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
                int count = tracks.ValueKind == JsonValueKind.Array ? tracks.GetArrayLength() : 0;
                if (rig.Islands != null && count > 16)
                {
                    Report(node, WallpaperSceneLimitations.Timeline, "Too many puppet tracks. Using the default appearance.");
                    count = 0;
                }
                bool dynamic = _createsClips && rig.Clips.Length != 0;
                // An island mesh must hide its unused atlas alternatives even
                // when the scene does not play any of the embedded clips.
                bool bindOnly = count == 0 && rig.Mesh != null && (rig.Clips.Length == 0 || rig.Islands != null);
                if (count == 0 && !dynamic && !bindOnly) continue;
                // Planar tracks preserve the full affine transform. BindAttachments
                // reports spatial clips separately, including inactive ones.
                if (rig.Mesh is not { } mesh || count > 16 ||
                    layer.Pixels.Atlas != null || layer.Pixels.Stream != null ||
                    layer.Source != WallpaperLayerSource.Image || layer.Anchor != Vector2.Zero)
                {
                    Report(node, WallpaperSceneLimitations.Timeline, "Unsupported puppet layout. Using the bind pose.");
                    continue;
                }
                if (mesh.Vertices.Length > vertices || mesh.Indices.Length > indices ||
                    rig.Bones.Length * Math.Max(1, count) > channels)
                {
                    Report(node, WallpaperSceneLimitations.Budget | WallpaperSceneLimitations.Timeline,
                        "Skinning budget exhausted. Using the bind pose.");
                    continue;
                }
                bool geometryValid = false;
                WallpaperSkin skin;
                try
                {
                    var size = Vector(node.Instance, "size");
                    if (size.X != layer.Pixels.Width || size.Y != layer.Pixels.Height) throw new InvalidDataException();
                    for (int i = 0; i < mesh.Vertices.Length; i++)
                    {
                        ref readonly var vertex = ref mesh.Vertices[i];
                        var source = mesh.Original?[i] ?? vertex.Position;
                        if (Math.Abs((vertex.UV.X - .5) * size.X - source.X) > .25 ||
                            Math.Abs((.5 - vertex.UV.Y) * size.Y - source.Y) > .25)
                            throw new InvalidDataException();
                    }
                    geometryValid = true;
                    var plan = new WallpaperRigTrack[count];
                    bool scripted = _queriesClips;
                    for (int k = 0; k < count; k++)
                    {
                        var instance = tracks[k];
                        scripted |= !Empty(Field(Field(instance, "visible"), "script")) ||
                            !Empty(Field(Field(instance, "rate"), "script")) ||
                            !Empty(Field(Field(instance, "blend"), "script"));
                        if (Field(instance, "animation") is not { ValueKind: JsonValueKind.Number } animation ||
                            !animation.TryGetInt32(out int key) ||
                            Array.Find(rig.Clips, clip => clip.Id == key) is not { } clip ||
                            Enabled(instance, "blendin") || Enabled(instance, "blendout"))
                            throw new InvalidDataException();
                        double rate = Number(Field(instance, "rate"), 1), blend = Number(Field(instance, "blend"), 1);
                        if (!(rate is >= 0 and <= 100 && blend is >= 0 and <= 1)) throw new InvalidDataException();
                        plan[k] = new(clip, Enabled(instance, "additive"),
                            Value(Field(instance, "visible")).ValueKind != JsonValueKind.False,
                            rate, (float)blend, null, Enabled(instance, "startpaused"));
                    }
                    // A static clip uses the scene clock. Unrelated local scripts
                    // must not start an interpreter just to advance that clock.
                    WallpaperScript[] slots = [];
                    if (_sceneHasScripts && scripted)
                    {
                        _scriptOwner = node.Instance;
                        List<WallpaperScript> bindings = [.. layer.Scripts];
                        for (int i = 0; i < plan.Length; i++)
                            plan[i] = plan[i] with { Control = BindClip(tracks[i], i, bindings, hostOnly: false) };
                        if (Array.Exists(plan, static track => track.Control == null))
                            Report(node, WallpaperSceneLimitations.Timeline,
                                "Missing animation control. Using authored playback for the affected track.");
                        if (dynamic)
                        {
                            // Reserve bounded transport slots, never additional
                            // vertex buffers or script-selected resource paths.
                            int capacity = Math.Min(4, channels / rig.Bones.Length - count);
                            int first = bindings.Count;
                            for (int j = 0; j < capacity; j++)
                            {
                                var slot = Bind(default, WallpaperField.AnimationLayer,
                                    name: "animation", supplied: new(0, Size: 4));
                                if (slot == null) break;
                                slot.AnimationBank = rig.Clips;
                                bindings.Add(slot);
                            }
                            slots = new WallpaperScript[bindings.Count - first];
                            bindings.CopyTo(first, slots, 0, slots.Length);
                            if (slots.Length < 4)
                                Report(node, WallpaperSceneLimitations.Timeline,
                                    "Insufficient capacity for all dynamic animation slots.");
                        }
                        layer.Scripts = [.. bindings];
                    }
                    if (count == 0 && slots.Length == 0 && !bindOnly) continue;
                    skin = new(rig, plan, layer.Pixels.Width, layer.Pixels.Height) { AnimationSlots = slots };
                }
                catch (Exception e) when (IsDeclarationError(e) || e is InvalidOperationException)
                {
                    Report(node, WallpaperSceneLimitations.Timeline, "Unsupported puppet tracks. Using the bind pose.");
                    if (!geometryValid || rig.Islands == null) continue;
                    skin = new(rig, [], layer.Pixels.Width, layer.Pixels.Height);
                }
                layer.Skin = skin;
                _skins.Add(id, skin);
                vertices -= mesh.Vertices.Length;
                indices -= mesh.Indices.Length;
                channels -= rig.Bones.Length * Math.Max(1, skin.Layers.Length + skin.AnimationSlots.Length);
            }
        }
    }
}

