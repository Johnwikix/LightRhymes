using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;
using Inst = WinExSpectrumTest.Service.WallpaperInstruction;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    private readonly List<Inst> _code = [];
    private readonly Dictionary<Inst, int> _ids = [];
    // Temporary component writes and unused varyings are pruned before
    // enforcing the smaller dispatch budget. No large IR crosses the ABI.
    private const int MaxTemporaryNodes = 512;
    private readonly int[] _width = new int[MaxTemporaryNodes];
    private readonly bool[] _varying = new bool[MaxTemporaryNodes];
    private readonly List<Vector4> _constants = [];
    private readonly Dictionary<string, int> _slots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _parameters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Size, JsonElement Annotation)> _uniforms = new(StringComparer.Ordinal);
    private int _samplers, _resolutions;
    internal bool MissingPointerState { get; private set; }

    private int Emit(Inst command, int simplifications = 0)
    {
        if (_ids.TryGetValue(command, out int found)) return found;
        int id = _code.Count;
        Require(id < _width.Length, "operator budget");
        try { _width[id] = WallpaperDialectHlsl.Check(command, _width.AsSpan(0, id), _constants.Count, 15); }
        catch (InvalidDataException) { Require(false, "incompatible expression types"); }
        // Remove redundant vector reconstruction caused by partial writes.
        // This never simplifies arithmetic, so NaNs and zero divisors are not
        // silently folded away.
        if (command.Op == Op.Swizzle && simplifications < 12)
        {
            var source = _code[command.A];
            int n = command.Index >> 8;
            if (n == _width[command.A] && (command.Index & 255) == (228 & ((1 << (n * 2)) - 1)))
                return command.A;
            if (source.Op == Op.Swizzle)
            {
                int packed = n << 8;
                for (int i = 0; i < n; i++)
                {
                    int part = (command.Index >> (2 * i)) & 3;
                    packed |= ((source.Index >> (2 * part)) & 3) << (2 * i);
                }
                return Emit(new(Op.Swizzle, source.A, Index: packed), simplifications + 1);
            }
            if (source.Op == Op.Construct)
            {
                int common = -1, packed = n << 8;
                for (int i = 0; i < n; i++)
                {
                    int part = (command.Index >> (2 * i)) & 3;
                    int input = source.A;
                    if (part >= _width[input]) { part -= _width[input]; input = source.B; }
                    if (part >= _width[input]) { part -= _width[input]; input = source.C; }
                    if (part >= _width[input]) { part -= _width[input]; input = source.D; }
                    if (_code[input].Op == Op.Swizzle)
                    {
                        part = (_code[input].Index >> (2 * part)) & 3;
                        input = _code[input].A;
                    }
                    if (i == 0) common = input;
                    else if (input != common) common = -1;
                    packed |= part << (i * 2);
                }
                if (common >= 0) return Emit(new(Op.Swizzle, common, Index: packed), simplifications + 1);
            }
        }
        bool a = command.A >= 0 && _varying[command.A];
        bool b = command.B >= 0 && _varying[command.B];
        bool c = command.C >= 0 && _varying[command.C];
        bool d = command.D >= 0 && _varying[command.D];
        // Only affine combinations of interpolants commute with rasterization.
        // Time, resolution and material arithmetic are constant over the quad.
        if (_vertex && (a || b || c || d))
            Require(command.Op switch
            {
                Op.Add or Op.Subtract or Op.Swizzle or Op.Construct or Op.Negative => true,
                Op.Dot or Op.Multiply => !a || !b,
                Op.Divide => !b,
                Op.Mix => !c || !a && !b,
                Op.Select => !a,
                _ => false
            }, "non-affine varying");
        _varying[id] = command.Op == Op.UV || a || b || c || d;
        _ids.Add(command, id);
        _code.Add(command);
        return id;
    }

    private int Num(float f) => Emit(new(Op.Literal, Value: f));
    private int Part(int id, int index)
    {
        while (_width[id] != 1)
        {
            var op = _code[id];
            if (op.Op == Op.Swizzle)
            {
                index = (op.Index >> (2 * index)) & 3;
                id = op.A;
            }
            else if (op.Op == Op.Construct)
            {
                if (index < _width[op.A]) id = op.A;
                else if ((index -= _width[op.A]) < _width[op.B]) id = op.B;
                else if ((index -= _width[op.B]) < _width[op.C]) id = op.C;
                else { index -= _width[op.C]; id = op.D; }
            }
            else return Emit(new(Op.Swizzle, id, Index: 256 + index));
        }
        return id;
    }

    private int Vector(int size, ReadOnlySpan<int> args)
    {
        Require(args.Length is > 0 and <= 4 && size is >= 1 and <= 4, "constructor arity");
        int a = args[0];
        if (args.Length == 1)
        {
            if (_width[a] == size) return a;
            Require(_width[a] is >= 1 and <= 4 && (_width[a] == 1 || _width[a] >= size), "constructor size");
            int mask = _width[a] == 1 ? 0 : 228 & ((1 << (2 * size)) - 1);
            return Emit(new(Op.Swizzle, a, Index: size * 256 + mask));
        }
        int output = Emit(new(Op.Construct, a, args[1], args.Length > 2 ? args[2] : -1, args.Length > 3 ? args[3] : -1));
        Require(_width[output] == size, "constructor width");
        return output;
    }

    private static bool TextureSlot(string text, string suffix, out int slot)
    {
        slot = -1;
        if (!text.StartsWith("g_Texture", StringComparison.Ordinal) || text.Length != 10 + suffix.Length ||
            !text.EndsWith(suffix, StringComparison.Ordinal) || text[9] is < '0' or > '3') return false;
        slot = text[9] - '0';
        return true;
    }

    private int Uniform(string name)
    {
        if (_parameters.TryGetValue(name, out int cached)) return cached;
        var (size, meta) = _uniforms[name];
        if (name == "g_Time" && size == 1) return Emit(new(Op.Time));
        if (name == "g_Frametime" && size == 1) return Emit(new(Op.FrameTime));
        if (name == "g_PointerPosition" && size == 2) return Emit(new(Op.Pointer));
        if (name == "g_PointerPositionLast" && size == 2) return Emit(new(Op.PreviousPointer));
        if (name == "g_PointerState" && size == 4)
        {
            MissingPointerState = true;
            return Vector(4, [Num(0)]);
        }
        if (name == "g_Screen" && size == 3) return Emit(new(Op.Screen));
        if (name is "g_TexelSize" or "g_TexelSizeHalf" && size == 2)
            return Emit(new(Op.Divide, Num(name == "g_TexelSize" ? 1 : .5f), Vector(2, [Emit(new(Op.Screen))])));
        if (size == 4 && TextureSlot(name, "Resolution", out int slot))
        {
            _resolutions |= 1 << slot;
            return Emit(new(Op.Resolution, Index: slot));
        }
        string? key = Label(meta, "material");
        Require(key is { Length: > 0 and <= 128 } && _constants.Count < WallpaperDialectHlsl.MaxConstants, "unbound uniform");
        var data = _constant(key!);
        if (data.ValueKind == JsonValueKind.Undefined) data = Property(meta, "default");
        if (data.ValueKind == JsonValueKind.Object) data = Property(data, "value");
        Vector4 value = default;
        if (size == 1 && data.ValueKind == JsonValueKind.Number) value.X = data.GetSingle();
        else
        {
            Require(data.ValueKind == JsonValueKind.String, "numeric material value");
            string[] components = data.GetString()!.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            Require(components.Length == size, "material vector size");
            for (int i = 0; i < size; i++)
            {
                Require(float.TryParse(components[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float number),
                    "invalid material component");
                value[i] = number;
            }
        }
        for (int i = 0; i < size; i++) Require(Math.Abs(value[i]) <= 1e8f, "material range");
        _constants.Add(value);
        int result = Emit(new(Op.Constant, Index: _constants.Count - 1));
        if (size < 4) result = Vector(size, [result]);
        _parameters[name] = result;
        return result;
    }

    private static JsonElement Property(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) ? v : default;
    private static string? Label(JsonElement o, string key) =>
        Property(o, key) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    private int Mask(string name, int size, bool write)
    {
        Require(name.Length is >= 1 and <= 4 && size <= 4, "swizzle width");
        int packed = name.Length * 256, used = 0;
        string members = "rgba".Contains(name[0]) ? "rgba" : "xyzw";
        for (int i = 0; i < name.Length; i++)
        {
            int part = members.IndexOf(name[i]);
            Require(part >= 0 && part < size && (!write || (used & (1 << part)) == 0), "swizzle component");
            used |= 1 << part;
            packed |= part << (i * 2);
        }
        return packed;
    }

    private int Expression() => Expression(out _);

    private int Expression(out bool integer, int minimum = 0)
    {
        Require(++_depth <= 40, "expression depth");
        integer = false;
        int left;
        string name = Take();
        if (name == "(") { left = Expression(out integer); Eat(")"); }
        else if (name is "+" or "-" or "!")
        {
            left = Expression(out integer, 8);
            if (name == "-" && integer) left = Num(-_code[left].Value);
            else if (name != "+") left = Emit(new(name == "-" ? Op.Negative : Op.Not, left));
        }
        else if (float.TryParse(name.AsSpan().TrimEnd('f'), NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
        {
            integer = name.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0;
            if (integer) Require(int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                number <= 16777216, "integer range");
            left = Num(f);
        }
        else if (Match("(")) left = Call(name, out integer);
        else if (_vars.TryGetValue(Element(name), out var v))
        {
            int valid = (1 << v.Width) - 1;
            if (Match("."))
            {
                int mask = Mask(Take(), v.Width, false);
                for (int i = 0; i < (mask >> 8); i++)
                    Require((v.Defined & (1 << ((mask >> (i * 2)) & 3))) != 0, "read unassigned component");
                left = Emit(new(Op.Swizzle, v.Id, Index: mask));
            }
            else { Require(v.Defined == valid, "uninitialized variable"); left = v.Id; integer = v.Integer; }
        }
        else if (_uniforms.ContainsKey(name)) left = Uniform(name);
        else if (_defines.TryGetValue(name, out float numeric)) { left = Num(numeric); integer = _integers.Contains(name); }
        else if (_common && name is "M_PI" or "M_PI_HALF" or "M_PI_2")
            left = Num(name switch { "M_PI" => MathF.PI, "M_PI_HALF" => MathF.PI / 2, _ => MathF.Tau });
        else if (_options.TryGetValue(name, out int n) || _defaults.TryGetValue(name, out n))
        {
            Require(n is >= -16777216 and <= 16777216, "combo range");
            left = Num(n);
            integer = true;
        }
        else { Require(false, "unknown identifier"); return -1; }
        while (Match("."))
        {
            Require(!integer, "integer swizzle");
            left = Emit(new(Op.Swizzle, left, Index: Mask(Take(), _width[left], false)));
        }
        while (true)
        {
            var (level, op) = Peek switch
            {
                "||" => (1, Op.Or),
                "&&" => (2, Op.And),
                "==" => (3, Op.Equal),
                "!=" => (3, Op.Unequal),
                "<" => (4, Op.Less),
                ">" => (4, Op.Greater),
                "<=" => (4, Op.LessEqual),
                ">=" => (4, Op.GreaterEqual),
                "+" => (5, Op.Add),
                "-" => (5, Op.Subtract),
                "*" => (6, Op.Multiply),
                "/" => (6, Op.Divide),
                "%" => (6, Op.Fmod),
                _ => (-1, Op.Literal)
            };
            if (level < minimum) break;
            Take();
            int right = Expression(out bool other, level + 1);
            integer = integer && other && level >= 5;
            Require(op != Op.Fmod || integer, "integer remainder requires integral operands");
            if (integer)
            {
                long a = (long)_code[left].Value, b = (long)_code[right].Value;
                Require(op is not (Op.Divide or Op.Fmod) || b != 0, "zero integer divisor");
                long folded = op switch { Op.Add => a + b, Op.Subtract => a - b, Op.Multiply => a * b, Op.Fmod => a % b, _ => a / b };
                Require(folded is >= -16777216 and <= 16777216, "integer range");
                left = Num(folded);
            }
            else left = Emit(new(op, left, right));
        }
        if (minimum == 0 && Match("?"))
        {
            int yes = Expression(out bool integral);
            Eat(":");
            int no = Expression(out bool alternate);
            Require(!integral || !alternate, "dynamic integer conditional");
            left = Emit(new(Op.Select, left, yes, no));
            integer = false;
        }
        _depth--;
        return left;
    }

    private int Call(string name, out bool integer)
    {
        integer = false;
        if (name is "texSample2D" or "texture2D" or "texSample2DLod")
        {
            Require(!_vertex && _slots.ContainsKey(Peek), "sampler binding");
            int slot = _slots[Take()];
            Eat(",");
            int uv = Expression();
            if (name == "texSample2DLod")
            {
                Eat(",");
                Require(Literal(Expression(), 0), "only the base texture level");
            }
            Eat(")");
            _samplers |= 1 << slot;
            return Emit(new(Op.Sample, uv, Index: slot));
        }
        if (name == "mul")
        {
            int p = Expression();
            Eat(",");
            if (_matrices.TryGetValue(Peek, out var rows))
            {
                Take();
                Eat(")");
                Require(_width[p] == 3, "matrix operand");
                return Vector(3, [Emit(new(Op.Dot, p, rows.X)), Emit(new(Op.Dot, p, rows.Y)), Emit(new(Op.Dot, p, rows.Z))]);
            }
            Eat("g_EffectTextureProjectionMatrixInverse");
            Eat(")");
            var position = _code[p];
            Require(_uniformTypes.ContainsKey("g_EffectTextureProjectionMatrixInverse") &&
                position.Op == Op.Construct && position.D < 0 && position.C >= 0 &&
                Literal(position.B, 0) && Literal(position.C, 1), "unsupported projective transform");
            return Emit(new(Op.ProjectLayer, p));
        }
        Span<int> args = stackalloc int[4];
        int count = 0;
        bool integral = true;
        if (!Match(")"))
        {
            do
            {
                Require(count < args.Length, "argument count");
                args[count++] = Expression(out bool inputInteger);
                integral &= inputInteger;
            } while (Match(","));
            Eat(")");
        }
        if (_functions.TryGetValue(name, out var fn)) return Inline(fn, args[..count]);
        if (integral && count > 0 && name is "min" or "max" or "abs" or "sign" or "clamp")
        {
            int a = (int)_code[args[0]].Value;
            int b = count > 1 ? (int)_code[args[1]].Value : 0;
            int c = count > 2 ? (int)_code[args[2]].Value : 0;
            int? result = (name, count) switch
            {
                ("min", 2) => Math.Min(a, b),
                ("max", 2) => Math.Max(a, b),
                ("abs", 1) => Math.Abs(a),
                ("sign", 1) => Math.Sign(a),
                ("clamp", 3) when b <= c => Math.Clamp(a, b, c),
                _ => null
            };
            Require(result.HasValue, "integer intrinsic arguments");
            integer = true;
            return Num(result.GetValueOrDefault());
        }
        int library = Library(name, args[..count]);
        if (library >= 0) return library;
        if (_blending && name == "ApplyBlending" && count == 4)
            return Blend(args[0], args[1], args[2], args[3]);
        if (_common && name == "greyscale")
        {
            Require(count == 1 && _width[args[0]] == 3, "greyscale arguments");
            return Emit(new(Op.Dot, args[0], Vector(3, [Num(.11f), Num(.59f), Num(.3f)])));
        }
        if (_common && name == "rotateVec2")
        {
            Require(count == 2 && _width[args[0]] == 2 && _width[args[1]] == 1, "rotation arguments");
            int x = Part(args[0], 0), y = Part(args[0], 1);
            int sine = Emit(new(Op.Sin, args[1])), cosine = Emit(new(Op.Cos, args[1]));
            int horizontal = Emit(new(Op.Subtract, Emit(new(Op.Multiply, x, cosine)), Emit(new(Op.Multiply, y, sine))));
            int vertical = Emit(new(Op.Add, Emit(new(Op.Multiply, x, sine)), Emit(new(Op.Multiply, y, cosine))));
            return Vector(2, [horizontal, vertical]);
        }
        int width = Size(name);
        if (width is >= 1 and <= 4) return Vector(width, args[..count]);
        Op op = name switch
        {
            "min" => Op.Min,
            "max" => Op.Max,
            "step" => Op.Step,
            "pow" => Op.Pow,
            "atan2" => Op.Atan2,
            "fmod" => Op.Fmod,
            "dot" => Op.Dot,
            "distance" => Op.Distance,
            "cross" => Op.Cross,
            "reflect" => Op.Reflect,
            "mix" or "lerp" => Op.Mix,
            "smoothstep" => Op.SmoothStep,
            "clamp" => Op.Clamp,
            "abs" => Op.Abs,
            "sin" => Op.Sin,
            "cos" => Op.Cos,
            "tan" => Op.Tan,
            "asin" => Op.Asin,
            "acos" => Op.Acos,
            "atan" => count == 2 ? Op.Atan2 : Op.Atan,
            "exp" => Op.Exp,
            "exp2" => Op.Exp2,
            "log" => Op.Log,
            "log2" => Op.Log2,
            "sqrt" => Op.Sqrt,
            "inversesqrt" or "rsqrt" => Op.Rsqrt,
            "length" => Op.Length,
            "normalize" => Op.Normalize,
            "floor" => Op.Floor,
            "ceil" => Op.Ceil,
            "round" => Op.Round,
            "frac" or "fract" => Op.Frac,
            "saturate" => Op.Saturate,
            "sign" => Op.Sign,
            _ => Op.Literal
        };
        Require(op != Op.Literal && count is >= 1 and <= 3, "unsupported intrinsic");
        return Emit(new(op, args[0], count > 1 ? args[1] : -1, count > 2 ? args[2] : -1));
    }
}
