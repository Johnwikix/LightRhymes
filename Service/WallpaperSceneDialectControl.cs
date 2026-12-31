using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    private readonly Dictionary<string, int> _arrays = new(StringComparer.Ordinal);
    private const int MaxUnrolledIterations = 16;
    private int _loopDepth;
    private bool Literal(int id, float value) => id >= 0 && _code[id].Op == Op.Literal && _code[id].Value == value;

    private int ConstantIndex(bool loopBound = false)
    {
        if (Match("int"))
        {
            Eat("(");
            int value = Expression();
            Eat(")");
            var node = _code[value];
            float scalar = float.NaN;
            if (node.Op == Op.Literal) scalar = node.Value;
            if (node.Op == Op.Swizzle && _width[value] == 1 && _code[node.A].Op == Op.Constant)
            {
                int slot = _code[node.A].Index;
                Require(!_dynamicSlots.Contains(slot), "dynamic array index");
                scalar = _constants[slot][node.Index & 3];
            }
            Require(scalar is >= 0 and <= 256, "nonconstant array index");
            return (int)scalar;
        }
        string operand = Take();
        // Some legacy loops declare float slider bounds for an int counter.
        // Only unroll integral material values with no live writer. In
        // particular a fractional upper bound cannot be truncated here.
        if (loopBound && !_vars.ContainsKey(operand) && _uniforms.TryGetValue(operand, out var uniform) &&
            uniform.Size == 1)
        {
            var node = _code[Uniform(operand)];
            Require(node.Op == Op.Swizzle && _code[node.A].Op == Op.Constant, "loop bound uniform");
            int slot = _code[node.A].Index;
            float value = _constants[slot][node.Index & 3];
            Require(!_dynamicSlots.Contains(slot) && value is >= 0 and <= 256 && value == (int)value,
                "nonconstant loop bound");
            return (int)value;
        }
        if (int.TryParse(operand, NumberStyles.None, CultureInfo.InvariantCulture, out int index)) return index;
        if (_options.TryGetValue(operand, out index) || _defaults.TryGetValue(operand, out index))
        {
            Require(index is >= 0 and <= 256, "index option");
            _switches.Add(operand);
            return index;
        }
        if (_integers.Contains(operand) && _defines.TryGetValue(operand, out float literal))
        {
            Require(literal is >= 0 and <= 256, "index definition");
            return (int)literal;
        }
        if (_vars.TryGetValue(operand, out var v) && v.ReadOnly && v.Id >= 0 && _code[v.Id].Op == Op.Literal &&
            _code[v.Id].Value is >= 0 and <= 256 && _code[v.Id].Value == (int)_code[v.Id].Value)
            return (int)_code[v.Id].Value;
        Require(false, "nonconstant index");
        return 0;
    }

    private string Element(string name)
    {
        if (!_arrays.TryGetValue(name, out int count)) return name;
        Eat("[");
        int index = ConstantIndex();
        Eat("]");
        Require((uint)index < count, "array bounds");
        return name + "#" + index.ToString(CultureInfo.InvariantCulture);
    }

    private void Varying(string name, int size)
    {
        int count = 1;
        bool array = Match("[");
        if (array)
        {
            count = ConstantIndex();
            if (!_mesh && size == 4 && count is 32 or 64)
            {
                Require(_vertex ? _packedVarying == null : _packedVarying == name && _packedLength == count &&
                    _packedTerm >= 0 && !_packedInput, "packed varying mismatch");
                _packedVarying = name;
                _packedLength = count;
                _packedInput = !_vertex;
                Eat("]");
                return;
            }
            Require(count is >= 1 and <= 16, "varying array length");
            _arrays.Add(name, count);
            Eat("]");
        }
        Require(_vars.Count + count <= 96, "varying budget");
        for (int i = 0; i < count; i++)
        {
            string key = array ? name + "#" + i.ToString(CultureInfo.InvariantCulture) : name;
            if (_vertex)
            {
                _outputs.Add(key, size);
                _vars.Add(key, new(size));
            }
            else
            {
                // Inactive fragment declarations need no matching output.
                // Any read requires the producer's definite assignment mask.
                if (!_links.TryGetValue(key, out var link)) link = new(size);
                // A narrower image input consumes only the producer's prefix.
                // Preserve its assignment mask even if only XY was written.
                if (!_mesh && size >= 2 && size < link.Width)
                {
                    if (link.Id >= 0)
                        link = link with { Id = Vector(size, [link.Id]) };
                    link = link with { Width = size, Defined = link.Defined & ((1 << size) - 1) };
                }
                // Legacy image fragments can also declare a wider UV than
                // their vertex producer. Only the written lanes can be read.
                // Keep the original register width and definite-assignment
                // bits so a whole-vector read or any extra lane still fails.
                Require(link.Width == size || !_mesh && link.Width >= 2 && link.Width < size && size <= 4,
                    "varying mismatch");
                link = link with { Width = size };
                _vars.Add(key, link with { ReadOnly = true });
                if (!_mesh) _fragmentInputs.Add(key);
            }
        }
    }

    // Expand canonical ascending loops over a constant range. Every iteration
    // spends tokens and instructions from the same budget as both entry points.
    private void Loop()
    {
        Require(++_loopDepth <= 3, "loop nesting");
        Eat("(");
        if (Match("float"))
        {
            if (!_mesh && !_vertex && _at + 2 < _tokens.Count && _tokens[_at + 2].Text == "-")
                SymmetricLoop();
            else Recurrence();
            _loopDepth--;
            return;
        }
        Eat("int");
        string counter = Name();
        Require(!_vars.ContainsKey(counter) && !_arrays.ContainsKey(counter) && !SpectrumOf(counter, out _), "loop variable");
        Eat("=");
        // A signed induction start is safe only for the ordinary unroller.
        // Array indices still have to pass the nonnegative check independently.
        bool negative = !_mesh && !_vertex && Match("-");
        int first = ConstantIndex(loopBound: true);
        if (negative)
        {
            Require(first <= MaxUnrolledIterations, "negative loop start");
            first = -first;
        }
        Eat(";");
        Eat(counter);
        bool inclusive = Match("<=");
        if (!inclusive) Eat("<");
        int end = ConstantIndex(loopBound: true);
        if (inclusive)
        {
            Require(end < 256, "loop bounds");
            end++;
        }
        Eat(";");
        if (Match("++")) Eat(counter);
        else
        {
            Eat(counter);
            if (_packedInput && Match("+=")) Require(ConstantIndex() == 1, "packed iteration stride");
            else Eat("++");
        }
        Eat(")");
        if (_offsetTable != null && first == 0 && end == _offsetCount && _loopDepth == 1 && Peek == "{")
        {
            TableReduction(counter);
            _loopDepth--;
            return;
        }
        if (first == 0 && end is >= 4 and <= WallpaperDialectHlsl.MaxIterations &&
            !_mesh && !_vertex && _loopDepth == 1 && LinearGather(counter, end))
        {
            _loopDepth--;
            return;
        }
        if (!_mesh && !_vertex && first == 0 && end is 32 or 64 && (_spectra.Count > 0 || _packedInput))
        {
            BandReduction(counter, end);
            _loopDepth--;
            return;
        }
        Require(end > first && end <= 256 && end - first <= MaxUnrolledIterations, "loop bounds");
        int begin = _at;
        for (int i = first; i < end; i++)
        {
            _at = begin;
            var outer = _vars;
            _vars = new(outer, StringComparer.Ordinal) { [counter] = new(1, Num(i), 1, true, true) };
            if (Peek == "{") Block();
            else Statement();
            foreach (var name in outer.Keys) outer[name] = _vars[name];
            _vars = outer;
        }
        _loopDepth--;
    }

    // A floating counter is exact for small, integral, symmetric kernels.
    // Recheck the radius after every iteration so a writable local cannot
    // change the termination test. The normal depth, fuel and SSA caps apply.
    private void SymmetricLoop()
    {
        string counter = Name();
        Require(!_vars.ContainsKey(counter) && !_uniformTypes.ContainsKey(counter) &&
            !_arrays.ContainsKey(counter) && !_options.ContainsKey(counter) && !_defaults.ContainsKey(counter),
            "kernel counter");
        Eat("=");
        Eat("-");
        string radius = Name();
        Require(_vars.TryGetValue(radius, out var bound) && bound is { Width: 1, Defined: 1, Integer: false },
            "kernel extent");
        float size = Bound(bound.Id, 0);
        Require(size >= 0 && size * 2 + 1 <= MaxUnrolledIterations && size == (int)size, "kernel bounds");
        Eat(";");
        Eat(counter);
        Eat("<=");
        Eat(radius);
        Eat(";");
        Eat(counter);
        Eat("++");
        Eat(")");
        if (size == 1 && _loopDepth == 1 && !_hasRecurrence && _calling.Count == 0 &&
            _at + 1 < _tokens.Count && Peek == "{" && _tokens[_at + 1].Text == "for")
        {
            Stencil(counter, radius);
            return;
        }
        int start = _at;
        for (int i = -(int)size; i <= (int)size; i++)
        {
            _at = start;
            var outer = _vars;
            _vars = new(outer, StringComparer.Ordinal) { [counter] = Variable.Full(1, Num(i), true) };
            Block();
            Require(_vars[radius] == bound, "modified kernel extent");
            foreach (var name in outer.Keys) outer[name] = _vars[name];
            _vars = outer;
        }

        float Bound(int id, int depth)
        {
            Require(depth < 8 && --_fuel >= 0, "kernel bound budget");
            if (Scalar(id, out float value)) return value;
            var op = _code[id];
            return op.Op switch
            {
                Op.Max => MathF.Max(Bound(op.A, depth + 1), Bound(op.B, depth + 1)),
                Op.Add => Bound(op.A, depth + 1) + Bound(op.B, depth + 1),
                Op.Ceil => MathF.Ceiling(Bound(op.A, depth + 1)),
                _ => float.NaN
            };
        }
    }

    private bool _stencil;

    private void Stencil(string x, string radius)
    {
        Require(!_stencil, "duplicate stencil");
        _stencil = true;
        Eat("{");
        Eat("for");
        Eat("(");
        Eat("float");
        string y = Name();
        Require(x != y && !_vars.ContainsKey(y) && !_uniformTypes.ContainsKey(y) && !_arrays.ContainsKey(y) &&
            !_options.ContainsKey(y) && !_defaults.ContainsKey(y), "stencil counter");
        Eat("=");
        Eat("-");
        Eat(radius);
        Eat(";");
        Eat(y);
        Eat("<=");
        Eat(radius);
        Eat(";");
        Eat(y);
        Eat("++");
        Eat(")");
        Eat("{");
        var outer = _vars;
        int offset = Emit(new(Op.KernelOffset));
        _vars = new(outer, StringComparer.Ordinal)
        {
            [x] = Variable.Full(1, Part(offset, 0), true),
            [y] = Variable.Full(1, Part(offset, 1), true)
        };
        // A single final scalar += is the only allowed side effect. No
        // term can read the running sum, even through another local.
        int start = _at;
        while (!outer.ContainsKey(Peek))
        {
            Require(Peek is not ("for" or "if"), "stencil control flow");
            Statement();
        }
        string target = Name();
        Require(outer[target] is { Width: 1, Defined: 1, ReadOnly: false, Integer: false } sum &&
            Literal(sum.Id, 0) && target != radius, "stencil accumulator");
        _vars[target] = new(1, ReadOnly: true);
        Eat("+=");
        int term = Expression();
        Eat(";");
        Eat("}");
        Eat("}");
        for (int i = start; i < _at; i++)
            Require(_tokens[i].Text != target || _tokens[i + 1].Text == "+=", "stencil dependence");
        foreach (var (name, value) in outer)
            Require(name == target || value == _vars[name], "stencil write");
        Require(_width[term] is >= 1 and <= 4, "stencil term");
        _vars = outer;
        _vars[target] = Variable.Full(1, Emit(new(Op.KernelSum, offset, Part(term, 0))));
    }

    // Hoist every expression independent of the tap. A stable partition
    // retains SSA order on both sides, including shared uniforms and taps.
    private void OrderStencil(WallpaperInstruction[] code)
    {
        int first = Array.FindIndex(code, static op => op.Op is Op.KernelOffset or Op.TableOffset);
        if (first < 0) return;
        int last = Array.FindIndex(code, static op => op.Op is Op.KernelSum or Op.TableSum);
        Require(last > first, "stencil scope");
        var dependent = new bool[last];
        dependent[first] = true;
        for (int i = first + 1; i < last; i++)
        {
            var op = code[i];
            dependent[i] = Uses(op.A) || Uses(op.B) || Uses(op.C) || Uses(op.D);
        }
        var ids = new int[code.Length];
        int next = 0;
        for (int i = 0; i < last; i++) if (!dependent[i]) ids[i] = next++;
        for (int i = first; i < last; i++) if (dependent[i]) ids[i] = next++;
        for (int i = last; i < code.Length; i++) ids[i] = i;
        for (int i = 0; i < code.Length; i++)
        {
            var op = _code[i];
            code[ids[i]] = op with { A = Id(op.A), B = Id(op.B), C = Id(op.C), D = Id(op.D) };
        }
        bool Uses(int id) => id >= 0 && dependent[id];
        int Id(int id) => id < 0 ? id : ids[id];
    }

    // Recognize a linearly weighted source gather. Keeping the
    // induction and accumulation in a closed instruction avoids expanding
    // each direction into hundreds of temporary nodes. No user loop body
    // or identifiers reach the compiler.
    private bool LinearGather(string counter, int count)
    {
        // Short loops with other fetches already fit the ordinary unroller.
        // Keep those there: a compact gather cannot share a program with a
        // regular sample. One helper site may still serve many directions.
        if (count <= MaxUnrolledIterations && (_sampleSites != 1 || _blur)) return false;
        var body = CollectionsMarshal.AsSpan(_tokens)[_at..];
        if (body is not
            [
                { Text: "{" }, { Text: "vec4" }, { Text: var tap }, { Text: "=" },
                { Text: "texSample2D" }, { Text: "(" }, { Text: var sampler }, { Text: "," },
                { Text: var uv }, { Text: ")" }, { Text: ";" },
                { Text: var cursor }, { Text: "-=" }, { Text: var delta }, { Text: ";" }, ..
            ]) return false;
        body = body[15..];
        // Some gathers tint each tap before weighting the RGBA sum. The
        // interpolation endpoints must be uniform RGB inputs and use the
        // same normalized index as the final weight.
        string? from = null, to = null, denominator = null;
        if (body is [
                { Text: var tint }, { Text: "." }, { Text: "rgb" }, { Text: "*=" }, { Text: "mix" },
                { Text: "(" }, { Text: var start }, { Text: "," }, { Text: var finish }, { Text: "," },
                { Text: var t }, { Text: "/" }, { Text: var span }, { Text: ")" }, { Text: ";" }, ..
            ])
        {
            if (tap != tint || t != counter || _functions.ContainsKey("mix") ||
                _vars.ContainsKey(start) || _vars.ContainsKey(finish) ||
                !_uniforms.TryGetValue(start, out var a) || a.Size != 3 ||
                !_uniforms.TryGetValue(finish, out var b) || b.Size != 3) return false;
            from = start;
            to = finish;
            denominator = span;
            body = body[15..];
        }
        if (body is not [
                { Text: var sum }, { Text: "+=" }, { Text: var value }, { Text: "*" },
                { Text: "(" }, { Text: var index }, { Text: "/" }, { Text: var divisor },
                { Text: ")" }, { Text: ";" }, { Text: "}" }, ..
            ] ||
            uv != cursor || tap != value || index != counter || denominator != null && denominator != divisor ||
            !_slots.TryGetValue(sampler, out int slot) || slot != 0 || _vars.ContainsKey(sampler) ||
            uv == delta || sampler == counter || _vars.Count >= 95 ||
            !_vars.TryGetValue(uv, out var coord) || coord is not { Width: 2, Defined: 3, ReadOnly: false } ||
            !_vars.TryGetValue(delta, out var stride) || stride is not { Width: 2, Defined: 3 } ||
            !_vars.TryGetValue(sum, out var color) || color is not { Width: 4, Defined: 15, ReadOnly: false } ||
            !_vars.TryGetValue(divisor, out var scale) || scale is not { Width: 1, Defined: 1, Integer: false, ReadOnly: true } ||
            !Literal(scale.Id, count - 1) || from != null && color.Id != Vector(4, [Num(0)]))
            return false;

        // Validate the declaration and operand types with the ordinary
        // statement parser, including all name, sampler and scope guards.
        var outer = _vars;
        _vars = new(outer, StringComparer.Ordinal) { [counter] = new(1, Num(0), 1, true, true) };
        Block();
        _vars = outer;
        // Preserve the original unroller's final cursor for a subsequent
        // read. Keep the subtraction order for float rounding. Unused
        // coordinates are pruned. Longer loops require a private cursor.
        if (count <= MaxUnrolledIterations)
        {
            int after = coord.Id;
            for (int i = 0; i < count; i++) after = Emit(new(Op.Subtract, after, stride.Id));
            _vars[uv] = Variable.Full(2, after);
        }
        else _vars[uv] = new(2);
        var gather = from == null ? new WallpaperInstruction(Op.LinearGather, coord.Id, stride.Id, color.Id, Index: count)
            : new WallpaperInstruction(Op.LinearGather, coord.Id, stride.Id, Uniform(from), Uniform(to!), count);
        _vars[sum] = Variable.Full(4, Emit(gather));
        return true;
    }

    private bool _hasRecurrence;

    // Retain a compact carried vector instead of unrolling long dependent
    // reads. Only a conjunction with an independent upper bound is admissible.
    private void Recurrence()
    {
        Require(!_hasRecurrence && !_vertex && _loopDepth == 1, "nested recurrence");
        _hasRecurrence = true;
        string counter = Name();
        Require(!_vars.ContainsKey(counter) && !_uniforms.ContainsKey(counter) &&
            !_defines.ContainsKey(counter) && !_options.ContainsKey(counter) && !_defaults.ContainsKey(counter),
            "recurrence counter");
        Eat("=");
        Require(Literal(Expression(), 0), "recurrence origin");
        Eat(";");
        int condition = _at;
        while (Peek != "&&") Take();
        Eat("&&");
        Eat(counter);
        Eat("<");
        string limit = Peek;
        int bound = _at;
        var cap = _code[Expression()];
        Require(_at == bound + 1 && cap.Op == Op.Literal && cap.Value is >= 1 and <= WallpaperDialectHlsl.MaxIterations &&
            cap.Value == (int)cap.Value, "recurrence limit");
        Eat(";");
        Eat(counter);
        Eat("++");
        Eat(")");
        Eat("{");
        int body = _at;
        var carried = new List<string>(4);
        int components = 0;
        while (!Match("}"))
        {
            string symbol = Name();
            Require(_vars.TryGetValue(symbol, out var v) && v.Width is >= 1 and <= 4 &&
                v.Defined == (1 << v.Width) - 1 && !v.ReadOnly && symbol != limit &&
                !carried.Contains(symbol), "recurrence state");
            components += v.Width;
            Require(components <= 4 && Take() is "=" or "+=" or "-=" or "*=", "recurrence assignment");
            carried.Add(symbol);
            do
            {
                Require(Peek is not ("=" or "{" or "}" or "+=" or "-=" or "*=" or "/=") &&
                    Peek != counter, "recurrence expression");
                Take();
            } while (Peek != ";");
            Eat(";");
        }
        Require(components > 0, "empty recurrence");
        int first = Emit(new(Op.Repeat, State(), Index: (int)cap.Value));
        Restore(first);
        _at = condition;
        int guard = Expression(out _, 3);
        Require(_width[guard] == WallpaperDialectHlsl.Boolean && Peek == "&&" &&
            _at + 3 == bound, "recurrence condition");
        _at = body;
        foreach (string symbol in carried)
        {
            Require(Peek == symbol, "recurrence state order");
            Assignment(0);
            Eat(";");
        }
        Eat("}");
        int last = Emit(new(Op.Carry, first, guard, State()));
        // Do not reuse a value defined inside the loop in subsequent code.
        for (int i = first; i < last; i++) _ids.Remove(_code[i]);
        Restore(last);

        int State()
        {
            Span<int> ids = stackalloc int[4];
            for (int i = 0; i < carried.Count; i++) ids[i] = _vars[carried[i]].Id;
            return Vector(components, ids[..carried.Count]);
        }

        void Restore(int state)
        {
            int offset = 0;
            foreach (string symbol in carried)
            {
                int size = _vars[symbol].Width;
                int mask = 228 >> (2 * offset) & ((1 << (2 * size)) - 1);
                _vars[symbol] = Variable.Full(size, Emit(new(Op.Swizzle, state, Index: size * 256 + mask)));
                offset += size;
            }
        }
    }

    private (int Result, int Basis, int Top)? _softLight;

    private int Blend(int mode, int basis, int top, int amount)
    {
        Require(_width[mode] == 1 && _width[basis] == 3 && _width[top] == 3 &&
            _width[amount] == 1, "blend arguments");
        if (_blendMode == 5) return Emit(new(Op.Min, basis, top));
        if (_blendMode == 10) return Emit(new(Op.Max, basis, top));
        if (_blendMode == 31) return Emit(new(Op.Add, basis, Emit(new(Op.Multiply, top, amount))));
        int color = _blendMode switch
        {
            0 => top,
            1 => Emit(new(Op.Min, basis, top)),
            2 => Emit(new(Op.Multiply, basis, top)),
            3 => Burn(top),
            4 or 20 => Emit(new(Op.Max, Emit(new(Op.Subtract, Emit(new(Op.Add, basis, top)), Num(1))), Num(0))),
            6 => Emit(new(Op.Max, basis, top)),
            7 => Complement(Emit(new(Op.Multiply, Complement(basis), Complement(top)))),
            8 => Dodge(basis, top),
            9 => Emit(new(Op.Min, Emit(new(Op.Add, basis, top)), Num(1))),
            11 => Overlay(basis, top),
            12 => SoftLight(),
            13 => Overlay(top, basis),
            14 => VividLight(),
            15 => LinearLight(),
            16 => Channels(top, Emit(new(Op.Min, basis, Twice(top))),
                Emit(new(Op.Max, basis, Twice(Emit(new(Op.Subtract, top, Num(.5f))))))),
            17 => Emit(new(Op.Step, Num(.5f), VividLight())),
            18 => Emit(new(Op.Abs, Emit(new(Op.Subtract, basis, top)))),
            19 => Emit(new(Op.Subtract, Emit(new(Op.Add, basis, top)), Emit(new(Op.Multiply, Twice(basis), top)))),
            21 => Dodge(Emit(new(Op.Multiply, basis, basis)), top),
            22 => Dodge(Emit(new(Op.Multiply, top, top)), basis),
            23 => Emit(new(Op.Add, Emit(new(Op.Subtract, Emit(new(Op.Min, basis, top)),
                Emit(new(Op.Max, basis, top)))), Num(1))),
            24 => Emit(new(Op.Divide, Emit(new(Op.Add, basis, top)), Num(2))),
            25 => Complement(Emit(new(Op.Abs, Emit(new(Op.Subtract, Complement(basis), top))))),
            26 or 27 or 28 or 29 => HslChannels(),
            30 => Emit(new(Op.Multiply, Emit(new(Op.Max, Part(basis, 0),
                Emit(new(Op.Max, Part(basis, 1), Part(basis, 2))))), top)),
            32 => Emit(new(Op.Add, basis, Emit(new(Op.Multiply, basis, top)))),
            _ => -1
        };
        Require(color >= 0, "unavailable blend mode " + _blendMode.ToString(CultureInfo.InvariantCulture));
        return Emit(new(Op.Mix, basis, color, amount));

        int Complement(int value) => Emit(new(Op.Subtract, Num(1), value));
        int Twice(int value) => Emit(new(Op.Multiply, Num(2), value));

        int Dodge(int value, int blend)
        {
            int ratio = Emit(new(Op.Divide, value, Complement(blend)));
            return Channels(blend, blend, Emit(new(Op.Min, ratio, Num(1))), Op.Equal, 1);
        }

        int Burn(int blend)
        {
            int ratio = Emit(new(Op.Divide, Complement(basis), blend));
            return Channels(blend, blend, Emit(new(Op.Max, Complement(ratio), Num(0))), Op.Equal, 0);
        }

        int VividLight() => Channels(top, Burn(Twice(top)),
            Dodge(basis, Twice(Emit(new(Op.Subtract, top, Num(.5f))))));

        int HslChannels()
        {
            int a = Emit(new(Op.RgbToHsl, basis)), b = Emit(new(Op.RgbToHsl, top));
            int h = Part(_blendMode is 26 or 28 ? b : a, 0);
            int s = Part(_blendMode is 27 or 28 ? b : a, 1);
            int l = Part(_blendMode == 29 ? b : a, 2);
            return Emit(new(Op.HslToRgb, Vector(3, [h, s, l])));
        }

        int Overlay(int a, int b)
        {
            int low = Emit(new(Op.Multiply, Emit(new(Op.Multiply, Num(2), a)), b));
            int high = Complement(Emit(new(Op.Multiply, Emit(new(Op.Multiply, Num(2), Complement(a))), Complement(b))));
            return Channels(a, low, high);
        }

        int LinearLight()
        {
            int scaled = Emit(new(Op.Multiply, Num(2), top));
            int low = Emit(new(Op.Max, Emit(new(Op.Subtract, Emit(new(Op.Add, basis, scaled)), Num(1))), Num(0)));
            int high = Emit(new(Op.Add, basis, Emit(new(Op.Multiply, Num(2), Emit(new(Op.Subtract, top, Num(.5f)))))));
            return Channels(top, low, high);
        }

        int SoftLight()
        {
            int twice = Emit(new(Op.Multiply, Num(2), basis));
            int light = Emit(new(Op.Multiply, Num(2), top));
            int low = Emit(new(Op.Add, Emit(new(Op.Multiply, twice, top)),
                Emit(new(Op.Multiply, Emit(new(Op.Multiply, basis, basis)), Complement(light)))));
            int bright = Emit(new(Op.Multiply, Emit(new(Op.Sqrt, basis)), Emit(new(Op.Subtract, light, Num(1)))));
            int high = Emit(new(Op.Add, bright, Emit(new(Op.Multiply, twice, Complement(top)))));
            int result = Channels(top, low, high);
            if (!_mesh && !_vertex) _softLight = (result, basis, top);
            return result;
        }

        int Channels(int a, int low, int high, Op comparison = Op.Less, float threshold = .5f)
        {
            Span<int> rgb = stackalloc int[3];
            for (int i = 0; i < rgb.Length; i++)
            {
                int test = Emit(new(comparison, Part(a, i), Num(threshold)));
                rgb[i] = Emit(new(Op.Select, test, Part(low, i), Part(high, i)));
            }
            return Vector(3, rgb);
        }
    }
}
