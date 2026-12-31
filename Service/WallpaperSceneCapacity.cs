namespace WinExSpectrumTest.Service;

// Bounds for a second, optional placement. The base scene and single texture
// limits are unchanged. The renderer bills projected and local additions
// together, even if the loader's local sample account has room left.
internal sealed class WallpaperSceneCapacity
{
    private const int Mi = 1024 * 1024;
    internal const int TargetPixels = 40 * Mi;
    internal const int TargetBytes = 4 * TargetPixels;
    internal const int Work = 96 * Mi;
    internal static readonly WallpaperSceneCapacity Standard = new(256, 128, WallpaperDialectHlsl.MaxPrograms);
    internal static readonly WallpaperSceneCapacity Detailed = new(384, 320, 2 * WallpaperDialectHlsl.MaxPrograms);

    internal int ExtraReads { get; }
    internal int VariableReads { get; }
    internal int Programs { get; }
    internal int LocalReads => WallpaperScene.LocalSampleLimit + VariableReads;

    private WallpaperSceneCapacity(int total, int variable, int programs)
    {
        ExtraReads = total * Mi;
        VariableReads = variable * Mi;
        Programs = programs;
    }

    // The planner and the device must agree on every optional draw before
    // an existing scene is replaced. A missing price rejects the whole chain.
    internal static int Reads(WallpaperPass operation, WallpaperRenderStep step)
    {
        static int Gaussian(int kernel) => kernel switch { 2 => 3, 1 => 4, _ => 7 };
        if (operation is WallpaperDialect program)
            return program.Samples + (program.TerminalMask ? 1 : 0);
        if (operation is WallpaperAxisFilter) return WallpaperAxisFilter.Reads;
        if (operation is WallpaperGodRays rays)
            return step.Shader switch
            {
                "effects/godrays_downsample2" => 1 + (rays.Mask == null ? 0 : 1) + (rays.TimeOffset == null ? 0 : 2),
                "effects/godrays_cast" => rays.Samples,
                "effects/godrays_gaussian" => Gaussian(WallpaperScene.IsVertical(step)
                    ? rays.VerticalKernel : rays.HorizontalKernel),
                "effects/godrays_combine" => 2,
                _ => -1
            };
        if (operation is WallpaperBlur blur)
        {
            if (step.Inputs.Length == 2)
                return (blur.Precise ? Gaussian(blur.VerticalKernel) : 1) + 1 + (blur.Mask == null ? 0 : 1);
            return step.Shader switch
            {
                "effects/blur_downsample4" => 4,
                "effects/blur_gaussian" or "effects/blur_precise_gaussian" =>
                    Gaussian(WallpaperScene.IsVertical(step) ? blur.VerticalKernel : blur.HorizontalKernel),
                _ => -1
            };
        }
        int phase = operation.TimeOffset == null ? 0 : 1;
        return operation switch
        {
            WallpaperWaves => 2 + phase,
            WallpaperShake => 2 + phase + (operation.OpacityMask == null ? 0 : 2),
            WallpaperPulse pulse => 2 + (pulse.NoiseAmount > 0 ? 1 : 0),
            WallpaperTint or WallpaperIris => 2,
            WallpaperFlow => 7,
            WallpaperSpin or WallpaperFoliage => 3,
            WallpaperRipple => 4,
            WallpaperScroll => 1,
            _ => -1
        };
    }
}
