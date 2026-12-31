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
    internal readonly List<(int Slot, int Width, string Key, JsonElement Value)> Parameters = [];
    private readonly HashSet<int> _dynamicSlots = [];
    internal Func<string, bool>? IsScriptTarget { get; init; }
    internal WallpaperPropertyBindings? ProjectProperties { get; init; }
    private readonly Dictionary<string, int> _slots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _parameters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Size, JsonElement Annotation)> _uniforms = new(StringComparer.Ordinal);
    private int _samplers, _resolutions;
    private readonly int[] _levels = new int[10];
    // One compiler-only logical slot. The usual live remap must find
    // physical space for both levels within the four existing SRVs.
    private const int AdjacentLevel = 10;
    private int _fractionalSlot = -1;
    private float _fraction;
    internal bool MissingPointerState { get; private set; }
    internal bool OpaqueFill { get; init; }

    private int Emit(Inst command, int simplifications = 0)
    {
        if (_ids.TryGetValue(command, out int found)) return found;
        int id = _code.Count;
        Require(id < _width.Length, "operator budget");
        // Logical sampler numbers exist only inside this reader. The worker
        // must still reject any nonphysical index at its trust boundary.
        var physical = command;
        if (command.Op is Op.Sample or Op.Resolution)
        {
            Require((uint)command.Index < AdjacentLevel ||
                command is { Op: Op.Sample, Index: AdjacentLevel } && _fractionalSlot >= 0, "logical texture index");
            physical = command with { Index = 0 };
        }
        // Band uploads are placed before the remaining constants after pruning.
        int constants = command.Op == Op.SineSum ? WallpaperDialectHlsl.MaxConstants : _constants.Count;
        try { _width[id] = WallpaperDialectHlsl.Check(physical, _width.AsSpan(0, id), constants, 15, CurrentStage); }
        catch (InvalidDataException) { Require(false, "incompatible expression types"); }
        // Static maps are UNORM. A single fetched component is finite and
        // nonnegative even for an invalid UV (ReadSlot returns zero). Keep
        // the original signed zero, never fold a runtime or graph input.
        if (FoldZeroSamples && !_vertex && !_mesh && command.Op == Op.Multiply && _width[id] == 1 &&
            _code[command.A].Op == Op.Swizzle && _code[_code[command.A].A] is
                { Op: Op.Sample, Index: > 0 and < AdjacentLevel } read &&
            (_inputMask & (1 << read.Index)) == 0 && MediaInputs?[read.Index] == null &&
            (read.Index != 1 || !_layerBound) && _levels[read.Index] == 0 && _fractionalSlot != read.Index &&
            Scalar(command.B, out float weight) && weight == 0 &&
            (_textures[read.Index] ?? _defaultsBySlot[read.Index]) is { } key &&
            _texture!(key) is { Atlas: null, Stream: null, Video: null, Media: WallpaperMediaSlot.None })
            return command.B;
        // Remove redundant vector reconstruction caused by partial writes.
        // This never simplifies arithmetic, so NaNs and zero divisors are not
        // silently folded away.
        if (command.Op == Op.Construct && simplifications < 12 && _code[command.A].Op == Op.Swizzle)
        {
            // Adjacent slices of the same register can be gathered directly,
            // even with repeated or out-of-order channels. No float arithmetic
            // moves across a texture read, condition or rounding boundary.
            int input = _code[command.A].A, mask = 0, width = 0;
            ReadOnlySpan<int> parts = [command.A, command.B, command.C, command.D];
            foreach (int part in parts)
            {
                if (part < 0) break;
                var node = _code[part];
                if (node.Op != Op.Swizzle || node.A != input) break;
                mask |= (node.Index & 255) << (width * 2);
                width += _width[part];
            }
            if (width == _width[id])
                return Emit(new(Op.Swizzle, input, Index: (width << 8) | mask), simplifications + 1);
        }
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
        if (_vertex && !_mesh && (a || b || c || d))
        {
            bool affine = command.Op switch
            {
                Op.Add or Op.Subtract or Op.Swizzle or Op.Construct or Op.Negative => true,
                Op.Dot or Op.Multiply => !a || !b,
                Op.Divide => !b,
                Op.Mix => !c || !a && !b,
                Op.Select => !a,
                _ => false
            };
            if (!affine || _cornerValues is { } corners &&
                (a && corners[command.A] || b && corners[command.B] || c && corners[command.C] || d && corners[command.D]))
            {
                Require(EffectQuad, "non-affine varying");
                (_cornerValues ??= new bool[MaxTemporaryNodes])[id] = true;
            }
        }
        _varying[id] = command.Op is Op.UV or Op.ProjectedXY || a || b || c || d;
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
            !text.EndsWith(suffix, StringComparison.Ordinal) || text[9] is < '0' or > '9') return false;
        slot = text[9] - '0';
        return true;
    }

    private int Uniform(string name)
    {
        if (_parameters.TryGetValue(name, out int cached)) return cached;
        var (size, meta) = _uniforms[name];
        if (_mesh)
        {
            if (name == "g_EyePosition" && size == 3) return Emit(new(Op.MeshEye));
            if (name == "g_LightAmbientColor" && size == 3) return Emit(new(Op.MeshAmbient));
            if (name == "g_LightSkylightColor" && size == 3) return Emit(new(Op.MeshSky));
            if (name == "g_TexelSize" && size == 2) return Emit(new(Op.MeshTexel));
            if (name == "g_TexelSizeHalf" && size == 2) return Emit(new(Op.Multiply, Emit(new(Op.MeshTexel)), Num(.5f)));
        }
        if (name == "g_Time" && size == 1) return Emit(new(Op.Time));
        if (name == "g_Frametime" && size == 1) return Emit(new(Op.FrameTime));
        if (name == "g_PointerPosition" && size == 2) return Emit(new(Op.Pointer));
        if (name == "g_ParallaxPosition" && size == 2) return Emit(new(Op.Parallax));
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
        var property = data;
        if (data.ValueKind == JsonValueKind.Object) data = Property(data, "value");
        Vector4 value = default;
        if (size == 1 && data.ValueKind == JsonValueKind.Number) value.X = data.GetSingle();
        else
        {
            Require(data.ValueKind == JsonValueKind.String, "numeric material value");
            var text = data.GetString()!;
            // Both image and mesh materials may serialize vectors as "x, y".
            // Keep empty comma fields so a missing component remains invalid.
            string[] components = text.Contains(',') ? text.Split(',', StringSplitOptions.TrimEntries)
                : text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            Require(components.Length == size, "material vector size");
            for (int i = 0; i < size; i++)
            {
                Require(float.TryParse(components[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float number),
                    "invalid material component");
                value[i] = number;
            }
        }
        for (int i = 0; i < size; i++) Require(Math.Abs(value[i]) <= 1e8f, "material range");
        if (size == 2 && Property(meta, "linked").ValueKind == JsonValueKind.True &&
            ProjectProperties?.TryLinkedSlider(property, out float scale) == true)
            value = new(scale, scale, 0, 0);
        int location = _constants.Count;
        _constants.Add(value);
        Parameters.Add((location, size, key!, property));
        if (IsScriptTarget?.Invoke(key!) == true || Property(property, "script").ValueKind == JsonValueKind.String ||
            Property(property, "animation").ValueKind == JsonValueKind.Object) _dynamicSlots.Add(location);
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

    private int Expression(out bool integer, int minimum = 0, bool xyOnly = false)
    {
        Require(++_depth <= 40, "expression depth");
        integer = false;
        int left;
        string name = Take();
        if (name == "(") { left = Expression(out integer, xyOnly: xyOnly); Eat(")"); }
        else if (name is "+" or "-" or "!")
        {
            left = Expression(out integer, 8, xyOnly);
            if (name == "-" && integer)
            {
                Require(_code[left].Op == Op.Literal, "dynamic integer negation");
                left = Num(-_code[left].Value);
            }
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
        else if (_vertex && ImageQuad && _positionUsesMatrix && name == "gl_Position")
        {
            // Only this vertex-stage quotient is an interpolant. Reading
            // arbitrary clip components in the pixel program is not equivalent.
            Eat(".");
            Eat("xy");
            Eat("/");
            Eat("gl_Position");
            Eat(".");
            Eat("w");
            Require(minimum <= 6 && Peek != ".", "projected quotient precedence");
            left = Emit(new(Op.ProjectedXY));
        }
        else if (SpectrumOf(name, out var spectrum)) left = SpectrumValue(spectrum);
        else if (name == _packedVarying) left = PackedInput();
        else if (name == _offsetTable) left = TableElement();
        else if (_vars.TryGetValue(FieldName(Element(name)), out var v))
        {
            Require(v.IndexBound == 0, "index-only variable in arithmetic");
            int valid = (1 << v.Width) - 1;
            if (Match("."))
            {
                int mask = Mask(Take(), v.Width, false);
                for (int i = 0; i < (mask >> 8); i++)
                    Require((v.Defined & (1 << ((mask >> (i * 2)) & 3))) != 0, "read unassigned component");
                left = Emit(new(Op.Swizzle, v.Id, Index: mask));
            }
            // A vec2 initializer only consumes XY through component-wise
            // arithmetic. Narrow at the input so later Z/W swizzles fail.
            // Function arguments and reductions parse with the full mask.
            else if (xyOnly && _calling.Count == 0 && v.Width > 2 && v.Defined == 3 &&
                _fragmentInputs.Contains(name))
                left = Vector(2, [v.Id]);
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
            int right = Expression(out bool other, level + 1, xyOnly && level >= 5);
            integer = integer && other && level >= 5;
            Require(op != Op.Fmod || integer, "integer remainder requires integral operands");
            if (integer)
            {
                Require(_code[left].Op == Op.Literal && _code[right].Op == Op.Literal, "dynamic integer arithmetic");
                long a = (long)_code[left].Value, b = (long)_code[right].Value;
                Require(op is not (Op.Divide or Op.Fmod) || b != 0, "zero integer divisor");
                long folded = op switch { Op.Add => a + b, Op.Subtract => a - b, Op.Multiply => a * b, Op.Fmod => a % b, _ => a / b };
                Require(folded is >= -16777216 and <= 16777216, "integer range");
                left = Num(folded);
            }
            else left = Binary(op, left, right);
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

    // HLSL promotes a scalar boolean mask to exactly zero or one for
    // multiplication. Keep the SSA representation explicitly typed.
    private int Binary(Op op, int left, int right)
    {
        // HLSL arithmetic on two vectors truncates the larger operand
        // to matching leading lanes. A scalar still broadcasts normally.
        if (op is Op.Add or Op.Subtract or Op.Multiply or Op.Divide &&
            _width[left] is > 1 and < 5 && _width[right] is > 1 and < 5 && _width[left] != _width[right])
        {
            int common = Math.Min(_width[left], _width[right]);
            left = Vector(common, [left]);
            right = Vector(common, [right]);
        }
        if (op == Op.Multiply && (_width[left] != _width[right] || !_mesh && !_vertex && _width[left] == WallpaperDialectHlsl.Boolean))
        {
            if (_width[left] == WallpaperDialectHlsl.Boolean)
                left = Emit(new(Op.Select, left, Num(1), Num(0)));
            if (_width[right] == WallpaperDialectHlsl.Boolean)
                right = Emit(new(Op.Select, right, Num(1), Num(0)));
        }
        return Emit(new(op, left, right));
    }

    // Missing UV components cannot influence a sample of a verified constant
    // map. Resolve the actual project override before the default, and accept
    // only bounded, uncropped CPU pixels. Never apply this to graph inputs.
    private bool ConstantSample(int slot)
    {
        if (_mesh || _texture == null || MediaInputs?[slot] != null ||
            (_inputMask & (1 << slot)) != 0 || slot == 1 && _layerBound ||
            _at + 3 >= _tokens.Count || _tokens[_at + 1].Text != "." || _tokens[_at + 3].Text != ")" ||
            !_links.TryGetValue(Peek, out var producer) || !_vars.TryGetValue(Peek, out var variable) ||
            variable != (producer with { ReadOnly = true }))
            return false;
        int mask = Mask(_tokens[_at + 2].Text, producer.Width, false);
        if ((mask >> 8) != 2) return false;
        int required = (1 << (mask & 3)) | (1 << ((mask >> 2) & 3));
        if ((producer.Defined & required) == required) return false;
        if (_constantImages[slot] == null)
        {
            string? key = _textures[slot] ?? _defaultsBySlot[slot];
            _constantImages[slot] = key != null && _texture(key) is
                { Encoded: false, BlockCompressed: false, Atlas: null, Stream: null, Channels: 4,
                  X: 0, Y: 0, Data.Length: >= 4 and <= 262144 } p &&
                p.StoredWidth == p.Width && p.StoredHeight == p.Height &&
                (long)p.Width * p.Height * 4 == p.Data.Length &&
                !System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(p.Data.AsSpan())
                    .ContainsAnyExcept(BitConverter.ToUInt32(p.Data));
        }
        if (_constantImages[slot] != true) return false;
        Take();
        Take();
        Take();
        return true;
    }

    // Each logical sampler has one fixed LOD, with two views for a fractional
    // value. Check before interning so identical UVs cannot hide a mixed level.
    private void RegisterSample(int slot, int mip = 0, float fraction = 0)
    {
        int bit = 1 << slot;
        Require((_samplers & bit) == 0 || _levels[slot] == mip && fraction ==
            (slot == _fractionalSlot ? _fraction : 0), "mixed texture levels");
        if (mip > 0 || fraction > 0)
            Require((_inputMask & bit) == 0 && (slot != 1 || !_layerBound) && MediaInputs?[slot] == null &&
                (_textures[slot] ?? _defaultsBySlot[slot]) != null,
                "explicit mip requires a static material texture");
        if (fraction > 0)
        {
            Require(_fractionalSlot < 0 || _fractionalSlot == slot, "multiple fractional mip inputs");
            _fractionalSlot = slot;
            _fraction = fraction;
        }
        _samplers |= bit;
        _levels[slot] = mip;
    }

    private int Call(string name, out bool integer)
    {
        integer = false;
        if (_blending && name == "BlendOpacity")
        {
            int source = Expression();
            Eat(",");
            int overlay = Expression();
            Eat(",");
            Eat("BlendLinearDodge");
            Eat(",");
            int opacity = Expression();
            Eat(")");
            Require(_width[source] == 3 && _width[overlay] is 1 or 3 && _width[opacity] == 1, "blend arguments");
            int result = Emit(new(Op.Min, Emit(new(Op.Add, source, overlay)), Num(1)));
            return Emit(new(Op.Mix, source, result, opacity));
        }
        if (name is "texSample2D" or "texture2D" or "texSample2DLod")
        {
            Require(!_vertex && _slots.ContainsKey(Peek), "sampler binding");
            int slot = _slots[Take()];
            Eat(",");
            int uv;
            // The 2D texture macro consumes only XY, even when the
            // interpolator is declared wider. Do not relax other reads.
            if (!_mesh && name == "texSample2D" && _at + 1 < _tokens.Count && _tokens[_at + 1].Text == ")" &&
                _vars.TryGetValue(Peek, out var coord) && coord.Width is >= 2 and <= 4 && (coord.Defined & 3) == 3)
            {
                Take();
                uv = Vector(2, [coord.Id]);
            }
            else uv = ConstantSample(slot) ? Vector(2, [Num(.5f)]) : Expression();
            int mip = 0;
            float fraction = 0;
            if (name == "texSample2DLod")
            {
                Eat(",");
                int lod = Expression();
                var level = _code[lod];
                float value = level.Op == Op.Literal ? level.Value : float.NaN;
                if (level.Op == Op.Negative && _code[level.A].Op == Op.Literal) value = -_code[level.A].Value;
                if (level.Op == Op.Swizzle && _width[lod] == 1 && _code[level.A].Op == Op.Constant)
                {
                    int index = _code[level.A].Index;
                    if (!_dynamicSlots.Contains(index)) value = _constants[index][level.Index & 3];
                }
                Require(float.IsFinite(value) && value <= 14 &&
                    (!_mesh || value <= 0 || value == MathF.Truncate(value)), "invalid or dynamic texture LOD");
                if (value > 0)
                {
                    mip = (int)value;
                    fraction = value - mip;
                }
            }
            Eat(")");
            if (_mesh) slot = MeshSampler(slot, mip);
            else RegisterSample(slot, mip, fraction);
            int lower = Emit(new(Op.Sample, uv, Index: slot));
            return fraction == 0 ? lower : Emit(new(Op.Mix, lower,
                Emit(new(Op.Sample, uv, Index: AdjacentLevel)), Num(fraction)));
        }
        if (name == "mul")
        {
            if (IsMatrix2) return MatrixProduct();
            if (_vertex && !_mesh && _position && _calling.Count == 0 && HomogeneousInput(_at))
                return EffectPosition();
            if (!_mesh && !_vertex && _matrices.TryGetValue(Peek, out var columns))
            {
                Require(columns.At < _at && !_vars.ContainsKey(Take()), "matrix visibility");
                Eat(",");
                int operand = Expression();
                Eat(")");
                Require(_width[operand] == 3, "matrix operand");
                int x = Emit(new(Op.Multiply, columns.X, Part(operand, 0)));
                int y = Emit(new(Op.Multiply, columns.Y, Part(operand, 1)));
                int z = Emit(new(Op.Multiply, columns.Z, Part(operand, 2)));
                return Emit(new(Op.Add, Emit(new(Op.Add, x, y)), z));
            }
            if (_mesh && _matrices2 != null && _matrices2.TryGetValue(Peek, out var rows2))
            {
                Take();
                Eat(",");
                int v = Expression();
                Eat(")");
                Require(_width[v] == 2, "matrix-vector dimensions");
                return Vector(2, [Emit(new(Op.Dot, rows2.X, v)), Emit(new(Op.Dot, rows2.Y, v))]);
            }
            if (_mesh && _vertex && _calling.Count == 0 && _bases.TryGetValue(Peek, out var basis))
            {
                Require(!_vars.ContainsKey(Take()), "shadowed tangent frame");
                Eat(",");
                int operand = Expression();
                Eat(")");
                Require(_width[operand] == 3, "tangent-space operand");
                return Vector(3, [Emit(new(Op.Dot, basis.U, operand)), Emit(new(Op.Dot, basis.V, operand)),
                    Emit(new(Op.Dot, basis.W, operand))]);
            }
            int p = Expression();
            Eat(",");
            if (IsMatrix2) return MatrixProduct(p);
            if (_mesh && Peek is "g_ModelMatrix" or "g_ViewProjectionMatrix" or "g_ModelViewProjectionMatrix" or "mat3" or "CAST3X3")
                return MeshTransform(p);
            if (_directions.Contains(Peek))
            {
                Require(_vertex && _calling.Count == 0 && !_vars.ContainsKey(Peek) &&
                    _width[p] == 3 && Literal(Part(p, 2), 0), "projected direction");
                Take();
                Eat(")");
                Eat(".");
                Eat("xy");
                // w = 0 excludes the translation from the inverse affine map.
                // Only XY is defined for the scene's planar geometry.
                int clip = Vector(4, [p, Num(0)]);
                return Vector(2, [Emit(new(Op.ProjectLayer, clip))]);
            }
            if (_matrices.TryGetValue(Peek, out var rows))
            {
                Require(rows.At < _at && !_vars.ContainsKey(Take()), "matrix visibility");
                Eat(")");
                Require(_width[p] == 3, "matrix operand");
                return Vector(3, [Emit(new(Op.Dot, p, rows.X)), Emit(new(Op.Dot, p, rows.Y)), Emit(new(Op.Dot, p, rows.Z))]);
            }
            string matrix = Peek;
            bool modelInverse = !_mesh && _vertex && matrix == "g_ModelViewProjectionMatrixInverse";
            bool effectInverse = !_mesh && !_vertex && EffectQuad && matrix == "g_EffectModelViewProjectionMatrixInverse";
            if (modelInverse || effectInverse) Take();
            else Eat("g_EffectTextureProjectionMatrixInverse");
            Eat(")");
            var position = _code[p];
            Require(!_vars.ContainsKey(matrix) && _uniformTypes.TryGetValue(matrix, out string? matrixType) &&
                matrixType == "mat4" &&
                position.Op == Op.Construct && position.D < 0 && position.C >= 0 &&
                Literal(position.B, 0) && Literal(position.C, 1), "unsupported projective transform");
            if (modelInverse && EffectQuad && TerminalQuad && _positionUsesMatrix && !_varying[p] && _width[p] == 4 &&
                EffectSize.X is >= 1 and <= 16384 && EffectSize.Y is >= 1 and <= 16384 &&
                Peek == "." && _at + 1 < _tokens.Count && _tokens[_at + 1].Text == "xyw")
            {
                // The plane inverse cannot recover Z. Preserve homogeneous W
                // for the authored divide, and convert only XY to layer pixels.
                Eat(".");
                Eat("xyw");
                int projected = Emit(new(Op.ProjectLayer, p));
                int xyw = Emit(new(Op.Swizzle, projected, Index: Mask("xyw", 4, false)));
                int scale = Vector(3, [Num(EffectSize.X * .5f), Num(EffectSize.Y * .5f), Num(1)]);
                return Emit(new(Op.Multiply, xyw, scale));
            }
            if (effectInverse)
            {
                // ProjectLayer returns centered Y-up coordinates spanning
                // [-1,1]. An inverse model transform instead returns local
                // pixels, independent of the current offscreen target size.
                Eat(".");
                Eat("xy");
                Require(EffectSize.X is >= 1 and <= 16384 && EffectSize.Y is >= 1 and <= 16384, "effect size");
                int scale = Vector(2, [Num(EffectSize.X * .5f), Num(EffectSize.Y * .5f)]);
                return Emit(new(Op.Multiply, Vector(2, [Emit(new(Op.ProjectLayer, p))]), scale));
            }
            if (modelInverse)
            {
                // A pointer varying may be present even with its consumer
                // disabled. Give the unsupported result a private, uninterned
                // SSA identity. Prune rejects every surviving dependency.
                int id = _code.Count;
                Require(id < MaxTemporaryNodes && _width[p] == 4 && !_varying[p], "inverse operand");
                _width[id] = 4;
                _code.Add(new(Op.ProjectLayer, p));
                (_unavailableTransforms ??= []).Add(id);
                return id;
            }
            return Emit(new(Op.ProjectLayer, p));
        }
        if (_mesh && !_vertex && _meshHeader && name == "ComputeLightSpecular" && !_functions.ContainsKey(name))
            return LightContribution();
        Span<int> args = stackalloc int[4];
        Span<Spectrum> channels = stackalloc Spectrum[4];
        _functions.TryGetValue(name, out var overloads);
        var fn = overloads?[0];
        Require(fn == null || fn.Result > 0, "invalid call in expression");
        int count = 0;
        bool integral = true;
        if (!Match(")"))
        {
            do
            {
                Require(count < args.Length, "argument count");
                if (fn != null && count < fn.Parameters.Count && fn.Parameters[count].Count > 0)
                {
                    Require(SpectrumOf(Take(), out channels[count]), "expected spectrum argument");
                    count++;
                }
                else
                {
                    args[count++] = Expression(out bool inputInteger);
                    integral &= inputInteger;
                }
            } while (Match(","));
            Eat(")");
        }
        if (overloads is { Count: > 1 })
        {
            fn = null;
            foreach (var candidate in overloads)
            {
                bool exact = candidate.Parameters.Count == count;
                for (int i = 0; exact && i < count; i++)
                    exact = candidate.Parameters[i].Width == _width[args[i]];
                if (!exact) continue;
                Require(candidate.Start < _at && fn == null, "ambiguous or forward overload");
                fn = candidate;
            }
            Require(fn != null, "no matching overload");
        }
        if (fn != null) return Inline(fn, args[..count], channels);
        // With an opaque fill the background term has zero weight. Do not
        // require an otherwise unused framebuffer or substitute a texture.
        if (OpaqueFill && !_mesh && !_vertex && name is "mix" or "lerp" && count == 3 &&
            _code[args[0]] is { Op: Op.Swizzle, Index: 0x324 } background &&
            _code[background.A] is { Op: Op.Sample, Index: > 0 and < AdjacentLevel } read &&
            (_inputMask & (1 << read.Index)) == 0 && _textures[read.Index] == null &&
            _defaultsBySlot[read.Index] == "_rt_FullFrameBuffer" &&
            _code[args[1]] is { Op: Op.Swizzle, Index: 0x324 } foreground &&
            _code[args[2]] is { Op: Op.Swizzle, Index: 0x103 } alpha &&
            foreground.A == alpha.A && _code[foreground.A] is { Op: Op.Sample, Index: 0 } sample &&
            _code[sample.A].Op == Op.UV) return args[1];
        if (name == "int" && count == 1 && integral && _code[args[0]].Op == Op.Literal)
        {
            integer = true;
            return args[0];
        }
        if (!_vertex && _meshHeader && name == "DecompressNormal" && count == 1)
        {
            if (_mesh) return Normal(args[0]);
            Require(ImageQuad && _code[args[0]] is { Op: Op.Sample, Index: 1 } &&
                _textures[1] != null && !_layerBound && _levels[1] == 0, "normal input");
            var texture = _texture!(_textures[1]!);
            Require(texture.StraightAlpha, "normal texture layout");
            return Normal(args[0], texture.TextureFormat);
        }
        if (_mesh && !_vertex && _meshHeader && name is "ComputeMaterialSpecularPower" or "ComputeMaterialSpecularStrength")
        {
            Require(count == 2 && _width[args[0]] == 1 && _width[args[1]] == 1, "surface parameters");
            int rough = args[0], metal = args[1];
            if (name == "ComputeMaterialSpecularPower")
                return Emit(new(Op.Multiply, Emit(new(Op.Subtract, Num(1.01f), rough)),
                    Emit(new(Op.Mix, Num(400), Num(250), metal))));
            int gain = Emit(new(Op.Add, Num(.5f), Emit(new(Op.Multiply, metal, Num(.5f)))));
            return Emit(new(Op.Multiply, gain, Emit(new(Op.Subtract, Num(1), Emit(new(Op.Multiply, rough, Num(.9f)))))));
        }
        if (!_mesh && !_vertex && name == "mod")
        {
            if (_scalarModulo)
            {
                Require(count == 2 && _width[args[0]] == 1 && _width[args[1]] == 1, "scalar modulo arguments");
                return FloatModulo(args[0], args[1]);
            }
            Require(count == 2 && _width[args[0]] is >= 1 and <= 4 &&
                (_width[args[1]] == 1 || _width[args[1]] == _width[args[0]]), "modulo operands");
            // The desktop macro floors the quotient. Two integer operands
            // divide with truncation before the floor, unlike a float phase.
            if (integral) return Emit(new(Op.Fmod, args[0], args[1]));
            return FloatModulo(args[0], args[1]);
        }
        if (integral && count > 0 && name is "min" or "max" or "abs" or "sign" or "clamp")
        {
            for (int i = 0; i < count; i++) Require(_code[args[i]].Op == Op.Literal, "dynamic integer intrinsic");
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
            return Blend(args[0], args[1], args[2], Vector(1, [args[3]]));
        if (_blending && name == "ContrastSaturationBrightness" && count == 4)
        {
            Require(_width[args[0]] == 3 && _width[args[1]] == 1 && _width[args[2]] == 1 &&
                _width[args[3]] == 1, "contrast arguments");
            int bright = Emit(new(Op.Multiply, args[0], args[1]));
            int intensity = Emit(new(Op.Dot, bright, Vector(3, [Num(.2125f), Num(.7154f), Num(.0721f)])));
            int color = Emit(new(Op.Mix, Vector(3, [intensity]), bright, args[2]));
            return Emit(new(Op.Mix, Vector(3, [Num(.5f)]), color, args[3]));
        }
        if (name == "log10" && count == 1)
            return Emit(new(Op.Multiply, Emit(new(Op.Log2, args[0])), Num(MathF.Log10(2))));
        if (name == "radians" && count == 1)
            return Emit(new(Op.Multiply, args[0], Num(MathF.PI / 180)));
        if (!_mesh && !_vertex && name == "dot" && count == 2 && _width[args[0]] is >= 2 and <= 4 &&
            _width[args[1]] is >= 2 and <= 4)
        {
            int common = Math.Min(_width[args[0]], _width[args[1]]);
            return Emit(new(Op.Dot, Vector(common, [args[0]]), Vector(common, [args[1]])));
        }
        if (_blending && count == 1 && name is "RGBToHSL" or "HSLToRGB")
            return Emit(new(name == "RGBToHSL" ? Op.RgbToHsl : Op.HslToRgb, args[0]));
        if (_common && count == 1 && name is "rgb2hsv" or "hsv2rgb")
            return Emit(new(name == "rgb2hsv" ? Op.RgbToHsv : Op.HsvToRgb, args[0]));
        if (_common && name == "greyscale")
        {
            Require(count == 1 && _width[args[0]] == 3, "greyscale arguments");
            return Emit(new(Op.Dot, args[0], Vector(3, [Num(.11f), Num(.59f), Num(.3f)])));
        }
        if (_common && name == "rotateVec2" || _blur && name == "blurRotateVec2")
        {
            Require(count == 2 && _width[args[0]] == 2 && _width[args[1]] == 1, "rotation arguments");
            return Rotate(args[0], args[1]);
        }
        int width = Size(name);
        if (!_mesh && !_vertex && name == "float" && count == 1 && _width[args[0]] == WallpaperDialectHlsl.Boolean)
            return Emit(new(Op.Select, args[0], Num(1), Num(0)));
        if (width is >= 1 and <= 4) return Vector(width, args[..count]);
        Op op = name switch
        {
            "min" => Op.Min,
            "ddx" or "dFdx" when !_vertex => Op.Ddx,
            "ddy" or "dFdy" when !_vertex => Op.Ddy,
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
