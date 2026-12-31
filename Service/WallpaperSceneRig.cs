using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal readonly record struct WallpaperJoint(string Name, int Parent, Matrix3x2 Local, Matrix3x2 Model);

// Planar bind transforms use row vectors in image-local pixels, Y up.
// Valid attachments survive even when the optional mesh or clips cannot be read.
internal sealed partial record WallpaperRig(WallpaperJoint[] Bones, WallpaperJoint[] Attachments)
{
    internal WallpaperRigClip[] Clips { get; init; } = [];
    internal bool UnsupportedClips { get; init; }
    internal WallpaperRigMesh? Mesh { get; init; }
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static WallpaperRig Read(ReadOnlySpan<byte> data, DenseInput? dense = null)
    {
        var reader = new Reader(data);
        if (dense == null && reader.StartsWith("MDLV0026\0"u8))
            return ReadIslandRig(reader);
        int version = reader.StartsWith("MDLV0013\0"u8) ? 13 :
            reader.StartsWith("MDLV0014\0"u8) ? 14 :
            reader.StartsWith("MDLV0016\0"u8) ? 16 :
            reader.StartsWith("MDLV0019\0"u8) ? 19 :
            reader.StartsWith("MDLV0023\0"u8) ? 23 : throw new InvalidDataException();
        reader.Skip(9);
        // One skinned draw. Geometry is validated after the skeleton is known.
        if (reader.Int() != 0x01800009 || reader.Int() != 1 || reader.Int() != 1)
            throw new InvalidDataException();
        reader.Text(2048);
        int stride = version <= 16 ? 52 : 80;
        if (version <= 14)
        {
            if (reader.Int() != 0) throw new InvalidDataException();
        }
        else if (version == 16)
        {
            if (reader.Int() != 4 || reader.Int() != 0x01800009) throw new InvalidDataException();
        }
        else
        {
            reader.Skip(28);
            if (reader.Int() != 0x0180000f) throw new InvalidDataException();
        }
        var vertices = reader.Array(stride);
        var indices = reader.Array(6);
        ReadOnlySpan<byte> ranges = default, original = default;
        if (version == 23)
        {
            int streams = reader.Byte();
            if (streams == 1)
            {
                if (reader.Int() != 1) throw new InvalidDataException();
                original = reader.Array(12);
                if (original.Length / 12 != vertices.Length / stride) throw new InvalidDataException();
            }
            if (streams > 1 || reader.Byte() != 1) throw new InvalidDataException();
            ranges = reader.Array(16);
            if (reader.Int() != 0) throw new InvalidDataException();
        }

        var skeleton = reader.Section(version switch
        {
            13 => "MDLS0001\0"u8,
            23 => "MDLS0004\0"u8,
            _ => "MDLS0002\0"u8
        });
        var bones = ReadBones(ref skeleton, 512);
        int count = bones.Length;
        // This variant has only the fixed per-bone bounds and index tables.
        int tail = version switch
        {
            13 => 0,
            23 => 14 + 84 * count,
            _ => 13 + 80 * count + (skeleton.StartsWith("\0\0\u0001"u8) ? 64 * count : 0)
        };
        if (skeleton.Remaining != tail) throw new InvalidDataException();

        var points = version == 23 && reader.StartsWith("MDAT0001\0"u8)
            ? ReadAttachments(reader.Section("MDAT0001\0"u8), bones) : [];
        ReadOnlySpan<byte> animation = version switch
        {
            13 => "MDLA0001\0"u8,
            14 => "MDLA0002\0"u8,
            16 => "MDLA0003\0"u8,
            19 => "MDLA0005\0"u8,
            _ => "MDLA0006\0"u8
        };
        var rig = new WallpaperRig(bones, points);
        // A bind-only model may end immediately after MDLS. Its indexed
        // silhouette and named joints are still used without an MDLA bank.
        if (dense == null && version == 23 && count <= 64 && original.IsEmpty &&
            reader.Remaining == 1 && reader.StartsWith("\0"u8))
            return rig with { Mesh = ReadMesh(vertices, indices, ranges, count, stride) };
        if (points.Length == 0 && !reader.StartsWith(animation)) throw new InvalidDataException();
        if (dense != null)
        {
            if (version != 13 || count > 64) throw new InvalidDataException();
            var mesh = ReadMesh(vertices, indices, ranges, count, stride);
            dense.Skip(data.Length - reader.Remaining);
            return rig with { Clips = dense.ReadClips(count), Mesh = mesh };
        }
        if (reader.Remaining == 0) return rig;
        try
        {
            var clips = ReadClips(reader.Section(animation), bones.Length, version);
            var mesh = ReadMesh(vertices, indices, ranges, bones.Length, stride);
            if (!original.IsEmpty)
                ValidateEditedBind(reader.Section("MDLE0002\0"u8), original, bones, mesh);
            return rig with { Clips = clips, Mesh = mesh };
        }
        catch (InvalidDataException)
        {
            // A missing/unsupported animation or mesh does not invalidate the
            // already verified bind-space attachment transforms.
            return rig;
        }
    }

