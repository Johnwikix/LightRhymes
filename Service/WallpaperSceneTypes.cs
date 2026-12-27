using System;
using System.Numerics;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene(int Width, int Height, WallpaperLayer[] Layers)
{
    // Cold-path declarations live until the GPU worker has consumed this scene.
    internal WallpaperSceneIr? Ir { get; init; }
    internal WallpaperDiagnostic[] Diagnostics { get; init; } = [];
    internal int OmittedDiagnostics { get; init; }
    internal WallpaperSceneLimitations Limitations { get; init; }
    internal byte[]? EmbeddedVideo { get; init; }
    internal WallpaperParallax? Parallax { get; init; }
    internal double Zoom { get; init; } = 1;
}

internal enum WallpaperLayerSource { Image, Compose, Fullscreen }

[Flags]
internal enum WallpaperSceneLimitations
{
    None = 0,
    Script = 1,
    UnsupportedObject = 2,
    MissingAsset = 4,
    Effect = 8,
    Material = 16,
    Timeline = 32,
    Camera = 64,
    Budget = 128,
    Font = 256
}

internal readonly record struct WallpaperImageDepth(bool Test, bool Write)
{
    internal bool Enabled => Test || Write;
}

internal sealed record WallpaperLayer(WallpaperPixels Pixels, double CenterX, double CenterY,
    double Width, double Height, double Rotation, double Opacity)
{
    internal WallpaperLayerSource Source { get; init; }
    internal int ColorBlendMode { get; init; }
    internal Vector2[]? Quad { get; init; }
    internal bool AdditionalComposition { get; init; }
    internal WallpaperImageLighting? Lighting { get; init; }
    internal WallpaperRenderGraph? SourceGraph { get; init; }
    internal int SourceWidth { get; init; }
    internal int SourceHeight { get; init; }
    internal WallpaperAnimation? RotationAnimation { get; init; }
    internal WallpaperAnimation? OpacityAnimation { get; init; }
    internal WallpaperAnimation? TranslateXAnimation { get; init; }
    internal WallpaperAnimation? TranslateYAnimation { get; init; }
    internal WallpaperPass[] Passes { get; init; } = [];
    internal Vector3 Tint { get; init; } = Vector3.One;
    internal Vector2 ParallaxDepth { get; init; } = Vector2.One;
    internal Vector2? ParallaxOrigin { get; init; }
    internal WallpaperImagePlane Plane { get; init; }
    internal WallpaperImageDepth ImageDepth { get; init; }
    internal double Shear { get; init; }
    internal WallpaperParticle? Particle { get; init; }
    internal WallpaperText? Text { get; init; }
    internal WallpaperScript[] Scripts { get; set; } = [];
    internal int? SourceId { get; init; }
    // Expanded particle children inherit the same scene index as their emitter.
    internal int SourceIndex { get; init; } = -1;
    internal Vector2 Anchor { get; init; }
    internal (double Width, double Height)? LocalSize { get; init; }
    internal WallpaperScriptLayout? Layout { get; set; }
    internal WallpaperRig? Rig { get; init; }
    internal WallpaperSkin? Skin { get; set; }
    internal float Brightness { get; init; } = 1;
}

internal abstract record WallpaperPass(WallpaperPixels? Mask, double Speed)
{
    // One controller for the whole effect instance, never its individual operations.
    internal WallpaperScript? Visibility { get; init; }
    internal WallpaperRenderGraph? Graph { get; init; }
    internal WallpaperPixels? TimeOffset { get; init; }
    internal WallpaperPixels? OpacityMask { get; init; }
    internal bool TerminalMask { get; init; }
}

internal sealed record WallpaperWaves(WallpaperPixels? Mask, double Direction, double Speed, double Scale,
    double Strength, double Exponent = 1) : WallpaperPass(Mask, Speed)
{
    internal WallpaperScript? StrengthScript { get; init; }
    internal WallpaperAnimation? StrengthTrack { get; init; }
    internal WallpaperSecondaryWave? Secondary { get; init; }
}

