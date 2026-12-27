using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    private readonly record struct Variable(int Width, int Id = -1, int Defined = 0, bool ReadOnly = false,
        bool Integer = false, int IndexBound = 0)
    {
        internal static Variable Full(int width, int id, bool frozen = false) => new(width, id, (1 << width) - 1, frozen);
    }
    private sealed record Function(int Start, int Result, List<(string Name, int Width, int Count)> Parameters);
    private Dictionary<string, Variable> _vars = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Function> _functions = new(StringComparer.Ordinal);
    private readonly HashSet<Function> _calling = [];
    private readonly HashSet<Function> _called = [];
    private readonly Dictionary<string, int> _outputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Variable> _links = new(StringComparer.Ordinal);
    private readonly HashSet<string> _positionAliases = new(StringComparer.Ordinal);
    private readonly List<(int At, string Name, Variable Value)> _globalConstants = [];
    private readonly Dictionary<string, string> _uniformTypes = new(StringComparer.Ordinal);
    private readonly string?[] _defaultsBySlot = new string?[10];
    private Func<string, WallpaperPixels>? _texture;
    internal Func<string, int, WallpaperPixels>? SelectMip { get; init; }
    private readonly bool?[] _constantImages = new bool?[10];
    private bool _position, _matrix, _written;
    internal bool ImageQuad { get; init; }
    private bool _projectedQuad;
    private int _blockDepth;
    private string Peek => _tokens[_at].Text;

    internal WallpaperDialect Parse(byte[] vertex, byte[] fragment, Func<string, WallpaperPixels> texture,
        WallpaperPixels? layer)
    {
        _layerBound = layer != null;
        _texture = texture;
        var v = Lines(vertex, true);
        var f = Lines(fragment, false);
        Lex(v, true);
        Stage();
        Lex(f, false);
        Stage();
        Prune();
        Require(_code.Count <= WallpaperDialectHlsl.MaxInstructions, "live operator budget");
        foreach (string key in _options.Keys)
            Require(_defaults.ContainsKey(key) || _switches.Contains(key) ||
                _materialSwitches != null && key == "VERSION" && _options[key] == 2, "unrecognized combo");
        // Retain graph binding indices, including explicit history. Never
        // alias a static mask over a live graph or layer input.
        int used = _samplers | _resolutions;
        int mask = _inputMask | (used & 15);
        Span<int> slots = stackalloc int[10];
        for (int i = 0; i < slots.Length; i++)
        {
            slots[i] = i;
            if (i < 4 || (used & (1 << i)) == 0) continue;
            Require(mask != 15, "more than four simultaneous inputs");
            int free = System.Numerics.BitOperations.TrailingZeroCount((uint)~mask);
            slots[i] = free;
            mask |= 1 << free;
        }
        for (int i = 0; i < _code.Count; i++)
        {
            var op = _code[i];
            if (op.Op is Op.Sample or Op.Resolution) _code[i] = op with { Index = slots[op.Index] };
        }
        var maps = new WallpaperPixels?[4];
        for (int i = 0; i < slots.Length; i++)
        {
            int bit = 1 << i;
            if ((_inputMask & bit) != 0) continue;
            if (((_samplers | _resolutions) & bit) == 0) continue;
            string? key = _textures[i] ?? _defaultsBySlot[i];
            Require(key != null || i == 1 && layer != null, "missing texture");
            maps[slots[i]] = _levels[i] > 0 ? LoadMip(i, key!) :
                i == 1 && layer != null ? layer : texture(key!);
        }
        WallpaperInstruction[] instructions = [.. _code];
        if (_audioBindings.Count != 0 && !_hasRecurrence) OrderLiterals(instructions);
        int samples = 0;
        try { samples = WallpaperDialectHlsl.SampleCost(instructions); }
        catch (InvalidDataException) { Require(false, "texture instructions or recurrence budget"); }
        return new(instructions, [.. _constants], maps, samples, mask) { Audio = [.. _audioBindings] };
    }

    // An unrolled spectrum index can intern a numeric literal long before
    // its first arithmetic use. Emit each literal immediately before that
    // use to give the same expression the same program identity. Arithmetic
    // order, operand values and all constant slots remain unchanged.
    private void OrderLiterals(WallpaperInstruction[] instructions)
    {
        int[] ids = new int[instructions.Length];
        Array.Fill(ids, -1);
        int next = 0;
        for (int i = 0; i < _code.Count; i++)
        {
            var op = _code[i];
            if (op.Op == Op.Literal) continue;
            var current = op with { A = Id(op.A), B = Id(op.B), C = Id(op.C), D = Id(op.D) };
            ids[i] = next;
            instructions[next++] = current;
        }
        Require(next == instructions.Length, "literal layout");

        int Id(int old)
        {
            if (old < 0) return -1;
            if (ids[old] >= 0) return ids[old];
            Require(_code[old].Op == Op.Literal, "literal reference");
            ids[old] = next;
            instructions[next++] = _code[old];
            return ids[old];
        }
    }

    private WallpaperPixels LoadMip(int slot, string key)
    {
        static string PathOf(string name)
        {
            name = name.Replace('\\', '/');
            if (!name.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)) name = "materials/" + name;
            return Path.GetExtension(name).ToLowerInvariant() is ".tex" or ".jpg" or ".jpeg" or ".png"
                ? name : name + ".tex";
        }

        string path = PathOf(key);
        Require(SelectMip != null && path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase),
            "explicit mip requires a TEX file");
        for (int i = 0; i < _levels.Length; i++)
        {
            if (i == slot || ((_samplers | _resolutions) & (1 << i)) == 0) continue;
            if ((_textures[i] ?? _defaultsBySlot[i]) is { } other)
                Require(!path.Equals(PathOf(other), StringComparison.OrdinalIgnoreCase), "aliased mip input");
        }
        return SelectMip!(path, _levels[slot]);
    }

    // Drop unused varyings only after validating both stages and all helper
    // bodies. Walk backwards without recursion or expanding shared expressions.
    private void Prune()
    {
        var live = new bool[_code.Count];
        live[^1] = true;
        for (int i = live.Length - 1; i >= 0; i--)
        {
            if (_code[i].Op == Op.MeshWrite) live[i] = true;
            if (!live[i]) continue;
            var op = _code[i];
            if (op.A >= 0) live[op.A] = true;
            if (op.B >= 0) live[op.B] = true;
            if (op.C >= 0) live[op.C] = true;
            if (op.D >= 0) live[op.D] = true;
        }
        int count = 0;
        int[] ids = new int[live.Length];
        ulong constants = 0;
        _samplers = _resolutions = 0;
        for (int i = 0; i < live.Length; i++)
        {
            if (!live[i]) continue;
            var op = _code[i];
            if (op.Op == Op.Sample) _samplers |= 1 << op.Index;
            if (op.Op == Op.Resolution) _resolutions |= 1 << op.Index;
            if (op.Op == Op.Constant) constants |= 1UL << op.Index;
            int packed = WallpaperDialectHlsl.SpectrumSize(op.Op) / 4;
            if (packed > 0) constants |= ((1UL << packed) - 1) << op.Index;
            ids[i] = count;
            _code[count++] = op with { A = Id(op.A), B = Id(op.B), C = Id(op.C), D = Id(op.D) };
        }
        _code.RemoveRange(count, _code.Count - count);
        constants |= _meshVertexConstants;
        if (_mesh && _vertex) _meshVertexConstants = constants;
        else
        {
            Parameters.RemoveAll(item => (constants & (1UL << item.Slot)) == 0);
            _audioBindings.RemoveAll(item => (constants & (1UL << item.Slot)) == 0);
        }
        int Id(int old) => old < 0 ? -1 : ids[old];
    }

    private readonly HashSet<string> _switches = new(StringComparer.Ordinal);
    private string Take()
    {
        Require(--_fuel >= 0 && Peek.Length > 0, "unexpected end or work budget");
        return _tokens[_at++].Text;
    }
    private bool Match(string token)
    {
        if (Peek != token) return false;
        Take();
        return true;
    }
    private void Eat(string token) => Require(Match(token), "unexpected token, expected " + token);
    private string Name()
    {
        Require(Peek.Length > 0 && (Peek[0] == '_' || char.IsAsciiLetter(Peek[0])), "identifier expected");
        return Take();
    }
    private static int Size(string type) => type switch
    {
        "float" => 1,
        "vec2" or "CAST2" => 2,
        "vec3" or "CAST3" => 3,
        "vec4" or "CAST4" => 4,
        "bool" => WallpaperDialectHlsl.Boolean,
        _ => 0
    };

    private void Stage()
    {
        _vars.Clear();
        _functions.Clear();
        _uniforms.Clear();
        _slots.Clear();
        _spectra.Clear();
        _globalConstants.Clear();
        _arrays.Clear();
        _matrices.Clear();
        _matrices2 = null;
        _directions.Clear();
        _called.Clear();
        var globals = new HashSet<string>(StringComparer.Ordinal);
        bool main = false;
        while (Peek != "")
        {
            int line = _tokens[_at].Line;
            string qualifier = Peek is "attribute" or "uniform" or "varying" or "const" ? Take() : "";
            // Desktop shader stages represent precision-qualified GLSL
            // attributes, varyings and uniforms as 32-bit values.
            if (qualifier.Length != 0 && Peek is "lowp" or "mediump" or "highp") Take();
            string type = Name();
            int width = Size(type);
            string name = Name();
            Require(globals.Add(name) && globals.Count <= 128 && !name.StartsWith("gl_", StringComparison.Ordinal),
                "ambiguous global");
            if (qualifier == "")
            {
                // A global without an initializer may be shadowed by a local
                // declaration. Do not insert an implicit zero into either
                // scope. All unshadowed reads and assignments remain invalid.
                if (width > 0 && Match(";"))
                {
                    Require(!_defines.ContainsKey(name) && !_options.ContainsKey(name) &&
                        !_defaults.ContainsKey(name), "ambiguous global placeholder");
                    continue;
                }
                Eat("(");
                if (name == "main")
                {
                    Require(type == "void" && !main, "entry type");
                    Match("void");
                    Eat(")");
                    main = true;
                    if (!_vertex) _vars.Add("gl_FragColor", new(4));
                    else if (_mesh) _vars.Add("gl_Position", new(4));
                    Block();
                    ValidateUncalledFunctions();
                    if (_vertex && _mesh) ExportMesh();
                    else if (_vertex)
                    {
                        Require(_written, "missing position");
                        foreach (var item in _outputs) _links.Add(item.Key, _vars[item.Key]);
                    }
                    else
                    {
                        var output = _vars["gl_FragColor"];
                        Require(output.Defined == 15, "incomplete fragment output");
                        if (output.Id != _code.Count - 1)
                        {
                            Require(_code.Count < _width.Length, "output budget");
                            _code.Add(new(Op.Swizzle, output.Id, Index: 4 * 256 + 228));
                        }
                    }
                    Require(Peek == "", "unexpected entry suffix");
                    break;
                }
                Require(width > 0 && _functions.Count < 12, "function signature");
                List<(string, int, int)> args = [];
                if (!Match(")"))
                {
                    do
                    {
                        Match("const");
                        Match("in");
                        int size = Size(Name());
                        Require(size > 0 && args.Count < 4, "function parameter");
                        string parameter = Name();
                        int length = 0;
                        if (Match("["))
                        {
                            length = ConstantIndex();
                            Require(size == 1 && length is 16 or 32 or 64, "spectrum parameter extent");
                            Eat("]");
                        }
                        args.Add((parameter, size, length));
                    } while (Match(","));
                    Eat(")");
                }
                _functions.Add(name, new(_at, width, args));
                Eat("{");
                int braces = 1;
                while (braces > 0)
                {
                    string item = Take();
                    if (item == "{") braces++;
                    else if (item == "}") braces--;
                }
                continue;
            }
            switch (qualifier)
            {
                case "attribute":
                    if (_mesh) { MeshAttribute(name, type, width); break; }
                    Require(_vertex && (name, type) is ("a_Position", "vec3") or ("a_TexCoord", "vec2"), "vertex layout");
                    if (name == "a_Position") _position = true;
                    else _vars.Add(name, Variable.Full(2, Emit(new(Op.UV)), true));
                    break;
                case "uniform":
                    Require(!_uniformTypes.TryGetValue(name, out var existing) || existing == type, "uniform type conflict");
                    _uniformTypes[name] = type;
                    _metadata.TryGetValue((_vertex, line), out var meta);
                    if (type == "sampler2D")
                    {
                        Require(TextureSlot(name, "", out int slot), "unsupported texture slot");
                        _slots.Add(name, slot);
                        string? fallback = Label(meta, "default");
                        if (fallback != null)
                        {
                            Require(_defaultsBySlot[slot] == null || _defaultsBySlot[slot] == fallback, "texture default conflict");
                            _defaultsBySlot[slot] = fallback;
                        }
                    }
                    else if (_mesh && name is "g_LightsPosition" or "g_LightsColorRadius" && Match("["))
                    {
                        int count = ConstantIndex();
                        Eat("]");
                        bool position = name == "g_LightsPosition";
                        Require(width == (position ? 3 : 4) && count is >= 1 and <= 4 &&
                            !_arrays.ContainsKey(name), "light array layout");
                        _arrays.Add(name, count);
                        for (int i = 0; i < count; i++)
                        {
                            int input = Emit(new(position ? Op.MeshLightPosition : Op.MeshLightEnergy, Index: i));
                            _vars.Add(name + "#" + i.ToString(CultureInfo.InvariantCulture), Variable.Full(width, input, true));
                        }
                    }
                    else if (type == "float" && Match("["))
                    {
                        AddSpectrum(name, ConstantIndex());
                        Eat("]");
                    }
                    else if (_mesh && type == "mat4" && name is "g_ModelViewProjectionMatrix" or
                        "g_ModelMatrix" or "g_ViewProjectionMatrix") { }
                    else if (_mesh && type == "mat3" && name == "g_ModelMatrix") { }
                    else if (_vertex && type == "mat4" && name == "g_ModelViewProjectionMatrix") _matrix = true;
                    // A matrix declaration in a disabled feature need not be
                    // consumed. Actual matrix reads still require an explicit
                    // transform contract in Call; there is no identity fallback.
                    else if (type == "mat4" && name is "g_EffectTextureProjectionMatrixInverse" or
                        "g_EffectTextureProjectionMatrix" or "g_ModelViewProjectionMatrixInverse") { }
                    else
                    {
                        Require(width is >= 1 and <= 4, "uniform type");
                        _uniforms.Add(name, (width, meta));
                    }
                    break;
                case "varying":
                    Require(width is >= 1 and <= 4, "varying type");
                    Varying(name, width);
                    break;
                case "const":
                    Eat("=");
                    int value = Expression();
                    Require(width > 0 && _width[value] == width, "global constant width");
                    _vars.Add(name, Variable.Full(width, value, true));
                    _globalConstants.Add((_at, name, _vars[name]));
                    break;
            }
            Eat(";");
        }
        Require(main, "missing entry");
    }

    // A feature switch can disable every call to an otherwise valid helper.
    // Validate its body with typed placeholders using the same instruction,
    // recursion and token limits. Unreachable instructions are pruned before
    // binding dynamic inputs and sending any data to the compiler worker.
    private void ValidateUncalledFunctions()
    {
        Span<int> arguments = stackalloc int[4];
        foreach (var fn in _functions.Values)
        {
            if (_called.Contains(fn)) continue;
            for (int i = 0; i < fn.Parameters.Count; i++)
            {
                var parameter = fn.Parameters[i];
                Require(parameter.Count == 0 && parameter.Width is >= 1 and <= 4, "unused helper signature");
                arguments[i] = parameter.Width == 1 ? Num(1) : Vector(parameter.Width, [Num(1)]);
            }
            Inline(fn, arguments[..fn.Parameters.Count], []);
        }
    }

    private int Inline(Function fn, ReadOnlySpan<int> args, ReadOnlySpan<Spectrum> channels)
    {
        Require(fn.Parameters.Count == args.Length && _calling.Count < 6 && _calling.Add(fn), "recursive call or invalid function");
        _called.Add(fn);
        int saved = _at;
        var outer = _vars;
        var outerChannels = _spectrumArguments;
        var outerMatrix = _matrices2;
        _matrices2 = null;
        _spectrumArguments = new(StringComparer.Ordinal);
        _at = fn.Start;
        _vars = new(StringComparer.Ordinal);
        // Only read-only globals preceding the function are visible. Caller
        // locals and later declarations must not leak into an inlined body.
        foreach (var item in _globalConstants)
        {
            if (item.At >= fn.Start) break;
            _vars.Add(item.Name, item.Value);
        }
        for (int i = 0; i < args.Length; i++)
        {
            var (name, width, count) = fn.Parameters[i];
            Require(!_spectra.ContainsKey(name) && !_spectrumArguments.ContainsKey(name) && !_vars.ContainsKey(name),
                "ambiguous argument");
            if (count > 0)
            {
                Require(channels[i].Count == count, "spectrum argument length");
                _spectrumArguments.Add(name, channels[i]);
            }
            else Require(width == _width[args[i]] && _vars.TryAdd(name, Variable.Full(width, args[i])), "argument type");
        }
        Eat("{");
        while (!Match("return")) Statement();
        int id = Expression();
        Require(_width[id] == fn.Result, "return type");
        Eat(";");
        Eat("}");
        _at = saved;
        _vars = outer;
        _matrices2 = outerMatrix;
        _spectrumArguments = outerChannels;
        _calling.Remove(fn);
        return id;
    }

    private void Block()
    {
        Require(++_blockDepth <= 12, "block depth");
        Eat("{");
        while (!Match("}")) Statement();
        _blockDepth--;
    }

    private void Branch()
    {
        Eat("(");
        int condition = Expression();
        Eat(")");
        Require(_width[condition] == WallpaperDialectHlsl.Boolean, "branch condition");
        var outer = _vars;
        _vars = new(outer, StringComparer.Ordinal);
        Block();
        var then = _vars;
        _vars = new(outer, StringComparer.Ordinal);
        if (Match("else")) Block();
        var other = _vars;
        _vars = outer;
        foreach (var (name, start) in outer)
        {
            var a = then[name];
            var b = other[name];
            if (a == start && b == start) continue;
            Require(a.Defined == b.Defined && a.Id >= 0 && b.Id >= 0, "conditional initialization");
            _vars[name] = a with { Id = Emit(new(Op.Select, condition, a.Id, b.Id)) };
        }
    }

    private void Position()
    {
        Require(_position && !_written && _blockDepth == 1 && _calling.Count == 0, "position assignment");
        Eat("=");
        bool matrix = Match("mul");
        if (matrix) { Require(_matrix, "missing projection"); Eat("("); }
        Eat("vec4");
        Eat("(");
        Require(Match("a_Position") || _positionAliases.Contains(Name()), "modified vertex position");
        Eat(",");
        Require(float.TryParse(Take(), NumberStyles.Float, CultureInfo.InvariantCulture, out float w) && w == 1, "position w");
        Eat(")");
        if (matrix) { Eat(","); Eat("g_ModelViewProjectionMatrix"); Eat(")"); }
        Eat(";");
        _written = true;
        _projectedQuad = ImageQuad && matrix;
    }

    private void Statement()
    {
        if (Match("for")) { Loop(); return; }
        if (Match("if")) { Branch(); return; }
        if (_vertex && !_mesh && Match("gl_Position")) { Position(); return; }
        bool constant = Match("const");
        if (_mesh && Match("mat2")) { Matrix2(); return; }
        if (Match("mat3")) { Matrix(); return; }
        if (Match("uint")) { UnsignedIndex(); return; }
        if (constant && Match("int"))
        {
            string symbol = Name();
            Eat("=");
            int count = ConstantIndex();
            Eat(";");
            Require(count <= 16777216 && !SpectrumOf(symbol, out _) &&
                _vars.TryAdd(symbol, new(1, Num(count), 1, true, true)), "integer collision");
            return;
        }
        if (Match("int"))
        {
            // step produces exactly 0 or 1. Retain the integer type until
            // promotion, and reject operations that would need dynamic idiv.
            string symbol = Name();
            Eat("=");
            if (_mesh && Peek is "int" or "CASTI")
            {
                // No integer ALU is synthesized. Keep an index-only value
                // and truncate at the checked spectrum fetch.
                Take();
                Eat("(");
                int index = Expression();
                Eat(")");
                Eat(";");
                Require(_vars.Count < 96 && _width[index] == 1 && !_uniforms.ContainsKey(symbol) &&
                    !_slots.ContainsKey(symbol) && !SpectrumOf(symbol, out _) &&
                    !symbol.StartsWith("gl_", StringComparison.Ordinal) &&
                    _vars.TryAdd(symbol, new(1, index, 1, true, IndexBound: int.MaxValue)), "mesh index declaration");
                return;
            }
            int rhs = Expression();
            Eat(";");
            Require(_width[rhs] == 1 && _code[rhs].Op == Op.Step, "dynamic integer initializer");
            Require(_vars.Count < 96 && !_uniforms.ContainsKey(symbol) && !_slots.ContainsKey(symbol) &&
                !SpectrumOf(symbol, out _) && !symbol.StartsWith("gl_", StringComparison.Ordinal) &&
                symbol != "a_Position" && _vars.TryAdd(symbol, new(1, rhs, 1, true, true)), "integer collision");
            return;
        }
        int declared = Size(Peek);
        if (declared > 0)
        {
            Take();
            do
            {
                string symbol = Name();
                Require(_vars.Count < 96 && !_uniforms.ContainsKey(symbol) && !_slots.ContainsKey(symbol) &&
                    !_spectra.ContainsKey(symbol) && !_spectrumArguments.ContainsKey(symbol) &&
                    !symbol.StartsWith("gl_", StringComparison.Ordinal) && symbol != "a_Position" &&
                    _vars.TryAdd(symbol, new(declared)), "variable collision");
                if (Match("="))
                {
                    // A local alias can carry the input position to the projection
                    // unchanged. It is not an interpolated UV or a mutable vector.
                    if (_vertex && _position && _blockDepth == 1 && _calling.Count == 0 &&
                        declared == 3 && (Peek == "a_Position" || _positionAliases.Contains(Peek)))
                    {
                        Take();
                        _positionAliases.Add(symbol);
                        _vars[symbol] = new(3, ReadOnly: true);
                        continue;
                    }
                    int rhs = Expression();
                    Require(_width[rhs] == declared, "initializer width");
                    _vars[symbol] = Variable.Full(declared, rhs, constant);
                }
                else Require(!constant, "missing initializer");
            } while (Match(","));
            Eat(";");
            return;
        }
        Require(!constant, "invalid constant declaration");
        Assignment(0);
        Eat(";");
    }

    private int Assignment(int depth)
    {
        Require(depth < 8, "assignment depth");
        string name = Element(Name());
        Require(_vars.TryGetValue(name, out var variable) && !variable.ReadOnly, "invalid assignment");
        int mask = Match(".") ? Mask(Name(), variable.Width, true) : 0;
        string action = Take();
        // Parse a = b = value from right to left. Refresh the current vector
        // after each store because the targets may be different swizzles of it.
        bool nested = action == "=" && _vars.ContainsKey(Peek) &&
            (_tokens[_at + 1].Text == "=" || _at + 3 < _tokens.Count &&
                _tokens[_at + 1].Text == "." && _tokens[_at + 3].Text == "=");
        int value = nested ? Assignment(depth + 1) : Expression();
        variable = _vars[name];
        if (action != "=")
        {
            Op op = action switch { "+=" => Op.Add, "-=" => Op.Subtract, "*=" => Op.Multiply, "/=" => Op.Divide, _ => Op.Literal };
            int needed = mask == 0 ? (1 << variable.Width) - 1 : 0;
            for (int i = 0; i < (mask >> 8); i++) needed |= 1 << ((mask >> (2 * i)) & 3);
            Require(op != Op.Literal && (variable.Defined & needed) == needed, "compound assignment");
            int left = mask == 0 ? variable.Id : Emit(new(Op.Swizzle, variable.Id, Index: mask));
            value = Binary(op, left, value);
        }
        if (mask == 0)
        {
            Require(_width[value] == variable.Width, "assignment width");
            _vars[name] = Variable.Full(variable.Width, value);
            return value;
        }
        Require((mask >> 8) == _width[value], "component assignment width");
        Span<int> parts = stackalloc int[4];
        int defined = variable.Defined;
        for (int i = 0; i < variable.Width; i++)
            parts[i] = ((defined >> i) & 1) == 0 ? Num(0) : Part(variable.Id, i);
        for (int i = 0; i < (mask >> 8); i++)
        {
            int index = (mask >> (2 * i)) & 3;
            parts[index] = Part(value, i);
            defined |= 1 << index;
        }
        _vars[name] = new(variable.Width, Vector(variable.Width, parts[..variable.Width]), defined);
        return value;
    }
}
