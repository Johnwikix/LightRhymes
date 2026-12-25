using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using static WinExSpectrumTest.Service.RayscapeScenes.RayscapePackage;

namespace WinExSpectrumTest.Service.SonicModes;

internal sealed record SonicTrustState(int Version, SonicPermission[] Entries);
internal sealed record SonicPermission(string Id, string Hash, bool Trusted, bool Activating, string Failure);

/// <summary>Worker-owned. A single replacement commits trust, crash probes and quarantine together.</summary>
internal sealed class SonicTrustStore(string directory)
{
    private const int MaxEntries = 512;
    private const int MaxBytes = 4 * 1024 * 1024;
    private readonly string _path = Path.Combine(directory, "permissions.json");
    private readonly Dictionary<string, SonicPermission> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<long>> _activations = new(StringComparer.Ordinal);
    private long _nextActivation;
    private bool _dirty;
    private bool _loaded;
    private bool _exists;
    internal string? ReadError { get; private set; }

    internal void Load()
    {
        // Never reinterpret this process's active probes as a previous-session crash.
        if (_loaded) return;
        try
        {
            using var app = SonicDirectoryScanner.PinAppRoot(directory);
            using var settings = OpenWithoutLinks(Path.GetDirectoryName(directory)!, directory: true, allowChildRename: true);
            using var root = OpenWithoutLinks(directory, directory: true);
            using var file = OpenWithoutLinks(_path, directory: false);
            _exists = true;
            if (RandomAccess.GetLength(file) is 0 or > MaxBytes) throw new InvalidDataException("Invalid Sonic permissions size.");
            using var stream = new FileStream(file, FileAccess.Read);
            var state = JsonSerializer.Deserialize(stream, SonicManifestReader.Json.SonicTrustState);
            if (state is not { Version: 1, Entries.Length: <= MaxEntries })
                throw new InvalidDataException("Unsupported or invalid Sonic permissions.");
            foreach (var entry in state.Entries)
            {
                if (entry == null || !SonicManifestReader.ValidId(entry.Id) || entry.Hash is not { Length: 64 }
                    || entry.Hash.Any(c => !char.IsAsciiHexDigitUpper(c)) || entry.Failure is not { Length: <= 1024 }
                    || !_entries.TryAdd(entry.Hash, entry))
                    throw new InvalidDataException("Invalid Sonic permission.");
            }
        }
        catch (IOException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 2 or 3 })
        {
            // Only FILE_NOT_FOUND and PATH_NOT_FOUND prove that the store is absent.
            _exists = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // Never infer trust from a preset, a package field or a partially read store.
            _entries.Clear();
            ReadError = $"Cannot read permissions.json. {ex.Message}";
            AppLog.Caught(ex, "Reading Sonic permissions");
            return;
        }

        ReadError = null;
        _loaded = true;
        bool recovered = false;
        foreach (var entry in _entries.Values)
        {
            if (!entry.Activating) continue;
            _entries[entry.Hash] = entry with { Activating = false, Failure = "Previous session exited during activation." };
            recovered = true;
        }
        if (recovered) TrySave();
    }

    internal SonicPermission Get(SonicPackage package) =>
        _entries.TryGetValue(package.Hash, out var entry) && entry.Id == package.Manifest.Id
            ? entry : new(package.Manifest.Id, package.Hash, false, false, "");

    internal void Authorize(SonicPackage package, SonicCatalog catalog)
    {
        // Prune only absent content. Forgotten versions must be explicitly authorized again.
        SonicPermission? evicted = null;
        if (_entries.Count >= MaxEntries && !_entries.ContainsKey(package.Hash))
        {
            evicted = _entries.Values.FirstOrDefault(item => !item.Activating && !catalog.RetainsHash(item.Hash)
                && (!catalog.TryGet(item.Id, out var entry)
                    || (entry.Package?.Hash != item.Hash && entry.Fallback?.Hash != item.Hash)));
            if (evicted is null) throw new IOException("Sonic permissions limit reached.");
            _entries.Remove(evicted.Hash);
        }
        try { Commit(Get(package) with { Trusted = true }); }
        catch
        {
            if (evicted is not null) _entries.Add(evicted.Hash, evicted);
            throw;
        }
    }

    internal bool Revoke(string id, string hash)
    {
        if (!_entries.TryGetValue(hash, out var entry) || entry.Id != id || !entry.Trusted) return false;
        Commit(entry with { Trusted = false });
        return true;
    }

    internal void Retry(SonicPackage package) =>
        Commit(Get(package) with { Failure = "" });

    internal void Fail(SonicPackage package, string message)
    {
        _entries[package.Hash] = Get(package) with
        {
            Failure = string.IsNullOrWhiteSpace(message) ? "Activation failed." : message.Length > 1024 ? message[..1024] : message,
            Activating = false
        };
        _activations.Remove(package.Hash);
        TrySave();
    }

    internal long Begin(SonicPackage package)
    {
        // Multiple windows share the durable marker until the last activation ends.
        if (!_activations.TryGetValue(package.Hash, out var active))
        {
            Commit(Get(package) with { Activating = true });
            _activations.Add(package.Hash, active = []);
        }
        long id = ++_nextActivation;
        active.Add(id);
        return id;
    }

    internal void End(string hash, long id)
    {
        if (!_activations.TryGetValue(hash, out var active) || !active.Remove(id) || active.Count != 0) return;
        _activations.Remove(hash);
        _entries[hash] = _entries[hash] with { Activating = false };
        TrySave();
    }

    internal void Close()
    {
        if (_activations.Count == 0 && !_dirty) return;
        foreach (string hash in _activations.Keys)
            _entries[hash] = _entries[hash] with { Activating = false };
        _activations.Clear();
        TrySave();
    }

    private void Commit(SonicPermission next)
    {
        var old = _entries.GetValueOrDefault(next.Hash);
        if (old == next) return;
        if (!next.Trusted && !next.Activating && next.Failure.Length == 0)
            _entries.Remove(next.Hash);
        else _entries[next.Hash] = next;
        try { Save(); }
        catch
        {
            if (old == null) _entries.Remove(next.Hash);
            else _entries[next.Hash] = old;
            throw;
        }
    }

    private void TrySave()
    {
        try { Save(); }
        catch (Exception ex)
        {
            _dirty = true;
            AppLog.Caught(ex, "Saving Sonic activation state");
        }
    }

    private void Save()
    {
        if (!_loaded) throw new IOException(ReadError ?? "Sonic permissions are unavailable.");
        using var app = SonicDirectoryScanner.PinAppRoot(directory);
        string parent = Path.GetDirectoryName(directory)!;
        Directory.CreateDirectory(parent);
        using var settings = OpenWithoutLinks(parent, directory: true, allowChildRename: true);
        Directory.CreateDirectory(directory);
        // Windows needs write sharing on the containing directory for the atomic rename.
        using var root = OpenWithoutLinks(directory, directory: true, allowChildRename: true);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new SonicTrustState(1, [.. _entries.Values]),
            SonicManifestReader.Json.SonicTrustState);
        if (bytes.Length > MaxBytes) throw new IOException("Sonic permissions file is too large.");
        string temp = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(true);
            }
            File.Move(temp, _path, overwrite: _exists);
            _exists = true;
            _dirty = false;
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) { AppLog.Caught(ex, "Removing temporary Sonic permissions"); }
            throw;
        }
    }
}
