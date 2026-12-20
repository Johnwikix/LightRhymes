using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Effects.Folia;

internal enum MachiDetail { Full, Fine, Balanced, Fast }

internal readonly record struct MachiGeometryOptions(MachiDetail Model, MachiDetail Proxy)
{
    private static MachiDetail Parse(string detail) => detail switch
    {
        "fine" => MachiDetail.Fine,
        "balanced" => MachiDetail.Balanced,
        "fast" => MachiDetail.Fast,
        _ => MachiDetail.Full
    };

    internal static MachiGeometryOptions From(AppSettings settings) =>
        new(Parse(settings.FoliaMachiLod), Parse(settings.FoliaMachiBvhQuality));
}

internal sealed partial class FoliaMachi
{
    internal MachiGeometryOptions GeometryOptions { get; private set; }

    // MLD1 shares the atlas, framing, lights, animation pivots and all unmodified
    // vertices with MCH4. Only the requested level is decoded, on the scene worker.
    private sealed class ModelLod
    {
        internal readonly int OceanVertices, AddedVertices, VertexCount, StaticIndices, IndexCount;
        internal readonly Stream Stream;
        private readonly byte[] _used;

        internal bool Contains(int i) => (_used[i >> 3] & (1 << (i & 7))) != 0;

        internal static BinaryReader? Open(string scene, Stream source, MachiDetail level)
        {
            if (level == MachiDetail.Full) return null;
            string name = level switch
            {
                MachiDetail.Fine => "fine",
                MachiDetail.Balanced => "balanced",
                MachiDetail.Fast => "fast",
                _ => throw new InvalidDataException("Unknown model detail level.")
            };
            // Don't pair a new authoring export with stale vertex selections.
            // The embedded source supports seeking. Verify before opening its decoder.
            Span<byte> expected = stackalloc byte[32];
            _ = SHA256.HashData(source, expected);
            source.Position = 0;
            var asset = typeof(FoliaMachi).Assembly.GetManifestResourceStream(
                $"Spectrum.Folia.Machi.{scene}.{name}.lod.br")
                ?? throw new InvalidDataException($"Missing {name} geometry for '{scene}'.");
            var reader = new BinaryReader(new BrotliStream(asset, CompressionMode.Decompress));
            try
            {
                Span<byte> hash = stackalloc byte[32];
                if (reader.ReadUInt32() != 0x31444C4D) throw new InvalidDataException("Expected MLD1 geometry.");
                reader.BaseStream.ReadExactly(hash);
                if (!hash.SequenceEqual(expected)) throw new InvalidDataException($"Stale {name} geometry for '{scene}'.");
                return reader;
            }
            catch
            {
                reader.Dispose();
                throw;
            }
        }

        internal ModelLod(BinaryReader reader, int sourceVertices, int sourceStatic, Span<Actor> actors, bool ship)
        {
            Stream = reader.BaseStream;
            if (reader.ReadInt32() != sourceVertices) throw new InvalidDataException("Invalid vertex selection.");
            int kept = ReadCount(reader, sourceVertices);
            OceanVertices = ReadCount(reader, sourceVertices - kept, minimum: 0);
            AddedVertices = ReadCount(reader, sourceVertices - kept - OceanVertices, minimum: 0);
            VertexCount = OceanVertices + kept + AddedVertices;
            if (ship != (OceanVertices != 0) || reader.ReadInt32() != actors.Length + 1)
                throw new InvalidDataException("Inconsistent model ranges.");

            StaticIndices = IndexCount = ReadRange(reader, sourceStatic);
            for (int i = 0; i < actors.Length; ++i)
            {
                int count = ReadRange(reader, (int)actors[i].IndexCount);
                actors[i] = actors[i] with { FirstIndex = (uint)IndexCount, IndexCount = (uint)count };
                IndexCount += count;
            }
            _used = new byte[(sourceVertices + 7) / 8];
            Stream.ReadExactly(_used);
        }

        private static int ReadRange(BinaryReader reader, int limit)
        {
            int count = ReadCount(reader, limit, 3);
            return count % 3 == 0 ? count : throw new InvalidDataException("Incomplete LOD triangle.");
        }

        internal void ReadIndices(Stream source, int sourceCount, Span<uint> indices, CancellationToken token)
        {
            // Advance the original stream to the sign atlas without retaining
            // another copy of the high-resolution index buffer.
            byte[] scratch = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                int bytes = checked(sourceCount * sizeof(uint));
                while (bytes > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(bytes, scratch.Length);
                    source.ReadExactly(scratch.AsSpan(0, count));
                    bytes -= count;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(scratch); }

            uint index = 0;
            while (!indices.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                var block = indices[..Math.Min(indices.Length, 16384)];
                Stream.ReadExactly(MemoryMarshal.AsBytes(block));
                foreach (ref uint delta in block)
                {
                    index = unchecked(index + delta);
                    delta = index;
                }
                indices = indices[block.Length..];
            }
            if (Stream.ReadByte() != -1) throw new InvalidDataException("Unexpected trailing model data.");
        }
    }
}
