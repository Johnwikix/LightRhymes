using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using WinExSpectrumTest.Manager;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Service.FoliaPlugins;

/// <summary>Persists multi-window active probes and content-hash quarantine entries atomically via source-generated JSON.</summary>
internal sealed class FoliaPluginQuarantineStore
{
    private readonly string _stateDirectory;
    private readonly string _probePath;
    private readonly string _quarantinePath;
    private readonly object _gate = new();
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private FoliaPluginProbeFile _activeProbes = new();
    private FoliaPluginQuarantineFile _quarantine = new();
    private bool _loaded;

    internal FoliaPluginQuarantineStore(string stateDirectory)
    {
        _stateDirectory = stateDirectory;
        _probePath = Path.Combine(stateDirectory, "active-probe.json");
        _quarantinePath = Path.Combine(stateDirectory, "quarantine.json");
    }

    internal IReadOnlyList<FoliaPluginQuarantineEntry> LoadAndCheckPreviousCrash()
    {
        var newlyQuarantined = new List<FoliaPluginQuarantineEntry>();
        lock (_gate)
        {
            LoadQuarantineLocked();
            var previousProbes = TryReadProbeFileLocked();
            if (previousProbes is { Probes.Count: > 0 })
            {
                bool sameLiveProcess = previousProbes.ProcessId > 0
                    && previousProbes.ProcessId != Environment.ProcessId
                    && IsProcessAlive(previousProbes.ProcessId);

                if (!sameLiveProcess)
                {
                    foreach (var probe in previousProbes.Probes)
                    {
                        if (string.IsNullOrEmpty(probe.PluginId) || string.IsNullOrEmpty(probe.ContentHash))
                            continue;
                        var entry = UpsertQuarantineLocked(probe.PluginId, probe.ContentHash,
                            "PreviousSessionCrash", probe.Phase);
                        newlyQuarantined.Add(entry);
                    }
                    SaveQuarantineLocked();
                    TryDeleteFile(_probePath);
                }
            }

            _activeProbes = new FoliaPluginProbeFile
            {
                SchemaVersion = 1,
                ProcessSessionId = _sessionId,
                ProcessId = Environment.ProcessId,
                Probes = []
            };
            _loaded = true;
        }
        return newlyQuarantined;
    }

    internal bool IsQuarantined(string pluginId, string contentHash, out FoliaPluginQuarantineEntry? entry)
    {
        lock (_gate)
        {
            if (!_loaded) LoadQuarantineLocked();
            for (int i = 0; i < _quarantine.Entries.Count; i++)
            {
                var item = _quarantine.Entries[i];
                if (string.Equals(item.PluginId, pluginId, StringComparison.Ordinal)
                    && string.Equals(item.ContentHash, contentHash, StringComparison.Ordinal))
                {
                    entry = item;
                    return true;
                }
            }
            entry = null;
            return false;
        }
    }

    internal bool TryPersistProbe(FoliaPluginProbeEntry probe)
    {
        lock (_gate)
        {
            _activeProbes.Probes.RemoveAll(p => string.Equals(p.ActivationId, probe.ActivationId, StringComparison.Ordinal));
            _activeProbes.Probes.Add(probe);
            return TrySaveProbesLocked();
        }
    }

    internal bool ClearProbe(string activationId)
    {
        lock (_gate)
        {
            int removed = _activeProbes.Probes.RemoveAll(p => string.Equals(p.ActivationId, activationId, StringComparison.Ordinal));
            if (removed == 0) return true;
            if (_activeProbes.Probes.Count == 0)
            {
                TryDeleteFile(_probePath);
                return true;
            }
            return TrySaveProbesLocked();
        }
    }

    internal void Quarantine(string pluginId, string contentHash, string reason, string phase, string? activationId = null)
    {
        lock (_gate)
        {
            if (!_loaded) LoadQuarantineLocked();
            UpsertQuarantineLocked(pluginId, contentHash, reason, phase);
            SaveQuarantineLocked();
            if (!string.IsNullOrEmpty(activationId))
            {
                _activeProbes.Probes.RemoveAll(p => string.Equals(p.ActivationId, activationId, StringComparison.Ordinal));
                if (_activeProbes.Probes.Count == 0) TryDeleteFile(_probePath);
                else TrySaveProbesLocked();
            }
        }
    }