internal readonly record struct WallpaperBoneKey(Vector3 Pose, Vector2 Scale, Vector2 Tilt = default, float Depth = 0);

internal sealed record WallpaperRigClip(int Id, float Fps, int Frames, string Mode, WallpaperBoneKey[] Keys)
{
    internal double Duration => Frames / (double)Fps;
    internal string Name { get; init; } = "";
    internal bool Spatial { get; init; }
    internal float[]? BoneOpacity { get; init; }
    internal ushort[]? AppearanceKeys { get; init; }
    internal WallpaperRig.PackedKeys? Packed { get; init; }

    // Each track includes the end key, including looped clips. The Z component
    // is an angle in radians, not an independent cartesian coordinate.
    internal WallpaperBoneKey Sample(int bone, double seconds, bool transport = false) =>
        Sample(bone, seconds, transport, out _);

    private double Frame(double seconds, bool transport)
    {
        if (!transport && Mode is "loop" or "mirror")
        {
            double period = Mode == "mirror" ? Duration * 2 : Duration;
            seconds %= period;
            if (seconds < 0) seconds += period;
            if (seconds > Duration) seconds = period - seconds;
        }
        return Math.Clamp(seconds * Fps, 0, Frames);
    }

    internal int SampleAppearance(double seconds, bool transport) =>
        AppearanceKeys?[(int)Frame(seconds, transport)] ?? -1;

    internal WallpaperBoneKey Sample(int bone, double seconds, bool transport, out float opacity)
    {
        double time = Frame(seconds, transport);
        int frame = Math.Min((int)time, Frames - 1);
        int first = bone * (Frames + 1) + frame;
        var a = Packed?.At(first) ?? Keys[first];
        var b = Packed?.At(first + 1) ?? Keys[first + 1];
        float t = (float)(time - frame);
        opacity = BoneOpacity is { } alpha ? float.Lerp(alpha[first], alpha[first + 1], t) : 1;
        return new(Vector3.Lerp(a.Pose, b.Pose, t), Vector2.Lerp(a.Scale, b.Scale, t),
            Spatial ? Vector2.Lerp(a.Tilt, b.Tilt, t) : default, float.Lerp(a.Depth, b.Depth, t));
    }
}

internal readonly record struct WallpaperSkinVertex(Vector2 Position, Vector2 UV,
    int Bone0, int Bone1, int Bone2, int Bone3, Vector4 Weights);
internal sealed record WallpaperRigMesh(WallpaperSkinVertex[] Vertices, ushort[] Indices)
{
    internal Vector2[]? Original { get; set; }
}

