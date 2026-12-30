using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;
using Inst = WinExSpectrumTest.Service.WallpaperInstruction;

namespace WinExSpectrumTest.Service;

// Only the per-band terms independent of pixel position are evaluated here.
// The render thread owns the upload and supplies stereo peaks in the first
// two contiguous arrays. Every instruction refers only to earlier scalars.
internal sealed record WallpaperBandMap(Inst[] Terms, int Amplitude, int Phase, int Count)
{
    internal const int Registers = 48;

    internal void Apply(Span<Vector4> upload)
    {
        int stride = Count / 4;
        Span<float> values = stackalloc float[Registers];
        for (int i = 0; i < Count; i++)
        {
            int slot = i >> 2, lane = i & 3;
            values[0] = upload[slot][lane];
            values[1] = upload[stride + slot][lane];
            values[2] = i;
            int next = 3;
            foreach (var term in Terms)
            {
                float a = term.A < 0 ? 0 : values[term.A];
                float b = term.B < 0 ? 0 : values[term.B];
                values[next++] = term.Op switch
                {
                    Op.Literal => term.Value,
                    Op.Add => a + b,
                    Op.Subtract => a - b,
                    Op.Multiply => a * b,
                    Op.Divide => a / b,
                    Op.Pow => MathF.Pow(a, b),
                    Op.Floor => MathF.Floor(a),
                    Op.Sqrt => MathF.Sqrt(a),
                    _ => throw new InvalidDataException()
                };
            }
            upload[slot][lane] = values[Amplitude];
            upload[stride + slot][lane] = values[Phase];
        }
    }
}

internal sealed partial class WallpaperDialectReader
{
    private WallpaperBandMap? _bandMap;
    private int _bandCount, _bandIndex = -1, _leftBand = -1, _rightBand = -1;
    private string? _bandCounter;
    private string? _packedVarying;
    private int _packedTerm = -1, _packedLength;
    private bool _packedInput;
    private bool _packedRead;

