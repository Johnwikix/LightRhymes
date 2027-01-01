using System;
using System.Numerics;

namespace WinExSpectrumTest.Service;

internal enum WallpaperParticleMap { Rgba, Coverage, LuminanceAlpha }
internal readonly record struct ParticlePalette(Vector3 First, Vector3 Second, bool WorldDepth);
internal enum WallpaperParticleAnimation { Lifetime, RandomFrame, Sequence }
internal enum ParticleTrigger { Static, Follow, Spawn, Death }
internal enum ParticleOrientation { Screen, Upright, Fixed }

internal readonly record struct ParticleAudio(int First, int Last, float Low, float High, float Exponent, int Mode)
{
    internal bool Enabled => Exponent > 0;

    internal float Gain(ReadOnlySpan<float> bands)
    {
        if (!Enabled) return 1;
        // The particle operator addresses two adjacent 16-float blocks
        // inside the first 64-band plane. Its second block starts at +16,
        // not at the shader's right channel (+64) or the 16-band reduction.
        float peak = 0;
        if (bands.Length >= 32)
            for (int i = First; i <= Last; i++)
            {
                float value = Mode switch
                {
                    1 => bands[i],
                    2 => bands[i + 16],
                    _ => (bands[i] + bands[i + 16]) * .5f
                };
                peak = MathF.Max(peak, value);
            }
        if (High == Low) return peak >= Low ? 1 : 0;
        float level = Math.Clamp((peak - Low) / (High - Low), 0, 1);
        return MathF.Pow(level * level * (3 - 2 * level), Exponent);
    }
}

internal readonly record struct ParticleSpawn(bool Box, Vector3 Origin, Vector3 Directions, Vector3 Sign,
    Vector3 MinDistance, Vector3 MaxDistance, Vector2 RadialSpeed, ParticleAudio Audio,
    ParticlePathSpawn? Path = null, float Delay = 0);

internal readonly record struct ParticleTurbulence(Vector2 Speed, Vector2 Phase, float Scale, float TimeScale,
    float Offset, Vector3 Mask, ParticleAudio Audio);
internal readonly record struct ParticleBlend(float InStart, float InEnd, float OutStart, float OutEnd)
{
    internal float Weight(float life)
    {
        if (life < InStart || life >= OutEnd) return 0;
        float start = life < InEnd ? (life - InStart) / (InEnd - InStart) : 1;
        float end = life > OutStart ? (OutEnd - life) / (OutEnd - OutStart) : 1;
        return Math.Min(start, end);
    }
}

internal enum ParticleMotionKind { Movement, Path, PathForce, Angular, Vortex, Turbulence, Attraction, CapVelocity }
internal readonly record struct ParticleMotion(ParticleMotionKind Kind, ParticleBlend? Blend,
    int Index = 0, float MaxSpeed = 0);
internal readonly record struct ParticleOscillation(Vector2 Frequency, Vector2 Scale, Vector2 Phase, Vector3 Mask,
    ParticleBlend? Blend, bool OnlyWhenMoving);
internal readonly record struct ParticleCurve(float StartTime, float EndTime, float StartValue, float EndValue,
    ParticleBlend? Blend);
internal readonly record struct ParticleColorCurve(float StartTime, float EndTime, Vector3 StartValue, Vector3 EndValue,
    ParticleBlend? Blend);
internal readonly record struct ParticleAttraction(Vector3 Origin, float Scale, float Threshold, bool Cursor,
    Vector3? WorldPoint);

