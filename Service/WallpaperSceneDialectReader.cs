using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    private readonly record struct Variable(int Width, int Id = -1, int Defined = 0, bool ReadOnly = false,
        bool Integer = false, int IndexBound = 0, bool BitMask = false)
    {
        internal static Variable Full(int width, int id, bool frozen = false) => new(width, id, (1 << width) - 1, frozen);
    }
    private enum Direction { Input, Output, InOut }
    private const int MaxProcedureArguments = 20;
    private readonly record struct Argument(string Name, int Width, int Count, Direction Direction, bool Constant,
        bool Integer);
    private sealed record Function(int Start, int Result, List<Argument> Parameters);
    private Dictionary<string, Variable> _vars = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Function>> _functions = new(StringComparer.Ordinal);
    private readonly HashSet<Function> _calling = [];
    private readonly HashSet<Function> _called = [];
    private readonly Dictionary<string, int> _outputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Variable> _links = new(StringComparer.Ordinal);
    private readonly HashSet<string> _fragmentInputs = new(StringComparer.Ordinal);
    private HashSet<int>? _unavailableTransforms;
    private readonly HashSet<string> _positionAliases = new(StringComparer.Ordinal);
    private readonly List<(int At, string Name, Variable Value)> _globalConstants = [];
    private readonly Dictionary<string, string> _uniformTypes = new(StringComparer.Ordinal);
    private readonly string?[] _defaultsBySlot = new string?[10];
    private bool _opacityMask;
    private Func<string, WallpaperPixels>? _texture;
    internal Func<string, int, bool, WallpaperPixels>? SelectMip { get; init; }
    internal WallpaperPixels?[]? MediaInputs { get; init; }
    private readonly bool?[] _constantImages = new bool?[10];
    private bool _position, _matrix, _written;
    internal bool ImageQuad { get; init; }
    internal bool AllowCompactBlend { get; init; }
    internal bool FoldZeroSamples { get; init; }
    internal bool AllowSamplerRequirements { get; init; }
    internal bool ReducedIntermediate { get; init; }
    private bool _positionUsesMatrix;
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
        if (_cornerValues != null) InterpolateCorners();
        Stage();
        Require(_packedVarying == null || _packedRead && _bandMap != null, "incomplete packed varying");
        foreach (string key in _options.Keys)
            Require(_defaults.ContainsKey(key) || _switches.Contains(key) ||
                _materialSwitches != null && key == "VERSION" && _options[key] == 2 || MirrorsUniform(key), "unrecognized combo");
        Prune();
        if (_bandMap != null) BindBands();
        Require(_code.Count <= WallpaperDialectHlsl.MaxInstructions, "live operator budget");
        ResolveMaskDimensions();
        // Retain graph binding indices, including explicit history. Never
        // alias a static mask over a live graph or layer input.
        int used = _samplers | _resolutions;
        int mask = _inputMask | (used & 15);
        Span<int> slots = stackalloc int[AdjacentLevel + 1];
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
        for (int i = 0; i < _textures.Length; i++)
        {
            int bit = 1 << i;
            if ((_inputMask & bit) != 0) continue;
            if (((_samplers | _resolutions) & bit) == 0) continue;
            if (MediaInputs?[i] is { } media)
            {
                Require(_levels[i] == 0, "media mip level");
                maps[slots[i]] = media;
                continue;
            }
            string? key = _textures[i] ?? _defaultsBySlot[i];
            Require(key != null || i == 1 && layer != null, "missing texture");
            maps[slots[i]] = _levels[i] > 0 || i == _fractionalSlot ? LoadMip(i, key!, maps, slots[AdjacentLevel]) :
                i == 1 && layer != null ? layer : texture(key!);
        }
        WallpaperInstruction[] instructions = [.. _code];
        if (_stencil) OrderStencil(instructions);
        else if (_audioBindings.Count != 0 && !_hasRecurrence) OrderLiterals(instructions);
        int samples = 0;
        try { samples = WallpaperDialectHlsl.SampleCost(instructions, reducedGather: ReducedIntermediate && mask == 1); }
        catch (InvalidDataException) { Require(false, "texture instructions or recurrence budget"); }
        return new(instructions, [.. _constants], maps, samples, mask)
        {
            Audio = [.. _audioBindings], Bands = _bandMap, Rotation = _rotation
        };
    }

    // Older blur variants read the dimensions of an absent third texture
    // while sampling their opacity mask from the second. Follow every live
    // use of that resolution. Only repair the conventional mask coordinate
    // (uv * logical / stored), never a missing sample or a general size read.
    private void ResolveMaskDimensions()
    {
        if (!_blur || !_opacityMask || _samplers != 3 || _inputMask != 1 || _resolutions != 4 ||
            _textures[1] == null || _layerBound || _textures[2] != null || _defaultsBySlot[2] != null ||
            MediaInputs?[1] != null || MediaInputs?[2] != null || _slots.ContainsKey("g_Texture2")) return;

        Span<bool> usesSize = stackalloc bool[_code.Count];
        int size = -1;
        for (int i = 0; i < _code.Count; i++)
        {
            var op = _code[i];
            if (op.Op == Op.Resolution)
            {
                size = i;
                usesSize[i] = true;
                continue;
            }
            usesSize[i] = op.A >= 0 && usesSize[op.A] || op.B >= 0 && usesSize[op.B] ||
                op.C >= 0 && usesSize[op.C] || op.D >= 0 && usesSize[op.D];
            if (!usesSize[i] || op.Op != Op.Sample) continue;
            if (op.Index != 1 || _code[op.A] is not { Op: Op.Construct, A: var x, B: var y, C: -1 } ||
                !Axis(x, 0) || !Axis(y, 1)) return;
            usesSize[i] = false;
        }
        if (size < 0 || usesSize[^1]) return;
        _code[size] = new(Op.Resolution, Index: 1);
        _resolutions = 2;

        bool Axis(int id, int axis) =>
            _code[id] is { Op: Op.Divide, A: var product, B: var stored } &&
            _code[product] is { Op: Op.Multiply, A: var uv, B: var logical } &&
            _code[uv] is { Op: Op.Swizzle, A: var source, Index: var lane } &&
            _code[source].Op == Op.UV && lane == 0x100 + axis &&
            _code[logical] == new WallpaperInstruction(Op.Swizzle, size, Index: lane + 2) &&
            _code[stored] == new WallpaperInstruction(Op.Swizzle, size, Index: lane);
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

    private WallpaperPixels LoadMip(int slot, string key, WallpaperPixels?[] maps, int adjacent)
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
        int level = _levels[slot];
        if (slot != _fractionalSlot) return SelectMip!(path, level, _textures[slot] == null);

        // Interpolate the two sampled straight values. Interpolating after
        // a premultiplied fetch and unpremultiply would distort alpha edges.
        Require((uint)adjacent < 4 && maps[adjacent] == null, "missing adjacent mip slot");
        var high = SelectMip!(path, level + 1, true);
        var low = SelectMip(path, level, true);
        var size = low.MipSource ?? (low.Width, low.Height);
        Require(high.MipSource == size && low.TextureFormat == high.TextureFormat &&
            low.TextureFlags == high.TextureFlags && low.Channels == high.Channels &&
            low.StraightAlpha && high.StraightAlpha &&
            high.Width == Math.Max(1, low.Width >> 1) && high.Height == Math.Max(1, low.Height >> 1),
            "mismatched adjacent mip views");
        maps[adjacent] = high;
        return low;
    }

    private int MarkLive(bool[] live)
    {
        int count = 0;
        live[^1] = true;
        for (int i = live.Length - 1; i >= 0; i--)
        {
            if (_code[i].Op == Op.MeshWrite) live[i] = true;
            if (!live[i]) continue;
            count++;
            var op = _code[i];
            if (op.A >= 0) live[op.A] = true;
            if (op.B >= 0) live[op.B] = true;
            if (op.C >= 0) live[op.C] = true;
            if (op.D >= 0) live[op.D] = true;
        }
        return count;
    }

    // Complete, consecutive slices of one vector in a constructor can use
    // that register directly. No reassociation, sampling or value folding.
    private void CompactConstructors()
    {
        Span<int> parts = stackalloc int[4];
        for (int i = 0; i < _code.Count; i++)
        {
            if (_code[i] is not { Op: Op.Construct } op) continue;
            parts[0] = op.A;
            parts[1] = op.B;
            parts[2] = op.C;
            parts[3] = op.D;
            int n = 0;
            for (int j = 0; j < 4 && parts[j] >= 0; j++)
            {
                int part = parts[j];
                if (_code[part] is { Op: Op.Swizzle, Index: 256 } x &&
                    _width[x.A] is >= 2 and <= 4 && j + _width[x.A] <= 4)
                {
                    int end = j + _width[x.A], k = j + 1;
                    while (k < end && parts[k] >= 0 &&
                        _code[parts[k]] is { Op: Op.Swizzle } slice &&
                        slice.A == x.A && slice.Index == 256 + k - j) k++;
                    if (k == end)
                    {
                        part = x.A;
                        j = end - 1;
                    }
                }
                parts[n++] = part;
            }
            if (n >= 2) _code[i] = new(Op.Construct, parts[0], parts[1], n > 2 ? parts[2] : -1, n > 3 ? parts[3] : -1);
        }
    }

    // Only compact routing. Preserve operand order, sampler reads, scalar
    // arithmetic and every index used by a timeline or writable parameter.
    private void CompactRegisters(bool[] live)
    {
        Span<int> parts = stackalloc int[4];
        for (int i = 0; i < _code.Count; i++)
        {
            if (!live[i]) continue;
            var op = _code[i];
            if (op.Op == Op.Swizzle)
            {
                var source = _code[op.A];
                int width = _width[i];
                if (source.Op == Op.Constant && (op.Index & 255) == (228 & ((1 << (2 * width)) - 1)))
                    _code[i] = new(Op.ConstantPrefix, Index: (source.Index << 2) | (width - 1));
                // Selecting scalar elements of a constructed vector does not
                // require materializing any of its other components.
                if (source.Op != Op.Construct || width < 2) continue;
                int count = 0;
                for (; count < width; count++)
                {
                    int lane = (op.Index >> (count * 2)) & 3;
                    int input = source.A;
                    if (lane >= _width[input]) { lane -= _width[input]; input = source.B; }
                    if (lane >= _width[input]) { lane -= _width[input]; input = source.C; }
                    if (lane >= _width[input]) input = source.D;
                    if (_width[input] != 1) break;
                    parts[count] = input;
                }
                if (count == width)
                    _code[i] = new(Op.Construct, parts[0], parts[1], width > 2 ? parts[2] : -1, width > 3 ? parts[3] : -1);
            }
            if (_code[i] is not { Op: Op.Construct } construct ||
                _constants.Count == WallpaperDialectHlsl.MaxConstants) continue;
            parts[0] = construct.A;
            parts[1] = construct.B;
            parts[2] = construct.C;
            parts[3] = construct.D;
            // A vector of literals is a single, immutable uniform. Never
            // evaluate functions or floating point expressions on the CPU.
            Vector4 value = default;
            int size = 0;
            while (size < _width[i] && parts[size] >= 0)
            {
                var part = _code[parts[size]];
                bool negative = part.Op == Op.Negative;
                if (negative) part = _code[part.A];
                if (part.Op != Op.Literal) break;
                value[size++] = negative ? -part.Value : part.Value;
            }
            if (size != _width[i]) continue;
            _code[i] = new(Op.ConstantPrefix, Index: (_constants.Count << 2) | (size - 1));
            _constants.Add(value);
        }
    }

    // Drop unused varyings only after validating both stages and all helper
    // bodies. Walk backwards without recursion or expanding shared expressions.
    private void Prune()
    {
        var live = new bool[_code.Count];
        int length = MarkLive(live);
        if (_bandIndex >= 0)
            Require(!live[_bandIndex] && !live[_leftBand] && !live[_rightBand], "band input escaped reduction");
        if (_unavailableTransforms != null)
            foreach (int id in _unavailableTransforms)
                Require(!live[id], "unsupported live inverse transform");
        // Preserve already admitted programs and their shared identities.
        // Only an over-limit image may use one closed soft-light intrinsic.
        if (!_mesh && AllowCompactBlend && length > WallpaperDialectHlsl.MaxInstructions &&
            _softLight is { } blend && live[blend.Result])
        {
            _code[blend.Result] = new(Op.SoftLight, blend.Basis, blend.Top);
            CompactConstructors();
            Array.Clear(live);
            if (MarkLive(live) > WallpaperDialectHlsl.MaxInstructions && !_hasRecurrence && _audioBindings.Count == 0)
            {
                CompactRegisters(live);
                Array.Clear(live);
                MarkLive(live);
            }
        }
        if (length > WallpaperDialectHlsl.MaxInstructions && TryPackFixedImage()) return;
        if (!_mesh && !_hasRecurrence && _audioBindings.Count == 0 &&
            (_bandMap != null || MarkLive(live) > WallpaperDialectHlsl.MaxInstructions))
        {
            live = PackExpressions(live);
            CompactConstructors();
            Array.Clear(live);
            MarkLive(live);
            CompactRegisters(live);
            Array.Clear(live);
            MarkLive(live);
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
            if (op.Op == Op.LinearGather) _samplers |= 1;
            if (op.Op == Op.Resolution) _resolutions |= 1 << op.Index;
            if (op.Op == Op.Constant) constants |= 1UL << op.Index;
            if (op.Op == Op.ConstantPrefix) constants |= 1UL << (op.Index >> 2);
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
        Require(Peek.Length > 0 && (Peek[0] == '_' || char.IsAsciiLetter(Peek[0])) &&
            !_defines.ContainsKey(Peek), "identifier expected");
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
        if (_composite) DeclareComposite(globals);
        bool main = false;
        int functionCount = 0;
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
            bool overload = qualifier == "" && Peek == "(" && _functions.ContainsKey(name);
            Require((overload || globals.Add(name)) && globals.Count <= 128 && !name.StartsWith("gl_", StringComparison.Ordinal),
                "ambiguous global");
            if (qualifier == "")
            {
                if (type == "struct")
                {
                    Record(name);
                    continue;
                }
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
                bool procedure = type == "void" && !_mesh;
                if (width == 0) width = Aggregate(type);
                Require(width != 0 || procedure, "function signature");
                List<Argument> args = [];
                if (!Match(")"))
                {
                    do
                    {
                        bool constant = Match("const");
                        Direction direction = Match("inout") ? Direction.InOut :
                            Match("out") ? Direction.Output : Direction.Input;
                        if (direction == Direction.Input) Match("in");
                        string argumentType = Name();
                        bool integer = procedure && direction == Direction.Input && argumentType == "int";
                        int size = integer ? 1 : Size(argumentType);
                        Require(size > 0 && args.Count < (procedure ? MaxProcedureArguments : 4), "function parameter");
                        if (direction != Direction.Input)
                            Require(procedure && !constant && size <= 4, "output parameter");
                        string parameter = Name();
                        int length = 0;
                        if (Match("["))
                        {
                            length = ConstantIndex();
                            Require(!integer && direction == Direction.Input && size == 1 && length is 16 or 32 or 64,
                                "spectrum parameter extent");
                            Eat("]");
                        }
                        args.Add(new(parameter, size, length, direction, constant, integer));
                    } while (Match(","));
                    Eat(")");
                }
                if (functionCount == 12)
                {
                    Require(name != "mod" && FoldModulo(), "function signature");
                    functionCount--;
                }
                functionCount++;
                if (!_functions.TryGetValue(name, out var candidates))
                    _functions.Add(name, candidates = []);
                foreach (var previous in candidates)
                {
                    // Only ordinary value parameters participate in overload
                    // resolution. Never speculate on an output or array binding.
                    Require(!procedure && previous.Result != 0 &&
                        !previous.Parameters.Exists(static p => p.Count != 0) &&
                        !args.Exists(static p => p.Count != 0), "unsupported overload");
                    bool same = previous.Parameters.Count == args.Count;
                    for (int i = 0; same && i < args.Count; i++)
                        same = previous.Parameters[i].Width == args[i].Width;
                    Require(!same, "duplicate function signature");
                }
                candidates.Add(new(_at, width, args));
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
                        if (!_vertex && slot == 1 && Label(meta, "mode") == "opacitymask") _opacityMask = true;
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
                        "g_EffectTextureProjectionMatrix" or "g_ModelViewProjectionMatrixInverse" or
                        "g_EffectModelViewProjectionMatrix" or "g_EffectModelViewProjectionMatrixInverse") { }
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
                    if (!_mesh && !_vertex && type == "vec2" && Match("["))
                    {
                        OffsetTable(name);
                        break;
                    }
                    if (!_mesh && !_vertex && type == "mat3")
                    {
                        Eat("=");
                        ConstantMatrix(name, MatrixExpression(0));
                        break;
                    }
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
        Span<int> arguments = stackalloc int[MaxProcedureArguments];
        foreach (var group in _functions.Values)
        foreach (var fn in group)
        {
            if (_called.Contains(fn)) continue;
            for (int i = 0; i < fn.Parameters.Count; i++)
            {
                var parameter = fn.Parameters[i];
                Require(parameter.Count == 0 && parameter.Width is >= 1 and <= 4, "unused helper signature");
                arguments[i] = parameter.Width == 1 ? Num(1) : Vector(parameter.Width, [Num(1)]);
            }
            Inline(fn, arguments[..fn.Parameters.Count], [], result: fn.Result < 0 ? new int[8] : default);
        }
    }

    private int Inline(Function fn, ReadOnlySpan<int> args, ReadOnlySpan<Spectrum> channels,
        ReadOnlySpan<int> targets = default, Span<int> result = default)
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
            var (name, width, count, direction, constant, integer) = fn.Parameters[i];
            Require(!_spectra.ContainsKey(name) && !_spectrumArguments.ContainsKey(name) && !_vars.ContainsKey(name),
                "ambiguous argument");
            if (count > 0)
            {
                Require(channels[i].Count == count, "spectrum argument length");
                _spectrumArguments.Add(name, channels[i]);
            }
            else if (direction == Direction.Output) _vars.Add(name, new(width));
            else Require(width == _width[args[i]] &&
                _vars.TryAdd(name, Variable.Full(width, args[i], constant || integer) with { Integer = integer }),
                "argument type");
        }
        int id = -1;
        if (fn.Result == 0)
        {
            Block();
            for (int i = 0; i < args.Length; i++)
            {
                var parameter = fn.Parameters[i];
                if (parameter.Direction == Direction.Input) continue;
                var output = _vars[parameter.Name];
                Require(output.Defined == (1 << parameter.Width) - 1, "incomplete output parameter");
                if (!targets.IsEmpty) outer[_tokens[targets[i]].Text] = output;
            }
        }
        else
        {
            Eat("{");
            while (!Match("return"))
            {
                if (Match("if"))
                {
                    id = Branch(allowReturn: fn.Result > 0 && !_mesh && !_vertex);
                    if (id >= 0) break;
                }
                else Statement();
            }
            if (fn.Result < 0)
            {
                Require(!result.IsEmpty, "aggregate used as scalar");
                ReadRecord(fn.Result, result);
                Eat(";");
            }
            else
            {
                if (id < 0)
                {
                    id = Expression();
                    Eat(";");
                }
                Require(_width[id] == fn.Result, "return type");
            }
            while (Match(";")) { }
            Eat("}");
        }
        _at = saved;
        _vars = outer;
        _matrices2 = outerMatrix;
        _spectrumArguments = outerChannels;
        _calling.Remove(fn);
        return id;
    }

    // Inline procedures with value-result arguments. Only whole writable
    // variables can receive results. Disallow colliding outputs so copy-out
    // order cannot change meaning. The compiler still sees pure SSA values.
    private void Procedure(Function fn)
    {
        Take();
        Eat("(");
        Span<int> args = stackalloc int[MaxProcedureArguments];
        Span<int> targets = stackalloc int[MaxProcedureArguments];
        Span<Spectrum> channels = stackalloc Spectrum[MaxProcedureArguments];
        for (int i = 0; i < fn.Parameters.Count; i++)
        {
            if (i > 0) Eat(",");
            var parameter = fn.Parameters[i];
            if (parameter.Count != 0)
                Require(SpectrumOf(Take(), out channels[i]), "expected spectrum argument");
            else if (parameter.Direction == Direction.Input)
            {
                args[i] = Expression(out bool integer);
                Require(!parameter.Integer || integer && _code[args[i]].Op == Op.Literal,
                    "expected constant integer argument");
            }
            else
            {
                targets[i] = _at;
                string name = Name();
                Require(_vars.TryGetValue(name, out var variable) && (!variable.ReadOnly || LocalInput(name)) &&
                    !variable.Integer && variable.Width == parameter.Width, "output variable");
                if (parameter.Direction == Direction.InOut)
                    Require(variable.Defined == (1 << variable.Width) - 1, "uninitialized input variable");
                for (int j = 0; j < i; j++)
                    Require(fn.Parameters[j].Direction == Direction.Input || _tokens[targets[j]].Text != name,
                        "aliased output arguments");
                args[i] = variable.Id;
            }
        }
        Eat(")");
        Eat(";");
        Inline(fn, args[..fn.Parameters.Count], channels, targets);
    }

    private int Block(bool allowReturn = false, bool singleStatement = false)
    {
        Require(++_blockDepth <= 12, "block depth");
        if (singleStatement && Peek != "{")
        {
            int value = -1;
            if (allowReturn && Match("return"))
            {
                value = Expression();
                Eat(";");
            }
            else if (Match("if")) value = Branch(allowReturn);
            else Statement();
            _blockDepth--;
            return value;
        }
        Eat("{");
        int result = -1;
        while (!Match("}"))
        {
            if (allowReturn && Match("return"))
            {
                result = Expression();
                Eat(";");
                Eat("}");
                break;
            }
            Statement();
        }
        _blockDepth--;
        return result;
    }

    private int Branch(bool allowReturn = false)
    {
        Eat("(");
        int condition = Expression();
        Eat(")");
        Require(_width[condition] == WallpaperDialectHlsl.Boolean, "branch condition");
        var outer = _vars;
        _vars = new(outer, StringComparer.Ordinal);
        int yes = Block(allowReturn, singleStatement: true);
        var then = _vars;
        _vars = new(outer, StringComparer.Ordinal);
        int no = -1;
        if (Match("else")) no = Block(allowReturn, singleStatement: true);
        var other = _vars;
        _vars = outer;
        // A final pair of pure returns has no live local stores. Both
        // expressions still participate in the instruction and read limits.
        if (yes >= 0 || no >= 0)
        {
            Require(yes >= 0 && no >= 0, "incomplete conditional return");
            return Emit(new(Op.Select, condition, yes, no));
        }
        bool known = FrozenCondition(condition, out bool taken);
        foreach (var (name, start) in outer)
        {
            var a = then[name];
            var b = other[name];
            if (a == start && b == start) continue;
            if (known && _records.Count > 1)
            {
                _vars[name] = taken ? a : b;
                continue;
            }
            Require(a.Defined == b.Defined && a.Id >= 0 && b.Id >= 0, "conditional initialization");
            _vars[name] = a with { Id = Emit(new(Op.Select, condition, a.Id, b.Id)) };
        }
        return -1;
    }

    private void Position()
    {
        Require(_position && !_written && _blockDepth == 1 && _calling.Count == 0, "position assignment");
        Eat("=");
        bool matrix = ReadPosition();
        Eat(";");
        _written = true;
        _positionUsesMatrix = matrix;
    }

    private void Statement()
    {
        if (Match(";")) return;
        if (Match("for")) { Loop(); return; }
        if (Match("if")) { Branch(); return; }
        if (_functions.TryGetValue(Peek, out var procedure) && procedure[0].Result == 0 &&
            _tokens[_at + 1].Text == "(")
        {
            Procedure(procedure[0]);
            return;
        }
        if (_vertex && !_mesh && Match("gl_Position")) { Position(); return; }
        if (_vertex && !_mesh && TerminalTextQuad && _positionAliases.Contains(Peek))
        {
            RotatePosition();
            return;
        }
        bool constant = Match("const");
        if (!constant && _vertex && _packedVarying != null && Peek == "float" &&
            _at + 2 < _tokens.Count && _tokens[_at + 2].Text == "[")
        {
            PackedOutput();
            return;
        }
        int aggregate = Aggregate(Peek);
        if (aggregate < 0)
        {
            Take();
            RecordStatement(aggregate, Name(), true, constant);
            return;
        }
        if (!constant && _vars.TryGetValue(Peek, out var record) && record.Width < 0 && _tokens[_at + 1].Text == "=")
        {
            RecordStatement(record.Width, Take(), false, false);
            return;
        }
        if (_mesh && Match("mat2")) { Matrix2(); return; }
        if (Match("mat3")) { Matrix(); return; }
        if (Match("uint")) { UnsignedIndex(); return; }
        if (!_mesh && !_vertex && Match("bool"))
        {
            string symbol = Name();
            Eat("=");
            int value = Expression();
            Eat(";");
            Require(_width[value] == WallpaperDialectHlsl.Boolean && _vars.Count < 96 &&
                !_uniforms.ContainsKey(symbol) && !_slots.ContainsKey(symbol) && !SpectrumOf(symbol, out _) &&
                !symbol.StartsWith("gl_", StringComparison.Ordinal) && symbol != "a_Position" &&
                _vars.TryAdd(symbol, Variable.Full(WallpaperDialectHlsl.Boolean, value, frozen: true)),
                "immutable boolean initializer");
            return;
        }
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
            bool cast = !_mesh && !_vertex && Match("int");
            if (cast) Eat("(");
            int rhs = Expression();
            if (cast) Eat(")");
            Eat(";");
            Require(_width[rhs] == 1 && (cast || _code[rhs].Op == Op.Step), "dynamic integer initializer");
            if (cast && _code[rhs].Op is not (Op.Step or Op.Floor or Op.Ceil))
            {
                // Preserve the sign of a truncated scalar. The read-only
                // integer still cannot be used as a dynamic index or divisor.
                rhs = Emit(new(Op.Multiply, Emit(new(Op.Sign, rhs)), Emit(new(Op.Floor, Emit(new(Op.Abs, rhs))))));
            }
            Require(_vars.Count < 96 && !_uniforms.ContainsKey(symbol) && !_slots.ContainsKey(symbol) &&
                !SpectrumOf(symbol, out _) && !symbol.StartsWith("gl_", StringComparison.Ordinal) &&
                symbol != "a_Position" && _vars.TryAdd(symbol, new(1, rhs, 1, true, true,
                    BitMask: _code[rhs].Op == Op.Step)), "integer collision");
            return;
        }
        int declared = Size(Peek);
        if (declared > 0)
        {
            Take();
            do
            {
                string symbol = Name();
                // Legacy fragments sometimes redeclare an unused varying as
                // an initialized main-local. Never shadow a linked input.
                if (!_mesh && !_vertex && _blockDepth == 1 && _calling.Count == 0 && Peek == "=" &&
                    !_links.ContainsKey(symbol) && _fragmentInputs.Remove(symbol))
                    _vars.Remove(symbol);
                Require(_vars.Count < 96 && !_uniforms.ContainsKey(symbol) && !_slots.ContainsKey(symbol) &&
                    !_spectra.ContainsKey(symbol) && !_spectrumArguments.ContainsKey(symbol) &&
                    !symbol.StartsWith("gl_", StringComparison.Ordinal) && symbol != "a_Position" &&
                    _vars.TryAdd(symbol, new(declared)), "variable collision");
                if (Match("="))
                {
                    // A local alias can carry the input position to the projection
                    // unchanged. It is not an interpolated UV or a mutable vector.
                    if (_vertex && !_mesh && _position && _blockDepth == 1 && _calling.Count == 0 &&
                        declared == 4 && StorePosition(symbol)) continue;
                    if (_vertex && _position && _blockDepth == 1 && _calling.Count == 0 &&
                        declared == 3 && (Peek == "a_Position" || _positionAliases.Contains(Peek)))
                    {
                        Take();
                        _positionAliases.Add(symbol);
                        _vars[symbol] = new(3, ReadOnly: true);
                        if (TerminalTextQuad && !constant) _mutablePosition = symbol;
                        continue;
                    }
                    int rhs = Expression(out _, xyOnly: !_mesh && !_vertex && declared == 2);
                    // Desktop HLSL broadcasts a scalar initializer or takes
                    // leading components of a wider, fully defined vector.
                    if (!_mesh && !_vertex && declared <= 4 &&
                        (_width[rhs] == 1 && declared > 1 || _width[rhs] > declared && _width[rhs] <= 4))
                        rhs = Vector(declared, [rhs]);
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

    // Desktop fragment interpolants are invocation-local values. Direct
    // assignments and copy-out from a procedure have the same write scope.
    private bool LocalInput(string name) => !_mesh && !_vertex && _calling.Count == 0 &&
        _fragmentInputs.Contains(name) && _links.ContainsKey(name);

    private int Assignment(int depth)
    {
        Require(depth < 8, "assignment depth");
        string name = FieldName(Element(Name()));
        Require(_vars.TryGetValue(name, out var variable) && (!variable.ReadOnly || LocalInput(name) ||
            variable.BitMask && Peek == "*="), "invalid assignment");
        int mask = Match(".") ? Mask(Name(), variable.Width, true) : 0;
        string action = Take();
        // Parse a = b = value from right to left. Refresh the current vector
        // after each store because the targets may be different swizzles of it.
        bool nested = action == "=" && _vars.ContainsKey(Peek) &&
            (_tokens[_at + 1].Text == "=" || _at + 3 < _tokens.Count &&
                _tokens[_at + 1].Text == "." && _tokens[_at + 3].Text == "=");
        int value = nested ? Assignment(depth + 1) : Expression();
        variable = _vars[name];
        if (variable.BitMask)
        {
            // A step-derived int stays exactly zero or one after a mask
            // intersection. Never generalize this to a float-to-int store.
            var test = _code[value];
            Require(_width[value] == WallpaperDialectHlsl.Boolean || _width[value] == 1 &&
                (test.Op == Op.Step || test.Op == Op.Subtract && Literal(test.A, 1) && _code[test.B].Op == Op.Step),
                "non-binary integer mask");
            int result = Binary(Op.Multiply, variable.Id, value);
            _vars[name] = variable with { Id = result };
            return result;
        }
        if (action != "=")
        {
            Op op = action switch { "+=" => Op.Add, "-=" => Op.Subtract, "*=" => Op.Multiply, "/=" => Op.Divide, _ => Op.Literal };
            // Scalar arithmetic is component-wise. Leave unwritten Z/W
            // undefined when a vertex supplies only the UV prefix.
            if (LocalInput(name) && mask == 0 && variable.Width > 2 && variable.Defined == 3 && _width[value] == 1)
                mask = Mask("xy", variable.Width, true);
            int needed = mask == 0 ? (1 << variable.Width) - 1 : 0;
            for (int i = 0; i < (mask >> 8); i++) needed |= 1 << ((mask >> (2 * i)) & 3);
            Require(op != Op.Literal && (variable.Defined & needed) == needed, "compound assignment");
            int left = mask == 0 ? variable.Id : Emit(new(Op.Swizzle, variable.Id, Index: mask));
            value = Binary(op, left, value);
        }
        if (mask == 0)
        {
            // Desktop vertex shaders can assign a fully defined packed UV
            // to a float2 interpolant. Keep the position and mesh contracts
            // strict, and require definite assignment at the original width.
            if (!_mesh && _vertex && _calling.Count == 0 && action == "=" &&
                _outputs.ContainsKey(name) && variable.Width == 2 && _width[value] is 3 or 4)
                value = Vector(2, [value]);
            if (!_mesh && !_vertex && action != "=" && variable.Width == 1 && _width[value] is >= 2 and <= 4)
                value = Part(value, 0);
            if (!_mesh && !_vertex && action == "=" && variable.Width is 2 or 3 or 4 && _width[value] == 1)
                value = Vector(variable.Width, [value]);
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
