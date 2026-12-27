using System;
using System.Numerics;

namespace WinExSpectrumTest.Service;

internal enum WallpaperParticleMap { Rgba, Coverage, LuminanceAlpha }
internal readonly record struct ParticlePalette(Vector3 First, Vector3 Second, bool WorldDepth);
internal enum WallpaperParticleAnimation { Lifetime, RandomFrame, Sequence }
internal enum ParticleTrigger { Static, Follow, Spawn, Death }
internal enum ParticleOrientation { Screen, Upright, Fixed }

internal readonly record struct ParticleTurbulence(Vector2 Speed, Vector2 Phase, float Scale, float TimeScale,
    float Offset, Vector3 Mask);
internal readonly record struct ParticleOscillation(Vector2 Frequency, Vector2 Scale, Vector2 Phase, Vector3 Mask);
internal readonly record struct ParticleCurve(float StartTime, float EndTime, float StartValue, float EndValue);
internal readonly record struct ParticleColorCurve(float StartTime, float EndTime, Vector3 StartValue, Vector3 EndValue);
internal readonly record struct ParticleAttraction(Vector3 Origin, float Scale, float Threshold, bool Cursor);

// One value per emitter per frame. Null color keeps the preset's random range.
internal record struct WallpaperParticleControls(float Size, float Count, float Rate, float Brightness,
    Vector3? Color, float Alpha = 1)
{
    internal static WallpaperParticleControls Default => new(1, 1, 1, 1, null);

    internal void Set(WallpaperField field, WallpaperScript.Value value)
    {
        float number = (float)Math.Clamp(value.X, 0, 100);
        switch (field)
        {
            case WallpaperField.ParticleSize: Size = number; break;
            case WallpaperField.ParticleCount: Count = number; break;
            case WallpaperField.Rate: Rate = number; break;
            case WallpaperField.ParticleBrightness: Brightness = number; break;
            case WallpaperField.ParticleColor:
                Color = value.X == -1 && value.Y == -1 && value.Z == -1 ? null :
                    Vector3.Clamp(new((float)value.X, (float)value.Y, (float)value.Z), Vector3.Zero, Vector3.One);
                break;
        }
    }
}

internal sealed partial record WallpaperParticle(WallpaperPixels Pixels, int Count, double Rate, double StartTime,
    Vector2 Lifetime, Vector2 Size, Vector2 Rotation, Vector2 Alpha, Vector3 Color, double FadeIn, double FadeOut)
{
    internal WallpaperParticleControls Controls { get; init; } = WallpaperParticleControls.Default;
    internal float MaterialBrightness { get; init; } = 1;
    internal WallpaperParticleMap Map { get; init; }
    internal ParticlePalette? Palette { get; init; }
    internal int Parent { get; init; } = -1;
    internal ParticleTrigger Trigger { get; init; }
    internal float Probability { get; init; } = 1;
    internal int MaxGroups { get; init; }
    internal int PerGroup { get; init; }
    internal Vector3 ParentScale { get; init; } = Vector3.One;
    internal int Burst { get; init; }
    internal float Duration { get; init; }
    internal double EventWarmup { get; init; }
    internal bool LimitOnePerFrame { get; init; }
    // Static points retain only birth attributes. Count still bounds all GPU writes.
    internal int StationaryCount { get; init; }
    internal bool StationaryBurst => Rate == 0 && Burst > 0 && Lifetime.X == Lifetime.Y &&
        Rope == null && TrailLength == 0 && Gravity == default && RadialSpeed == default &&
        VelocityMin == default && VelocityMax == default && TurbulentVelocity == null &&
        AngularVelocity == default && AngularForce == 0 && SpinMin == default && SpinMax == default &&
        TiltForce == default && Attraction == null && Turbulence == null && Vortex == null;
    internal double FocalScale { get; init; }
    internal double OriginZ { get; init; }
    internal double ScaleZ { get; init; } = 1;
    internal float SizeExponent { get; init; } = 1;
    internal float LifetimeExponent { get; init; } = 1;
    internal bool Additive { get; init; }
    internal bool Refract { get; init; }
    internal float RefractAmount { get; init; } = .05f;
    internal WallpaperPixels? Normal { get; init; }
    internal int NormalFormat { get; init; } = 8;
    internal bool DepthTest { get; init; }
    internal bool DepthWrite { get; init; }
    internal bool CullBack { get; init; }
    internal Vector2 Tilt { get; init; }
    internal Vector2 TiltMin { get; init; }
    internal Vector2 TiltMax { get; init; }
    internal Vector2 SpinMin { get; init; }
    internal Vector2 SpinMax { get; init; }
    internal Vector2 TiltForce { get; init; }
    internal ParticleOrientation Orientation { get; init; }
    internal Vector3 Axis { get; init; } = Vector3.UnitY;
    internal bool LockOrientation { get; init; }
    internal WallpaperParticleAnimation Animation { get; init; }
    internal float SequenceMultiplier { get; init; } = 1;
    internal float TrailLength { get; init; }
    internal float TrailMaxLength { get; init; }
    internal int Flags { get; init; }
    internal Vector3 ColorMax { get; init; } = Color;
    internal bool Box { get; init; }
    internal Vector3 Origin { get; init; }
    internal Vector3 MinDistance { get; init; }
    internal Vector3 MaxDistance { get; init; }
    internal Vector3 Directions { get; init; } = Vector3.One;
    internal Vector3 Sign { get; init; }
    internal Vector2 RadialSpeed { get; init; }
    internal Vector3 VelocityMin { get; init; }
    internal Vector3 VelocityMax { get; init; }
    internal ParticleTurbulence? TurbulentVelocity { get; init; }
    internal Vector2 AngularVelocity { get; init; }
    internal Vector3 Gravity { get; init; }
    internal float Drag { get; init; }
    internal float AngularForce { get; init; }
    internal float AngularDrag { get; init; }
    internal ParticleTurbulence? Turbulence { get; init; }
    internal ParticleOscillation? OscillatePosition { get; init; }
    internal ParticleOscillation? OscillateAlpha { get; init; }
    internal ParticleOscillation? OscillateSize { get; init; }
    internal ParticleAttraction? Attraction { get; init; }
    internal ParticleCurve? SizeChange { get; init; }
    internal ParticleCurve? SecondSizeChange { get; init; }
    internal ParticleCurve? AlphaChange { get; init; }
    internal ParticleColorCurve? ColorChange { get; init; }
}
