using System;
using System.Numerics;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

// A local, single-sample RGBA operation. Match the validated expression tree,
// independent of filenames, declaration order and constant register numbers.
internal sealed record WallpaperScroll(Vector4 Parameters) : WallpaperPass(null, 0)
{
    internal static WallpaperScroll? Match(WallpaperPass pass)
    {
        if (pass is not WallpaperDialect
            {
                HasDynamicInputs: false, NativeFallback: null, Visibility: null, LitInput: false,
                TerminalMask: false, OpacityMask: null, TimeOffset: null, Mask: null,
                Samples: 1, TextureMask: 1, RepeatSource: false,
                Graph: { History: null, Feedback.Length: 0, Steps:
                    [{ Inputs: [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }] }] }
            } shader) return null;

        var code = shader.Instructions;
        if (code[^1] is not { Op: Op.Sample, Index: 0 } sample ||
            code[sample.A] is not { Op: Op.Frac } wrap ||
            code[wrap.A] is not { Op: Op.Multiply } repeat ||
            code[repeat.B] is not { Op: Op.Swizzle, Index: 0x204 } xy ||
            code[xy.A] is not { Op: Op.Constant } scale ||
            code[repeat.A] is not { Op: Op.Add } offset || code[offset.A].Op != Op.UV ||
            code[offset.B] is not { Op: Op.Multiply } timed || code[timed.B].Op != Op.Time ||
            code[timed.A] is not { Op: Op.Multiply } signed ||
            code[signed.A] is not { Op: Op.Sign } direction ||
            code[signed.B] is not { Op: Op.Pow } power || power.A != direction.A ||
            code[power.B] is not { Op: Op.Swizzle, Index: 0x200 } exponent ||
            code[exponent.A] is not { Op: Op.Literal, Value: 2 } ||
            code[power.A] is not { Op: Op.Construct, C: -1 } speed ||
            code[speed.A] is not { Op: Op.Swizzle, Index: 0x100 } x ||
            code[speed.B] is not { Op: Op.Swizzle, Index: 0x100 } y ||
            code[x.A] is not { Op: Op.Constant } horizontal ||
            code[y.A] is not { Op: Op.Constant } vertical) return null;

        var tile = shader.Constants[scale.Index];
        float u = shader.Constants[horizontal.Index].X;
        float v = shader.Constants[vertical.Index].X;
        // Leave negative pow bases and extreme coordinates to the dialect.
        if (!(u is >= 0 and <= 1 && v is >= 0 and <= 1 &&
            MathF.Abs(tile.X) <= 16 && MathF.Abs(tile.Y) <= 16)) return null;
        return new(new Vector4(u, v, tile.X, tile.Y)) { Graph = shader.Graph };
    }
}

internal sealed partial record WallpaperScene
{
    internal static bool CanFilterOriginal(WallpaperLayer layer) =>
        layer is { Source: WallpaperLayerSource.Image, Rig: null, Lighting: null, Skin: null, Quad: null,
            Text: null, Particle: null, Pixels: { Channels: 4, StraightAlpha: false, Atlas: null, Stream: null,
                Video: null, GlyphCoverage: false, MipSource: null, Media: WallpaperMediaSlot.None } };
}