    internal bool ClearQuarantine(string pluginId, string contentHash)
    {
        lock (_gate)
        {
            if (!_loaded) LoadQuarantineLocked();
            int removed = _quarantine.Entries.RemoveAll(e =>
                string.Equals(e.PluginId, pluginId, StringComparison.Ordinal)
                && string.Equals(e.ContentHash, contentHash, StringComparison.Ordinal));
            if (removed == 0) return false;
            SaveQuarantineLocked();
            return true;
        }
    }

    internal void ClearAllCurrentSessionProbes()
    {
        lock (_gate)
        {
            // Initialization can be refused when a plugin folder points outside the data directory.
            if (!_loaded && _activeProbes.Probes.Count == 0) return;
            _activeProbes.Probes.Clear();
            TryDeleteFile(_probePath);
        }
    }

    private FoliaPluginQuarantineEntry UpsertQuarantineLocked(string pluginId, string contentHash, string reason, string phase)
    {
        var existing = _quarantine.Entries.Find(e =>
            string.Equals(e.PluginId, pluginId, StringComparison.Ordinal)
            && string.Equals(e.ContentHash, contentHash, StringComparison.Ordinal));
        if (existing is not null)
        {
            existing.Reason = reason;
            existing.Phase = phase;
            existing.FailureCount++;
            existing.LastFailureUtc = DateTimeOffset.UtcNow;
            return existing;
        }
        var created = new FoliaPluginQuarantineEntry
        {
            PluginId = pluginId,
            ContentHash = contentHash,
            Reason = reason,
            Phase = phase,
            FailureCount = 1,
            LastFailureUtc = DateTimeOffset.UtcNow
        };
        _quarantine.Entries.Add(created);
        return created;
    }

    private void LoadQuarantineLocked()
    {
        _quarantine = new FoliaPluginQuarantineFile();
        try
        {
            if (!File.Exists(_quarantinePath)) return;
            using var fs = new FileStream(_quarantinePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length is 0 or > 1024 * 1024) return;
            var loaded = JsonSerializer.Deserialize(fs, SettingsJsonContext.Default.FoliaPluginQuarantineFile);
            if (loaded?.Entries is null) return;
            loaded.Entries.RemoveAll(e => e is null || string.IsNullOrEmpty(e.PluginId) || string.IsNullOrEmpty(e.ContentHash));
            _quarantine = loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Caught(ex, "Loading Folia plugin quarantine store");
        }
    }

    private FoliaPluginProbeFile? TryReadProbeFileLocked()
    {
        try
        {
            if (!File.Exists(_probePath)) return null;
            using var fs = new FileStream(_probePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length is 0 or > 256 * 1024) return null;
            var loaded = JsonSerializer.Deserialize(fs, SettingsJsonContext.Default.FoliaPluginProbeFile);
            loaded?.Probes?.RemoveAll(p => p is null);
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Caught(ex, "Reading Folia plugin active probe");
            return null;
        }
    }

    private bool TrySaveProbesLocked()
    {
        try
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(_activeProbes, SettingsJsonContext.Default.FoliaPluginProbeFile);
            WriteAtomic(_probePath, bytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Caught(ex, "Saving Folia plugin active probe");
            return false;
        }
    }

    private void SaveQuarantineLocked()
    {
        try
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(_quarantine, SettingsJsonContext.Default.FoliaPluginQuarantineFile);
            WriteAtomic(_quarantinePath, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Caught(ex, "Saving Folia plugin quarantine store");
        }
    }

    private void WriteAtomic(string destination, byte[] bytes)
    {
        Directory.CreateDirectory(_stateDirectory);
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(true);
            }
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Caught(ex);
        }
    }

    private static readonly string CurrentProcessName = GetCurrentProcessName();

    private static string GetCurrentProcessName()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            return proc.ProcessName;
        }
        catch
        {
            return "";
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited) return false;
            if (!string.IsNullOrEmpty(CurrentProcessName)
                && !string.Equals(proc.ProcessName, CurrentProcessName, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
