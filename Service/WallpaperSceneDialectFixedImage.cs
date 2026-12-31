using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;
using Inst = WinExSpectrumTest.Service.WallpaperInstruction;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    internal Vector2 FixedImage { get; init; }
    private Dictionary<int, Inst>? _rotations;

    // A large inlined procedure can have many uniform-only intermediates.
    // Specialize the immutable subgraph once. The wire program still performs
    // all time, UV and sampling operations in their original order.
    private bool TryPackFixedImage()
    {
        if (FixedImage.X <= 0 || FixedImage.Y <= 0 || _mesh || _hasRecurrence || _bandMap != null ||
            _stencil || _softLight != null || _audioBindings.Count != 0 || _dynamicSlots.Count != 0 ||
            _rotations == null || _samplers != 1 || _inputMask != 1 || _resolutions != 1 ||
            Parameters.Exists(static p => p.Value.ValueKind == JsonValueKind.Object)) return false;
        int count = _code.Count;
        Inst[] code = [.. _code];
        foreach (var (id, rotation) in _rotations)
            if (rotation.A < id && rotation.B < id) code[id] = rotation;
        var live = new bool[count];
        live[^1] = true;
        for (int i = count - 1; i >= 0; i--)
        {
            if (!live[i]) continue;
            var op = code[i];
            if (op.A >= 0) live[op.A] = true;
            if (op.B >= 0) live[op.B] = true;
            if (op.C >= 0) live[op.C] = true;
            if (op.D >= 0) live[op.D] = true;
        }
        var immutable = new bool[count];
        var values = new Vector4[count];
        var constants = new List<Vector4>();
        var packed = new List<Inst>();
        var ids = new int[count];
        Array.Fill(ids, -1);
        int lane = 4;
        for (int i = 0; i < count; i++)
        {
            if (!live[i]) continue;
            var op = code[i];
            if (op.Op is Op.Literal or Op.Constant or Op.Resolution ||
                op.A >= 0 && immutable[op.A] && (op.B < 0 || immutable[op.B]) &&
                (op.C < 0 || immutable[op.C]) && (op.D < 0 || immutable[op.D]) &&
                op.Op is not (Op.Sample or Op.Rotate2))
            {
                if (!EvaluateFixed(op, values, _width[i], out values[i])) return false;
                immutable[i] = true;
                continue;
            }
            var kind = op.Op switch
            {
                Op.Multiply => Op.MultiplyConstant,
                Op.Add => Op.AddConstant,
                Op.Subtract => Op.SubtractConstant,
                Op.Divide => Op.DivideConstant,
                Op.Dot => Op.DotConstant,
                _ => Op.Literal
            };
            // One binary operation can read its RHS directly from a uniform
            // register. Pack its slot, first lane and width into the index.
            if (kind != Op.Literal && immutable[op.B])
            {
                int width = _width[op.B];
                if (lane + width > 4)
                {
                    constants.Add(default);
                    lane = 0;
                }
                int slot = constants.Count - 1;
                var value = constants[slot];
                for (int j = 0; j < width; j++) value[lane + j] = values[op.B][j];
                constants[slot] = value;
                op = new(kind, Id(op.A), Index: (slot << 4) | (lane << 2) | (width - 1));
                lane += width;
            }
            else op = op with { A = Id(op.A), B = Id(op.B), C = Id(op.C), D = Id(op.D) };
            ids[i] = packed.Count;
            packed.Add(op);
            if (constants.Count > WallpaperDialectHlsl.MaxConstants ||
                packed.Count > WallpaperDialectHlsl.MaxInstructions) return false;
        }
        if (immutable[^1]) return false;
        Parameters.Clear();
        _constants.Clear();
        _constants.AddRange(constants);
        _code.Clear();
        _code.AddRange(packed);
        _resolutions = 0;
        return true;

        int Id(int id)
        {
            if (id < 0 || ids[id] >= 0) return id < 0 ? -1 : ids[id];
            ids[id] = packed.Count;
            packed.Add(new(Op.ConstantPrefix, Index: (constants.Count << 2) | (_width[id] - 1)));
            constants.Add(values[id]);
            lane = 4;
            return ids[id];
        }
    }

    private bool EvaluateFixed(Inst op, Vector4[] values, int width, out Vector4 value)
    {
        value = default;
        if (width is < 1 or > 4) return false;
        // Operands broadcast only from a scalar. No reassociation, cancellation
        // of terms or folding across a zero divisor or a degenerate normal.
        float Lane(int id, int i) => id < 0 ? 0 : values[id][_width[id] == 1 ? 0 : i];
        if (op.Op == Op.Construct)
        {
            int n = 0;
            foreach (int id in (ReadOnlySpan<int>)[op.A, op.B, op.C, op.D])
                if (id >= 0)
                    for (int j = 0; j < _width[id]; j++) value[n++] = values[id][j];
            return n == width;
        }
        float length = 0;
        if (op.Op is Op.Dot or Op.Normalize)
        {
            int rhs = op.Op == Op.Dot ? op.B : op.A;
            for (int j = 0; j < _width[op.A]; j++) length += values[op.A][j] * values[rhs][j];
            if (op.Op == Op.Normalize)
            {
                if (!(length >= 1e-12f)) return false;
                length = 1 / MathF.Sqrt(length);
            }
        }
        for (int i = 0; i < width; i++)
        {
            float a = Lane(op.A, i), b = Lane(op.B, i), c = Lane(op.C, i);
            float result = op.Op switch
            {
                Op.Literal => op.Value,
                Op.Constant => _constants[op.Index][i],
                Op.Resolution when op.Index == 0 => FixedImage[i & 1],
                Op.Swizzle => values[op.A][(op.Index >> (2 * i)) & 3],
                Op.Add => a + b,
                Op.Subtract => a - b,
                Op.Multiply => a * b,
                Op.Divide when MathF.Abs(b) >= 1e-8f => a / b,
                Op.Negative => -a,
                Op.Saturate => Math.Clamp(a, 0, 1),
                Op.Step => b >= a ? 1 : 0,
                Op.Sin when MathF.Abs(a) <= MathF.Tau => MathF.Sin(a),
                Op.Mix => a + (b - a) * c,
                Op.Dot => length,
                Op.Normalize => a * length,
                _ => float.NaN
            };
            if (!(MathF.Abs(result) <= 1e8f)) return false;
            value[i] = result;
        }
        return true;
    }
}
