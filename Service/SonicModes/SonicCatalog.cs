using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using static WinExSpectrumTest.Service.RayscapeScenes.RayscapePackage;

namespace WinExSpectrumTest.Service.SonicModes;

internal sealed class SonicCatalog
{
    internal static readonly SonicCatalog Empty = new([]);
    private readonly Dictionary<string, SonicEntry> _entries = new(StringComparer.Ordinal);
    internal IReadOnlyList<SonicEntry> Entries { get; }

    private readonly HashSet<SonicPackage> _retained;
    internal IEnumerable<SonicPackage> RetainedVersions => _retained;

    internal SonicCatalog(SonicEntry[] entries, HashSet<SonicPackage>? retained = null)
    {
        _retained = retained ?? new(ReferenceEqualityComparer.Instance);
        Entries = Array.AsReadOnly(entries);
        foreach (var entry in entries)
            if (entry.Id.Length > 0) _entries.TryAdd(entry.Id, entry);
    }

    // Editors see the candidate on disk. Renderers can keep using an explicitly trusted
    // in-memory snapshot if the candidate is incomplete, awaiting consent or quarantined.
    internal bool TryGet(string? id, [NotNullWhen(true)] out SonicEntry? entry) =>
        _entries.TryGetValue(id ?? "", out entry);

    internal bool TryGetReady(string? id, [NotNullWhen(true)] out SonicPackage? package)
    {
        TryGet(id, out var entry);
        package = entry?.Ready == true ? entry.Package : entry?.Fallback;
        return package != null;
    }

    internal bool RetainsHash(string hash) => _retained.Any(p => p.Hash == hash);

    internal bool SameRetained(HashSet<SonicPackage> retained) => _retained.SetEquals(retained);

    // A leased previous version may finish on another window, but cannot be selected again.
    internal bool IsAuthorized(SonicPackage package) =>
        TryGet(package.Manifest.Id, out var entry)
        && ((entry.Ready && ReferenceEquals(entry.Package, package)) || ReferenceEquals(entry.Fallback, package)
            || _retained.Contains(package));
}

/// <summary>Only referenced files are loaded. Compilation and execution never reopen package paths.</summary>
internal static class SonicDirectoryScanner
{
    private const int MaxPackages = 128;
    private const int MaxInputBytes = 128 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static SafeFileHandle PinAppRoot(string category)
    {
        // The user's Documents folder can legitimately be redirected. LightRhymes itself cannot.
        string app = Path.GetDirectoryName(Path.GetDirectoryName(category)!)!;
        Directory.CreateDirectory(app);
        return OpenWithoutLinks(app, directory: true);
    }

    internal static SonicEntry[] Scan(string root, SonicCatalog previous, HashSet<string>? changed,
        CancellationToken token, out bool retry)
    {
        retry = false;
        // Pin both parent directories through the complete scan, including enumeration.
        using var plugins = OpenWithoutLinks(Path.GetDirectoryName(root)!, directory: true);
        using var category = OpenWithoutLinks(root, directory: true);
        var paths = Directory.EnumerateDirectories(root)
            .Where(static p => !Path.GetFileName(p).StartsWith('.')).Take(MaxPackages + 1).ToArray();
        if (paths.Length > MaxPackages)
            throw new InvalidDataException($"Expected at most {MaxPackages} Sonic packages.");
        Array.Sort(paths, StringComparer.Ordinal);
        var entries = new SonicEntry[paths.Length];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        int remaining = MaxInputBytes;
        for (int i = 0; i < paths.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            string path = paths[i];
            var old = previous.Entries.FirstOrDefault(e => e.DirectoryPath == path);
            string id = old?.Id ?? "";
            try
            {
                if (path.EndsWith('.') || path.EndsWith(' '))
                    throw new InvalidDataException("Ambiguous package directory name.");
                using var directory = OpenWithoutLinks(path, directory: true);
                SonicPackage package;
                if (old?.Package is { } cached && changed is not null && !changed.Contains(path))
                {
                    package = cached;
                    remaining -= package.InputBytes;
                    if (remaining < 0) throw new InvalidDataException("Catalog exceeds 128 MiB.");
                }
                else
                {
                    package = ReadPackage(path, ref id, ref remaining, token);
                    if (package.Hash == old?.Package?.Hash) package = old.Package;
                    else if (package.Hash == old?.Fallback?.Hash) package = old.Fallback;
                }
                entries[i] = new(id, package.Manifest.Name, path, package, false, false, "");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or ArgumentException)
            {
                retry |= ex is IOException;
                string error = ex is JsonException ? $"manifest.json — {ex.Message}" : ex.Message;
                entries[i] = new(id, Path.GetFileName(path), path, null, false, false, error);
            }
            if (id.Length > 0 && !ids.Add(id)) duplicates.Add(id);
        }

        for (int i = 0; i < entries.Length; ++i)
        {
            var e = entries[i];
            if (duplicates.Contains(e.Id))
                entries[i] = e with { Id = "", Package = null, Diagnostic = $"Duplicate Sonic id '{e.Id}'." };
        }
        return entries;
    }

