using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly Dictionary<int, WallpaperSkin> _skins = [];

        private void BindSkins(List<WallpaperLayer> layers)
        {
            int vertices = 32768, indices = 131072, channels = 2048;
            foreach (var layer in layers)
            {
                if (layer.Rig is not { } rig || layer.SourceId is not int id ||
                    !_objects.TryGetValue(id, out var node) || node == null) continue;
                var tracks = Field(node.Instance, "animationlayers");
                if (tracks.ValueKind != JsonValueKind.Array || tracks.GetArrayLength() == 0) continue;
                // The active sampler intentionally covers only planar local transforms.
                _limitations |= WallpaperSceneLimitations.Timeline;
                if (rig.Mesh is not { } mesh || tracks.GetArrayLength() > 16 ||
                    layer.Pixels.Atlas != null || layer.Pixels.Stream != null ||
                    layer.Source != WallpaperLayerSource.Image || layer.Anchor != Vector2.Zero)
                {
                    Report(node, WallpaperSceneLimitations.Timeline, "Unsupported puppet layout. Using the bind pose.");
                    continue;
                }
                if (mesh.Vertices.Length > vertices || mesh.Indices.Length > indices ||
                    rig.Bones.Length * tracks.GetArrayLength() > channels)
                {
                    Report(node, WallpaperSceneLimitations.Budget, "Skinning budget exhausted. Using the bind pose.");
                    continue;
                }
                try
                {
                    var size = Vector(node.Instance, "size");
                    if (size.X != layer.Pixels.Width || size.Y != layer.Pixels.Height) throw new InvalidDataException();
                    foreach (ref readonly var vertex in mesh.Vertices.AsSpan())
                        if (Math.Abs((vertex.UV.X - .5) * size.X - vertex.Position.X) > .25 ||
                            Math.Abs((.5 - vertex.UV.Y) * size.Y - vertex.Position.Y) > .25)
                            throw new InvalidDataException();
                    var plan = new WallpaperRigTrack[tracks.GetArrayLength()];
                    int k = 0;
                    foreach (var instance in tracks.EnumerateArray())
                    {
                        if (Field(instance, "animation") is not { ValueKind: JsonValueKind.Number } animation ||
                            !animation.TryGetInt32(out int key) ||
                            Array.Find(rig.Clips, clip => clip.Id == key) is not { } clip ||
                            Enabled(instance, "blendin") || Enabled(instance, "blendout"))
                            throw new InvalidDataException();
                        double rate = Number(Field(instance, "rate"), 1), blend = Number(Field(instance, "blend"), 1);
                        if (!(rate is >= 0 and <= 100 && blend is >= 0 and <= 1)) throw new InvalidDataException();
                        plan[k++] = new(clip, Enabled(instance, "additive"),
                            Value(Field(instance, "visible")).ValueKind != JsonValueKind.False,
                            rate, (float)blend, null, Enabled(instance, "startpaused"));
                    }
                    // Reserve render bindings only after the entire skin is
                    // admissible. Host-only controllers are linked afterwards.
                    if (_sceneHasScripts)
                    {
                        _scriptOwner = node.Instance;
                        List<WallpaperScript> bindings = [.. layer.Scripts];
                        for (int i = 0; i < plan.Length; i++)
                            plan[i] = plan[i] with { Control = BindClip(tracks[i], i, bindings, hostOnly: false) };
                        layer.Scripts = [.. bindings];
                    }
                    layer.Skin = new(rig, plan, layer.Pixels.Width, layer.Pixels.Height);
                    _skins.Add(id, layer.Skin);
                    vertices -= mesh.Vertices.Length;
                    indices -= mesh.Indices.Length;
                    channels -= rig.Bones.Length * plan.Length;
                }
                catch (Exception e) when (IsDeclarationError(e) || e is InvalidOperationException)
                {
                    Report(node, WallpaperSceneLimitations.Timeline, "Unsupported puppet tracks. Using the bind pose.");
                }
            }
        }
    }
}

internal readonly record struct WallpaperBoneKey(Vector3 Pose, Vector2 Scale);

