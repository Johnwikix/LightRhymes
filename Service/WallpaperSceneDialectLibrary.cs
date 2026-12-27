using System;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    private int Rotate(int vector, int angle)
    {
        int x = Part(vector, 0), y = Part(vector, 1);
        int sine = Emit(new(Op.Sin, angle)), cosine = Emit(new(Op.Cos, angle));
        int horizontal = Emit(new(Op.Subtract, Emit(new(Op.Multiply, x, cosine)), Emit(new(Op.Multiply, y, sine))));
        int vertical = Emit(new(Op.Add, Emit(new(Op.Multiply, x, sine)), Emit(new(Op.Multiply, y, cosine))));
        return Vector(2, [horizontal, vertical]);
    }

    // Only declarations from the verified blur header introduce these names.
    // Expand them before checking resource usage so every tap counts against
    // the same sampler and instruction budgets as a direct texture lookup.
    private int Library(string name, ReadOnlySpan<int> args)
    {
        if (!_blur) return -1;
        int taps = name switch
        {
            "blur3" or "blur3a" or "blurRadial3a" => 3,
            "blur7" or "blur7a" or "blurRadial7a" => 7,
            "blur13" or "blur13a" or "blurRadial13a" => 13,
            _ => 0
        };
        if (taps == 0) return -1;
        bool radial = args.Length == 3 && _width[args[2]] == 1;
        Require(!_vertex && (radial && name.StartsWith("blurRadial", StringComparison.Ordinal) ||
            args.Length == 2 && !name.StartsWith("blurRadial", StringComparison.Ordinal)) &&
            _width[args[0]] == 2 && _width[args[1]] == 2 &&
            _slots.ContainsKey("g_Texture0"), "blur arguments or sampler");
        int uv = args[0], delta = args[1], slot = _slots["g_Texture0"];
        RegisterSample(slot);
        int result = -1;
        int pivot = radial ? delta : -1;
        int angle = radial ? Emit(new(Op.Multiply, args[2], Num(.025f))) : -1;
        if (radial) delta = Emit(new(Op.Subtract, uv, pivot));
        // The same one-dimensional kernels as WallpaperShaderSource.Gaussian.
        // Adjacent weights a,b fold into a linear tap at i + b/(a+b).
        if (taps == 3)
        {
            Add(Sample(radial ? Emit(new(Op.Add, pivot, delta)) : uv), .5f);
            Pair(1, .25f);
        }
        else if (taps == 7)
        {
            Add(At(2.3515644f), .20281755f);
            Add(At(.46943378f), .40448566f);
            Add(At(-1.4091999f), .32139335f);
            Add(At(-3), .07130343f);
        }
        else
        {
            Add(Sample(uv), .19764065f);
            Pair(1.4091999f, .29598551f);
            Pair(3.2979348f, .09353336f);
            Pair(5.2062901f, .011660806f);
        }
        return name.EndsWith('a') ? result : Vector(3, [result]);

        int Sample(int position) => Emit(new(Op.Sample, position, Index: slot));
        int Displacement(float offset) => radial
            ? Emit(new(Op.Subtract, Rotate(delta, Emit(new(Op.Multiply, Num(offset), angle))), delta))
            : Emit(new(Op.Multiply, delta, Num(offset)));
        int Position(int displacement, Op direction)
        {
            int moved = Emit(new(direction, radial ? pivot : uv, displacement));
            return radial ? Emit(new(Op.Add, moved, delta)) : moved;
        }
        int At(float offset) => Sample(Position(Displacement(offset), Op.Add));

        void Pair(float distance, float weight)
        {
            int displacement = Displacement(distance);
            Add(Sample(Position(displacement, Op.Add)), weight);
            Add(Sample(Position(displacement, Op.Subtract)), weight);
        }

        void Add(int sample, float weight)
        {
            int term = Emit(new(Op.Multiply, sample, Num(weight)));
            result = result < 0 ? term : Emit(new(Op.Add, result, term));
        }
    }
}
