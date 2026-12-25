using System;
using System.Buffers;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using WinExSpectrumTest.Service.RayscapeScenes;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed partial class FoliaMachi
{
    private static class CommunityCache
    {
        // Multiple windows can request the same replacement at once. Bound
        // temporary decode memory even when they request different packages.
        internal static readonly SemaphoreSlim Gate = new(1, 1);
        internal static readonly WeakReference<FoliaMachi>?[] Entries = new WeakReference<FoliaMachi>?[8];
        internal static int Next;
    }

    internal static FoliaMachi LoadCommunity(RayscapeSceneDefinition definition, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!definition.IsReady) throw new InvalidDataException(definition.Diagnostic);
        CommunityCache.Gate.Wait(token);
        try
        {
            foreach (var entry in CommunityCache.Entries)
                if (entry != null && entry.TryGetTarget(out var cached) && cached.SceneId == definition.Id &&
                    cached._communityAssetHash == definition.AssetHash && definition.AssetHash.Length != 0)
                    return cached;

            using var reader = new BinaryReader(definition.OpenGeometry(token));
            var scene = new FoliaMachi(reader, definition, token);
            token.ThrowIfCancellationRequested();
            CommunityCache.Entries[CommunityCache.Next] = new(scene);
            CommunityCache.Next = (CommunityCache.Next + 1) % CommunityCache.Entries.Length;
            return scene;
        }
        finally
        {
            CommunityCache.Gate.Release();
        }
    }

    // External MCH4 has a narrower contract. No generated displays, vehicle
    // geometry, sign fitting, sea deformation or other built-in overrides.
    private FoliaMachi(BinaryReader reader, RayscapeSceneDefinition definition, CancellationToken token)
    {
        SceneId = definition.Id;
        CommunityManifest = definition.Manifest;
        _communityAssetHash = definition.AssetHash;
        Weather = CommunityWeather(definition.Manifest.Weather);
        _billboardPoints = [];
        _coreDisplayPoints = [];
        _framingPoints = [];
        if (reader.ReadUInt32() != SceneMagic)
            throw new InvalidDataException("Expected an MCH4 scene.");
        int vertices = ReadCount(reader, 4_000_000, 3);
        int indices = ReadCount(reader, 12_000_000, 3);
        SignWidth = ReadCount(reader, 4096);
        SignHeight = ReadCount(reader, 4096);
        int points = ReadCount(reader, 128);
        // Camera, fit points and weather are legacy fields in the binary.
        // Validate them but use the manifest for framing and simulation.
        for (int i = 0; i < 4; i++)
            if (!float.IsFinite(reader.ReadSingle()))
                throw new InvalidDataException("Invalid MCH4 camera or weather header.");
        int actors = ReadCount(reader, 16, 0);
        StaticIndexCount = ReadCount(reader, indices, 3);
        int lights = ReadCount(reader, 128, 0);
        if (indices % 3 != 0 || StaticIndexCount % 3 != 0 || actors != definition.Manifest.Actors.Length)
            throw new InvalidDataException("Invalid community triangle count or actor list.");
        long length = 52 + points * 12L + actors * 36L + lights * 52L
            + vertices * 32L + indices * 4L + SignWidth * SignHeight * 4L;
        if (length > 256L * 1024 * 1024 || length != reader.BaseStream.Length)
            throw new InvalidDataException("MCH4 section sizes do not match the gzip payload.");
        for (int i = 0; i < points; i++) ReadCommunityPoint(reader);

        Actors = new Actor[actors];
        int next = StaticIndexCount;
        for (int i = 0; i < actors; i++)
        {
            const int ActorKind = 3;
            int kind = reader.ReadInt32();
            int start = reader.ReadInt32();
            int count = reader.ReadInt32();
            if (kind != ActorKind || start != next || count < 3 || count % 3 != 0 || count > indices - next)
                throw new InvalidDataException($"Invalid community actor range at actor {i}.");
            Actors[i] = new((uint)start, (uint)count, ActorKind, ReadCommunityPoint(reader), ReadDirection(reader));
            next += count;
        }
        if (next != indices)
            throw new InvalidDataException("Community actor ranges leave unclaimed triangles.");
        Lights = new Light[lights];
        for (int i = 0; i < lights; i++) Lights[i] = ReadCommunityLight(reader);
        Steam = CommunitySteam(definition.Manifest.Weather);

        Mesh = ReadCommunityVertices(reader.BaseStream, vertices, token);
        Indices = new uint[indices];
        ReadSection(reader.BaseStream, MemoryMarshal.AsBytes(Indices.AsSpan()), token);
        ValidateCommunityTriangles(token);
        SignPixels = new byte[SignWidth * SignHeight * 4];
        ReadSection(reader.BaseStream, SignPixels, token);
        if (reader.BaseStream.ReadByte() != -1)
            throw new InvalidDataException("Unexpected data after the MCH4 texture atlas.");

        int panes = SplitGlazing(token);
        if (panes > 0)
        {
            StaticIndexCount -= panes;
            Actors = [new Actor((uint)StaticIndexCount, (uint)panes, PaneActorKind, default, default), .. Actors];
        }
        _boardFaces = BuildBoardFaces(token);
        Layout = new VertexLayout(Mesh, token, community: true);
    }

    private static void ReadSection(Stream stream, Span<byte> destination, CancellationToken token)
    {
        while (!destination.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int bytes = Math.Min(destination.Length, 64 * 1024);
            stream.ReadExactly(destination[..bytes]);
            destination = destination[bytes..];
        }
    }

    private static bool WithinScene(Vector3 p) =>
        p.X is >= -1000 and <= 1000 && p.Y is >= -1000 and <= 1000 && p.Z is >= -1000 and <= 1000;

    private static Vector3 ReadCommunityPoint(BinaryReader reader)
    {
        Vector3 p = new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        return WithinScene(p) ? p : throw new InvalidDataException("Invalid MCH4 world coordinate.");
    }

    private static Vector3 ReadDirection(BinaryReader reader)
    {
        Vector3 direction = ReadCommunityPoint(reader);
        if (MathF.Abs(direction.LengthSquared() - 1) > .002f)
            throw new InvalidDataException("Invalid MCH4 rotation axis or light direction.");
        return Vector3.Normalize(direction);
    }

    private static Light ReadCommunityLight(BinaryReader reader)
    {
        Vector3 position = ReadCommunityPoint(reader);
        Vector3 direction = ReadDirection(reader);
        Vector3 color = ReadCommunityPoint(reader);
        float intensity = reader.ReadSingle();
        float range = reader.ReadSingle();
        float inner = reader.ReadSingle();
        float outer = reader.ReadSingle();
        if (color.X is < 0 or > 1 || color.Y is < 0 or > 1 || color.Z is < 0 or > 1 ||
            intensity is not (>= 0 and <= 100_000) || range is not (>= .01f and <= 1000) ||
            !(outer == -1 && inner == -1 || outer >= 0 && outer < inner && inner <= 1))
            throw new InvalidDataException("Invalid community point or spot light.");
        // The light alias table normalizes its total weight by division, and
        // spot shading divides by the difference between the two cone cosines.
        float weight = Vector3.Dot(color, new(.2126f, .7152f, .0722f)) * intensity *
            (outer < 0 ? 4 : 2 * (1 - outer));
        if (float.IsSubnormal(weight) || float.IsSubnormal(inner - outer))
            throw new InvalidDataException("Community light weight or cone is below the supported precision.");
        // An empty lens marks an analytic point/spot, with no mesh aperture.
        return new(position, direction, color, intensity, range, inner, outer, LensFaces: []);
    }

    private static Vertex[] ReadCommunityVertices(Stream stream, int count, CancellationToken token)
    {
        const int Block = 2048;
        var vertices = new Vertex[count];
        Span<float> linear = stackalloc float[256];
        for (int i = 0; i < linear.Length; i++) linear[i] = ToLinear((byte)i);
        var buffer = ArrayPool<PackedVertex>.Shared.Rent(Block);
        try
        {
            for (int start = 0; start < count; start += Block)
            {
                token.ThrowIfCancellationRequested();
                var batch = buffer.AsSpan(0, Math.Min(Block, count - start));
                stream.ReadExactly(MemoryMarshal.AsBytes(batch));
                for (int i = 0; i < batch.Length; i++)
                    vertices[start + i] = DecodeCommunityVertex(in batch[i], linear);
            }
            return vertices;
        }
        finally
        {
            ArrayPool<PackedVertex>.Shared.Return(buffer);
        }
    }

    private static Vertex DecodeCommunityVertex(in PackedVertex source, ReadOnlySpan<float> linear)
    {
        Vector3 point = new(source.X, source.Y, source.Z);
        Vector3 normal = new Vector3(source.Nx, source.Ny, source.Nz) / 32767f;
        if (!WithinScene(point) || MathF.Abs(normal.LengthSquared() - 1) > .002f)
            throw new InvalidDataException("Invalid community vertex position or normal.");
        float u = source.U / 65535f, v = source.V / 65535f;
        float x = source.OverlayU / 16383.75f - 2, y = source.OverlayV / 16383.75f - 2;
        switch (source.Material)
        {
            case 0 or 1 or 3 or 4 or 9 or 13 or 14 or 15 or 16 or 18 or 22:
                break;
            case 7:
                // Overlay coordinates use a signed range four times wider
                // than ordinary UVs. Allow half a quantization step at edges.
                if (x is < -.000031f or > 1.000031f || y * PanelHeight is < 399.98f or > 560.02f)
                    throw new InvalidDataException("Media UV exceeds the title, artist and cover bands.");
                break;
            case 2 or 6 or 8:
                float row = v * PanelHeight;
                if (source.Material == 6 ? row is < 319.99f or > 400.01f : row > 320.01f)
                    throw new InvalidDataException("Community lyric UV exceeds its panel band.");
                break;
            case 5:
                y = -1; // No built-in neon fixture tag.
                break;
            case 11:
                u = (float)BitConverter.UInt16BitsToHalf(source.U);
                v = (float)BitConverter.UInt16BitsToHalf(source.V);
                x = (float)BitConverter.UInt16BitsToHalf(source.OverlayU);
                y = -1;
                if (u is not (>= 0 and <= 1024) || v is not (>= 0 and <= 1024) ||
                    x is not (>= 0 and <= 1024) || source.OverlayV != 0)
                    throw new InvalidDataException("Invalid community fixture radiance.");
                break;
            case SpectrumDisplayMaterial:
                x = (float)BitConverter.UInt16BitsToHalf(source.OverlayU);
                y = (float)BitConverter.UInt16BitsToHalf(source.OverlayV);
                if (x is not (>= .001f and <= 1000) || y is not (>= .001f and <= 1000) ||
                    source.Gain is not (0 or 16 or 32))
                    throw new InvalidDataException("Invalid spectrum display dimensions or palette.");
                break;
            case TidegateLightMaterial:
                if (source.OverlayU is < 1 or > 19 || source.OverlayV != 0)
                    throw new InvalidDataException("Invalid spectrum lamp band.");
                x = source.OverlayU - 1;
                y = 33; // A single fixture follows the full bar height in MachiEmission.
                break;
            default:
                throw new InvalidDataException($"Unsupported community material {source.Material}.");
        }
        return new(new(point, source.Material),
            new(linear[source.R], linear[source.G], linear[source.B], source.Gain / 16f),
            new(normal, u), new(v, x, y, source.Surface));
    }

    // Materials 3, 5 and 7 interpolate gain at each hit. Use their mean for
    // both the package limit and DXR sampling, even when the first corner is dark.
    internal static float CommunityEmissionGain(in Vertex a, in Vertex b, in Vertex c) =>
        (a.Color.W + b.Color.W + c.Color.W) / 3;

    private void ValidateCommunityTriangles(CancellationToken token)
    {
        int luminous = 0;
        for (int i = 0; i < Indices.Length; i += 3)
        {
            if ((i & 0x3fff) == 0) token.ThrowIfCancellationRequested();
            uint ia = Indices[i], ib = Indices[i + 1], ic = Indices[i + 2];
            if (ia >= Mesh.Length || ib >= Mesh.Length || ic >= Mesh.Length)
                throw new InvalidDataException($"Community triangle {i / 3} references a missing vertex.");
            ref readonly Vertex a = ref Mesh[ia];
            ref readonly Vertex b = ref Mesh[ib];
            ref readonly Vertex c = ref Mesh[ic];
            float material = a.PositionMaterial.W;
            if (material != b.PositionMaterial.W || material != c.PositionMaterial.W)
                throw new InvalidDataException($"Community triangle {i / 3} mixes materials.");
            Vector3 origin = Position(a);
            Vector3 cross = Vector3.Cross(Position(b) - origin, Position(c) - origin);
            if (cross.LengthSquared() <= 1e-18f)
                throw new InvalidDataException($"Degenerate community triangle {i / 3}.");
            if (NormalsCancel(a.NormalUvX, b.NormalUvX, c.NormalUvX))
                throw new InvalidDataException($"Community triangle {i / 3} has opposing normals.");
            if (material is 2 or 6 or 7 or 8 or SpectrumDisplayMaterial &&
                HasDegeneratePanelUv(a, b, c, overlay: material == 7))
                throw new InvalidDataException($"Degenerate panel UV at community triangle {i / 3}.");
            if (material is SpectrumDisplayMaterial or TidegateLightMaterial &&
                (a.UvY.Y != b.UvY.Y || a.UvY.Y != c.UvY.Y || a.UvY.Z != b.UvY.Z || a.UvY.Z != c.UvY.Z ||
                 a.Color.W != b.Color.W || a.Color.W != c.Color.W))
                throw new InvalidDataException($"Inconsistent spectrum controls at community triangle {i / 3}.");
            // Each luminous face can grow both the DXR alias table and the
            // connected-component maps used to illuminate fog and precipitation.
            bool emits = material is 2 or 6 or 8 or 11 or SpectrumDisplayMaterial or TidegateLightMaterial ||
                material is 3 or 5 or 7 && CommunityEmissionGain(a, b, c) > 0;
            if (emits && ++luminous > 250_000)
                throw new InvalidDataException("Community scenes support up to 250,000 emitting triangles.");
        }

        static Vector3 Position(in Vertex vertex) =>
            new(vertex.PositionMaterial.X, vertex.PositionMaterial.Y, vertex.PositionMaterial.Z);
    }

    private static bool HasDegeneratePanelUv(in Vertex a, in Vertex b, in Vertex c, bool overlay)
    {
        // Recover the exact 16-bit coordinates used by the exporter. Computing
        // this determinant in float can both lose a one-unit area and turn
        // collinear texels into a triangle. Products can exceed signed 32 bits.
        var (au, av) = PackedUv(a, overlay);
        var (bu, bv) = PackedUv(b, overlay);
        var (cu, cv) = PackedUv(c, overlay);
        return (bu - au) * (cv - av) == (cu - au) * (bv - av);

        static (long U, long V) PackedUv(in Vertex vertex, bool overlay) => overlay
            ? ((long)MathF.Round((vertex.UvY.Y + 2) * 16383.75f), (long)MathF.Round((vertex.UvY.Z + 2) * 16383.75f))
            : ((long)MathF.Round(vertex.NormalUvX.W * 65535), (long)MathF.Round(vertex.UvY.X * 65535));
    }

    // The trace normalizes the interpolated normal. Unit length at each
    // corner is insufficient if their triangle in normal space contains zero.
    private static bool NormalsCancel(Vector4 first, Vector4 second, Vector4 third)
    {
        Vector3 a = new(first.X, first.Y, first.Z);
        Vector3 b = new(second.X, second.Y, second.Z);
        Vector3 c = new(third.X, third.Y, third.Z);
        if (Vector3.Dot(a, b) > 0 && Vector3.Dot(a, c) > 0) return false;
        if (Opposite(a, b) || Opposite(a, c) || Opposite(b, c)) return true;
        Vector3 plane = Vector3.Cross(b - a, c - a);
        float length = plane.LengthSquared();
        float offset = Vector3.Dot(plane, a);
        if (length == 0 || offset * offset > length * 1e-12f) return false;
        return Vector3.Dot(Vector3.Cross(a, b), plane) >= 0 &&
               Vector3.Dot(Vector3.Cross(b, c), plane) >= 0 &&
               Vector3.Dot(Vector3.Cross(c, a), plane) >= 0;

        // Packed normals can differ in length. An antiparallel pair can
        // cancel away from the midpoint, even if their sum is nonzero.
        static bool Opposite(Vector3 x, Vector3 y) =>
            Vector3.Dot(x, y) < 0 && Vector3.Cross(x, y).LengthSquared() < 1e-8f;
    }
}