internal sealed record WallpaperRigClip(int Id, float Fps, int Frames, string Mode, WallpaperBoneKey[] Keys)
{
    internal double Duration => Frames / (double)Fps;

    // Each track includes the end key, including looped clips. The Z component
    // is an angle in radians, not an independent cartesian coordinate.
    internal WallpaperBoneKey Sample(int bone, double seconds)
    {
        if (Mode == "loop")
        {
            seconds %= Duration;
            if (seconds < 0) seconds += Duration;
        }
        double time = Math.Clamp(seconds * Fps, 0, Frames);
        int frame = Math.Min((int)time, Frames - 1);
        int first = bone * (Frames + 1) + frame;
        var a = Keys[first];
        var b = Keys[first + 1];
        float t = (float)(time - frame);
        return new(Vector3.Lerp(a.Pose, b.Pose, t), Vector2.Lerp(a.Scale, b.Scale, t));
    }
}

internal readonly record struct WallpaperSkinVertex(Vector2 Position, Vector2 UV,
    int Bone0, int Bone1, int Bone2, int Bone3, Vector4 Weights);
internal sealed record WallpaperRigMesh(WallpaperSkinVertex[] Vertices, ushort[] Indices);

internal sealed partial record WallpaperRig
{
    private static WallpaperRigClip[] ReadClips(Reader reader, int bones)
    {
        int count = reader.Int();
        if (count is < 1 or > 32 || bones > 64) throw new InvalidDataException();
        var clips = new WallpaperRigClip[count];
        var ids = new HashSet<int>();
        int capacity = 65536;
        for (int i = 0; i < count; i++)
        {
            int id = reader.Int();
            if (id < 0 || reader.Int() != 0 || !ids.Add(id)) throw new InvalidDataException();
            reader.Text(256);
            string mode = reader.Text(32);
            float fps = BitConverter.Int32BitsToSingle(reader.Int());
            int frames = reader.Int();
            if (mode is not ("loop" or "single") || !(fps is >= .01f and <= 240) ||
                frames is < 1 or > 4096 || (frames + 1) * bones > capacity ||
                reader.Int() != 0 || reader.Int() != bones) throw new InvalidDataException();
            var keys = new WallpaperBoneKey[(frames + 1) * bones];
            capacity -= keys.Length;
            for (int bone = 0; bone < bones; bone++)
            {
                if (reader.Int() != 0) throw new InvalidDataException();
                var track = MemoryMarshal.Cast<byte, Vector3>(reader.Array(36));
                if (track.Length != (frames + 1) * 3) throw new InvalidDataException();
                for (int frame = 0; frame <= frames; frame++)
                {
                    var origin = track[frame * 3];
                    var angles = track[frame * 3 + 1];
                    var scale = track[frame * 3 + 2];
                    if (!(Math.Abs(origin.X) <= 65536 && Math.Abs(origin.Y) <= 65536 && origin.Z == 0 &&
                        angles.X == 0 && angles.Y == 0 && Math.Abs(angles.Z) <= 1000) ||
                        !(scale.X is >= .5f and <= 1.5f && scale.Y is >= .5f and <= 1.5f &&
                          Math.Abs(scale.Z - 1) < .0001f)) throw new InvalidDataException();
                    keys[bone * (frames + 1) + frame] = new(new(origin.X, origin.Y, angles.Z), new(scale.X, scale.Y));
                }
            }
            if (reader.ArrayIsNonzero(35)) throw new InvalidDataException();
            clips[i] = new(id, fps, frames, mode, keys);
        }
        if (reader.Remaining != 0) throw new InvalidDataException();
        return clips;
    }

