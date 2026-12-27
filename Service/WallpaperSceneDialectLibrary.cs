using System;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    // Only declarations from the verified blur header introduce these names.
    // Expand them before checking resource usage so every tap counts against
    // the same sampler and instruction budgets as a direct texture lookup.
    private int Library(string name, ReadOnlySpan<int> args)
    {
        if (!_blur) return -1;
        int taps = name switch
        {
            "blur3" or "blur3a" => 3,
            "blur7" or "blur7a" => 7,
            "blur13" or "blur13a" => 13,
            _ => 0
        };
        if (taps == 0) return -1;
        Require(!_vertex && args.Length == 2 && _width[args[0]] == 2 && _width[args[1]] == 2 &&
            _slots.ContainsKey("g_Texture0"), "blur arguments or sampler");
        int uv = args[0], delta = args[1], slot = _slots["g_Texture0"];
        _samplers |= 1 << slot;
        int result = -1;
        // The same one-dimensional kernels as WallpaperShaderSource.Gaussian.
        // Adjacent weights a,b fold into a linear tap at i + b/(a+b).
        if (taps == 3)
        {
            Pair(1, .25f);
            Add(Sample(uv), .5f);
        }
        else if (taps == 7)
        {
            Add(At(-3), .07130343f);
            Add(At(-1.4091999f), .32139335f);
            Add(At(.46943378f), .40448566f);
            Add(At(2.3515644f), .20281755f);
        }
        else
        {
            Add(Sample(uv), .19764065f);
            Pair(1.4091999f, .29598551f);
            Pair(3.2979348f, .09353336f);
            Pair(5.2062901f, .01166081f);
        }
        return name.EndsWith('a') ? result : Vector(3, [result]);

        int Sample(int position) => Emit(new(Op.Sample, position, Index: slot));
        int At(float offset) => Sample(Emit(new(Op.Add, uv, Emit(new(Op.Multiply, delta, Num(offset))))));

        void Pair(float distance, float weight)
        {
            int displacement = Emit(new(Op.Multiply, delta, Num(distance)));
            int left = Sample(Emit(new(Op.Subtract, uv, displacement)));
            int right = Sample(Emit(new(Op.Add, uv, displacement)));
            Add(Emit(new(Op.Add, left, right)), weight);
        }

        void Add(int sample, float weight)
        {
            int term = Emit(new(Op.Multiply, sample, Num(weight)));
            result = result < 0 ? term : Emit(new(Op.Add, result, term));
        }
    }
}
