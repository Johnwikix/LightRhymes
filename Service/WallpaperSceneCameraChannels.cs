using System;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// Camera-layer files use separate frame curves. The older scene-level
// "transforms" file has a different clock and interpolation rule.
internal sealed class WallpaperCameraChannels(WallpaperCameraChannels.Point[][] curves, Matrix4x4 parent,
    WallpaperCameraTrack.Key rest)
{
    internal readonly record struct Point(int Frame, float Value, Vector2 Back, Vector2 Front, bool Step);
    private readonly int _axes = CountAxes(curves);

    private static int CountAxes(Point[][] tracks)
    {
        int count = 0;
        for (int i = 0; i < 9; i++)
            if (tracks[i].Length != 0) count++;
        return count;
    }

    internal WallpaperCameraRig.View Apply(WallpaperCameraRig.View view, double frame, Matrix4x4? currentParent = null)
    {
        int start = (int)Math.Floor(frame);
        float fraction = (float)(frame - start);
        float zoom = Math.Clamp(Read(9, view.Pose.Zoom), .01f, 100);
        float fov = Math.Clamp(Read(10, view.Fov), .1f, 179.9f);
        if (_axes == 0) return view with { Pose = view.Pose with { Zoom = zoom }, Fov = fov };
        var basis = currentParent ?? parent;
        // A lens-only path must leave the animated pose untouched. Individual
        // axis curves also inherit the other axes from the current layer.
        var local = rest;
        if (_axes < 9 && Matrix4x4.Invert(basis, out var inverse))
            local = view.Pose with
            {
                Eye = Vector3.Transform(view.Pose.Eye, inverse),
                Center = Vector3.Transform(view.Pose.Center, inverse),
                Up = Vector3.TransformNormal(view.Pose.Up, inverse)
            };
        var eye = Vector3.Transform(Read3(0, local.Eye), basis);
        var center = Vector3.Transform(Read3(3, local.Center), basis);
        var up = Vector3.TransformNormal(Read3(6, local.Up), basis);
        var pose = new WallpaperCameraTrack.Key(0, eye, center, up, zoom);
        return pose.Valid ? view with { Pose = pose, Fov = fov } : view;

        Vector3 Read3(int i, Vector3 fallback) =>
            new(Read(i, fallback.X), Read(i + 1, fallback.Y), Read(i + 2, fallback.Z));

        float Read(int i, float fallback)
        {
            var keys = curves[i];
            if (keys.Length == 0) return fallback;
            float a = AtFrame(keys, start);
            return fraction == 0 ? a : float.Lerp(a, AtFrame(keys, start + 1), fraction);
        }
    }

    private static float AtFrame(Point[] keys, int frame)
    {
        if (frame <= keys[0].Frame) return keys[0].Value;
        if (frame >= keys[^1].Frame) return keys[^1].Value;
        int lo = 0, hi = keys.Length - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) / 2;
            if (keys[mid].Frame <= frame) lo = mid;
            else hi = mid;
        }
        ref readonly var a = ref keys[lo];
        ref readonly var b = ref keys[hi];
        if (a.Step || frame == a.Frame) return a.Value;
        float position = (float)(frame - a.Frame) / (b.Frame - a.Frame);
        // Handles span half of the key interval in X, and use unscaled
        // vertical deltas. Solve the time coordinate before sampling Y.
        float x1 = a.Front.X * .5f, x2 = 1 + b.Back.X * .5f;
        float left = 0, right = 1;
        for (int i = 0; i < 22; i++)
        {
            float t = (left + right) * .5f;
            if (Cubic(0, x1, x2, 1, t) < position) left = t;
            else right = t;
        }
        return Cubic(a.Value, a.Value + a.Front.Y, b.Value + b.Back.Y, b.Value, (left + right) * .5f);

        static float Cubic(float a, float b, float c, float d, float t)
        {
            float s = 1 - t;
            return a * s * s * s + 3 * s * t * (s * b + t * c) + d * t * t * t;
        }
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private WallpaperCameraTrack.Shot ReadCameraChannels(JsonElement path, JsonElement options, double start,
            int index, Matrix4x4 parent, WallpaperCameraTrack.Key rest)
        {
            float fps = (float)Number(Field(options, "fps"), 30);
            double frames = Number(Field(options, "length"));
            if (!(fps is >= .01f and <= 1000 && frames >= 1 && frames == Math.Truncate(frames) &&
                frames / fps is >= .001 and <= 86400)) throw new InvalidDataException();

            var channels = new WallpaperCameraChannels.Point[11][];
            int count = 0;
            foreach (string name in (ReadOnlySpan<string>)["eye", "center", "up"])
            {
                var vector = Field(path, name);
                channels[count++] = Curve(Field(vector, "c0"));
                channels[count++] = Curve(Field(vector, "c1"));
                channels[count++] = Curve(Field(vector, "c2"));
            }
            channels[9] = Curve(Field(path, "zoom"));
            channels[10] = Curve(Field(path, "fov"));
            if (Array.TrueForAll(channels, static keys => keys.Length == 0)) throw new InvalidDataException();
            string id = Text(path, "id"), nameLabel = Text(path, "name");
            if (nameLabel.Length == 0) nameLabel = Text(options, "name");
            if (id.Length > 256 || nameLabel.Length > 256) throw new InvalidDataException();
            if (Field(options, "events") is { ValueKind: JsonValueKind.Array } events && events.GetArrayLength() != 0)
                _limitations |= WallpaperSceneLimitations.Timeline;
            _remainingShots--;
            return new(start, [])
            {
                Length = frames / fps,
                Fps = fps,
                Name = nameLabel,
                Id = id.Length > 0 ? id : index.ToString(CultureInfo.InvariantCulture),
                Hidden = Value(Field(path, "visible")).ValueKind == JsonValueKind.False,
                Paused = Enabled(options, "startpaused"),
                Mode = Text(options, "mode") switch { "loop" => "loop", "mirror" => "mirror", _ => "single" },
                Channels = new(channels, parent, rest)
            };

            WallpaperCameraChannels.Point[] Curve(JsonElement list)
            {
                if (Empty(list)) return [];
                if (list.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
                int size = list.GetArrayLength();
                if (size == 0) return [];
                bool wrap = Enabled(options, "wraploop");
                if (size + (wrap ? 1 : 0) > _remainingCameraKeys)
                {
                    _limitations |= WallpaperSceneLimitations.Budget;
                    throw new InvalidDataException();
                }
                if (wrap && Number(Field(list[size - 1], "frame")) >= frames) wrap = false;
                if (wrap) size++;
                _remainingCameraKeys -= size;
                var result = new WallpaperCameraChannels.Point[size];
                int i = 0;
                foreach (var point in list.EnumerateArray())
                {
                    double frame = Number(Field(point, "frame"), -1);
                    float value = (float)Number(Field(point, "value"), double.NaN);
                    if (!(Math.Abs(value) <= 1e7f && frame >= 0 && frame <= frames &&
                        frame == Math.Truncate(frame) && (i == 0 || frame > result[i - 1].Frame)))
                        throw new InvalidDataException();
                    var front = Field(point, "front");
                    result[i++] = new((int)frame, value, Handle(Field(point, "back"), -1),
                        Handle(front, 1), Enabled(front, "step") || Enabled(point, "step"));
                }
                if (wrap) result[^1] = result[0] with { Frame = (int)frames };
                return result;
            }

            static Vector2 Handle(JsonElement handle, int sign)
            {
                if (!Enabled(handle, "enabled")) return Vector2.Zero;
                float x = (float)Number(Field(handle, "x"), sign);
                float y = (float)Number(Field(handle, "y"));
                if (!(x * sign is >= 0 and <= 1 && Math.Abs(y) <= 1e7f)) throw new InvalidDataException();
                return new(x, y);
            }
        }
    }
}
