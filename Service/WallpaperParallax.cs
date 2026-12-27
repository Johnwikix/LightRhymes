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

    internal Vector2 NormalizedPosition => Vector2.Clamp(_position / size, Vector2.Zero, Vector2.One);

    internal void Advance(double elapsed, int width, int height, bool fit, double zoom = 1)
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
        var target = center + Vector2.Clamp(delta, -center, center) * (settings.Influence / (float)zoom);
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
        private double _zoom = 1;

        private WallpaperParallax? ReadParallax(JsonElement root, JsonElement general, JsonElement projection)
        {
            double zoom = Number(Field(general, "zoom"), 1);
            // Orthographic scenes without a path reset the editor's eye/center/up
            // when loading. The scene-wide zoom is a separate runtime setting.
            var paths = Field(Field(root, "camera"), "paths");
            if (!(zoom is >= .01 and <= 100) || Enabled(projection, "auto") ||
                paths.ValueKind == JsonValueKind.Array && paths.GetArrayLength() != 0)
            {
                _limitations |= WallpaperSceneLimitations.Camera;
                return null;
            }
            _zoom = zoom;
            if (!Enabled(general, "cameraparallax")) return null;
            float amount = (float)Number(Field(general, "cameraparallaxamount"), .5);
            if (amount == 0) return null;
            float delay = (float)Number(Field(general, "cameraparallaxdelay"), .1);
            float influence = (float)Number(Field(general, "cameraparallaxmouseinfluence"), .5);
            if (Math.Abs(amount) <= 4 && delay is >= 0 and <= 3 && Math.Abs(influence) <= 1)
                return new(amount, delay, influence);
            _limitations |= WallpaperSceneLimitations.Camera;
            return null;
        }

        private Vector2 ReadDepth(JsonElement item)
        {
            try
            {
                // Depth belongs to the topmost parent. Every descendant must also
                // measure its translation from that same origin to keep the group rigid.
                int remaining = 32;
                while (Field(item, "parent") is { ValueKind: JsonValueKind.Number } parent)
                {
                    if (--remaining <= 0 || !parent.TryGetInt32(out int id) ||
                        !_objects.TryGetValue(id, out var node) || node == null) throw new InvalidDataException();
                    item = node.Instance;
                }
                var depth = Vector(item, "parallaxDepth", 1);
                if (Math.Abs(depth.X) <= 16 && Math.Abs(depth.Y) <= 16)
                    return new((float)depth.X, (float)depth.Y);
            }
            catch (InvalidDataException) { }
            _limitations |= WallpaperSceneLimitations.Camera;
            return Vector2.Zero;
        }
    }
}
