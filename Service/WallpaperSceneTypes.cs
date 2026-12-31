using System;
using System.Numerics;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene(int Width, int Height, WallpaperLayer[] Layers)
{
    // Cold-path declarations live until the GPU worker has consumed this scene.
    internal WallpaperSceneIr? Ir { get; init; }
    internal bool Expanded { get; init; }
    internal WallpaperDiagnostic[] Diagnostics { get; init; } = [];
    internal int OmittedDiagnostics { get; init; }
    internal WallpaperSceneLimitations Limitations { get; init; }
    internal byte[]? EmbeddedVideo { get; init; }
    internal WallpaperParallax? Parallax { get; init; }
    internal double Zoom { get; init; } = 1;
}

internal enum WallpaperLayerSource { Image, Compose, Fullscreen, Fill, Transparent, Group }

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

internal sealed record WallpaperAdditiveImage(Vector2 Velocity, float Alpha)
{
    internal Vector2 Offset(double time, bool repeat) => repeat
        ? new((float)(Velocity.X * time % 1), (float)(Velocity.Y * time % 1))
        : Vector2.Clamp(Velocity * (float)time, -Vector2.One, Vector2.One);
}

internal static class WallpaperImageFacing
{
    // Clipping keeps positive W. The projected winding of any triangle on
    // the plane is its signed local area times this homogeneous determinant.
    // Screen Y is inverted. A normal UV strip therefore faces us for det < 0.
    internal static double Determinant(Vector4 x, Vector4 y, Vector4 w) =>
        x.X * ((double)y.Y * w.Z - (double)y.Z * w.Y) -
        x.Y * ((double)y.X * w.Z - (double)y.Z * w.X) +
        x.Z * ((double)y.X * w.Y - (double)y.Y * w.X);
}

internal sealed record WallpaperLayer(WallpaperPixels Pixels, double CenterX, double CenterY,
    double Width, double Height, double Rotation, double Opacity)
{
    internal WallpaperLayerSource Source { get; init; }
    internal int ColorBlendMode { get; init; }
    internal Vector2[]? Quad { get; init; }
    internal bool AdditionalComposition { get; init; }
    internal bool ReadBackdrop { get; init; }
    internal WallpaperImageLighting? Lighting { get; init; }
    internal WallpaperRenderGraph? SourceGraph { get; init; }
    internal int SourceWidth { get; init; }
    internal int SourceHeight { get; init; }
    internal bool RasterizeText => Text != null && Passes.Length != 0;
    internal bool LocalSource => Source != WallpaperLayerSource.Image || RasterizeText;
    internal bool FusedFill => Source == WallpaperLayerSource.Fill &&
        Passes is [WallpaperOpacity { FusedFill: true }, WallpaperDialect];
    internal bool ProjectedCapture { get; init; }
    internal bool ProgramRetry { get; init; }
    internal bool RecoveredCapture { get; init; }
    internal bool ExpandedLayer { get; init; }
    // Device-only image filters keep an independently drawable original
    // stack. Both alternatives are prepared before the first frame.
    internal WallpaperPass[]? BasePasses { get; init; }
    internal bool OptionalStack => ExpandedLayer || BasePasses != null;
    internal bool InlineCapture => ProjectedCapture &&
        (Passes is [WallpaperBlend { InlineCapture: true }] || Passes is [WallpaperDialect shader] &&
            Array.Exists(shader.Instructions, static op => op.Op == WallpaperOpcode.CapturedColor));
    internal bool MaterializeSource => LocalSource && !FusedFill && !InlineCapture;
    internal int EffectWidth => LocalSource ? Text?.RasterSize?.Width ?? SourceWidth : Pixels.Atlas?.Width ?? Pixels.Width;
    internal int EffectHeight => LocalSource ? Text?.RasterSize?.Height ?? SourceHeight : Pixels.Atlas?.Height ?? Pixels.Height;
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
    internal bool CullBack { get; init; }
    internal WallpaperAdditiveImage? AdditiveImage { get; init; }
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
    internal WallpaperPatch? Patch { get; init; }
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
    internal float? LegacyPerspective { get; init; }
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
    internal bool SinePhase { get; init; }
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
    // Never reinsert a displacement between two masks folded into one draw.
    internal int LastOpacityIndex { get; init; } = -1;
    internal WallpaperScript? Script { get; init; }
    internal bool FusedFill { get; init; }
}

