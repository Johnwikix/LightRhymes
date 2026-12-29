using System;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        // max(r, max(g, b)) * color, mixed with the original straight RGB
        // by a uniform amount. The original alpha passes through unchanged.
        // Require the entire validated expression, including the sampler UV.
        private static readonly WallpaperInstruction[] MaxChannelTint =
        [
            new(Op.UV), new(Op.Sample, 0), new(Op.Constant), new(Op.Swizzle, 2, Index: 0x100),
            new(Op.Swizzle, 1, Index: 0x324), new(Op.Constant, Index: 1), new(Op.Swizzle, 5, Index: 0x324),
            new(Op.Swizzle, 1, Index: 0x100), new(Op.Swizzle, 1, Index: 0x101), new(Op.Swizzle, 1, Index: 0x102),
            new(Op.Max, 8, 9), new(Op.Max, 7, 10), new(Op.Multiply, 11, 6), new(Op.Mix, 4, 12, 3),
            new(Op.Swizzle, 1, Index: 0x103), new(Op.Swizzle, 13, Index: 0x100),
            new(Op.Swizzle, 13, Index: 0x101), new(Op.Swizzle, 13, Index: 0x102),
            new(Op.Construct, 15, 16, 17, 14)
        ];

        private static WallpaperTint? MatchStaticTint(WallpaperDialect shader)
        {
            if (shader is not { HasDynamicInputs: false, NativeFallback: null, LitInput: false,
                    Mask: null, TimeOffset: null, OpacityMask: null, RepeatSource: false,
                    Constants: [var amount, var color], TextureMask: 1, Samples: 1 } ||
                !shader.Instructions.AsSpan().SequenceEqual(MaxChannelTint)) return null;
            if (!(amount.X is >= 0 and <= 1 && color.X is >= 0 and <= 1 &&
                color.Y is >= 0 and <= 1 && color.Z is >= 0 and <= 1)) return null;
            return new(null, new(color.X, color.Y, color.Z), amount.X, 30);
        }
    }
}
