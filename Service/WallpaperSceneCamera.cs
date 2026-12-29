using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// Camera shake translates both eye and target in world axes. A 2D
// project's amplitude is a percentage of the authored canvas height,
// even on layers that use the perspective override.
internal readonly record struct WallpaperCameraShake(float Speed, float Amplitude, float Roughness)
{
    internal bool Enabled => Amplitude != 0;

    internal Vector3 Offset(double seconds, int canvasHeight, bool perspective)
    {
        if (!Enabled) return default;
        float phase = Speed * Speed * (float)seconds;
        float exponent = Roughness * Roughness * Roughness;
        if (!float.IsFinite(phase * 1.333f) || !float.IsFinite(exponent)) return default;
        var (sin, cos) = MathF.SinCos(phase);
        var direction = new Vector3(cos, MathF.Sin(phase * 1.333f), perspective ? sin : 0);
        if (exponent > .001f && exponent != 1)
        {
            float length = direction.Length();
            if (length == 0) return default;
            direction = direction / length * MathF.Pow(length, exponent);
        }
        float amount = Amplitude * .1f;
        if (!perspective) amount *= canvasHeight * .1f;
        var offset = direction * amount;
        return offset.LengthSquared() <= 1e16f ? offset : default;
    }
}

// Render-thread state borrowed only while preparing input for this frame.
// Nothing from this object crosses the isolated worker boundary.
internal sealed class WallpaperCameraFrame
{
    internal WallpaperSceneCamera Scene, Override;
    internal Vector2 ClipScale;

    internal Vector2 OnCanvas(Vector2 point)
    {
        if (Scene.IsPerspective) return point;
        var view = Scene.View;
        var x = new Vector3(view.M11, view.M21, view.M31);
        var y = new Vector3(view.M12, view.M22, view.M32);
        var origin = Scene.CameraPosition + point.X * x + point.Y * y;
        if (Math.Abs(Scene.Forward.Z) < 1e-6f) return new(origin.X, origin.Y);
        var world = origin - Scene.Forward * (origin.Z / Scene.Forward.Z);
        return new(world.X, world.Y);
    }
}

// World space is Y-up, with the observer looking down -Z. All transforms use
// row vectors, and the D3D clip interval is 0 <= z <= w.
internal readonly struct WallpaperSceneCamera
{
    internal const float CanvasHalfDepth = 2000;
    internal const float CanvasPerspectiveNear = 5;
    internal readonly bool IsPerspective;
    internal readonly Vector3 CameraPosition, Forward;
    internal readonly Matrix4x4 View, Projection, ViewProjection;
    internal readonly float Near, Far;
    // Only a 2D canvas with a perspective override has this virtual offset.
    internal readonly float CanvasDistance;

    internal WallpaperSceneCamera(Vector3 eye, Vector3 forward, Vector3 up, Matrix4x4 projection,
        float near, float far, bool perspective, float canvasDistance = 0)
    {
        CanvasDistance = canvasDistance;
        IsPerspective = perspective;
        CameraPosition = eye;
        Forward = Vector3.Normalize(forward);
        View = Matrix4x4.CreateLookTo(eye, Forward, up);
        Projection = projection;
        ViewProjection = View * projection;
        Near = near;
        Far = far;
    }

    internal static WallpaperSceneCamera Canvas(int width, int height, double spanX, double spanY, double focal,
        WallpaperCameraTrack.Key? pose = null, Vector3 offset = default)
    {
        bool perspective = focal > 0;
        float near = perspective ? CanvasPerspectiveNear : -CanvasHalfDepth;
        float far = perspective ? (float)Math.Max(15000, focal + 1000) : CanvasHalfDepth;
        var eye = new Vector3(width * .5f, height * .5f, perspective ? (float)focal : 0);
        var forward = -Vector3.UnitZ;
        var up = Vector3.UnitY;
        if (pose is { } key)
        {
            forward = Vector3.Normalize(key.Center - key.Eye);
            up = key.Up;
            // Only the perspective override moves the virtual eye away
            // from the local canvas, along the camera layer's own axis.
            eye = key.Eye - forward * eye.Z;
        }
        var projection = perspective
            ? Matrix4x4.CreatePerspective((float)(spanX * near / focal), (float)(spanY * near / focal), near, far)
            : Matrix4x4.CreateOrthographic((float)spanX, (float)spanY, near, far);
        return new(eye + offset, forward, up, projection, near, far, perspective, perspective ? (float)focal : 0);
    }

    internal static WallpaperSceneCamera Perspective(in WallpaperCameraTrack.Key key, float fov, float aspect,
        float near, float far, Vector3 offset = default) =>
        new(key.Eye + offset, key.Center - key.Eye, key.Up,
            Matrix4x4.CreatePerspectiveFieldOfView(fov * (MathF.PI / 180), aspect, near, far), near, far, true);
}

