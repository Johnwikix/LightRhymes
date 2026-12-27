using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// Camera paths are immutable project assets. The interpreter can select a
// path and a timestamp, but never supplies geometry, buffers or file names.
internal sealed record WallpaperCameraRig(WallpaperCameraRig.View Rest, WallpaperCameraRig.Layer[] Layers)
{
    internal readonly record struct View(WallpaperCameraTrack.Key Pose, float Fov, float Near, float Far, float OverrideFov)
    {
        internal bool Valid => Pose.Valid && Fov is >= .1f and <= 179.9f && OverrideFov is >= .1f and <= 179.9f &&
            Near >= 1e-5f && Far > Near && Far <= 1e8f;
    }

    internal sealed record Layer(int Index, View View, bool Visible, WallpaperCameraTrack.Shot[] Paths,
        bool Random, bool Repeat, bool DisableAfterCompletion, bool BackgroundPlay)
    {
        internal WallpaperScriptPose? Pose { get; set; }
        internal Lens Fov { get; set; }
        internal Lens Zoom { get; set; }

        internal View Sample(View input, WallpaperScriptPlayer? player, double seconds, out Matrix4x4? parent)
        {
            parent = null;
            var key = input.Pose;
            if (Pose is { Dynamic: true } pose)
            {
                var world = pose.Evaluate(player, seconds).World;
                key = key with
                {
                    Eye = world.Translation,
                    Center = world.Translation + Vector3.TransformNormal(-Vector3.UnitZ, world),
                    Up = Vector3.TransformNormal(Vector3.UnitY, world)
                };
            }
            if (Paths.Length != 0 && Pose?.Parent is { } ancestor)
                parent = ancestor.ChildBasis(player, seconds, Pose.Attachment).World;
            key = key with { Zoom = Math.Clamp(Zoom.Sample(key.Zoom, player, seconds), .01f, 100) };
            var result = input with { Pose = key, Fov = Math.Clamp(Fov.Sample(input.Fov, player, seconds), .1f, 179.9f) };
            return result.Valid ? result : View;
        }
    }

    internal readonly record struct Lens(WallpaperAnimation? Curve, WallpaperScript? Script)
    {
        internal float Sample(float fallback, WallpaperScriptPlayer? player, double seconds) =>
            Curve != null && !(Script != null && player?.HasResult(Script) == true)
                ? (float)Curve.Sample(seconds) : fallback;
    }

    internal const int ChannelCount = 6;
    internal Vector3 StaticOffset { get; init; }
    internal WallpaperScript[] Channels { get; set; } = [];

    internal View Resolve(WallpaperScriptPlayer? player, double seconds, WallpaperCameraTrack? legacy)
    {
        if (player != null && Channels.Length == ChannelCount && TryRead(player, seconds, legacy, out var view)) return view;
        // Before the first response and after a failed worker, preserve the
        // saved camera and independently advance any declared static path.
        for (int i = Layers.Length - 1; i >= 0; i--)
        {
            var layer = Layers[i];
            if (!layer.Visible) continue;
            var result = layer.Sample(layer.View, null, seconds, out var parent);
            double duration = 0;
            foreach (ref readonly var path in layer.Paths.AsSpan())
            {
                if (path.Hidden) continue;
                if (path.Paused || path.Mode != "single")
                {
                    duration = double.PositiveInfinity;
                    break;
                }
                duration += path.Length;
            }
            if (!(duration > 0)) return result;
            if (!layer.Repeat && layer.DisableAfterCompletion && seconds >= duration) continue;
            double time = layer.Repeat ? seconds % duration : Math.Min(seconds, duration);
            var basis = result;
            foreach (ref readonly var path in layer.Paths.AsSpan())
            {
                if (path.Hidden) continue;
                if (path.Paused) return path.Apply(basis, 0, parent);
                if (path.Mode == "loop") return path.Apply(basis, time % path.Length, parent);
                if (path.Mode == "mirror")
                {
                    double offset = time % (2 * path.Length);
                    return path.Apply(basis, path.Length - Math.Abs(offset - path.Length), parent);
                }
                result = path.Apply(basis, Math.Min(path.Length, time), parent);
                if (time < path.Length) break;
                time -= path.Length;
            }
            return result;
        }
        return legacy is { Shots.Length: > 0 } ? Rest with { Pose = legacy.SampleKey(seconds) } : Rest;
    }

