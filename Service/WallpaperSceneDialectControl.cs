using System;
using System.Collections.Generic;
using System.Globalization;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    private readonly Dictionary<string, int> _arrays = new(StringComparer.Ordinal);
    private int _loopDepth;
    private bool Literal(int id, float value) => id >= 0 && _code[id].Op == Op.Literal && _code[id].Value == value;

    private int ConstantIndex()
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
                // Legacy image fragments sometimes declare a wider UV than
                // their vertex producer. Only the written lanes can be read.
                // Keep the original register width and definite-assignment
                // bits so a whole-vector read or any extra lane still fails.
                Require(link.Width == size || !_mesh && link.Width >= 2 && link.Width < size && size <= 4,
                    "varying mismatch");
                link = link with { Width = size };
                _vars.Add(key, link with { ReadOnly = true });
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
            Recurrence();
            _loopDepth--;
            return;
        }
        Eat("int");
        string counter = Name();
        Require(!_vars.ContainsKey(counter) && !_arrays.ContainsKey(counter) && !SpectrumOf(counter, out _), "loop variable");
        Eat("=");
        int first = ConstantIndex();
        Eat(";");
        Eat(counter);
        bool inclusive = Match("<=");
        if (!inclusive) Eat("<");
        int end = ConstantIndex();
        if (inclusive)
        {
            Require(end < 256, "loop bounds");
            end++;
        }
        Eat(";");
        if (Match("++")) Eat(counter);
        else { Eat(counter); Eat("++"); }
        Eat(")");
        Require(end > first && end <= 256 && end - first <= 16, "loop bounds");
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
            4 or 20 => Emit(new(Op.Max, Emit(new(Op.Subtract, Emit(new(Op.Add, basis, top)), Num(1))), Num(0))),
            6 => Emit(new(Op.Max, basis, top)),
            7 => Complement(Emit(new(Op.Multiply, Complement(basis), Complement(top)))),
            9 => Emit(new(Op.Min, Emit(new(Op.Add, basis, top)), Num(1))),
            11 => Overlay(basis, top),
            12 => SoftLight(),
            13 => Overlay(top, basis),
            15 => LinearLight(),
            18 => Emit(new(Op.Abs, Emit(new(Op.Subtract, basis, top)))),
            24 => Emit(new(Op.Divide, Emit(new(Op.Add, basis, top)), Num(2))),
            26 or 27 or 28 or 29 => HslChannels(),
            30 => Emit(new(Op.Multiply, Emit(new(Op.Max, Part(basis, 0),
                Emit(new(Op.Max, Part(basis, 1), Part(basis, 2))))), top)),
            32 => Emit(new(Op.Add, basis, Emit(new(Op.Multiply, basis, top)))),
            _ => -1
        };
        Require(color >= 0, "unavailable blend mode " + _blendMode.ToString(CultureInfo.InvariantCulture));
        return Emit(new(Op.Mix, basis, color, amount));

        int Complement(int value) => Emit(new(Op.Subtract, Num(1), value));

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
            return Channels(top, low, high);
        }

        int Channels(int a, int low, int high)
        {
            Span<int> rgb = stackalloc int[3];
            for (int i = 0; i < rgb.Length; i++)
            {
                int test = Emit(new(Op.Less, Part(a, i), Num(.5f)));
                rgb[i] = Emit(new(Op.Select, test, Part(low, i), Part(high, i)));
            }
            return Vector(3, rgb);
        }
    }
}