internal sealed record WallpaperCameraTrack(float Fov, float Near, float Far, float Zoom,
    WallpaperCameraTrack.Key Rest, WallpaperCameraTrack.Shot[] Shots, double Duration)
{
    internal readonly record struct Key(double Time, Vector3 Eye, Vector3 Center, Vector3 Up, float Zoom)
    {
        internal bool Valid => Eye.LengthSquared() <= 1e16f && Center.LengthSquared() <= 1e16f &&
            Up.LengthSquared() <= 1e16f && (Center - Eye).LengthSquared() > 1e-12f &&
            Vector3.Cross(Vector3.Normalize(Center - Eye), Up).LengthSquared() > 1e-12f && Zoom is >= .01f and <= 100;
    }

    internal readonly record struct Shot(double Start, Key[] Keys)
    {
        internal double Length { get; init; }
        internal float Fps { get; init; }
        internal string Name { get; init; } = "";
        internal string Id { get; init; } = "";
        internal bool Hidden { get; init; }
        internal string Mode { get; init; } = "single";
        internal bool Paused { get; init; }
        internal WallpaperCameraChannels? Channels { get; init; }

        internal WallpaperCameraRig.View Apply(WallpaperCameraRig.View view, double seconds, Matrix4x4? parent = null)
        {
            if (Channels != null) return Channels.Apply(view, seconds * Fps, parent);
            var key = Sample(seconds);
            if (parent is { } basis)
                key = key with
                {
                    Eye = Vector3.Transform(key.Eye, basis),
                    Center = Vector3.Transform(key.Center, basis),
                    Up = Vector3.TransformNormal(key.Up, basis)
                };
            return key.Valid ? view with { Pose = key } : view;
        }

        internal Key Sample(double time)
        {
            if (time <= Keys[0].Time) return Keys[0];
            if (time >= Keys[^1].Time) return Keys[^1];
            int lo = 0, hi = Keys.Length - 1;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) / 2;
                if (Keys[mid].Time <= time) lo = mid;
                else hi = mid;
            }
            ref readonly var a = ref Keys[lo];
            ref readonly var b = ref Keys[hi];
            float t = (float)((time - a.Time) / (b.Time - a.Time));
            // Hermite endpoints use half the segment delta as both tangents.
            float u = t * (.5f + t * (1.5f - t));
            var key = new Key(time, Vector3.Lerp(a.Eye, b.Eye, u), Vector3.Lerp(a.Center, b.Center, u),
                Vector3.Lerp(a.Up, b.Up, u), float.Lerp(a.Zoom, b.Zoom, u));
            return key.Valid ? key : a;
        }
    }

    internal WallpaperSceneCamera Sample(double seconds, float aspect, Vector3 offset = default) =>
        WallpaperSceneCamera.Perspective(SampleKey(seconds), Fov, aspect, Near, Far, offset);

    internal Key SampleKey(double seconds)
    {
        var key = Rest;
        if (Shots.Length != 0)
        {
            double time = seconds % Duration;
            int index = 0;
            while (index + 1 < Shots.Length && time >= Shots[index + 1].Start) index++;
            key = Shots[index].Sample(time - Shots[index].Start);
        }
        return key;
    }
}

