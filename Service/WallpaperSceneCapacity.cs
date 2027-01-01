namespace WinExSpectrumTest.Service;

// Bounds for a second, optional placement. The base scene keeps its
// original limits. The renderer bills projected and local additions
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
    internal int ParticleSlots => ReferenceEquals(this, Detailed) ? 65536 : 16384;
    internal int LocalReads => WallpaperScene.LocalSampleLimit + VariableReads;

    private WallpaperSceneCapacity(int total, int variable, int programs)
    {
        ExtraReads = total * Mi;
        VariableReads = variable * Mi;
        Programs = programs;
    }

    // Only one stack is submitted. A retained pass has the same local
    // dimensions and taps as the original. The former terminal draw is
    // different: inserting after it turns a projected draw into a full target.
    internal static bool AlreadyLocal(WallpaperLayer layer, WallpaperPass pass, int step)
    {
        if (layer.BasePasses is not { Length: > 0 } original || pass.Graph == null) return false;
        for (int i = 0; i < original.Length; i++)
        {
            if (!ReferenceEquals(original[i], pass)) continue;
            return i < original.Length - 1 || step < pass.Graph.Steps.Length - 1;
        }
        return false;
    }

    // A retained, statically priced kernel stays in its original read class.
    // Charging it as variable after translation can evict an entire optional
    // stack even though the new draw executes exactly the same number of taps.
    internal static bool VariableCost(WallpaperPass operation, WallpaperRenderStep step) =>
        operation is WallpaperDialect shader &&
        (!shader.UsesNativeAllowance || shader.NativeFallback is not { } native ||
            shader.Samples > Reads(native, step));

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
            WallpaperOpacity { Track: null, Script: null, FusedFill: false } =>
                2 + phase + (operation.OpacityMask == null ? 0 : 1),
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
