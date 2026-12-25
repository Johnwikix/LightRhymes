using System;
using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace WinExSpectrumTest.Service.RayscapeScenes;

/// <summary>Fixed package names only. The catalog never owns compressed or expanded geometry.</summary>
internal static partial class RayscapePackage
{
    internal const string Manifest = "manifest.json";
    internal const string Geometry = "scene.machi.gz";
    internal const string Script = "scene.js";
    internal const string Preview = "preview.png";
    private const int MaxCompressed = 128 * 1024 * 1024;
    private const int MaxExpanded = 256 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal readonly record struct Stamp(long Length, DateTime LastWrite, DateTime Created);

    internal static void CheckDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException($"Expected a directory without links or junctions at {path}.");
    }

    internal static Stamp? Inspect(string directory, string name)
    {
        var file = new FileInfo(Path.Combine(directory, name));
        try
        {
            var attributes = File.GetAttributes(file.FullName);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException($"{name} must be a regular file.");
            return new Stamp(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        }
        catch (FileNotFoundException) when (name is Script or Preview)
        {
            return null;
        }
    }

    internal static byte[] ReadManifest(string directory) => ReadSmallFile(directory, Manifest, 64 * 1024);

    // Only the expanded settings editor requests this optional image. Never let preview data reach geometry caching.
    internal static byte[] ReadPreview(string directory)
    {
        byte[] bytes = ReadSmallFile(directory, Preview, 8 * 1024 * 1024);
        ReadOnlySpan<byte> pngHeader = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82];
        if (bytes.Length < 33 || !bytes.AsSpan().StartsWith(pngHeader)
            || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) is 0 or > 4096
            || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)) is 0 or > 4096)
            throw new InvalidDataException("Expected a PNG preview up to 4096 × 4096 pixels.");
        return bytes;
    }

    internal static byte[] ReadScript(string directory)
    {
        byte[] bytes = ReadSmallFile(directory, Script, 128 * 1024);
        if (bytes.AsSpan().Contains((byte)0) || StrictUtf8.GetCharCount(bytes) == 0)
            throw new InvalidDataException("scene.js must contain UTF-8 text without null characters.");
        return bytes;
    }

    private static byte[] ReadSmallFile(string directory, string name, int limit)
    {
        using var file = Open(directory, name, limit);
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static FileStream Open(string directory, string name, int limit)
    {
        // OPEN_REPARSE_POINT only covers the last component. Pin Plugins, the category
        // and the package until the data handle is bound to the checked file.
        string category = Path.GetDirectoryName(directory)!;
        using var plugins = OpenWithoutLinks(Path.GetDirectoryName(category)!, directory: true);
        using var root = OpenWithoutLinks(category, directory: true);
        using var package = OpenWithoutLinks(directory, directory: true);
        var handle = OpenWithoutLinks(Path.Combine(directory, name), directory: false);
        try
        {
            long length = RandomAccess.GetLength(handle);
            if (length is 0 || length > limit)
                throw new InvalidDataException($"{name} must contain 1 to {limit} bytes.");
            return new FileStream(handle, FileAccess.Read, 64 * 1024);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static SafeFileHandle OpenWithoutLinks(string path, bool directory, bool allowChildRename = false)
    {
        const uint GenericRead = 0x80000000, OpenExisting = 3;
        const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000, SequentialScan = 0x08000000;
        FileShare share = directory ? (allowChildRename ? FileShare.ReadWrite : FileShare.Read) : FileShare.Read | FileShare.Delete;
        var handle = CreateFileW(path, GenericRead, share,
            0, OpenExisting, OpenReparsePoint | (directory ? BackupSemantics : SequentialScan), 0);
        try
        {
            if (handle.IsInvalid)
            {
                var error = new Win32Exception(Marshal.GetLastPInvokeError());
                throw new IOException($"Cannot open {path}. {error.Message}", error);
            }
            const FileAttributes mask = FileAttributes.Directory | FileAttributes.ReparsePoint;
            if ((File.GetAttributes(handle) & mask) != (directory ? FileAttributes.Directory : 0))
                throw new InvalidDataException($"Unexpected file type or link at {path}.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint securityAttributes, uint creation, uint flags, nint template);

    internal static string HashGeometry(string directory, CancellationToken token)
    {
        using var file = Open(directory, Geometry, MaxCompressed);
        return HashGeometry(file, token);
    }

    private static string HashGeometry(FileStream file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int read;
            while ((read = file.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Hash fixed-size fingerprints so a change at a file boundary cannot preserve the combined hash.
    internal static string HashContent(byte[] manifest, string geometryHash, byte[]? script, out string assetHash)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(SHA256.HashData(manifest));
        hash.AppendData(Convert.FromHexString(geometryHash));
        // A script-only edit must restart the VM and its probe, but can keep the
        // validated mesh, camera and weather data (and the installed GPU BLAS).
        assetHash = Convert.ToHexString(hash.GetCurrentHash());
        if (script == null) return assetHash;
        hash.AppendData(SHA256.HashData(script));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static Stream OpenGeometry(string directory, string geometryHash, CancellationToken token = default)
    {
        // Verify and inflate the same open handle, even if an exporter replaces the path in between.
        token.ThrowIfCancellationRequested();
        FileStream file;
        try { file = Open(directory, Geometry, MaxCompressed); }
        catch (InvalidDataException ex)
        {
            // Discovery already checked the file type and length. A new failure here
            // belongs to the replacement, so do not quarantine the previous content hash.
            throw new IOException("scene.machi.gz changed after discovery.", ex);
        }
        try
        {
            if (HashGeometry(file, token) != geometryHash)
                throw new IOException("scene.machi.gz changed after discovery. Refresh the scene catalog.");
            if (file.Length < 18)
                throw new InvalidDataException("Truncated gzip header or footer.");
            Span<byte> footer = stackalloc byte[4];
            file.Position = file.Length - footer.Length;
            file.ReadExactly(footer);
            uint expected = BinaryPrimitives.ReadUInt32LittleEndian(footer);
            if (expected is < 52 or > MaxExpanded)
                throw new InvalidDataException("Invalid gzip size. Expected 52 bytes to 256 MiB.");
            file.Position = 0;
            return new GeometryStream(file, expected);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    // GZipStream verifies CRC but can report EOF for a truncated footer. Limit the entire
    // output to the final member's advertised size, including across concatenated members.
    private sealed class GeometryStream(FileStream file, uint expected) : Stream
    {
        private readonly GZipStream _gzip = new(file, CompressionMode.Decompress, leaveOpen: true);
        private long _read;
        private bool _complete;

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty || _complete) return 0;
            int count = _gzip.Read(buffer[..(int)Math.Min(buffer.Length, expected - _read)]);
            _read += count;
            if (_read == expected)
            {
                if (_gzip.ReadByte() != -1 || file.Position != file.Length)
                    throw new InvalidDataException("Unexpected data after scene geometry.");
                _complete = true;
            }
            else if (count == 0)
                throw new InvalidDataException("Incomplete scene geometry.");
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => expected;
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _gzip.Dispose(); }
                finally { file.Dispose(); }
            }
            base.Dispose(disposing);
        }
    }
}
