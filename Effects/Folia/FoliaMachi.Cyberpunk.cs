using System;
using System.Numerics;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed partial class FoliaMachi
{
    internal const string CyberpunkSceneId = "cyberpunk";
    internal const byte TidegateLightMaterial = 23;

    private static readonly Vector3 TidegateNightSky = Color(0x0b1029);
    private static readonly Vector3 TidegateNightHorizon = Color(0x27234a);
    private static readonly Vector3 TidegateGlow = new(.084f, .163f, .384f);
    private static readonly Vector3 TidegateRail = Vector3.Normalize(new(1, 0, .22f));

    // The shop fronts turn towards the junction. Approximate the two awnings
    // with staggered rectangles, keeping rain over the traffic lane.
    private static readonly WeatherLayout TidegateWeather = new(
        14, 0, .28f, .12f,
        [
            new(-7.68f, 1.85f, -5.18f, 3.90f, 2.98f),
            new(-6.61f, -.98f, -4.16f, 1.85f, 2.98f),
            new(5.49f, 1.11f, 8.36f, 2.57f, 2.98f),
            new(4.01f, -1.93f, 7.11f, 1.11f, 2.98f)
        ],
        [
            new(-5.95f, 3.62f, 2.77f, .14f, 1.42f, .09f),
            new(-5.73f, 3.23f, 2.77f, .14f, 1.86f, .61f),
            new(-5.40f, 2.64f, 2.77f, .14f, 2.61f, .31f),
            new(-4.83f, 1.62f, 2.77f, .14f, 1.93f, .92f),
            new(-4.51f, 1.05f, 2.77f, .14f, 2.15f, .44f),
            new(-4.04f, .21f, 2.77f, 0, 1.56f, .78f),
            new(6.93f, 2.37f, 2.77f, .14f, 2.21f, .28f),
            new(6.49f, 1.94f, 2.77f, .14f, 1.74f, .07f),
            new(5.97f, 1.42f, 2.77f, .14f, 1.48f, .75f),
            new(5.27f, .73f, 2.77f, .14f, 2.02f, .63f),
            new(4.67f, .14f, 2.77f, .14f, 2.75f, .23f),
            new(3.95f, -.58f, 2.77f, 0, 1.67f, .49f)
        ]);

    private static Matrix4x4 TidegateTrainPose(double ambientTime)
    {
        // The train's yaw is baked into the mesh. Identity masks the whole
        // instance while it traverses the hidden part of its 24 second loop.
        float along = (float)(TrafficSpeed * (ambientTime % 24) - 36);
        return MathF.Abs(along) > 36 ? Matrix4x4.Identity
            : Matrix4x4.CreateTranslation(new Vector3(0, 6.98f, -12) + TidegateRail * along);
    }

    private static MachiCamera CreateTidegateCamera(float aspect, double time, float motionWeight, int focalLengthMm, bool classic)
    {
        // Leave clearance for the top meter at maximum dolly and the two
        // outermost peak columns during lateral travel in portrait windows.
        const int normal = AppSettings.MachiDefaultFocalLengthMm;
        const int wide = AppSettings.MachiMinimumFocalLengthMm;
        const int tele = AppSettings.MachiMaximumFocalLengthMm;
        float normalHeight = classic ? 4.93f : 5.53f;
        float halfHeight = focalLengthMm <= normal
            ? float.Lerp(classic ? 5.60f : 5.98f, normalHeight, (float)(focalLengthMm - wide) / (normal - wide))
            : float.Lerp(normalHeight, classic ? 4.88f : 4.94f, (float)(focalLengthMm - normal) / (tele - normal));
        float tanHalfFov = TanHalfVerticalFov(focalLengthMm, aspect);
        float narrow = 1 - FoliaPainter.Ease((aspect - FullPortraitAspect) / (1.55f - FullPortraitAspect));
        (float wideWeight, float teleWeight) = LensWeights(focalLengthMm);
        float baseEyeX = (classic ? -.18f : -.78f) * (1 - .65f * narrow);
        float signFill = .92f - .08f * wideWeight + .14f * teleWeight;
        float invSignSlope = 1 / (aspect * tanHalfFov * signFill);
        float invCoreSlope = 1 / (aspect * tanHalfFov * .94f);
        // Foreground shop awning light bars sit at (-6.10, Z=+3.82) and (+7.00, Z=+2.49).
        float leftShop = 3.82f + MathF.Abs(-6.10f - baseEyeX) * invSignSlope;
        float rightShop = 2.49f + MathF.Abs(7.00f - baseEyeX) * invSignSlope;
        float coreWidth = MathF.Max(6.05f / (aspect * tanHalfFov), .12f + 4.20f * invCoreSlope);
        float widthFit = SmoothMax(SmoothMax(leftShop, rightShop, .5f), coreWidth, .4f);
        float distance = MathF.Min(132, SmoothMax(halfHeight / tanHalfFov, widthFit, 1f));
        // Just above the wet road, with enough headroom for the carriages
        // above the bridge on the long end of the lens.
        Vector3 eye = new(baseEyeX, classic ? 1.16f : 1.38f, distance);
        if (motionWeight > 0)
        {
            float weight = motionWeight * motionWeight * (3 - 2 * motionWeight);
            // Cross the street once per two train passes, travelling in
            // opposite directions to vary the parallax against the shops.
            float track = weight * Wave(time, 48, -.58);
            float push = weight * Wave(time, 48, Math.PI * .5 - .58);
            eye.X += .87f * track;
            eye.Y -= .11f * push;
            eye.Z = MathF.Min(132, distance * (1 - .041f * push));
        }
        float rise = MathF.Max(0, (float)(focalLengthMm - normal) / (tele - normal));
        Vector3 target = classic
            ? new(.09f * eye.X, 1.56f + .53f * rise + .28f * (eye.Y - 1.16f), 0)
            : new(.08f * eye.X, 2.53f + .24f * rise + .28f * (eye.Y - 1.38f), 0);
        // Focus on the resting plane, independent of the phrase animation.
        Vector3 lyricCentre = new(0, 2.42f, 0);
        float focus = Vector3.Dot(lyricCentre - eye, Vector3.Normalize(target - eye));
        return BuildCamera(eye, target, aspect, MathF.Atan(tanHalfFov), focus);
    }
}