    private bool TryRead(WallpaperScriptPlayer player, double seconds, WallpaperCameraTrack? legacy, out View view)
    {
        view = default;
        Span<Vector3> values = stackalloc Vector3[ChannelCount];
        for (int i = 0; i < ChannelCount; i++)
        {
            var channel = Channels[i];
            if (!player.HasResult(channel)) return false;
            var v = player[channel];
            values[i] = new((float)v.X, (float)v.Y, (float)v.Z);
        }
        var lens = values[3];
        var settings = values[4];
        if (settings.Z is < 0 or > 3 || settings.Z != (int)settings.Z) return false;
        var path = values[5];
        var pose = new WallpaperCameraTrack.Key(0, values[0], values[1], values[2], settings.X);
        if (path.X == -1)
        {
            // The orthographic static view is centered at world zero.
            // Layer origins, including camera layers, use the authored canvas.
            pose = pose with { Eye = pose.Eye + StaticOffset, Center = pose.Center + StaticOffset };
            if (legacy is { Shots.Length: > 0 })
            {
                var key = legacy.SampleKey(seconds);
                if (((int)settings.Z & 1) == 0) pose = key;
                pose = pose with { Zoom = ((int)settings.Z & 2) != 0 ? settings.X : key.Zoom };
            }
        }
        else
        {
            if (path.X < 0 || path.X >= Layers.Length || path.X != (int)path.X) return false;
            var layer = Layers[(int)path.X];
            var paths = layer.Paths;
            view = layer.Sample(new(pose, lens.X, lens.Y, lens.Z, settings.Y), player, seconds, out var parent);
            if (path.Y != -1)
            {
                if (path.Y < 0 || path.Y >= paths.Length || path.Y != (int)path.Y) return false;
                ref readonly var shot = ref paths[(int)path.Y];
                if (path.Z < 0 || path.Z > shot.Length + .01) return false;
                view = shot.Apply(view, path.Z, parent);
            }
            return view.Valid;
        }
        view = new(pose, lens.X, lens.Y, lens.Z, settings.Y);
        return view.Valid;
    }
}

internal sealed partial record WallpaperScene
{
    internal WallpaperCameraRig? CameraRig { get; init; }

    private sealed partial class Loader
    {
        private WallpaperCameraRig? _cameraRig;
        private readonly HashSet<JsonElement> _cameraAncestors = [];
        private bool _cameraRequested;
        private JsonElement _cameraGeneral;

        private void ReadCameraLayers(WallpaperObjectIr[] nodes, JsonElement general, double width, double height)
        {
            if (!_cameraRequested && !Array.Exists(nodes, static n => !Empty(Field(n.Instance, "camera"))) &&
                Empty(Field(Field(general, "fov"), "script")) && Empty(Field(Field(general, "zoom"), "script")) &&
                Empty(Field(Field(general, "nearz"), "script")) && Empty(Field(Field(general, "farz"), "script")) &&
                Empty(Field(Field(general, "perspectiveoverridefov"), "script"))) return;

            _cameraGeneral = general;
            var eye = new Vector3((float)(width * .5), (float)(height * .5), 0);
            var rest = new WallpaperCameraRig.View(_cameraTrack?.Rest ??
                new(0, eye, eye - Vector3.UnitZ, Vector3.UnitY, (float)_zoom),
                _cameraTrack?.Fov ?? 50, _cameraTrack?.Near ?? .1f, _cameraTrack?.Far ?? 10000,
                (float)Math.Clamp(Number(Field(general, "perspectiveoverridefov"), 95), .1, 179.9));
            List<WallpaperCameraRig.Layer> cameras = [];
            foreach (var node in nodes)
            {
                var item = node.Instance;
                if (Empty(Field(item, "camera"))) continue;
                if (cameras.Count >= 32)
                {
                    Report(node, WallpaperSceneLimitations.Camera | WallpaperSceneLimitations.Budget,
                        "Camera layer limit exceeded.", skipped: true);
                    continue;
                }
                try
                {
                    var pose = ReadPose(item, out _, dynamicVisibility: true);
                    if (_sceneHasScripts)
                    {
                        var current = item;
                        while (_cameraAncestors.Add(current) &&
                            Field(current, "parent") is { ValueKind: JsonValueKind.Number } id &&
                            id.TryGetInt32(out int keyId) && _objects.GetValueOrDefault(keyId) is { } ancestorNode)
                            current = ancestorNode.Instance;
                    }
                    var world = pose.World;
                    var origin = world.Translation;
                    var key = new WallpaperCameraTrack.Key(0, origin,
                        origin + Vector3.TransformNormal(-Vector3.UnitZ, world),
                        Vector3.TransformNormal(Vector3.UnitY, world), (float)Number(Field(item, "zoom"), 1));
                    var view = rest with { Pose = key, Fov = (float)Number(Field(item, "fov"), rest.Fov) };
                    if (!view.Valid) throw new InvalidDataException();
                    List<WallpaperCameraTrack.Shot> paths = [];
                    double duration = 0;
                    var file = Field(item, "path");
                    if (!Empty(file))
                    {
                        var parent = Matrix4x4.Identity;
                        var local = key;
                        if (node.ParentId is int parentId && _parents.TryGetValue(parentId, out var ancestor))
                        {
                            parent = ancestor.Pose.World;
                            if (!Matrix4x4.Invert(parent, out var inverse)) throw new InvalidDataException();
                            local = key with
                            {
                                Eye = Vector3.Transform(key.Eye, inverse),
                                Center = Vector3.Transform(key.Center, inverse),
                                Up = Vector3.TransformNormal(key.Up, inverse)
                            };
                        }
                        ReadCameraPaths(file, paths, ref duration, parent, local);
                    }
                    cameras.Add(new(node.Index, view, pose.Visible && !Off("visible"), [.. paths],
                        Text(item, "queuemode") == "random", !Off("repeatsequence"),
                        Enabled(item, "disableaftercompletion"), !Off("backgroundplay")));
                    bool Off(string key) => Value(Field(item, key)).ValueKind == JsonValueKind.False;
                }
                catch (Exception error) when (IsDeclarationError(error))
                {
                    Report(node, WallpaperSceneLimitations.Camera, "Invalid camera pose or path.", skipped: true);
                }
            }
            _cameraRig = new(rest, [.. cameras]) { StaticOffset = _cameraTrack == null ? eye : default };
        }

