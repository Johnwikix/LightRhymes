using System;
using System.Numerics;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Service.RayscapeScenes;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed partial class FoliaMachi
{
    private readonly string? _communityAssetHash;
    internal RayscapeManifest? CommunityManifest { get; }

    private static MachiCamera CreateCommunityCamera(RayscapeCamera camera, float aspect, double time,
        float motionWeight, int focalLengthMm)
    {
        Vector3 eye = new(camera.Eye);
        Vector3 target = new(camera.Target);
        if (motionWeight > 0 && camera.Sweep != 0)
        {
            float weight = motionWeight * motionWeight * (3 - 2 * motionWeight);
            float yaw = weight * camera.Sweep * (MathF.PI / 180) * Wave(time, camera.Period, 0);
            eye = target + Vector3.Transform(eye - target, Matrix4x4.CreateRotationY(yaw));
        }
        // Keep the author's framing at the default setting. The user's focal
        // length remains a relative zoom and never moves the camera through walls.
        float lens = camera.Lens * (focalLengthMm / (float)AppSettings.MachiDefaultFocalLengthMm);
        return BuildCamera(eye, target, aspect, MathF.Atan(TanHalfVerticalFov(lens, aspect)),
            Math.Clamp(Vector3.Distance(eye, target), Near, Far));
    }

    internal void WriteCommunityTransforms(Span<Matrix4x4> output, double time,
        ReadOnlySpan<float> bands, ReadOnlySpan<Vector4> script)
    {
        var motions = CommunityManifest!.Actors;
        // SplitGlazing inserts a stationary range before the authored actors.
        // Script indices and frequency bindings always use the manifest order.
        int offset = Actors.Length - motions.Length;
        if (offset != 0) output[0] = Matrix4x4.Identity;
        for (int i = 0; i < motions.Length; i++)
        {
            ref readonly Actor actor = ref Actors[i + offset];
            var motion = motions[i];
            float angle = (float)(time * motion.Speed % Math.Tau);
            float drive = motion.Band < 0 ? MathF.Sin(angle)
                : motion.Band < bands.Length && float.IsFinite(bands[motion.Band])
                    ? Math.Clamp(bands[motion.Band], 0, 1) : 0;
            var adjustment = i < script.Length ? script[i] : default;
            var transform = RotateAt(actor.Pivot, actor.Axis, angle + adjustment.W);
            transform.Translation += actor.Axis * (motion.Amplitude * drive)
                + new Vector3(adjustment.X, adjustment.Y, adjustment.Z);
            output[i + offset] = transform;
        }
    }

    private static WeatherLayout CommunityWeather(RayscapeWeather weather)
    {
        var roofs = new WeatherRoof[weather.Roofs.Length];
        for (int i = 0; i < roofs.Length; i++)
        {
            float[] r = weather.Roofs[i];
            roofs[i] = new(r[0], r[1], r[2], r[3], r[4]);
        }
        return new(weather.Half, weather.GroundY, weather.WindYaw, weather.WindSlant, roofs, []);
    }

    private SteamEmitter[] CommunitySteam(RayscapeWeather weather)
    {
        var emitters = new SteamEmitter[weather.Steam.Length];
        Vector2 wind = new Vector2(MathF.Sin(weather.WindYaw), MathF.Cos(weather.WindYaw)) * weather.WindSlant;
        for (int i = 0; i < emitters.Length; i++)
        {
            float[] s = weather.Steam[i];
            Vector3 origin = new(s);
            float height = s[3], radius = s[4];
            Vector2 drift = wind * height;
            Vector3 rise = new(drift.X, height, drift.Y);
            emitters[i] = new(origin, height, radius, radius * 2, 2, .45f, drift, radius * .6f, 1,
                SampleSteam(origin), SampleSteam(origin + rise / 3), SampleSteam(origin + rise * (2f / 3)),
                SampleSteam(origin + rise));
        }
        return emitters;
    }

    // Built-ins ship baked probes. Approximate the incident light from the
    // package's stationary lamps once on the preparation worker.
    private SteamProbe SampleSteam(Vector3 position)
    {
        Vector3 radiance = default, moment = default;
        float total = 0;
        foreach (ref readonly Light light in Lights.AsSpan())
        {
            Vector3 offset = position - light.Position;
            float distance = offset.Length();
            if (distance >= light.Range) continue;
            Vector3 direction = offset / MathF.Max(.001f, distance);
            float cone = light.CosOuter < 0 ? 1 :
                Smooth(light.CosOuter, light.CosInner, Vector3.Dot(direction, light.Direction));
            float fade = 1 - distance / light.Range;
            float intensity = cone * fade * fade * light.Intensity / (4 * MathF.PI * (.04f + distance * distance));
            Vector3 sample = light.Color * intensity;
            radiance += sample;
            float weight = sample.Length();
            moment += direction * weight;
            total += weight;
        }
        return new(Vector3.Min(radiance, Vector3.One), moment / MathF.Max(total, .001f));
    }
}