    // No 32/64-element varying array is allocated. Accept only a dense
    // prefix produced and consumed by matching four-lane pack/unpack loops.
    private void PackedOutput()
    {
        Require(_vertex && !_mesh && _calling.Count == 0 && _blockDepth == 1 && _packedTerm < 0,
            "packed band scope");
        Eat("float");
        string data = Name();
        Eat("[");
        int count = ConstantIndex();
        Eat("]");
        Eat(";");
        Eat("int");
        string counter = Name();
        Eat(";");
        Require(count == _packedLength && data != counter && BandName(data) && BandName(counter), "packed band local");
        _loopDepth++;
        Header(1);
        BeginBands(count, counter);
        var outer = _vars;
        _vars = new(outer, StringComparer.Ordinal) { [counter] = new(1, _bandIndex, 1, true, true) };
        var changed = BandWrites(outer, data);
        while (Peek != data) Statement();
        Eat(data);
        Eat("[");
        Eat(counter);
        Eat("]");
        Eat("=");
        _packedTerm = Expression();
        Require(_width[_packedTerm] == 1 && !_varying[_packedTerm], "nonuniform band");
        Eat(";");
        Eat("}");
        _vars = outer;
        foreach (string key in changed) _vars[key] = new(1);
        _bandCounter = null;
        Header(4);
        Eat(_packedVarying!);
        Eat("[");
        Cast("uint", counter);
        Eat("/");
        Cast("uint", "4");
        Eat("]");
        Eat("=");
        Eat("vec4");
        Eat("(");
        for (int lane = 0; lane < 4; lane++)
        {
            if (lane > 0) Eat(",");
            Eat(data);
            Eat("[");
            Eat(counter);
            if (lane > 0)
            {
                Eat("+");
                Cast("int", lane.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            Eat("]");
        }
        Eat(")");
        Eat(";");
        Eat("}");
        _loopDepth--;

        void Header(int step)
        {
            Eat("for");
            Eat("(");
            Eat(counter);
            Eat("=");
            Eat("0");
            Eat(";");
            Eat(counter);
            Eat("<");
            Require(ConstantIndex() == count, "packed band count");
            Eat(";");
            Eat(counter);
            Eat("+=");
            Require(ConstantIndex() == step, "packed band stride");
            Eat(")");
            Eat("{");
        }
        void Cast(string type, string value)
        {
            Eat(type);
            Eat("(");
            Eat(value);
            Eat(")");
        }
    }

    private int PackedInput()
    {
        Require(!_vertex && _packedInput && _packedTerm >= 0 && _bandCounter != null &&
            _calling.Count == 0 && _bandCount == _packedLength, "packed band read");
        Eat("[");
        Eat("int");
        Eat("(");
        var address = _code[Expression()];
        Require(address.Op == Op.Multiply && address.A == _bandIndex && Literal(address.B, .25f),
            "packed band address");
        Eat(")");
        Eat("]");
        Eat("[");
        Eat(_bandCounter!);
        Eat("%");
        Eat("int");
        Eat("(");
        Eat("4");
        Eat(")");
        Eat("]");
        _packedRead = true;
        return _packedTerm;
    }

    // Stand-ins are not interned, and are rejected by the live expression
    // check if they ever escape the uniform-only computation.
    private int BandInput()
    {
        int id = _code.Count;
        Require(id < _width.Length, "band input budget");
        _width[id] = 1;
        _code.Add(new(Op.Time));
        return id;
    }

    private bool BandName(string name) => !_vars.ContainsKey(name) && !_uniformTypes.ContainsKey(name) &&
        !_arrays.ContainsKey(name) && !_functions.ContainsKey(name) && !_defaults.ContainsKey(name) &&
        !_options.ContainsKey(name) && _packedVarying != name && !name.StartsWith("gl_", StringComparison.Ordinal);

    private void BeginBands(int count, string counter)
    {
        Require(_bandCounter == null && _bandMap == null && _loopDepth == 1 && _calling.Count == 0 &&
            !_mesh && !_hasRecurrence && !_stencil && _audioBindings.Count == 0 && count is 32 or 64 &&
            (_bandCount == 0 || _bandCount == count) && BandName(counter), "band loop");
        _bandCounter = counter;
        _bandCount = count;
        if (_bandIndex >= 0) return;
        _bandIndex = BandInput();
        _leftBand = BandInput();
        _rightBand = BandInput();
    }

    private void BandReduction(string counter, int count)
    {
        BeginBands(count, counter);
        Eat("{");
        var outer = _vars;
        _vars = new(outer, StringComparer.Ordinal)
        {
            [counter] = new(1, _bandIndex, 1, true, true)
        };
        // Every scalar scratch variable must be assigned before its first
        // read on every iteration. Only two independent sums can escape.
        var changed = BandWrites(outer);
        while (_at + 1 < _tokens.Count && _tokens[_at + 1].Text == "=") Statement();
        var (first, a) = Sum();
        var (second, b) = Sum();
        Eat("}");
        _vars = outer;
        foreach (string key in changed) _vars[key] = new(1);
        if (_code[a].Op == Op.Multiply && _code[a].B == b)
        {
            (a, b) = (b, a);
            (first, second) = (second, first);
        }
        // Match the typed data flow. Preserve the order of all phase operations.
        var product = Expect(b, Op.Multiply);
        Require(product.B == a, "band weight");
        var scaled = Expect(Expect(product.A, Op.Sin).A, Op.Multiply);
        var wave = Expect(scaled.A, Op.Multiply);
        var phase = Expect(wave.A, Op.Add);
        var basePhase = Expect(phase.A, Op.Add);
        Require(!_varying[scaled.B], "band scale");
        BuildBandMap(a, phase.B, basePhase.B, wave.B);
        int result = Emit(new(Op.SineSum, basePhase.A, scaled.B, Index: count));
        _vars[first] = Variable.Full(1, Part(result, 1));
        _vars[second] = Variable.Full(1, Part(result, 0));
        _bandCounter = null;
        return;

        Inst Expect(int id, Op kind)
        {
            Require(id >= 0 && _width[id] == 1 && _code[id].Op == kind, "band sum expression");
            return _code[id];
        }

        (string Name, int Value) Sum()
        {
            string name = Name();
            Require(outer.TryGetValue(name, out var sum) && Literal(sum.Id, 0), "band sum initialization");
            Eat("+=");
            int term = Expression();
            Eat(";");
            Require(_width[term] == 1, "band sum width");
            return (name, term);
        }
    }

    private HashSet<string> BandWrites(Dictionary<string, Variable> outer, string? end = null)
    {
        var written = new HashSet<string>(StringComparer.Ordinal);
        int at = _at;
        while (Peek != "}" && Peek != end)
        {
            string name = Name();
            Require(outer.TryGetValue(name, out var value) && value is { Width: 1, Integer: false, ReadOnly: false } &&
                written.Add(name) && (end == null ? Take() is "=" or "+=" : Take() == "="), "band loop write");
            _vars[name] = new(1);
            while (!Match(";"))
                Require(Take() is not ("{" or "}" or "=" or "+="), "band loop statement");
        }
        _at = at;
        return written;
    }

    private void BuildBandMap(int amplitude, int phase, int frequency, int factor)
    {
        // Reduce a closed DAG to three scalar inputs. Frequency and its
        // multiplier are sampled once at load time and must agree for both
        // bands of each pair at the higher resolution.
        var terms = new List<Inst>();
        var mapping = new Dictionary<int, int> { [_leftBand] = 0, [_rightBand] = 1, [_bandIndex] = 2 };
        bool usesAudio = false;
        int amp = Term(amplitude, 0), shift = Term(phase, 0);
        Require(usesAudio, "audio terms");
        _bandMap = new([.. terms], amp, shift, _bandCount);
        _factors = new Vector4[8];
        for (int i = 0; i < _bandCount; i++)
        {
            int j = i * 32 / _bandCount;
            float f = Static(frequency, i, 0), multiplier = Static(factor, i, 0);
            Require(f == j && Math.Abs(multiplier) <= 1e6f &&
                (_bandCount == 32 || i % 2 == 0 || _factors[j >> 2][j & 3] == multiplier),
                "band frequency layout");
            _factors[j >> 2][j & 3] = multiplier;
        }

        int Term(int id, int depth)
        {
            if (id == _leftBand || id == _rightBand) usesAudio = true;
            if (mapping.TryGetValue(id, out int cached)) return cached;
            Require(depth <= 24 && _width[id] == 1, "band expression depth");
            var op = _code[id];
            if (Scalar(id, out float literal)) op = new(Op.Literal, Value: literal);
            else
            {
                Require(op.Op is Op.Add or Op.Subtract or Op.Multiply or Op.Divide or Op.Pow or Op.Floor or Op.Sqrt,
                    "uniform band operation");
                op = op with { A = Term(op.A, depth + 1), B = op.B < 0 ? -1 : Term(op.B, depth + 1) };
            }
            int index = terms.Count + 3;
            Require(index < WallpaperBandMap.Registers, "band work budget");
            terms.Add(op);
            mapping[id] = index;
            return index;
        }

        float Static(int id, int i, int depth)
        {
            Require(depth <= 16 && --_fuel >= 0 && _width[id] == 1, "frequency work budget");
            if (id == _bandIndex) return i;
            if (Scalar(id, out float literal)) return literal;
            var op = _code[id];
            Require(op.A >= 0, "dynamic frequency");
            float x = Static(op.A, i, depth + 1), y = op.B < 0 ? 0 : Static(op.B, i, depth + 1);
            return op.Op switch
            {
                Op.Add => x + y,
                Op.Subtract => x - y,
                Op.Multiply => x * y,
                Op.Divide => x / y,
                Op.Exp => MathF.Exp(x),
                Op.Pow => MathF.Pow(x, y),
                Op.Floor => MathF.Floor(x),
                _ => float.NaN
            };
        }
    }

    private Vector4[]? _factors;

    private void BindBands()
    {
        Require(_audioBindings.Count == 0 && !_hasRecurrence && !_stencil && _factors != null &&
            _code.Exists(static op => op.Op == Op.SineSum), "band binding");
        Vector4[] original = [.. _constants];
        _constants.Clear();
        int[] slots = new int[original.Length];
        Array.Fill(slots, -1);
        foreach (bool right in new[] { false, true })
            for (int i = 0; i < _bandCount; i += 4) ReserveSpectrum(new(_bandCount, right), i);
        _constants.AddRange(_factors!);
        for (int i = 0; i < _code.Count; i++)
        {
            var op = _code[i];
            if (op.Op is not (Op.Constant or Op.ConstantPrefix)) continue;
            int originalSlot = op.Op == Op.Constant ? op.Index : op.Index >> 2;
            if (slots[originalSlot] < 0)
            {
                Require(_constants.Count < WallpaperDialectHlsl.MaxConstants, "band constants");
                slots[originalSlot] = _constants.Count;
                _constants.Add(original[originalSlot]);
            }
            int slot = slots[originalSlot];
            _code[i] = op with { Index = op.Op == Op.Constant ? slot : (slot << 2) | (op.Index & 3) };
        }
        for (int i = 0; i < Parameters.Count; i++)
        {
            var entry = Parameters[i];
            entry.Slot = slots[entry.Slot];
            Require(entry.Slot >= 0, "band parameter");
            Parameters[i] = entry;
        }
    }
}