    private static SonicPackage ReadPackage(string path, ref string id, ref int remaining, CancellationToken token)
    {
        // Hash ordered, fixed-size file digests. Raw manifest bytes bind names, slots and order.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int before = remaining;
        var m = SonicManifestReader.Read(ReadFile(path, "manifest.json", 64 * 1024, hash, ref remaining, token));
        id = m.Id;
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        var data = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var pass in m.Passes)
        {
            if (sources.ContainsKey(pass.File)) continue;
            var bytes = ReadFile(path, pass.File, 256 * 1024, hash, ref remaining, token);
            string source = ReadText(bytes, pass.File);
            if (source.Contains('#'))
                throw new InvalidDataException($"{pass.File}: preprocessor directives (including #include) are unsupported.");
            sources.Add(pass.File, source);
        }
        foreach (var texture in m.Textures)
        {
            if (texture.Source is not { } file) continue;
            int size = texture.Width * texture.Height * 16;
            if (!data.TryGetValue(file, out var bytes))
            {
                bytes = ReadFile(path, file, size, hash, ref remaining, token);
                foreach (float value in MemoryMarshal.Cast<byte, float>(bytes))
                    if (!float.IsFinite(value)) throw new InvalidDataException($"{file}: non-finite component.");
                data.Add(file, bytes);
            }
            if (bytes.Length != size) throw new InvalidDataException($"{file}: expected {size} bytes of float4 data.");
        }
        byte[]? script = null;
        if (m.Script is { } js)
        {
            script = ReadFile(path, js, 128 * 1024, hash, ref remaining, token);
            _ = ReadText(script, js);
            if (script.AsSpan().StartsWith(Encoding.UTF8.Preamble)) script = script[Encoding.UTF8.Preamble.Length..];
        }
        return new(m, Convert.ToHexString(hash.GetHashAndReset()), sources, data, script) { InputBytes = before - remaining };
    }

    private static string ReadText(byte[] bytes, string name)
    {
        var span = bytes.AsSpan();
        if (span.StartsWith(Encoding.UTF8.Preamble)) span = span[Encoding.UTF8.Preamble.Length..];
        if (span.IsEmpty || span.Contains((byte)0))
            throw new InvalidDataException($"{name}: expected nonempty UTF-8 without null characters.");
        return Utf8.GetString(span);
    }

    private static byte[] ReadFile(string path, string name, int max, IncrementalHash hash,
        ref int remaining, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var handle = OpenWithoutLinks(Path.Combine(path, name), directory: false);
        long length = RandomAccess.GetLength(handle);
        if (length < 1 || length > max) throw new InvalidDataException($"{name}: expected 1 to {max} bytes.");
        if (length > remaining) throw new InvalidDataException("Catalog exceeds 128 MiB.");
        remaining -= (int)length;
        var bytes = new byte[(int)length];
        using var stream = new FileStream(handle, FileAccess.Read);
        for (int offset = 0; offset < bytes.Length; offset += 65536)
        {
            token.ThrowIfCancellationRequested();
            stream.ReadExactly(bytes.AsSpan(offset, Math.Min(65536, bytes.Length - offset)));
        }
        hash.AppendData(SHA256.HashData(bytes));
        return bytes;
    }
}