    private static WallpaperRigMesh ReadMesh(ReadOnlySpan<byte> stream, ReadOnlySpan<byte> triangles,
        ReadOnlySpan<byte> sections, int bones)
    {
        int count = stream.Length / 80, indexCount = triangles.Length / 2;
        if (count is < 3 or > 8192 || indexCount > 49152 || sections.Length / 16 != bones)
            throw new InvalidDataException();
        int covered = 0;
        for (int i = 0; i < bones; i++)
        {
            var range = MemoryMarshal.Cast<byte, int>(sections.Slice(i * 16, 16));
            if (range[0] != i || range[1] != 0 || range[2] != covered || range[3] < 0 ||
                range[3] % 3 != 0 || range[3] > indexCount - covered) throw new InvalidDataException();
            covered += range[3];
        }
        if (covered != indexCount) throw new InvalidDataException();
        var indices = MemoryMarshal.Cast<byte, ushort>(triangles);
        foreach (ushort index in indices)
            if (index >= count) throw new InvalidDataException();
        var vertices = new WallpaperSkinVertex[count];
        for (int i = 0; i < count; i++)
        {
            var input = stream.Slice(i * 80, 80);
            var xyz = MemoryMarshal.Read<Vector3>(input);
            var ids = MemoryMarshal.Cast<byte, int>(input.Slice(40, 16));
            var weights = MemoryMarshal.Read<Vector4>(input[56..]);
            var uv = MemoryMarshal.Read<Vector2>(input[72..]);
            if (!(Math.Abs(xyz.X) <= 65536 && Math.Abs(xyz.Y) <= 65536 && xyz.Z == 0 &&
                uv.X is >= -.125f and <= 1.125f && uv.Y is >= -.125f and <= 1.125f))
                throw new InvalidDataException();
            for (int j = 0; j < 4; j++)
                if ((uint)ids[j] >= (uint)bones || !(weights[j] is >= 0 and <= 1)) throw new InvalidDataException();
            float sum = Vector4.Dot(weights, Vector4.One);
            if (!(Math.Abs(sum - 1) <= .001f)) throw new InvalidDataException();
            vertices[i] = new(new(xyz.X, xyz.Y), uv, ids[0], ids[1], ids[2], ids[3], weights / sum);
        }
        return new(vertices, indices.ToArray());
    }
}

internal readonly record struct WallpaperRigTrack(WallpaperRigClip Clip, bool Additive, bool Visible,
    double Rate, float Blend, WallpaperScript? Control, bool StartPaused = false);

internal sealed record WallpaperSkin(WallpaperRig Rig, WallpaperRigTrack[] Layers, int Width, int Height)
{
    // Both the renderer and the asynchronous host read the last committed controls.
    // Parent indices are validated to precede their children when the rig is loaded.
    internal Matrix3x2 SampleBone(int index, WallpaperScriptPlayer? player, double seconds, Span<Matrix3x2> model)
    {
        int parent = Rig.Bones[index].Parent;
        var local = Local(index, player, seconds);
        model[index] = parent < 0 ? local : local * model[parent];
        return local;
    }

    internal Matrix3x2 Local(int bone, WallpaperScriptPlayer? player, double seconds)
    {
        var bind = Rig.Bones[bone].Local;
        var origin = new Vector3(bind.M31, bind.M32, MathF.Atan2(bind.M12, bind.M11));
        var result = origin;
        var scale = Vector2.One;
        foreach (ref readonly var layer in Layers.AsSpan())
        {
            bool visible = layer.Visible;
            // Before the first worker snapshot, and if it becomes unavailable,
            // respect the authored transport just as a script-free scene does.
            double time = layer.StartPaused ? 0 : seconds * layer.Rate;
            float blend = layer.Blend;
            if (layer.Control is { Index: >= 0 } control && player?.HasResult(control) == true)
            {
                var state = player[control];
                if (state.Size == 4 && Math.Abs(state.X) <= 1e10 && state.Z is >= 0 and <= 1)
                {
                    time = state.X;
                    blend = (float)state.Z;
                    visible = state.W != 0;
                }
            }
            if (!visible || blend == 0) continue;
            var sample = layer.Clip.Sample(bone, time);
            result += (sample.Pose - (layer.Additive ? origin : result)) * blend;
            scale += (sample.Scale - (layer.Additive ? Vector2.One : scale)) * blend;
        }
        var local = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateRotation(result.Z);
        local.Translation = new(result.X, result.Y);
        return local;
    }

    internal Matrix3x2 Attachment(WallpaperJoint point, WallpaperScriptPlayer? player, double seconds)
    {
        var matrix = point.Local;
        for (int bone = point.Parent; bone >= 0; bone = Rig.Bones[bone].Parent)
            matrix *= Local(bone, player, seconds);
        return matrix;
    }
}
