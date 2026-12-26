using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using static WinExSpectrumTest.Service.RayscapeScenes.RayscapePackage;

namespace WinExSpectrumTest.Service.SonicModes;

internal sealed record SonicQuarantineFile(int Version, SonicQuarantineEntry[] Entries);
internal sealed record SonicQuarantineEntry(string Id, string Hash, bool Activating, string Failure);

/// <summary>Only unfinished activations and failed content versions have a record.</summary>
internal sealed class SonicQuarantineStore(string directory)
{
    private const int MaxEntries = 512;
    private const int MaxBytes = 4 * 1024 * 1024;
    private readonly string _path = Path.Combine(directory, "quarantine.json");
    private readonly Dictionary<string, SonicQuarantineEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<long>> _activations = new(StringComparer.Ordinal);
    private long _nextActivation;
    private bool _dirty;
    private bool _loaded;
    private bool _exists;
    internal string? ReadError { get; private set; }
    internal bool RetryRead { get; private set; }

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
            if (RandomAccess.GetLength(file) is 0 or > MaxBytes) throw new InvalidDataException("Invalid Sonic quarantine size.");
            using var stream = new FileStream(file, FileAccess.Read);
            var state = JsonSerializer.Deserialize(stream, SonicManifestReader.Json.SonicQuarantineFile);
            if (state is not { Version: 1, Entries.Length: <= MaxEntries })
                throw new InvalidDataException("Unsupported or invalid Sonic quarantine file.");
            foreach (var entry in state.Entries)
            {
                if (entry == null || !SonicManifestReader.ValidId(entry.Id) || entry.Hash is not { Length: 64 }
                    || entry.Hash.Any(c => !char.IsAsciiHexDigitUpper(c)) || entry.Failure is not { Length: <= 1024 }
                    || entry.Activating != (entry.Failure.Length == 0)
                    || !_entries.TryAdd(entry.Hash, entry))
                    throw new InvalidDataException("Invalid Sonic quarantine entry.");
            }
        }
        catch (IOException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 2 or 3 })
        {
            // Only FILE_NOT_FOUND and PATH_NOT_FOUND prove that the store is absent.
            _exists = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // A refresh can recover from a transient read error without overwriting earlier failures.
            _entries.Clear();
            RetryRead = ex is IOException;
            ReadError = $"Cannot read quarantine.json. {ex.Message}";
            AppLog.Caught(ex, "Reading Sonic quarantine");
            return;
        }

        RetryRead = false;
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

    internal string Failure(SonicPackage package) =>
        _entries.TryGetValue(package.Hash, out var entry) && entry.Id == package.Manifest.Id
            ? entry.Failure : "";

    private SonicQuarantineEntry? EvictObsolete(SonicCatalog catalog)
    {
        if (_entries.Count < MaxEntries) return null;
        var evicted = _entries.Values.FirstOrDefault(item => !item.Activating && !catalog.RetainsHash(item.Hash)
            && (!catalog.TryGet(item.Id, out var entry)
                || (entry.Package?.Hash != item.Hash && entry.Fallback?.Hash != item.Hash)));
        if (evicted != null) _entries.Remove(evicted.Hash);
        return evicted;
    }

    private void MarkActivating(SonicPackage package, SonicCatalog catalog)
    {
        if (_entries.ContainsKey(package.Hash)) throw new IOException("Sonic version is quarantined.");
        var evicted = EvictObsolete(catalog);
        if (_entries.Count >= MaxEntries) throw new IOException("Sonic quarantine limit reached.");
        try
        {
            _entries.Add(package.Hash, new(package.Manifest.Id, package.Hash, true, ""));
            Save();
        }
        catch
        {
            _entries.Remove(package.Hash);
            if (evicted is not null) _entries.Add(evicted.Hash, evicted);
            throw;
        }
    }

    internal void Retry(SonicPackage package)
    {
        if (!_entries.Remove(package.Hash, out var old)) return;
        try { Save(); }
        catch
        {
            _entries.Add(package.Hash, old);
            throw;
        }
    }

    internal void Fail(SonicPackage package, string message, SonicCatalog catalog)
    {
        // A runtime failure may arrive after the activation marker has been cleared.
        if (!_entries.ContainsKey(package.Hash)) EvictObsolete(catalog);
        string reason = string.IsNullOrWhiteSpace(message) ? "Activation failed." : message.Length > 1024 ? message[..1024] : message;
        _entries[package.Hash] = new(package.Manifest.Id, package.Hash, false, reason);
        _activations.Remove(package.Hash);
        TrySave();
    }

    internal long Begin(SonicPackage package, SonicCatalog catalog)
    {
        // Multiple windows share the durable marker until the last activation ends.
        if (!_activations.TryGetValue(package.Hash, out var active))
        {
            MarkActivating(package, catalog);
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
        _entries.Remove(hash);
        TrySave();
    }

    internal void Close()
    {
        if (_activations.Count == 0 && !_dirty) return;
        foreach (string hash in _activations.Keys) _entries.Remove(hash);
        _activations.Clear();
        TrySave();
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
        if (!_loaded) throw new IOException(ReadError ?? "Sonic quarantine is unavailable.");
        if (_entries.Count > MaxEntries) throw new IOException("Sonic quarantine limit reached.");
        using var app = SonicDirectoryScanner.PinAppRoot(directory);
        string parent = Path.GetDirectoryName(directory)!;
        Directory.CreateDirectory(parent);
        using var settings = OpenWithoutLinks(parent, directory: true, allowChildRename: true);
        Directory.CreateDirectory(directory);
        // Windows needs write sharing on the containing directory for the atomic rename.
        using var root = OpenWithoutLinks(directory, directory: true, allowChildRename: true);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new SonicQuarantineFile(1, [.. _entries.Values]),
            SonicManifestReader.Json.SonicQuarantineFile);
        if (bytes.Length > MaxBytes) throw new IOException("Sonic quarantine file is too large.");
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
            catch (Exception ex) { AppLog.Caught(ex, "Removing temporary Sonic quarantine file"); }
            throw;
        }
    }
}
