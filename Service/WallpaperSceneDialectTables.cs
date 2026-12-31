using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    private const int MaxDeclaredOffsets = 96;
    private string? _offsetTable, _offsetCounter;
    private int _offsetCount, _offsetSlot, _offsetId, _offsetScope;

    private static bool IsOffsetList(List<Token> tokens)
    {
        int i = 0, count = 0;
        do
        {
            if (++count > MaxDeclaredOffsets || !ReadOffset(tokens, ref i, out _)) return false;
            if (i == tokens.Count) return count > 1;
        } while (tokens[i++].Text == ",");
        return false;
    }

    private static bool ReadOffset(List<Token> tokens, ref int i, out Vector2 pair)
    {
        pair = default;
        return i + 5 < tokens.Count && tokens[i++].Text == "vec2" && tokens[i++].Text == "(" &&
            Number(ref i, out pair.X) && tokens[i++].Text == "," &&
            Number(ref i, out pair.Y) && tokens[i++].Text == ")";

        bool Number(ref int at, out float value)
        {
            value = 0;
            if (at >= tokens.Count) return false;
            bool negative = tokens[at].Text == "-";
            if (negative || tokens[at].Text == "+") at++;
            if (at + 1 >= tokens.Count) return false;
            var text = tokens[at++].Text.AsSpan();
            if (text.EndsWith('f')) text = text[..^1];
            if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
                !(value is >= 0 and <= 1e6f)) return false;
            if (negative) value = -value;
            return true;
        }
    }

    // Two literal float2 values share one upload register. No authored
    // expression can select a constant-buffer address. Even inside a helper
    // the sole legal subscript is the owning loop's immutable counter.
    private void OffsetTable(string name)
    {
        int count = ConstantIndex();
        Require(_offsetTable == null && count is >= 2 and <= WallpaperDialectHlsl.MaxIterations &&
            _constants.Count + (count + 1) / 2 <= WallpaperDialectHlsl.MaxConstants &&
            !_options.ContainsKey(name) && !_defaults.ContainsKey(name), "offset table extent");
        Eat("]");
        Eat("=");
        Eat("{");
        _offsetTable = name;
        _offsetCount = count;
        _offsetSlot = _constants.Count;
        for (int i = 0; i < count; i++)
        {
            if (i != 0) Eat(",");
            int next = _at;
            Require(ReadOffset(_tokens, ref next, out var pair), "literal offset expected");
            while (_at < next) Take();
            if ((i & 1) == 0) _constants.Add(new(pair, 0, 0));
            else _constants[^1] = _constants[^1] with { Z = pair.X, W = pair.Y };
        }
        Eat("}");
        // Reserve the name in the usual lexical scope, including only
        // functions declared after the initializer.
        _vars.Add(name, new(2, ReadOnly: true, IndexBound: count));
        _globalConstants.Add((_at, name, _vars[name]));
    }

    private int TableElement()
    {
        Require(_offsetCounter != null && _calling.Count == _offsetScope, "offset outside reduction");
        Eat("[");
        Eat(_offsetCounter!);
        Eat("]");
        return _offsetId;
    }

    private void TableReduction(string counter)
    {
        Require(!_stencil && !_hasRecurrence && _vars.TryGetValue(_offsetTable!, out var table) &&
            table is { ReadOnly: true, Defined: 0 } && table.IndexBound == _offsetCount &&
            !_uniformTypes.ContainsKey(counter) && !_options.ContainsKey(counter) && !_defaults.ContainsKey(counter),
            "offset reduction scope");
        _stencil = true;
        _offsetCounter = counter;
        _offsetScope = _calling.Count;
        _offsetId = Emit(new(Op.TableOffset, Index: (_offsetSlot << 8) | _offsetCount));
        Eat("{");
        var outer = _vars;
        _vars = new(outer, StringComparer.Ordinal) { [counter] = new(1, ReadOnly: true) };
        // There is exactly one observable write, the final +=. Scratch
        // variables declared outside the loop must be uninitialized on entry
        // and remain unreadable afterwards. Never carry their previous value.
        int start = _at;
        while (Peek != "" && _tokens[_at + 1].Text != "+=")
        {
            Require(Size(Peek) is >= 1 and <= 4 || _tokens[_at + 1].Text == "=" &&
                _vars.TryGetValue(Peek, out var local) && local is { ReadOnly: false, Defined: 0, Width: >= 1 and <= 4 },
                "offset reduction temporary");
            Statement();
        }
        string target = Name();
        Require(outer.TryGetValue(target, out var initial) && initial is
            { ReadOnly: false, Integer: false, Width: >= 1 and <= 4 } &&
            initial.Defined == (1 << initial.Width) - 1, "offset reduction accumulator");
        for (int i = start; i < _at - 1; i++)
            Require(_tokens[i].Text != target, "offset reduction feedback");
        _vars[target] = new(initial.Width, ReadOnly: true);
        Eat("+=");
        int term = Expression();
        Eat(";");
        Eat("}");
        foreach (var (name, value) in outer)
            Require(name == target || value == _vars[name] || value.Defined == 0 && !value.ReadOnly,
                "offset reduction side effect");
        _offsetCounter = null;
        _vars = outer;
        _vars[target] = Variable.Full(initial.Width, Emit(new(Op.TableSum, _offsetId, term, initial.Id)));
    }
}