internal sealed record WallpaperSecondaryWave(double Direction, double Speed, double Scale, double Exponent, double Offset);

internal sealed record WallpaperShake(WallpaperPixels? Mask, double Speed, double Strength, Vector2 Friction,
    Vector2 Bounds, int Direction) : WallpaperPass(Mask, Speed)
{
    internal bool Noise { get; init; }
}

internal sealed record WallpaperPulse(WallpaperPixels? Mask, double Speed, double Phase, double Amount,
    Vector2 Bounds, double Power, Vector3 Low, Vector3 High, bool Alpha, bool Color) : WallpaperPass(Mask, Speed)
{
    internal double NoiseAmount { get; init; }
    internal double NoiseSpeed { get; init; }
    internal int Mode { get; init; } = 9;
}

internal sealed record WallpaperFoliage(WallpaperPixels? Mask, double Speed, double Strength, double Scale,
    double Ratio, double Direction, double Phase, double Power) : WallpaperPass(Mask, Speed);

internal sealed record WallpaperSpin(WallpaperPixels? Mask, double Speed, double Phase, Vector2 Center, double Size,
    double Feather, double Ratio, double Angle, bool Repeat) : WallpaperPass(Mask, Speed);

internal sealed record WallpaperGodRays(WallpaperPixels? Mask, double Speed, double Threshold, double Amount,
    double Smoothness, double Scale, Vector2 Origin, bool Directional, double Length, double Intensity, Vector3 Color,
    int Samples, Vector2 Blur, int HorizontalKernel, int VerticalKernel, int Mode) : WallpaperPass(Mask, Speed)
{
    internal WallpaperAnimation? IntensityTrack { get; init; }
    internal WallpaperScript? IntensityScript { get; init; }
}

// Consecutive opacity masks multiply in place. TimeOffset and OpacityMask hold masks 2 and 3.
internal sealed record WallpaperOpacity(WallpaperPixels? Mask, double Alpha, WallpaperAnimation? Track = null)
    : WallpaperPass(Mask, 0)
{
    internal WallpaperScript? Script { get; init; }
}

internal sealed record WallpaperTint(WallpaperPixels? Mask, Vector3 Color, double Alpha, int Mode)
    : WallpaperPass(Mask, 0);

internal sealed record WallpaperIris(WallpaperPixels? Mask, double Speed, double Phase, Vector2 Scale,
    double Roughness, double Noise) : WallpaperPass(Mask, Speed);

internal sealed record WallpaperFlow(WallpaperPixels? Mask, double Speed, double Strength, double PhaseScale,
    double Feather) : WallpaperPass(Mask, Speed);

internal sealed record WallpaperRipple(WallpaperPixels? Mask, double Speed, double Strength, double Scale,
    double Ratio, double ScrollSpeed, double Direction) : WallpaperPass(Mask, Speed);

internal readonly record struct WallpaperKeyframe(TimeSpan Time, double Value);

internal sealed record WallpaperAnimation(TimeSpan Duration, bool Loop, bool AutoReverse, WallpaperKeyframe[] Frames)
{
    internal double Sample(double seconds)
    {
        double duration = Duration.TotalSeconds;
        if (Loop) seconds %= AutoReverse ? 2 * duration : duration;
        if (AutoReverse && seconds > duration) seconds = 2 * duration - seconds;
        if (seconds <= Frames[0].Time.TotalSeconds) return Frames[0].Value;
        if (seconds >= Frames[^1].Time.TotalSeconds) return Frames[^1].Value;
        int lo = 0, hi = Frames.Length - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) / 2;
            if (seconds < Frames[mid].Time.TotalSeconds) hi = mid;
            else lo = mid;
        }
        double t = (seconds - Frames[lo].Time.TotalSeconds) / (Frames[hi].Time - Frames[lo].Time).TotalSeconds;
        return Frames[lo].Value + (Frames[hi].Value - Frames[lo].Value) * t;
    }
}