    private static WallpaperJoint[] ReadBones(ref Reader skeleton, int limit)
    {
        int count = skeleton.Int();
        if (count <= 0 || count > limit) throw new InvalidDataException();
        var bones = new WallpaperJoint[count];
        for (int i = 0; i < count; i++)
        {
            string name = skeleton.Text(256);
            int flags = skeleton.Int(), parent = skeleton.Int();
            // Parents must precede children for the single forward pose pass.
            if (flags is not (0 or 1) || parent < -1 || parent >= i || skeleton.Int() != 64)
                throw new InvalidDataException();
            var local = skeleton.Planar();
            var model = parent < 0 ? local : local * bones[parent].Model;
            bones[i] = Joint(name, parent, local, model);
            skeleton.Text(4096);
        }
        return bones;
    }

    private static WallpaperJoint[] ReadAttachments(Reader links, WallpaperJoint[] bones)
    {
        int length = links.Short();
        if (length is <= 0 or > 256) throw new InvalidDataException();
        var points = new WallpaperJoint[length];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < points.Length; i++)
        {
            int parent = links.Short();
            string name = links.Text(256);
            if (parent >= bones.Length || name.Length == 0 || !names.Add(name))
                throw new InvalidDataException();
            var local = links.Planar();
            points[i] = Joint(name, parent, local, local * bones[parent].Model);
        }
        if (links.Remaining != 0) throw new InvalidDataException();
        return points;
    }

    private static WallpaperJoint Joint(string name, int parent, Matrix3x2 local, Matrix3x2 model)
    {
        if (!(Math.Abs(model.M31) <= 1e6f && Math.Abs(model.M32) <= 1e6f &&
              Math.Abs(model.M11 - model.M22) < .001f && Math.Abs(model.M12 + model.M21) < .001f &&
              Math.Abs(model.GetDeterminant() - 1) < .001f))
            throw new InvalidDataException();
        return new(name, parent, local, model);
    }

    internal ref struct Reader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _input = data;
        private int _offset;
        internal readonly int Remaining => _input.Length - _offset;
        internal readonly bool StartsWith(ReadOnlySpan<byte> tag) => _input[_offset..].StartsWith(tag);

        private ReadOnlySpan<byte> Take(int length)
        {
            if ((uint)length > (uint)Remaining) throw new InvalidDataException();
            int start = _offset;
            _offset += length;
            return _input.Slice(start, length);
        }

        internal void Match(ReadOnlySpan<byte> tag)
        {
            if (!Take(tag.Length).SequenceEqual(tag)) throw new InvalidDataException();
        }

        internal Reader Section(ReadOnlySpan<byte> tag)
        {
            Match(tag);
            int end = Int();
            if (end < _offset) throw new InvalidDataException();
            return new(Take(end - _offset));
        }

        internal int Int() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal float Float() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));
        internal int Short() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        internal int Byte() => Take(1)[0];
        internal void Skip(int length) => Take(length);
        internal bool ArrayIsNonzero(int length) => Take(length).ContainsAnyExcept((byte)0);

        internal ReadOnlySpan<byte> Array(int stride)
        {
            int length = Int();
            if (length <= 0 || length % stride != 0) throw new InvalidDataException();
            return Take(length);
        }

        internal string Text(int limit)
        {
            int length = _input.Slice(_offset, Math.Min(limit + 1, Remaining)).IndexOf((byte)0);
            if (length < 0) throw new InvalidDataException();
            try { return Utf8.GetString(Take(length + 1)[..length]); }
            catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid model string.", e); }
        }

        internal Matrix3x2 Planar()
        {
            var m = MemoryMarshal.Read<Matrix4x4>(Take(64));
            if (m.M13 != 0 || m.M14 != 0 || m.M23 != 0 || m.M24 != 0 ||
                m.M31 != 0 || m.M32 != 0 || m.M33 != 1 || m.M34 != 0 || m.M43 != 0 || m.M44 != 1)
                throw new InvalidDataException();
            return new(m.M11, m.M12, m.M21, m.M22, m.M41, m.M42);
        }
    }
}