internal sealed partial record WallpaperRig
{
    private static WallpaperRigClip[] ReadClips(Reader reader, int bones, int version, int appearances = 0)
    {
        int count = reader.Int();
        if (version == 26 && count == 0 && reader.Remaining == 0) return [];
        if (count is < 1 or > 32 || bones > (version == 26 ? 128 : 64)) throw new InvalidDataException();
        var clips = new WallpaperRigClip[count];
        var ids = new HashSet<int>();
        int capacity = 98304;
        for (int i = 0; i < count; i++)
        {
            int id = reader.Int();
            if (id < 0 || reader.Int() != 0 || !ids.Add(id)) throw new InvalidDataException();
            string name = reader.Text(256);
            string mode = reader.Text(32);
            // An unspecified MDLA0007 mode has no verified repeat behavior.
            // Hold its inclusive last key unless the transport seeks elsewhere.
            if (version == 26 && mode.Length == 0) mode = "single";
            float fps = BitConverter.Int32BitsToSingle(reader.Int());
            int frames = reader.Int();
            if (mode is not ("loop" or "single" or "mirror") || !(fps is >= .01f and <= 240) ||
                frames is < 1 or > 4096 || (frames + 1) * bones > capacity ||
                reader.Int() != 0 || reader.Int() != bones) throw new InvalidDataException();
            var keys = new WallpaperBoneKey[(frames + 1) * bones];
            bool spatial = false;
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
                    if (!(Math.Abs(origin.X) <= 65536 && Math.Abs(origin.Y) <= 65536 && Math.Abs(origin.Z) <= 65536 &&
                        Math.Abs(angles.X) <= 1000 && Math.Abs(angles.Y) <= 1000 && Math.Abs(angles.Z) <= 1000) ||
                        !(Math.Abs(scale.X) <= 1.5f && Math.Abs(scale.Y) <= 1.5f &&
                          Math.Abs(scale.Z - 1) < .0001f)) throw new InvalidDataException();
                    Vector2 tilt = new(angles.X, angles.Y);
                    spatial |= tilt != Vector2.Zero || origin.Z != 0;
                    keys[bone * (frames + 1) + frame] = new(new(origin.X, origin.Y, angles.Z),
                        new(scale.X, scale.Y), tilt, origin.Z);
                }
            }
            float[]? opacity = null;
            if (version == 16)
            {
                // MDLA0003 stores the skinned image's per-bone alpha in a
                // parallel bank, with the same inclusive endpoint as the pose.
                if (reader.Int() != 0 || reader.Byte() != 1) throw new InvalidDataException();
                opacity = new float[keys.Length];
                for (int bone = 0; bone < bones; bone++)
                {
                    if (reader.Int() != 0) throw new InvalidDataException();
                    var values = MemoryMarshal.Cast<byte, float>(reader.Array(4));
                    if (values.Length != frames + 1) throw new InvalidDataException();
                    foreach (float value in values)
                        if (!(value is >= 0 and <= 1)) throw new InvalidDataException();
                    values.CopyTo(opacity.AsSpan(bone * (frames + 1)));
                }
            }
            ushort[]? choices = null;
            if (version == 26) choices = ReadAppearanceTrack(ref reader, frames, appearances);
            else if (reader.ArrayIsNonzero(version switch { 23 => 35, 19 => 34, _ => 4 })) throw new InvalidDataException();
            clips[i] = new(id, fps, frames, mode, keys)
            {
                Name = name, Spatial = spatial, BoneOpacity = opacity, AppearanceKeys = choices
            };
        }
        if (reader.Remaining != 0) throw new InvalidDataException();
        return clips;
    }

    private static WallpaperRigMesh ReadMesh(ReadOnlySpan<byte> stream, ReadOnlySpan<byte> triangles,
        ReadOnlySpan<byte> sections, int bones, int stride)
    {
        int count = stream.Length / stride, indexCount = triangles.Length / 2;
        if (count is < 3 or > 16384 || indexCount > 98304 || !sections.IsEmpty && sections.Length / 16 != bones)
            throw new InvalidDataException();
        int covered = 0;
        ulong seen = 0;
        for (int i = 0; i < sections.Length / 16; i++)
        {
            var range = MemoryMarshal.Cast<byte, int>(sections.Slice(i * 16, 16));
            if ((uint)range[0] >= (uint)bones || (seen & (1UL << range[0])) != 0 ||
                range[1] != 0 || range[2] != covered || range[3] < 0 ||
                range[3] % 3 != 0 || range[3] > indexCount - covered) throw new InvalidDataException();
            seen |= 1UL << range[0];
            covered += range[3];
        }
        if (!sections.IsEmpty && covered != indexCount) throw new InvalidDataException();
        var indices = MemoryMarshal.Cast<byte, ushort>(triangles);
        foreach (ushort index in indices)
            if (index >= count) throw new InvalidDataException();
        var vertices = new WallpaperSkinVertex[count];
        for (int i = 0; i < count; i++)
        {
            var input = stream.Slice(i * stride, stride);
            var xyz = MemoryMarshal.Read<Vector3>(input);
            var ids = MemoryMarshal.Cast<byte, int>(input[^40..^24]);
            var weights = MemoryMarshal.Read<Vector4>(input[^24..]);
            var uv = MemoryMarshal.Read<Vector2>(input[^8..]);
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

    // Edited puppets store both the UV-aligned original and the runtime
    // bind position. Accept the pair only if skinning the former with the
    // two sets of bind matrices reproduces every primary-stream vertex.
    private static void ValidateEditedBind(Reader edit, ReadOnlySpan<byte> original,
        WallpaperJoint[] bones, WallpaperRigMesh mesh)
    {
        if (edit.Int() != bones.Length * 64 || edit.Remaining != bones.Length * 64)
            throw new InvalidDataException();
        Span<Matrix3x2> source = stackalloc Matrix3x2[bones.Length];
        Span<Matrix3x2> transforms = stackalloc Matrix3x2[bones.Length];
        for (int i = 0; i < bones.Length; ++i)
        {
            var local = edit.Planar();
            int parent = bones[i].Parent;
            source[i] = parent < 0 ? local : local * source[parent];
            if (!Matrix3x2.Invert(source[i], out var inverse)) throw new InvalidDataException();
            transforms[i] = inverse * bones[i].Model;
        }
        var points = MemoryMarshal.Cast<byte, Vector3>(original);
        var positions = new Vector2[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            var p = points[i];
            if (!(p.Z == 0 && Math.Abs(p.X) <= 65536 && Math.Abs(p.Y) <= 65536))
                throw new InvalidDataException();
            Vector2 position = new(p.X, p.Y);
            ref readonly var v = ref mesh.Vertices[i];
            var expected = Vector2.Transform(position, transforms[v.Bone0]) * v.Weights.X +
                Vector2.Transform(position, transforms[v.Bone1]) * v.Weights.Y +
                Vector2.Transform(position, transforms[v.Bone2]) * v.Weights.Z +
                Vector2.Transform(position, transforms[v.Bone3]) * v.Weights.W;
            if (!(Vector2.DistanceSquared(expected, v.Position) <= .001f)) throw new InvalidDataException();
            positions[i] = position;
        }
        mesh.Original = positions;
    }
}

internal readonly record struct WallpaperRigTrack(WallpaperRigClip Clip, bool Additive, bool Visible,
    double Rate, float Blend, WallpaperScript? Control, bool StartPaused = false)
{
    internal bool TryPlayback(WallpaperScriptPlayer? player, double seconds,
        out double time, out bool transport, out float blend, out bool additive)
    {
        // Until the first worker snapshot (and if the worker drops out),
        // use the authored transport for both bone and appearance channels.
        bool visible = Visible;
        additive = Additive;
        time = StartPaused ? 0 : seconds * Rate;
        blend = Blend;
        transport = false;
        if (Control is { Index: >= 0 } control && player?.HasResult(control) == true)
        {
            var state = player[control];
            if (state.Size == 4 && Math.Abs(state.X) <= 1e10 && state.Z is >= 0 and <= 1)
            {
                time = state.X;
                blend = (float)state.Z;
                visible = state.W != 0;
                additive = state.W == 2;
                transport = true;
            }
        }
        return visible && blend > 0;
    }
}

internal sealed record WallpaperSkin(WallpaperRig Rig, WallpaperRigTrack[] Layers, int Width, int Height)
{
    internal WallpaperScript[] AnimationSlots { get; init; } = [];

    internal int SampleAppearance(WallpaperScriptPlayer? player, double seconds)
    {
        if (Rig.Islands is not { Count: > 0 } islands) return -1;
        // A discrete selection cannot be interpolated. In a stack of active
        // channels, keep the last one with a nonzero contribution.
        int selected = islands.Initial;
        foreach (ref readonly var layer in Layers.AsSpan())
            if (layer.Clip.AppearanceKeys != null &&
                layer.TryPlayback(player, seconds, out var time, out var transport, out _, out _))
                selected = layer.Clip.SampleAppearance(time, transport);
        if (player != null)
            foreach (var control in AnimationSlots)
            {
                if (!player.HasResult(control)) continue;
                var state = player[control];
                if (state.W == 0 || state.Z == 0) continue;
                var clip = Rig.Clips[(int)state.Y];
                if (clip.AppearanceKeys != null) selected = clip.SampleAppearance(state.X, true);
            }
        return selected;
    }

    // Both the renderer and the asynchronous host read the last committed controls.
    // Parent indices are validated to precede their children when the rig is loaded.
    internal Matrix3x2 SampleBone(int index, WallpaperScriptPlayer? player, double seconds, Span<Matrix4x4> model) =>
        SampleBone(index, player, seconds, model, out _);

    internal Matrix3x2 SampleBone(int index, WallpaperScriptPlayer? player, double seconds, Span<Matrix4x4> model,
        out float opacity)
    {
        int parent = Rig.Bones[index].Parent;
        var local = Local(index, player, seconds, out opacity);
        model[index] = parent < 0 ? local : local * model[parent];
        return Project(local);
    }

    // Retain the entire basis through the ancestor chain. Only the final
    // deformation of an image-plane point (z = 0) is projected into XY.
    internal static Matrix3x2 Project(in Matrix4x4 m) => new(m.M11, m.M12, m.M21, m.M22, m.M41, m.M42);

    private Matrix4x4 Local(int bone, WallpaperScriptPlayer? player, double seconds, out float opacity)
    {
        opacity = 1;
        var bind = Rig.Bones[bone].Local;
        if (Layers.Length == 0 && AnimationSlots.Length == 0) return new Matrix4x4(bind);
        var origin = new Vector3(bind.M31, bind.M32, MathF.Atan2(bind.M12, bind.M11));
        var result = origin;
        var scale = Vector2.One;
        var tilt = Vector2.Zero;
        float depth = 0, alpha = 1;
        bool active = false;
        foreach (ref readonly var layer in Layers.AsSpan())
        {
            if (!layer.TryPlayback(player, seconds, out var time, out var transport, out var blend, out var additive))
                continue;
            Apply(layer.Clip.Sample(bone, time, transport, out var amount), amount, additive, blend);
        }
        if (player != null)
            foreach (var control in AnimationSlots)
            {
                if (!player.HasResult(control)) continue;
                var state = player[control];
                if (state.W == 0 || state.Z == 0) continue;
                var clip = Rig.Clips[(int)state.Y];
                Apply(clip.Sample(bone, state.X, true, out var amount), amount, state.W == 2, (float)state.Z);
            }
        // Reconstructing the angle would discard the original basis when
        // the last playing layer becomes hidden or fades to zero.
        if (!active) return new Matrix4x4(bind);
        opacity = Math.Clamp(alpha, 0, 1);
        if (tilt == Vector2.Zero && depth == 0)
        {
            var (sin, cos) = MathF.SinCos(result.Z);
            return new Matrix4x4(new Matrix3x2(
                scale.X * cos, scale.X * sin, -scale.Y * sin, scale.Y * cos, result.X, result.Y));
        }
        var local = Matrix4x4.CreateScale(scale.X, scale.Y, 1);
        if (tilt != Vector2.Zero)
            local *= Matrix4x4.CreateRotationX(tilt.X) * Matrix4x4.CreateRotationY(tilt.Y);
        local *= Matrix4x4.CreateRotationZ(result.Z);
        local.Translation = new(result.X, result.Y, depth);
        return local;

        void Apply(in WallpaperBoneKey sample, float amount, bool additive, float blend)
        {
            active = true;
            result += (sample.Pose - (additive ? origin : result)) * blend;
            scale += (sample.Scale - (additive ? Vector2.One : scale)) * blend;
            tilt += (sample.Tilt - (additive ? Vector2.Zero : tilt)) * blend;
            depth += (sample.Depth - (additive ? 0 : depth)) * blend;
            alpha += (amount - (additive ? 1 : alpha)) * blend;
        }
    }

    internal Matrix3x2 Attachment(WallpaperJoint point, WallpaperScriptPlayer? player, double seconds)
    {
        var matrix = new Matrix4x4(point.Local);
        for (int bone = point.Parent; bone >= 0; bone = Rig.Bones[bone].Parent)
            matrix *= Local(bone, player, seconds, out _);
        return Project(matrix);
    }
}
