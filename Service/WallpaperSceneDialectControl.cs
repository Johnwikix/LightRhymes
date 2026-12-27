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
        string operand = Take();
        if (int.TryParse(operand, NumberStyles.None, CultureInfo.InvariantCulture, out int index)) return index;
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
                Require(link.Width == size, "varying mismatch");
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
        Eat("int");
        string counter = Name();
        Require(!_vars.ContainsKey(counter) && !_arrays.ContainsKey(counter), "loop variable");
        Eat("=");
        int first = ConstantIndex();
        Eat(";");
        Eat(counter);
        Eat("<");
        int end = ConstantIndex();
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
            13 => Overlay(top, basis),
            18 => Emit(new(Op.Abs, Emit(new(Op.Subtract, basis, top)))),
            24 => Emit(new(Op.Divide, Emit(new(Op.Add, basis, top)), Num(2))),
            30 => Emit(new(Op.Multiply, Emit(new(Op.Max, Part(basis, 0),
                Emit(new(Op.Max, Part(basis, 1), Part(basis, 2))))), top)),
            32 => Emit(new(Op.Add, basis, Emit(new(Op.Multiply, basis, top)))),
            _ => -1
        };
        Require(color >= 0, "unavailable blend mode");
        return Emit(new(Op.Mix, basis, color, amount));

        int Complement(int value) => Emit(new(Op.Subtract, Num(1), value));

        int Overlay(int a, int b)
        {
            int low = Emit(new(Op.Multiply, Emit(new(Op.Multiply, Num(2), a)), b));
            int high = Complement(Emit(new(Op.Multiply, Emit(new(Op.Multiply, Num(2), Complement(a))), Complement(b))));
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
