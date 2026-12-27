using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using WinExSpectrumTest.Rendering;

namespace WinExSpectrumTest.Service;

// Called only by the scene loader, including reloads after device replacement.
// Shader bytes are process-local, immutable to the renderer, and independent
// of the per-device PSO lifetime. No Workshop content is persisted in a cache.
internal static partial class WallpaperDialectCompiler
{
    // This is a transient invalidation of the whole loader snapshot, not a
    // malformed effect or a missing worker. Let it escape per-effect fallback.
    internal sealed class StaleGenerationException : Exception;
    internal static int Generation => Volatile.Read(ref ShaderCompiler.DialectGeneration);

    internal sealed class Program
    {
        private readonly byte[] _dxil;
        internal readonly string Key;
        internal ReadOnlyMemory<byte> Bytecode => _dxil;

        private Program(string key, byte[] dxil)
        {
            Key = key;
            _dxil = dxil;
        }

        internal static Program Create(WallpaperInstruction[] instructions, int constants, int textures,
            int samples, byte[] fingerprint, CancellationToken cancellation, WallpaperDialectStage stage)
        {
            var data = Launch(instructions, constants, textures, samples, fingerprint, cancellation, stage);
            ValidateContainer(data, stage);
            return new(Convert.ToHexString(fingerprint), data);
        }
    }

    private const int CacheLimit = 32;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Dictionary<string, Program> Cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> Order = new();
    private static int _generation;

    internal static Program Compile(WallpaperInstruction[] instructions, int constantCount, int textureMask,
        int samples, CancellationToken cancellation, WallpaperDialectStage stage = WallpaperDialectStage.Image)
    {
        cancellation.ThrowIfCancellationRequested();
        string source = ShaderCompiler.DialectSource(instructions, constantCount, textureMask, samples, stage);
        byte[] fingerprint = ShaderCompiler.DialectFingerprint(source, stage);
        string key = Convert.ToHexString(fingerprint);
        Gate.Wait(cancellation);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            int generation = Generation;
            if (_generation != generation)
            {
                Cache.Clear();
                Order.Clear();
                _generation = generation;
            }
            if (Cache.TryGetValue(key, out var cached)) return cached;
            var program = Program.Create(instructions, constantCount, textureMask, samples, fingerprint, cancellation, stage);
            cancellation.ThrowIfCancellationRequested();
            if (Generation != generation) throw new StaleGenerationException();
            if (Order.Count == CacheLimit) Cache.Remove(Order.Dequeue());
            Cache.Add(key, program);
            Order.Enqueue(key);
            return program;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or TimeoutException)
        {
            throw new NotSupportedException("Isolated wallpaper shader compiler unavailable.", ex);
        }
        finally { Gate.Release(); }
    }

    // The MSIX payload and loose development builds both pin the exact helper
    // and DXC pair at build time. Keep the verified files open without sharing
    // write/delete access until the child exits.
    private static FileStream Verify(string path, StreamReader hashes)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new NotSupportedException("Unexpected compiler link.");
        var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (file.Length > 64 * 1024 * 1024 ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(file)), hashes.ReadLine(), StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Unexpected compiler identity.");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    // Require the selected graphics stage at shader model 6.0. Reject
    // shader-supplied root signatures. DXC validation stays enabled.
    internal static void ValidateContainer(ReadOnlySpan<byte> bytes, WallpaperDialectStage stage = WallpaperDialectStage.Image)
    {
        const int prefix = 32;
        static uint Read(ReadOnlySpan<byte> data, int offset) =>
            BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
        if (bytes.Length is < 64 or > ShaderCompiler.DialectCapacity - ShaderCompiler.DialectHeader ||
            !bytes[..4].SequenceEqual("DXBC"u8) || Read(bytes, 24) != bytes.Length)
            throw new InvalidDataException();
        uint count = Read(bytes, 28);
        if (count is 0 or > 32 || bytes.Length < prefix + 4 * count) throw new InvalidDataException();
        bool program = false;
        int end = prefix + 4 * (int)count;
        for (int i = 0; i < count; i++)
        {
            uint offset = Read(bytes, prefix + 4 * i);
            if (offset < end || offset > bytes.Length - 8) throw new InvalidDataException();
            var part = bytes[(int)offset..];
            uint size = Read(part, 4);
            if (size > part.Length - 8 || part[..4].SequenceEqual("RTS0"u8)) throw new InvalidDataException();
            end = (int)(offset + size + 8);
            if (!part[..4].SequenceEqual("DXIL"u8)) continue;
            uint kind = stage == WallpaperDialectStage.MeshVertex ? 0x10060u : 0x60u;
            if (program || size < 24 || Read(part, 8) != kind || Read(part, 12) != size / 4 ||
                !part[16..20].SequenceEqual("DXIL"u8)) throw new InvalidDataException();
            program = true;
        }
        if (!program || end != bytes.Length) throw new InvalidDataException();
    }

    private static unsafe byte[] Launch(WallpaperInstruction[] instructions, int constantCount, int textureMask,
        int samples, byte[] fingerprint, CancellationToken cancellation, WallpaperDialectStage stage)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "DXC");
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new NotSupportedException("Unexpected compiler directory.");
        using var manifest = typeof(WallpaperDialectCompiler).Assembly.GetManifestResourceStream(
            "Spectrum.WallpaperWorker.Integrity") ?? throw new NotSupportedException("Compiler not packaged.");
        using var hashes = new StreamReader(manifest);
        string executable = Path.Combine(directory, "WallpaperShaderWorker.exe");
        using var helper = Verify(executable, hashes);
        using var dxcompiler = Verify(Path.Combine(directory, "dxcompiler.dll"), hashes);
        using var dxil = Verify(Path.Combine(directory, "dxil.dll"), hashes);
        cancellation.ThrowIfCancellationRequested();

        using var mapping = Native.Section();
        void* address = Native.Map(mapping);
        try
        {
            var packet = new Span<byte>(address, ShaderCompiler.DialectCapacity);
            var fields = MemoryMarshal.Cast<byte, int>(packet[..32]);
            int version = ShaderCompiler.ProtocolVersion(stage);
            fields[0] = version;
            fields[6] = (int)stage;
            fields[1] = instructions.Length;
            fields[2] = constantCount;
            fields[3] = textureMask;
            fields[4] = samples;
            fingerprint.CopyTo(packet[32..]);
            MemoryMarshal.AsBytes(instructions.AsSpan()).CopyTo(packet[ShaderCompiler.DialectHeader..]);
            Native.Run(directory, executable, mapping, cancellation);
            int count = fields[5];
            if (count is < 64 or > ShaderCompiler.DialectCapacity - ShaderCompiler.DialectHeader ||
                fields[0] != version || fields[6] != (int)stage || !fingerprint.AsSpan().SequenceEqual(packet[32..64]))
                throw new InvalidDataException();
            return packet.Slice(ShaderCompiler.DialectHeader, count).ToArray();
        }
        finally { Native.UnmapViewOfFile(address); }
    }
}