// One value per emitter per frame. Null color keeps the preset's random range.
internal record struct WallpaperParticleControls(float Size, float Count, float Rate, float Brightness,
    Vector3? Color, float Alpha = 1)
{
    internal static WallpaperParticleControls Default => new(1, 1, 1, 1, null);

    internal void Set(WallpaperField field, WallpaperScript.Value value)
    {
        float number = (float)Math.Clamp(value.X, 0, field == WallpaperField.ParticleCount ? 1000 : 100);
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
    internal Matrix4x4 EventTransform { get; init; } = Matrix4x4.Identity;
    internal int WarmupTicks { get; init; }
    internal int Burst { get; init; }
    internal float Duration { get; init; }
    internal double EventWarmup { get; init; }
    internal bool LimitOnePerFrame { get; init; }
    // Static points retain only birth attributes. Count still bounds all GPU writes.
    internal int StationaryCount { get; init; }
    internal bool StationaryBurst => Rate == 0 && Burst > 0 && Spawn.Delay == 0 && Lifetime.X == Lifetime.Y &&
        Rope == null && Path == null && PathMotion == null && !HasTrail && Gravity == default && Spawn.RadialSpeed == default &&
        VelocityMin == default && VelocityMax == default && TurbulentVelocity == null &&
        AngularVelocity == default && AngularForce == 0 && SpinMin == default && SpinMax == default &&
        TiltForce == default && Attractions.Length == 0 && Turbulence.Length == 0 && Vortex == null;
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
    internal float TrailMinLength { get; init; }
    internal float TrailMaxLength { get; init; }
    internal bool HasTrail => TrailLength > 0 || TrailMinLength > 0;
    internal bool SpriteAndTrail { get; init; }
    internal bool TrailFirst { get; init; }
    internal int RendererCount => SpriteAndTrail ? 2 : 1;
    internal int InstanceSlots => checked(DrawCount * RendererCount);
    internal int DrawCount => CompactSlots > 0 ? CompactSlots : Count;
    internal int CompactSlots { get; init; }
    // Linear streams need neither per-particle paths and history nor event
    // identifiers. The renderer checks the storage ratio at initialization.
    internal bool CanCompact => Parent < 0 && Trigger == ParticleTrigger.Static && StationaryCount == 0 &&
        SecondaryFraction == 0 && Path == null && Spawn.Path == null && PathMotion == null &&
        Rope == null && !SpriteAndTrail && TiltMin == default && TiltMax == default &&
        Motion is [] or [{ Kind: ParticleMotionKind.Movement, Blend: null }];
    // A nonzero count marks a pool expanded after all other reservations.
    internal int ReservedCount { get; init; }
    internal double ReservedArea { get; init; }
    internal int BaseDrawCount { get; init; }
    internal bool InsertedChild { get; init; }
    internal double ExtraArea { get; init; }
    internal int ReplaySteps { get; init; }
    internal int Flags { get; init; }
    internal Vector3 ColorMax { get; init; } = Color;
    internal ParticleSpawn Spawn { get; init; }
    internal ParticleSpawn Secondary { get; init; }
    internal double SecondaryFraction { get; init; }
    internal bool NeedsAudio => Spawn.Audio.Enabled || Secondary.Audio.Enabled || Vortex?.Audio.Enabled == true ||
        TurbulentVelocity?.Audio.Enabled == true || Array.Exists(Turbulence, static noise => noise.Audio.Enabled);
    internal Vector3 VelocityMin { get; init; }
    internal Vector3 VelocityMax { get; init; }
    internal float VelocityExponent { get; init; } = 1;
    internal Vector3 WindForward { get; init; } = Vector3.UnitY;
    internal Vector3 WindAxis { get; init; } = Vector3.UnitZ;
    internal ParticleTurbulence? TurbulentVelocity { get; init; }
    internal Vector2 AngularVelocity { get; init; }
    internal ParticleMotion[] Motion { get; init; } = [];
    internal WallpaperParticlePath? Path { get; init; }
    internal ParticlePathMotion? PathMotion { get; init; }
    internal ParticlePathForce[] PathForces { get; init; } = [];
    internal Vector3 Gravity { get; init; }
    internal float GravitySpeedLimit { get; init; }
    internal bool GravityWorldSpace { get; init; }
    internal bool GravityOnlyWhenMoving { get; init; }
    internal float Drag { get; init; }
    internal float AngularForce { get; init; }
    internal float AngularDrag { get; init; }
    internal ParticleTurbulence[] Turbulence { get; init; } = [];
    internal ParticleOscillation? OscillatePosition { get; init; }
    internal ParticleOscillation? OscillateAlpha { get; init; }
    internal ParticleOscillation? OscillateSize { get; init; }
    internal ParticleAttraction[] Attractions { get; init; } = [];
    internal bool UsesCursor { get; init; }
    internal ParticleCurve? SizeChange { get; init; }
    internal ParticleCurve? SecondSizeChange { get; init; }
    internal ParticleCurve? AlphaChange { get; init; }
    internal ParticleBlend? FadeBlend { get; init; }
    internal ParticleColorCurve? ColorChange { get; init; }
}
