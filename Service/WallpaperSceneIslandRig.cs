using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace WinExSpectrumTest.Service;

// One optional appearance group. Each triangle either follows a zero-based
// selection or belongs to an independent island (-1). No per-frame index lists.
internal sealed record WallpaperRigIslands(int Count, int Initial, short[]? TriangleChoices);

internal sealed partial record WallpaperRig
{
    internal WallpaperRigIslands? Islands { get; init; }

    private static WallpaperRig ReadIslandRig(Reader reader)
    {
        reader.Match("MDLV0026\0"u8);
        if (reader.Int() != 0x0180000f || reader.Int() != 1 || reader.Int() != 1)
            throw new InvalidDataException();
        reader.Text(2048);
        if (reader.Int() != 0) throw new InvalidDataException();
        reader.Skip(24); // draw bounds
        if (reader.Int() != 0x0180000f) throw new InvalidDataException();
        var vertices = reader.Array(80);
        var indices = reader.Array(6);
        int vertexCount = vertices.Length / 80;
        if (vertexCount is < 3 or > 16384 || indices.Length / 2 > 98304 ||
            reader.Byte() != 1 || reader.Int() != 0) throw new InvalidDataException();
        var original = MemoryMarshal.Cast<byte, Vector3>(reader.Array(12));
        if (original.Length != vertexCount || reader.Byte() != 1) throw new InvalidDataException();
        var ranges = MemoryMarshal.Cast<byte, int>(reader.Array(16));
        if (ranges.Length / 4 > 32768 || reader.Int() != 0) throw new InvalidDataException();
        int flags = reader.Int();
        if (flags is not (0 or 8) || reader.Int() != 0) throw new InvalidDataException();
        int initial = 0, count = 0;
        var choices = flags == 8 ? ReadAppearanceGroup(ref reader, vertexCount, out initial, out count) : null;

        var skeleton = reader.Section("MDLS0004\0"u8);
        var bones = ReadBones(ref skeleton, 128);
        if (skeleton.ArrayIsNonzero(12) || skeleton.Byte() != 1) throw new InvalidDataException();
        Span<bool> seen = stackalloc bool[bones.Length];
        seen.Clear();
        for (int i = 0; i < bones.Length; i++)
        {
            int index = skeleton.Int();
            if ((uint)index >= (uint)bones.Length || seen[index]) throw new InvalidDataException();
            seen[index] = true;
        }
        if (skeleton.Byte() != 1 || skeleton.Remaining != bones.Length * 4) throw new InvalidDataException();
        // Use the compiled index order. Dynamic priority changes are not decoded.
        var triangles = MapIslands(ranges, choices, bones.Length, indices.Length / 2);
        var mesh = ReadMesh(vertices, indices, default, bones.Length, 80);
        var points = reader.StartsWith("MDAT0001\0"u8)
            ? ReadAttachments(reader.Section("MDAT0001\0"u8), bones) : [];

        // Both mesh and UV substitutions have already been expanded in the
        // primary stream. The extra positions still point into the unshifted
        // atlas and are only used to verify UVs once the image size is known.
        var edit = reader.Section("MDLE0002\0"u8);
        if (edit.Int() != bones.Length * 64 || edit.Remaining != bones.Length * 64)
            throw new InvalidDataException();
        foreach (ref readonly var bone in bones.AsSpan())
            if (edit.Planar() != bone.Local) throw new InvalidDataException();
        var atlas = new Vector2[vertexCount];
        for (int i = 0; i < atlas.Length; i++)
        {
            var p = original[i];
            if (!(p.Z == 0 && Math.Abs(p.X) <= 65536 && Math.Abs(p.Y) <= 65536))
                throw new InvalidDataException();
            atlas[i] = new(p.X, p.Y);
        }
        mesh.Original = atlas;
        var rig = new WallpaperRig(bones, points) { Mesh = mesh, Islands = new(count, initial, triangles) };
        if (reader.StartsWith("MDLA0007\0"u8))
        {
            // Only the optional clip payload can fall back. Section boundaries,
            // vertex influences and island mappings must still be valid.
            var animation = reader.Section("MDLA0007\0"u8);
            try { rig = rig with { Clips = ReadClips(animation, bones.Length, 26, count) }; }
            catch (InvalidDataException) { rig = rig with { UnsupportedClips = true }; }
        }
        if (reader.Remaining != 1 || reader.Byte() != 0) throw new InvalidDataException();
        return rig;
    }