internal sealed partial class WallpaperScenePackage
{
    private int _rigBytes = 16 * MiB;
    private int _denseRigInput = 96 * MiB;

    internal WallpaperRig? ReadRig(string path)
    {
        _cancellation.ThrowIfCancellationRequested();
        string key = Normalize(path);
        if (_package != null)
        {
            if (!_entries.TryGetValue(key, out var entry)) return null;
            _package.Position = _dataStart + entry.Offset;
            return ReadModel(_package, entry.Size);
        }
        if (WallpaperLibrary.ResolveAsset(_folder, key) is not { } file) return null;
        using var stream = File.OpenRead(file);
        return ReadModel(stream, stream.Length);

        WallpaperRig ReadModel(FileStream input, long length)
        {
            const int limit = 4 * MiB;
            if (length <= limit) return WallpaperRig.Read(ReadBytes(input, length, limit, ref _rigBytes));
            // Retain the same per-model and aggregate rig reservations.
            // Charge the full input, including failures and aliased entries.
            if (length > 64 * MiB || length > _denseRigInput || _rigBytes < limit ||
                !_streamBudget.TryReserveRigInput((int)length))
            {
                BudgetExceeded = true;
                throw new InvalidDataException();
            }
            _denseRigInput -= (int)length;
            _rigBytes -= limit;
            var dense = new WallpaperRig.DenseInput(input, (int)length, _cancellation);
            return WallpaperRig.Read(dense.Header, dense);
        }
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly Dictionary<int, WallpaperRig> _rigs = [];
        private readonly Dictionary<int, WallpaperJoint> _attachmentPoints = [];

        private WallpaperRig? RigFor(JsonElement item) =>
            WallpaperScriptLayers.Id(item) is int id ? _rigs.GetValueOrDefault(id) : null;

        private void BindAttachments(WallpaperObjectIr[] objects)
        {
            var models = new Dictionary<string, WallpaperRig?>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in objects)
            {
                if (node.Id is int owner && node.Model != null &&
                    Text(node.Model.Model.Data, "puppet").Length > 0 &&
                    !TryLoad(owner))
                    Report(node, WallpaperSceneLimitations.Timeline,
                        "Unavailable or unsupported puppet. Using static image geometry.");
                if (node.Id is int id && _rigs.TryGetValue(id, out var loaded))
                {
                    if (loaded.UnsupportedClips)
                        Report(node, WallpaperSceneLimitations.Timeline,
                            "Unsupported puppet animation. Using the default appearance.");
                    if (Array.Exists(loaded.Clips, static clip => clip.Spatial))
                        Report(node, WallpaperSceneLimitations.Timeline,
                            "Spatial bones are projected onto the image plane after hierarchy composition.");
                }
            }
            foreach (var node in objects)
            {
                if (node.ParentId is not int parent || node.Id is not int id ||
                    !_objects.TryGetValue(id, out var child) || !ReferenceEquals(node, child) ||
                    Text(node.Instance, "attachment") is not { Length: > 0 } name) continue;
                if (_rigs.TryGetValue(parent, out var rig))
                    foreach (ref readonly var point in rig.Attachments.AsSpan())
                        if (point.Name == name)
                        {
                            _attachmentPoints[id] = point;
                            break;
                        }
                if (!_attachmentPoints.ContainsKey(id))
                    Report(node, WallpaperSceneLimitations.UnsupportedObject,
                        "Unavailable attachment transform. Using the parent origin.");
            }

            bool TryLoad(int parent)
            {
                if (!_objects.TryGetValue(parent, out var owner) || owner?.Model is not { } model ||
                    Text(owner.Instance, "alignment") is not ("" or "center") ||
                    model.Model.Origin != WallpaperAssetOrigin.Project) return false;
                string path = Text(model.Model.Data, "puppet");
                if (!path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)) return false;
                if (!models.TryGetValue(path, out var rig))
                {
                    if (models.Count >= 32)
                    {
                        _limitations |= WallpaperSceneLimitations.Budget;
                        return false;
                    }
                    try { rig = assets.ReadRig(path); }
                    catch (Exception e) when (IsDeclarationError(e)) { rig = null; }
                    models[path] = rig;
                }
                if (rig == null) return false;
                _rigs[parent] = rig;
                return true;
            }
        }
    }
}