internal sealed partial record WallpaperScene
{
    internal WallpaperCameraTrack? CameraTrack { get; init; }
    internal WallpaperCameraShake CameraShake { get; init; }
    internal double PerspectiveScale { get; init; }

    private sealed partial class Loader
    {
        private WallpaperCameraTrack? _cameraTrack;
        private WallpaperCameraShake _cameraShake;

        private void ResolveAutoProjection(WallpaperObjectIr[] nodes, ref double width, ref double height)
        {
            // Use the first image's local dimensions after property binding,
            // before scale, animation, texture cropping or mip selection.
            foreach (var node in nodes)
            {
                if (node.Model is not { Source: WallpaperLayerSource.Image } model) continue;
                var item = node.Instance;
                if (model.Graph == null || Value(Field(item, "visible")).ValueKind == JsonValueKind.False)
                {
                    _limitations |= WallpaperSceneLimitations.Camera;
                    continue;
                }
                var size = Vector(item, "size");
                if (size.X is >= 1 and <= 32768 && size.Y is >= 1 and <= 32768)
                    (width, height) = (size.X, size.Y);
                else break;
                // A moving source, parent or noncentral anchor would need
                // per-frame canvas updates. Keep those limitations explicit.
                if (node.ParentId != null || Text(item, "alignment") is not ("" or "center") ||
                    model.TextureBinding != null || HasCameraDriver(item, "size") ||
                    HasCameraDriver(item, "origin") || HasCameraDriver(item, "visible"))
                {
                    _limitations |= WallpaperSceneLimitations.Camera;
                    return;
                }
                // Validate the bound declaration, then share one numeric origin
                // with poses and both script engines. Script write targets were
                // collected before lowering and depend on this element's identity.
                _ = Vector(item, "origin");
                _namedLayers.CenterOnCanvas(item, width, height);
                return;
            }
            _limitations |= WallpaperSceneLimitations.Camera;
        }

        private (double X, double Y, double Z) LayerOrigin(JsonElement item) =>
            _namedLayers.AutoOrigin(item) is { } origin ? (origin.X, origin.Y, origin.Z) : LayerVector(item, WallpaperField.Origin);

        private static bool HasCameraDriver(JsonElement owner, string key)
        {
            var value = Field(owner, key);
            return !Empty(Field(value, "script")) || !Empty(Field(value, "animation"));
        }

        private void ReadCameraShake(JsonElement general)
        {
            if (HasCameraDriver(general, "camerashake") || HasCameraDriver(general, "camerashakespeed") ||
                HasCameraDriver(general, "camerashakeamplitude") || HasCameraDriver(general, "camerashakeroughness"))
                _limitations |= WallpaperSceneLimitations.Camera;
            if (!Enabled(general, "camerashake")) return;
            float speed = (float)Number(Field(general, "camerashakespeed"), 3);
            float amplitude = (float)Number(Field(general, "camerashakeamplitude"), .5);
            float roughness = (float)Number(Field(general, "camerashakeroughness"), 1);
            if (float.IsFinite(speed * speed) && float.IsFinite(amplitude) && float.IsFinite(roughness))
                _cameraShake = new(speed, amplitude, roughness);
            else _limitations |= WallpaperSceneLimitations.Camera;
        }
        private int _remainingCameraKeys = 4096;
        private int _remainingCameraFiles = 16;
        private int _remainingShots = 128;

        private WallpaperCameraTrack ReadCamera(JsonElement camera, JsonElement general)
        {
            var rest = CameraKey(camera, 0);
            float fov = (float)Math.Clamp(Number(Field(general, "fov"), 50), .1, 179.9);
            float near = (float)Number(Field(general, "nearz"), .1);
            float far = (float)Number(Field(general, "farz"), 10000);
            float zoom = (float)Number(Field(general, "zoom"), 1);
            if (!(near >= 1e-5f && far > near && far <= 1e8f && zoom is >= .01f and <= 100))
                throw new InvalidDataException("Invalid scene camera frustum.");

            var paths = Field(camera, "paths");
            List<WallpaperCameraTrack.Shot> shots = [];
            double duration = 0;
            if (paths.ValueKind == JsonValueKind.Array)
            {
                foreach (var path in paths.EnumerateArray())
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (_remainingCameraFiles == 0 || _remainingShots == 0 || _remainingCameraKeys == 0)
                    {
                        _limitations |= WallpaperSceneLimitations.Camera | WallpaperSceneLimitations.Budget;
                        break;
                    }
                    ReadCameraPaths(path, shots, ref duration);
                }
            }
            return new(fov, near, far, zoom, rest, [.. shots], duration);
        }