    private static short[] ReadAppearanceGroup(ref Reader reader, int vertices, out int initial, out int count)
    {
        if (reader.Int() != 1) throw new InvalidDataException();
        reader.Skip(8); // group id
        reader.Text(256);
        int kind = reader.Int();
        initial = reader.Int();
        count = reader.Int();
        if (kind is not (0 or 1) || count is < 1 or > 256 || (uint)initial >= (uint)count)
            throw new InvalidDataException();
        for (int i = 0; i < count; i++)
        {
            reader.Skip(8); // appearance id
            reader.Text(256);
            if (!(Math.Abs(reader.Float()) <= 1 && Math.Abs(reader.Float()) <= 1) ||
                reader.Float() != 1 || reader.Float() != 1 || reader.Float() != 0)
                throw new InvalidDataException();
        }
        int islands = reader.Int();
        if (islands is < 1 or > 32768) throw new InvalidDataException();
        var choices = new short[islands];
        for (int i = 0; i < islands; i++)
        {
            int choice = reader.Int();
            if (choice < -1 || choice >= count) throw new InvalidDataException();
            choices[i] = (short)choice;
        }
        int sources = reader.Int();
        if ((uint)sources > (uint)vertices || kind == 1 && sources != 0) throw new InvalidDataException();
        for (int i = 0; i < sources; i++)
            if ((uint)reader.Int() >= (uint)vertices) throw new InvalidDataException();
        return choices;
    }

    private static short[]? MapIslands(ReadOnlySpan<int> ranges, short[]? choices, int bones, int indices)
    {
        // Unlike the earlier per-bone table, one bone may own many islands.
        var triangles = choices == null ? null : new short[indices / 3];
        int covered = 0;
        for (int i = 0; i < ranges.Length; i += 4)
        {
            int bone = ranges[i], island = ranges[i + 1], first = ranges[i + 2], length = ranges[i + 3];
            if ((uint)bone >= (uint)bones || (uint)island >= (uint)(choices?.Length ?? 32768) ||
                first != covered || length < 0 || length % 3 != 0 || length > indices - covered)
                throw new InvalidDataException();
            if (choices != null) triangles.AsSpan(first / 3, length / 3).Fill(choices[island]);
            covered += length;
        }
        if (covered != indices) throw new InvalidDataException();
        return triangles;
    }

    private static ushort[]? ReadAppearanceTrack(ref Reader reader, int frames, int choices)
    {
        if (reader.ArrayIsNonzero(6)) throw new InvalidDataException();
        reader.Skip(24); // clip bounds
        if (reader.ArrayIsNonzero(5)) throw new InvalidDataException();
        int tracks = reader.Int();
        ushort[]? keys = null;
        if (tracks != 0)
        {
            if (tracks != 1 || choices == 0 || reader.Int() != frames + 1 || reader.Int() != 1 ||
                reader.Int() != 8 + 2 * (frames + 1) || reader.Int() != 1 || reader.Int() != 0)
                throw new InvalidDataException();
            keys = new ushort[frames + 1];
            for (int i = 0; i < keys.Length; i++)
            {
                int choice = reader.Short();
                if (choice >= choices) throw new InvalidDataException();
                keys[i] = (ushort)choice;
            }
        }
        if (reader.ArrayIsNonzero(12)) throw new InvalidDataException();
        return keys;
    }
}
