using System;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    // Only the verified, single-channel height loop qualifies. Its initial
    // sample, one probe per iteration and previous-hit sample are R8. Price
    // every other input (including the final color) at the ordinary rate.
    private static int HeightReadCount(WallpaperPass pass)
    {
        if (pass is not WallpaperDialect { Textures: [_, { Channels: 1, BlockCompressed: false,
            Encoded: false, Video: null, Stream: null, Atlas: null, Media: WallpaperMediaSlot.None }, ..] } shader)
            return 0;
        int steps = WallpaperDialectHlsl.InterpolatedDepthSteps(shader.Instructions);
        return steps is >= 8 and <= 24 && shader.Samples == steps + 3 ? steps + 2 : 0;
    }

    private const long MixedHeightLimit = 256L << 20;

    // A dedicated image-only scene can use the otherwise idle local and
    // projected budgets for colors. Bound the additional single-byte reads
    // independently. This path cannot coexist with expanded stacks, scripts,
    // dynamic geometry, text or other filters.
    private bool TryReserveHeightLayers()
    {
        if (!ExpandedBudget || ReadCapacity != WallpaperSceneCapacity.Detailed ||
            !CanTransferLocalSamples()) return false;
        long samples = 0, colors = 0;
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            if (layer.Filter is not { HeightReads: > 0, ProjectedArea: > 0 } filter ||
                filter.Samples != filter.HeightReads + 1 || layer.Option != null) return false;
            samples += filter.ProjectedArea * filter.HeightReads;
            colors += filter.ProjectedArea;
            if (samples > 2L << 30 || colors > TerminalSampleLimit + _spareLocalReads) return false;
        }
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            var filter = layer.Filter!;
            filter.OverBudget = false;
            filter.Reserved = filter.ProjectedArea;
        }
        _projectionLimit = 0;
        TerminalFilters = _viewportFilters = new(Math.Min(colors, TerminalSampleLimit), 0, 0)
        {
            HeightSamples = samples,
            BorrowedSamples = Math.Max(0, colors - TerminalSampleLimit)
        };
        return true;
    }

    private bool TryHeightRefinement(ProjectedFilter filter)
    {
        // A negative probe count is the number of R8 reads already paid for.
        long extra = filter.ProjectedArea * (filter.HeightReads + filter.Probes);
        var current = TerminalFilters;
        if (!ExpandedBudget || ReadCapacity != WallpaperSceneCapacity.Detailed ||
            extra <= 0 || extra > MixedHeightLimit - current.HeightSamples) return false;
        TerminalFilters = current with { HeightSamples = current.HeightSamples + extra };
        return true;
    }

    private bool TryHeightUpgrade(ref (long Total, long Variable) remaining, long total, long variable, long height)
    {
        long previous = TerminalFilters.HeightSamples;
        if (height <= 0 || height > MixedHeightLimit - previous || ReadCapacity != WallpaperSceneCapacity.Detailed ||
            !TryUpgrade(ref remaining, total - height, variable - height)) return false;
        TerminalFilters = TerminalFilters with { HeightSamples = previous + height };
        return true;
    }
}
