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

    // Match the two service gallery eaves in Build/FoliaMachi/cyberpunk.py.
    // Water falls just outside the inner lip onto the perforated deck.
    private static readonly WeatherLayout TidegateWeather = new(
        14, 0, .28f, .12f,
        [
            new(-7.80f, 1.25f, -4.92f, 8.75f, 2.56f),
            new(4.92f, 1.25f, 7.80f, 8.75f, 3.22f)
        ],
        [
            new(-4.89f, 1.53f, 2.45f, .10f, 1.42f, .09f),
            new(-4.89f, 2.14f, 2.45f, .10f, 1.86f, .61f),
            new(-4.89f, 2.79f, 2.45f, .10f, 2.61f, .31f),
            new(-4.89f, 4.22f, 2.45f, .10f, 1.93f, .92f),
            new(-4.89f, 5.67f, 2.45f, .10f, 2.15f, .44f),
            new(-4.89f, 6.82f, 2.45f, .10f, 1.56f, .78f),
            new(-4.89f, 8.45f, 2.45f, .10f, 2.32f, .12f),
            new(4.89f, 1.71f, 3.11f, .10f, 2.21f, .28f),
            new(4.89f, 2.46f, 3.11f, .10f, 1.74f, .07f),
            new(4.89f, 3.19f, 3.11f, .10f, 1.48f, .75f),
            new(4.89f, 4.91f, 3.11f, .10f, 2.02f, .63f),
            new(4.89f, 5.37f, 3.11f, .10f, 2.75f, .23f),
            new(4.89f, 7.15f, 3.11f, .10f, 2.39f, .85f),
            new(4.89f, 8.30f, 3.11f, .10f, 1.67f, .49f)
        ],
        [
            new(new(-5.13f, 2.18f, -1.65f), 1.78f),
            new(new(5.13f, 2.52f, .15f), 1.70f),
            new(new(4.90f, 1.30f, 3.00f), 1.24f)
        ]);

    private static readonly SteamEmitter[] TidegateSteam =
    [
        new(new(-3.60f, .18f, 3.50f), 1.05f, .08f, .27f, 1.12f, .44f,
            new(-.45f, .07f), .11f, 1, new(-5.10f, 1.50f, 3.20f), new(.068f, .069f, .21f)),
        new(new(3.80f, .18f, 2.35f), .70f, .08f, .27f, .95f, .42f,
            new(.36f, .12f), .09f, 1, new(4.90f, 1.30f, 3.00f), new(.20f, .104f, .055f))
    ];

    private static Matrix4x4 TidegateTrainPose(double ambientTime)
    {
        // The train's yaw is baked into the mesh. Identity masks the whole
        // instance while it traverses the hidden part of its 24 second loop.
        float along = (float)(TrafficSpeed * (ambientTime % 24) - 36);
        return MathF.Abs(along) > 36 ? Matrix4x4.Identity
            : Matrix4x4.CreateTranslation(new Vector3(0, 6.30f, -12) + TidegateRail * along);
    }

    private static MachiCamera CreateTidegateCamera(float aspect, double time, float motionWeight, int focalLengthMm)
    {
        // Leave clearance for the top meter at maximum dolly and the two
        // outermost peak columns during lateral travel in portrait windows.
        const int normal = AppSettings.MachiDefaultFocalLengthMm;
        const int wide = AppSettings.MachiMinimumFocalLengthMm;
        const int tele = AppSettings.MachiMaximumFocalLengthMm;
        float halfHeight = focalLengthMm <= normal
            ? float.Lerp(5.60f, 4.40f, (float)(focalLengthMm - wide) / (normal - wide))
            : float.Lerp(4.40f, 4.56f, (float)(focalLengthMm - normal) / (tele - normal));
        float tanHalfFov = HalfFrameHeightMm / focalLengthMm;
        float distance = MathF.Min(132, MathF.Max(halfHeight, 6.05f / aspect) / tanHalfFov);
        Vector3 eye = new(0, .56f, distance);
        if (motionWeight > 0)
        {
            float weight = motionWeight * motionWeight * (3 - 2 * motionWeight);
            eye.X = weight * (1.65f * Wave(time, 36, 0) + .18f * Wave(time, 15, .7));
            // Dip towards the water near either bank. The target follows only
            // part of the excursion so the gantries pass across the skyline.
            float bank = eye.X / 1.83f;
            float heave = .09f * Wave(time, 24, .5) + .022f * Wave(time, 12, 0);
            eye.Y = float.Lerp(.56f + weight * heave, .36f, bank * bank);
            float dolly = .068f * Wave(time, 45, 1.25) + .012f * Wave(time, 20, 0);
            eye.Z = MathF.Min(132, distance * (1 + weight * dolly));
        }
        Vector3 target = new(.12f * eye.X, .56f + .35f * (eye.Y - .56f), 0);
        // Focus on the resting plane, independent of the phrase animation.
        Vector3 lyricCentre = new(0, 1.85f, 0);
        float focus = Vector3.Dot(lyricCentre - eye, Vector3.Normalize(target - eye));
        return BuildCamera(eye, target, aspect, MathF.Atan(tanHalfFov), focus);
    }
}
