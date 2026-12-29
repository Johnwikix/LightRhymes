using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace WinExSpectrumTest.Service;

/// <summary>One project-local asset source. PKG entries are read in place and cannot refer to loose files.</summary>
internal sealed partial class WallpaperScenePackage : IDisposable
{
    private const int MiB = 1024 * 1024;
    private readonly Dictionary<string, (uint Offset, uint Size)> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly FileStream? _package;
    private readonly string _folder;
    private readonly CancellationToken _cancellation;
    private long _dataStart;
    private int _metadataRemaining = 16 * MiB;
    private int _texturesRemaining = 256 * MiB;
    private bool _triedStream;
    private readonly Dictionary<string, WallpaperPixels> _streams = new(StringComparer.OrdinalIgnoreCase);
    private WallpaperStreamPlan.Budget _streamBudget;
    internal bool BudgetExceeded { get; private set; }
    internal string ContainerVersion { get; private set; } = "loose";
    internal bool IsPackage => _package != null;

    internal WallpaperScenePackage(string folder, string scene, CancellationToken cancellation)
    {
        _folder = folder;
        _cancellation = cancellation;
        if (WallpaperLibrary.ResolveAsset(folder, Normalize(scene)) != null) return;

        string path = WallpaperLibrary.ResolveAsset(folder, "scene.pkg") ?? throw new InvalidDataException();
        _package = File.OpenRead(path);
        try
        {
            ReadIndex(_package);
        }
        catch
        {
            _package.Dispose();
            throw;
        }
    }

    private void ReadIndex(FileStream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        Span<byte> version = stackalloc byte[8];
        if (reader.ReadInt32() != version.Length) throw new InvalidDataException();
        stream.ReadExactly(version);
        if (!version.StartsWith("PKGV"u8) || version[4..].ContainsAnyExceptInRange((byte)'0', (byte)'9'))
            throw new InvalidDataException();
        ContainerVersion = Encoding.ASCII.GetString(version);

        int count = reader.ReadInt32();
        if (count is <= 0 or > 16384) throw new InvalidDataException();
        var utf8 = new UTF8Encoding(false, true);
        Span<byte> buffer = stackalloc byte[2048];
        for (int i = 0; i < count; i++)
        {
            _cancellation.ThrowIfCancellationRequested();
            int length = reader.ReadInt32();
            if (length <= 0 || length > buffer.Length || stream.Position > 4 * MiB)
                throw new InvalidDataException();
            stream.ReadExactly(buffer[..length]);
            string key = Normalize(utf8.GetString(buffer[..length]));
            if (!_entries.TryAdd(key, (reader.ReadUInt32(), reader.ReadUInt32())))
                throw new InvalidDataException();
        }

        // Offsets are relative to the end of the entire table, even in older PKGV versions.
        _dataStart = stream.Position;
        long available = stream.Length - _dataStart;
        foreach (var entry in _entries.Values)
            if ((long)entry.Offset + entry.Size > available) throw new InvalidDataException();
    }

    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    internal static string Normalize(string name)
    {
        if (name.Length is 0 or > 1024) throw new InvalidDataException();
        string path = name.Replace('\\', '/');
        int depth = 0;
        foreach (var range in path.AsSpan().Split('/'))
        {
            ReadOnlySpan<char> part = path.AsSpan(range);
            if (++depth > 32 || part.IsEmpty || part[^1] is ' ' or '.' ||
                part.IndexOfAny(InvalidNameChars) >= 0 || IsDeviceName(part))
                throw new InvalidDataException();
        }
        return path;
    }

    private static bool IsDeviceName(ReadOnlySpan<char> part)
    {
        int dot = part.IndexOf('.');
        if (dot >= 0) part = part[..dot].TrimEnd(' ');
        return part.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            (part.Length == 4 && "0123456789¹²³".Contains(part[3]) &&
             (part.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
              part.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)));
    }

    internal bool Contains(string name)
    {
        string key = Normalize(name);
        return _package != null ? _entries.ContainsKey(key) : WallpaperLibrary.ResolveAsset(_folder, key) != null;
    }

    internal JsonDocument? ReadJson(string name, bool scene = false)
    {
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        byte[]? data = Read(name, scene ? 8 * MiB : 512 * 1024, ref _metadataRemaining);
        if (data == null) return null;
        return ParseJson(data);
    }

    private static JsonDocument ParseJson(byte[] data)
    {
        int bom = data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        return JsonDocument.Parse(data.AsMemory(bom), new JsonDocumentOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, AllowDuplicateProperties = false
        });
    }

    internal byte[]? ReadTexture(string name, int limit = 128 * MiB) => Read(name, limit, ref _texturesRemaining);

    internal WallpaperPixels? TryReadStream(string name, int remainingPixels)
    {
        if (_package == null || !name.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)) return null;
        _cancellation.ThrowIfCancellationRequested();
        string path = Normalize(name);
        // A rejected layer releases its texture reservation. Keep its validated
        // seek plan local to this load so a later owner can reserve it again.
        if (_streams.TryGetValue(path, out var cached))
            return (long)cached.Width * cached.Height <= remainingPixels ? cached : null;
        if (_triedStream || _streams.Count >= WallpaperStreamPlan.MaxStreams ||
            !_entries.TryGetValue(path, out var entry) || entry.Size < 8 * MiB) return null;
        _package.Position = _dataStart + entry.Offset;
        // Charge even a malformed payload if validation has started. Different names in an
        // untrusted package may point to the same compressed bytes. A cheap miss is free.
        _triedStream = true;
        var pixels = WallpaperStreamPlan.TryCreate(_package, entry.Size, remainingPixels, _cancellation, ref _streamBudget);
        _triedStream = false;
        if (pixels != null) _streams.Add(path, pixels);
        return pixels;
    }

    private byte[]? Read(string name, int limit, ref int remaining)
    {
        _cancellation.ThrowIfCancellationRequested();
        string key = Normalize(name);
        if (_package != null)
        {
            if (!_entries.TryGetValue(key, out var entry)) return null;
            _package.Position = _dataStart + entry.Offset;
            return ReadBytes(_package, entry.Size, limit, ref remaining);
        }
        if (WallpaperLibrary.ResolveAsset(_folder, key) is not { } path) return null;
        using var file = File.OpenRead(path);
        return ReadBytes(file, file.Length, limit, ref remaining);
    }

    private byte[] ReadBytes(Stream stream, long size, int limit, ref int remaining)
    {
        if (size <= 0) throw new InvalidDataException();
        if (size > limit || size > remaining)
        {
            BudgetExceeded = true;
            throw new InvalidDataException();
        }
        remaining -= (int)size;
        byte[] data = GC.AllocateUninitializedArray<byte>((int)size);
        Span<byte> output = data;
        while (!output.IsEmpty)
        {
            _cancellation.ThrowIfCancellationRequested();
            int n = Math.Min(MiB, output.Length);
            stream.ReadExactly(output[..n]);
            output = output[n..];
        }
        return data;
    }

    public void Dispose()
    {
        _streams.Clear();
        _package?.Dispose();
    }
}