        private void BindCameras(List<WallpaperScript> programs)
        {
            if (_cameraRig is not { } rig || !_sceneHasScripts) return;
            var previous = _scriptOwner;
            _scriptOwner = default;
            var outputs = new WallpaperScript[WallpaperCameraRig.ChannelCount];
            try
            {
                if (_bindings < outputs.Length)
                {
                    _limitations |= WallpaperSceneLimitations.Camera | WallpaperSceneLimitations.Budget;
                    return;
                }
                for (int i = 0; i < outputs.Length; i++)
                {
                    var slot = Bind(default, WallpaperField.General, name: "camera", supplied: new(0, Size: 3))!;
                    slot.CameraChannel = i;
                    outputs[i] = slot;
                    programs.Add(slot);
                }
                rig.Channels = outputs;
                foreach (var key in (ReadOnlySpan<string>)["fov", "zoom", "nearz", "farz", "perspectiveoverridefov"])
                {
                    var property = Field(_cameraGeneral, key);
                    if (Field(property, "script").ValueKind == JsonValueKind.String &&
                        Bind(property, WallpaperField.General, name: key, supplied: new(Number(property))) is { } script)
                        programs.Add(script);
                }
            }
            finally { _scriptOwner = previous; }
        }

        private void ProjectCameras(Utf8JsonWriter json)
        {
            if (_cameraRig is not { Channels.Length: > 0 } rig) return;
            json.WriteStartObject("camera");
            var rest = rig.Rest;
            Vector("eye", rest.Pose.Eye - rig.StaticOffset);
            Vector("center", rest.Pose.Center - rig.StaticOffset);
            Vector("up", rest.Pose.Up);
            json.WriteNumber("zoom", rest.Pose.Zoom);
            json.WriteNumber("fov", rest.Fov);
            json.WriteNumber("nearz", rest.Near);
            json.WriteNumber("farz", rest.Far);
            json.WriteNumber("perspectiveoverridefov", rest.OverrideFov);
            json.WriteStartArray("layers");
            foreach (var camera in rig.Layers)
            {
                json.WriteStartObject();
                json.WriteNumber("index", camera.Index);
                json.WriteNumber("fov", camera.View.Fov);
                json.WriteNumber("zoom", camera.View.Pose.Zoom);
                json.WriteBoolean("random", camera.Random);
                json.WriteBoolean("repeat", camera.Repeat);
                json.WriteBoolean("disable", camera.DisableAfterCompletion);
                json.WriteBoolean("background", camera.BackgroundPlay);
                json.WriteStartArray("paths");
                foreach (ref readonly var path in camera.Paths.AsSpan())
                {
                    json.WriteStartObject();
                    json.WriteString("name", path.Name);
                    json.WriteString("id", path.Id);
                    json.WriteString("mode", path.Mode);
                    json.WriteNumber("fps", path.Fps);
                    json.WriteNumber("duration", path.Length);
                    json.WriteBoolean("visible", !path.Hidden);
                    json.WriteBoolean("paused", path.Paused);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();

            void Vector(string key, Vector3 v)
            {
                json.WriteStartArray(key);
                json.WriteNumberValue(v.X);
                json.WriteNumberValue(v.Y);
                json.WriteNumberValue(v.Z);
                json.WriteEndArray();
            }
        }
    }
}
