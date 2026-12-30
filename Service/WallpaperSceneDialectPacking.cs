using System;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;
using Inst = WinExSpectrumTest.Service.WallpaperInstruction;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    // Retry over-limit images and make room for a fixed band upload.
    // Rebuild in SSA order under the original temporary and token budgets.
    // The ordinary emitter checks all instructions again.
    private bool[] PackExpressions(bool[] live)
    {
        Inst[] original = [.. _code];
        var ids = new int[original.Length];
        _code.Clear();
        _ids.Clear();
        for (int i = 0; i < original.Length; i++)
        {
            if (!live[i]) continue;
            var op = original[i];
            ids[i] = Compact(op with { A = Id(op.A), B = Id(op.B), C = Id(op.C), D = Id(op.D) });
        }
        if (ids[^1] != _code.Count - 1)
        {
            Require(_code.Count < _width.Length, "output budget");
            _width[_code.Count] = 4;
            _code.Add(new(Op.Swizzle, ids[^1], Index: 4 * 256 + 228));
        }
        return new bool[_code.Count];

        int Id(int id) => id < 0 ? -1 : ids[id];
    }

    private int Compact(Inst op)
    {
        if (op.Op == Op.Swizzle && _code[op.A] is { Op: Op.Constant, Index: var slot } &&
            !_dynamicSlots.Contains(slot))
        {
            int n = op.Index >> 8;
            float value = _constants[slot][op.Index & 3];
            bool same = true;
            for (int i = 1; i < n; i++) same &= _constants[slot][(op.Index >> (i * 2)) & 3] == value;
            if (same) return n == 1 ? Num(value) : Vector(n, [Num(value)]);
        }
        if (op.Op == Op.Negative && _code[op.A].Op == Op.Literal) return Num(-_code[op.A].Value);
        if (op.Op is Op.Sin or Op.Cos && Literal(op.A, 0)) return Num(op.Op == Op.Sin ? 0 : 1);
        if (op.Op == Op.Multiply && Unit(op.A, op.B)) return op.B;
        if (op.Op is Op.Multiply or Op.Divide && Unit(op.B, op.A)) return op.A;
        // distance(a,b) is length(a-b). A scalar literal factor can
        // absorb a sign change without another operation or rounding.
        if (op.Op == Op.Length && _code[op.A] is { Op: Op.Add or Op.Subtract } pair &&
            _width[pair.A] == _width[pair.B] && _width[pair.A] > 1)
        {
            if (pair.Op == Op.Subtract) return Emit(new(Op.Distance, pair.A, pair.B));
            if (_code[pair.B] is { Op: Op.Multiply } product && _code[product.A] is { Op: Op.Literal } scale &&
                scale.Value != 0)
                return Emit(new(Op.Distance, pair.A, Emit(product with { A = Num(-scale.Value) })));
        }
        if (op.Op == Op.Construct && op.C >= 0 && op.D < 0 && _width[op.A] == 1 &&
            _width[op.B] == 1 && _width[op.C] == 1)
            return Vector(3, [Pack(op.A, op.B, op.C, 0)]);
        return Emit(op);

        bool Unit(int unit, int other) => Literal(unit, 1) ||
            _width[unit] <= _width[other] && _code[unit] is { Op: Op.Swizzle } lanes && Literal(lanes.A, 1);
    }

    // Pack parallel scalar channels without reassociation. Stop at reductions,
    // texture fetches, branches and any differences in operation or arity.
    private int Pack(int x, int y, int z, int depth)
    {
        Require(--_fuel >= 0, "vectorization budget");
        if (x == y && y == z) return x;
        var a = _code[x];
        var b = _code[y];
        var c = _code[z];
        if (depth < 16 && a.Op == b.Op && a.Op == c.Op &&
            a.Op is >= Op.Add and <= Op.Negative or >= Op.Min and <= Op.Fmod or
                >= Op.Abs and <= Op.Rsqrt or >= Op.Floor and <= Op.Sign)
        {
            int left = Pack(a.A, b.A, c.A, depth + 1);
            int right = a.B < 0 ? -1 : Pack(a.B, b.B, c.B, depth + 1);
            return Emit(new(a.Op, left, right));
        }
        return Vector(3, [x, y, z]);
    }
}