        private void ReadCameraPaths(JsonElement path, List<WallpaperCameraTrack.Shot> shots, ref double duration,
            Matrix4x4? parent = null, WallpaperCameraTrack.Key rest = default)
        {
            try
            {
                if (_remainingCameraFiles == 0 || path.ValueKind != JsonValueKind.String) throw new InvalidDataException();
                _remainingCameraFiles--;
                using var file = assets.ReadJson(path.GetString()!) ?? throw new InvalidDataException();
                var list = Field(file.RootElement, "paths");
                if (list.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
                foreach (var shot in list.EnumerateArray())
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (_remainingShots == 0 || _remainingCameraKeys == 0)
                    {
                        _limitations |= WallpaperSceneLimitations.Camera | WallpaperSceneLimitations.Budget;
                        break;
                    }
                    var transforms = Field(shot, "transforms");
                    if (transforms.ValueKind == JsonValueKind.Undefined &&
                        Field(shot, "options") is { ValueKind: JsonValueKind.Object } options)
                    {
                        if (!parent.HasValue) throw new InvalidDataException();
                        var clip = ReadCameraChannels(shot, options, duration, shots.Count, parent.Value, rest);
                        shots.Add(clip);
                        duration += clip.Length;
                        continue;
                    }
                    double length = Number(Field(shot, "duration"));
                    if (transforms.ValueKind != JsonValueKind.Array ||
                        transforms.GetArrayLength() is not (> 0 and <= 4096) ||
                        transforms.GetArrayLength() > _remainingCameraKeys || length is < .001 or > 86400)
                        throw new InvalidDataException();
                    var keys = new WallpaperCameraTrack.Key[transforms.GetArrayLength()];
                    _remainingCameraKeys -= keys.Length;
                    _remainingShots--;
                    int i = 0;
                    foreach (var transform in transforms.EnumerateArray())
                    {
                        double time = Number(Field(transform, "timestamp"), i * length / Math.Max(1, keys.Length - 1));
                        if (time < 0 || time > length || i > 0 && time <= keys[i - 1].Time)
                            throw new InvalidDataException();
                        keys[i++] = CameraKey(transform, time);
                    }
                    string id = Text(shot, "id"), name = Text(shot, "name");
                    if (id.Length > 256 || name.Length > 256) throw new InvalidDataException();
                    shots.Add(new(duration, keys)
                    {
                        Length = length,
                        Fps = (float)Math.Clamp(Number(Field(shot, "fps"), 30), 1, 1000),
                        Name = name,
                        Id = id.Length > 0 ? id : shots.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        Hidden = Value(Field(shot, "visible")).ValueKind == JsonValueKind.False,
                        Mode = Text(shot, "mode") switch { "loop" => "loop", "mirror" => "mirror", _ => "single" }
                    });
                    duration += length;
                }
            }
            catch (Exception error) when (IsDeclarationError(error))
            {
                _limitations |= WallpaperSceneLimitations.Camera;
            }
        }

        private static WallpaperCameraTrack.Key CameraKey(JsonElement item, double time)
        {
            Vector3 Read(string name)
            {
                var value = Vector(item, name);
                return new((float)value.X, (float)value.Y, (float)value.Z);
            }

            var result = new WallpaperCameraTrack.Key(time, Read("eye"), Read("center"), Read("up"),
                (float)Number(Field(item, "zoom"), 1));
            return result.Valid ? result : throw new InvalidDataException("Invalid camera transform.");
        }
    }
}
