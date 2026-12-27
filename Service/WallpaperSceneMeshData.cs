using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperScenePackage
{
    private int _modelBytes = 64 * MiB;

    internal byte[] ReadMesh(string path)
    {
        if (!path.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ||
            !path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid model path.");
        return Read(path, 32 * MiB, ref _modelBytes) ?? throw new FileNotFoundException();
    }
}

// Each part has a local index space and one material name per appearance.
// Store the paths separately from the shared geometry so changing appearance
// cannot mutate another instance. All offsets in the draw table are in indices.
internal sealed record WallpaperMeshData(int Version, WallpaperGeometry Geometry, WallpaperMeshData.Part[] Parts)
{
    internal readonly record struct Part(int Layout, int IndexOffset, int IndexCount, string[] Materials);
    private readonly record struct Stream(int VertexOffset, int VertexCount, int IndexOffset);

    internal static WallpaperMeshData Read(ReadOnlySpan<byte> data, int vertexLimit, int indexLimit,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var reader = new WallpaperRig.Reader(data);
        reader.Match("MDLV"u8);
        if (data.Length < 9 || data[8] != 0 || data[4..8].ContainsAnyExceptInRange((byte)'0', (byte)'9'))
            throw new InvalidDataException("Invalid model version.");
        int version = 0;
        foreach (byte digit in data[4..8]) version = version * 10 + digit - '0';
        if (version is not (4 or 14 or 23 or 26))
            throw new NotSupportedException("Unsupported model version.");
        reader.Skip(5);
        int layout = reader.Int(), appearanceCount = reader.Int(), count = reader.Int();
        if (appearanceCount is < 1 or > 32 || count is < 1 or > WallpaperMesh.MaxDraws ||
            count * appearanceCount > 4096)
            throw new InvalidDataException("Invalid model part table.");
        ValidateLayout(layout);
        var parts = new Part[count];
        var streams = new Stream[count];
        int vertices = 0, indices = 0;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var names = new string[appearanceCount];
            for (int j = 0; j < names.Length; j++)
            {
                string path = WallpaperScenePackage.Normalize(reader.Text(1024));
                if (!path.StartsWith("materials/", StringComparison.OrdinalIgnoreCase) ||
                    !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Invalid model material reference.");
                names[j] = path;
            }
            if (reader.Int() != 0) throw new NotSupportedException("Unsupported model part flags.");
            int format = layout;
            if (version >= 23)
            {
                // Object-space bounds precede the part's own vertex layout.
                for (int j = 0; j < 6; j++)
                    CheckFinite(BitConverter.Int32BitsToSingle(reader.Int()));
                format = reader.Int();
            }
            int stride = ValidateLayout(format);
            var vb = reader.Array(stride);
            int start = data.Length - reader.Remaining - vb.Length;
            var ib = reader.Array(3 * sizeof(ushort));
            int length = vb.Length / stride, elements = ib.Length / sizeof(ushort);
            if (length > 65536 || length > vertexLimit - vertices || elements > indexLimit - indices)
                throw new InvalidDataException("Model geometry exceeds its limit.");
            streams[i] = new(start, length, data.Length - reader.Remaining - ib.Length);
            parts[i] = new(format, indices, elements, names);
            vertices += length;
            indices += elements;
            // The skinned format introduces per-range joint remapping and
            // separate skeleton sections. Never reinterpret those as rigid.
            if (version >= 23 && (reader.Short() != 0 || reader.Int() != 0))
                throw new NotSupportedException("Unsupported model draw ranges.");
        }
        int trailer = version switch { 4 => 0, 26 => 9, _ => 1 };
        if (reader.Remaining != trailer || reader.ArrayIsNonzero(trailer))
            throw new NotSupportedException("Unsupported model extension.");

        var output = new WallpaperMeshVertex[vertices];
        var triangles = new uint[indices];
        int first = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            var stream = streams[i];
            var part = parts[i];
            int stride = ValidateLayout(part.Layout);
            var bytes = data.Slice(stream.VertexOffset, stride * stream.VertexCount);
            var values = MemoryMarshal.Cast<byte, float>(bytes);
            for (int j = 0; j < stream.VertexCount; j++)
            {
                if ((j & 1023) == 0) token.ThrowIfCancellationRequested();
                output[first + j] = Vertex(values[..(stride / 4)], part.Layout);
                values = values[(stride / 4)..];
            }
            var local = MemoryMarshal.Cast<byte, ushort>(data.Slice(stream.IndexOffset, part.IndexCount * 2));
            for (int j = 0; j < local.Length; j++)
            {
                if ((j & 8191) == 0) token.ThrowIfCancellationRequested();
                if (local[j] >= stream.VertexCount) throw new InvalidDataException("Model index outside its part.");
                triangles[part.IndexOffset + j] = (uint)(first + local[j]);
            }
            first += stream.VertexCount;
        }
        return new(version, new(output, triangles), parts);
    }

    private static int ValidateLayout(int layout)
    {
        // Position, optional normal and tangent with handedness, then one
        // two-component or four-component (UV + baked-light UV) channel.
        if ((layout & ~0x2F) != 0 || (layout & 1) == 0 || (layout & 6) == 4 ||
            (layout & 0x28) is not (8 or 32))
            throw new NotSupportedException("Unsupported model vertex layout.");
        return 12 + ((layout & 2) != 0 ? 12 : 0) + ((layout & 4) != 0 ? 16 : 0) +
            ((layout & 32) != 0 ? 16 : 8);
    }

    private static void CheckFinite(float x)
    {
        if (!(Math.Abs(x) <= 1e7f)) throw new InvalidDataException("Invalid model component.");
    }

    private static WallpaperMeshVertex Vertex(ReadOnlySpan<float> values, int format)
    {
        foreach (float value in values) CheckFinite(value);
        var position = new Vector3(values);
        values = values[3..];
        Vector3 normal = Vector3.UnitZ;
        if ((format & 2) != 0)
        {
            normal = new(values);
            values = values[3..];
        }
        Vector4 tangent = new(1, 0, 0, 1);
        if ((format & 4) != 0)
        {
            tangent = new(values);
            values = values[4..];
        }
        var uv = new Vector2(values);
        return new(position, normal, tangent, uv, Vector4.One,
            (format & 32) != 0 ? new Vector2(values[2..]) : uv);
    }
}