internal sealed record WallpaperTint(WallpaperPixels? Mask, Vector3 Color, double Alpha, int Mode)
    : WallpaperPass(Mask, 0);

internal sealed record WallpaperIris(WallpaperPixels? Mask, double Speed, double Phase, Vector2 Scale,
    double Roughness, double Noise) : WallpaperPass(Mask, Speed);

internal sealed record WallpaperFlow(WallpaperPixels? Mask, double Speed, double Strength, double PhaseScale,
    double Feather) : WallpaperPass(Mask, Speed);

internal sealed record WallpaperRipple(WallpaperPixels? Mask, double Speed, double Strength, double Scale,
    double Ratio, double ScrollSpeed, double Direction) : WallpaperPass(Mask, Speed);

internal readonly record struct WallpaperKeyframe(TimeSpan Time, double Value)
{
    internal int Frame { get; init; }
    internal Vector2 Back { get; init; }
    internal Vector2 Front { get; init; }
    internal bool Step { get; init; }
}

internal sealed record WallpaperAnimation(TimeSpan Duration, bool Loop, bool AutoReverse, WallpaperKeyframe[] Frames)
{
    internal bool StartPaused { get; init; }
    internal double Fps { get; init; }
    internal bool ClampOpacity { get; init; }

    // Renderer clocks have no playback controls. Only a controller can
    // advance or seek past the initial sample of a paused track.
    internal double Sample(double seconds) => StartPaused ? Frames[0].Value : SamplePosition(seconds);

    internal double SamplePosition(double seconds)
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
        ref readonly var a = ref Frames[lo];
        ref readonly var b = ref Frames[hi];
        if (Fps == 0)
        {
            double t = (seconds - a.Time.TotalSeconds) / (b.Time - a.Time).TotalSeconds;
            return a.Value + (b.Value - a.Value) * t;
        }
        // Scene curves are evaluated at integer frames. Fractional playback
        // blends the adjacent frame values, even next to a stepped key.
        double frame = Math.Clamp(seconds * Fps - a.Frame, 0, b.Frame - a.Frame);
        int lower = (int)frame;
        double value = Evaluate(a, b, lower);
        if (lower < frame) value += (Evaluate(a, b, lower + 1) - value) * (frame - lower);
        return ClampOpacity ? Math.Clamp(value, 0, 1) : value;
    }

    private static double Evaluate(in WallpaperKeyframe a, in WallpaperKeyframe b, int frame)
    {
        int length = b.Frame - a.Frame;
        if (frame >= length) return b.Value;
        if (frame == 0 || b.Step || a.Value == b.Value && a.Front.Y == 0 && b.Back.Y == 0) return a.Value;
        // The editor stores X in half-intervals and Y as an absolute offset.
        // Bound inversion work even for a degenerate tangent or long track.
        double t = 0, step = .4995;
        for (int i = 0; i < 35; i++)
        {
            double x = Bezier(0, .5 * a.Front.X, 1 + .5 * b.Back.X, 1, t) * length;
            if (Math.Abs(x - frame) < .01) break;
            t += x > frame ? -step : step;
            step *= .5;
        }
        return Bezier(a.Value, a.Value + a.Front.Y, b.Value + b.Back.Y, b.Value, t);
    }

    private static double Bezier(double a, double b, double c, double d, double t)
    {
        double u = 1 - t;
        return u * u * u * a + 3 * u * u * t * b + 3 * u * t * t * c + t * t * t * d;
    }
}
