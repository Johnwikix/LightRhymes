using System;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

/// <summary>Returns a normalized location within the current host, with Y increasing downwards.</summary>
internal delegate Vector2 WallpaperPointer(int width, int height);

internal sealed record WallpaperParallax(float Amount, float Delay, float Influence)
{
    internal WallpaperCamera CreateCamera(WallpaperPointer? pointer, int width, int height) =>
        new(this, pointer, new(width, height));
}

/// <summary>Per-renderer state. Both the camera and layer origins use top-left scene coordinates.</summary>
internal sealed class WallpaperCamera(WallpaperParallax settings, WallpaperPointer? pointer, Vector2 size)
{
    private Vector2 _position = size * .5f;
    private bool _started;

    internal void Advance(double elapsed, int width, int height, bool fit)
    {
        if (!_started)
        {
            _started = true;
            return;
        }
        if (pointer == null || settings.Influence == 0 || settings.Delay >= 3 || elapsed <= 0 || !double.IsFinite(elapsed)
            || width <= 0 || height <= 0) return;

        var output = new Vector2(width, height);
        var ratio = output / size;
        float scale = fit ? Math.Min(ratio.X, ratio.Y) : Math.Max(ratio.X, ratio.Y);
        var center = size * .5f;
        var uv = pointer(width, height);
        if (!float.IsFinite(uv.X) || !float.IsFinite(uv.Y)) uv = new(.5f);
        var delta = (uv - new Vector2(.5f)) * output / scale;
        var target = center + Vector2.Clamp(delta, -center, center) * settings.Influence;
        float blend = settings.Delay <= 0 ? 1 : Math.Min(1, (1 - settings.Delay / 3) * 10 * (float)elapsed);
        _position += (target - _position) * blend;
    }

    // The layer's own origin is the reference, including for off-center layers.
    internal Vector2 Offset(float x, float y, Vector2 depth) =>
        (new Vector2(x, y) - _position) * settings.Amount * depth;
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private WallpaperParallax? ReadParallax(JsonElement root, JsonElement general, JsonElement projection)
        {
            if (!Enabled(general, "cameraparallax")) return null;
            float amount = (float)Number(Field(general, "cameraparallaxamount"), .5);
            if (amount == 0) return null;
            float delay = (float)Number(Field(general, "cameraparallaxdelay"), .1);
            float influence = (float)Number(Field(general, "cameraparallaxmouseinfluence"), .5);
            if (Math.Abs(amount) <= 4 && delay is >= 0 and <= 3 && Math.Abs(influence) <= 1
                && Number(Field(general, "zoom"), 1) == 1 && !Enabled(projection, "auto")
                && IsAxisAlignedCamera(Field(root, "camera")))
                return new(amount, delay, influence);
            _limitations |= WallpaperSceneLimitations.Camera;
            return null;
        }

        private static bool IsAxisAlignedCamera(JsonElement camera)
        {
            if (camera.ValueKind == JsonValueKind.Undefined) return true;
            if (camera.ValueKind != JsonValueKind.Object) return false;
            try
            {
                var eye = Vector(camera, "eye");
                var center = Vector(camera, "center");
                return eye.X == 0 && eye.Y == 0 && center.X == 0 && center.Y == 0 &&
                    (Field(camera, "eye").ValueKind == JsonValueKind.Undefined || eye.Z > center.Z) &&
                    (Field(camera, "up").ValueKind == JsonValueKind.Undefined || Vector(camera, "up") == (0, 1, 0));
            }
            catch (InvalidDataException) { return false; }
        }

        private Vector2 ReadDepth(JsonElement item)
        {
            try
            {
                var depth = Vector(item, "parallaxDepth", 1);
                if (Field(item, "parent").ValueKind == JsonValueKind.Undefined
                    && Text(item, "alignment") is "" or "center"
                    && Math.Abs(depth.X) <= 16 && Math.Abs(depth.Y) <= 16)
                    return new((float)depth.X, (float)depth.Y);
            }
            catch (InvalidDataException) { }
            _limitations |= WallpaperSceneLimitations.Camera;
            return Vector2.Zero;
        }
    }
}
