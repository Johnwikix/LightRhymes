using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Service.FoliaPlugins;

namespace WinExSpectrumTest.Service.RayscapeScenes;

/// <summary>Serializes discovery, probe writes and quarantine changes off the UI and render threads.</summary>
internal sealed class RayscapeSceneService : IAsyncDisposable
{
    internal static RayscapeSceneService Shared { get; } = new(UserDataPaths.RayscapeScenesDirectory,
        Path.Combine(UserDataPaths.SettingsDirectory, "RayscapeScenes"));

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<Action> _commands = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RayscapeDirectoryScanner _scanner = new();
    private readonly FoliaPluginQuarantineStore _store;
    private readonly HashSet<RayscapeActivation> _active = [];
    private readonly Timer _debounce;
    private FileSystemWatcher? _watcher;
    private HashSet<string> _changes = new(StringComparer.OrdinalIgnoreCase);
    private bool _restartWatcher;
    private bool _scanQueued;
    private int _retries;
    private Task? _worker;
    private RayscapeSceneCatalog _catalog = RayscapeSceneCatalog.Empty;

    internal string RootDirectory { get; }
    internal RayscapeSceneCatalog Current => Volatile.Read(ref _catalog);
    internal event Action<RayscapeSceneCatalog>? CatalogChanged;

    internal RayscapeSceneService(string rootDirectory, string stateDirectory)
    {
        RootDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        _store = new(stateDirectory);
        _debounce = new Timer(OnDebounced);
    }

    internal Task InitializeAsync(CancellationToken token = default)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return Task.CompletedTask;
            _worker ??= Task.Run(WorkerAsync);
            return _initialized.Task.WaitAsync(token);
        }
    }

    internal Task RefreshAsync(CancellationToken token = default) =>
        ExecuteAsync(() =>
        {
            // The directory itself may have been replaced since the last watch was attached.
            RestartWatcher();
            Scan(null);
            return true;
        }, token);

    internal Task RecheckAsync(RayscapeSceneDefinition scene, CancellationToken token) =>
        ExecuteAsync(() =>
        {
            // An exporter replaced or locked the model between discovery and activation.
            if (Current.TryGet(scene.Id, out var current) && ReferenceEquals(scene, current))
                Scan(new(StringComparer.OrdinalIgnoreCase) { scene.DirectoryPath });
            return true;
        }, token);

    internal Task RetryAsync(string id, string contentHash, CancellationToken token = default) =>
        ExecuteAsync(() =>
        {
            if (Current.TryGet(id, out var scene) && scene.ContentHash == contentHash && scene.IsQuarantined)
            {
                // Late callbacks from a different window must not quarantine the retry.
                _active.RemoveWhere(a =>
                {
                    if (a.Scene.Id != id || a.Scene.ContentHash != contentHash) return false;
                    ClearProbe(a.ActivationId);
                    return true;
                });
                _scanner.Invalidate(scene);
                _store.ClearQuarantine(id, contentHash);
            }
            Scan(new(StringComparer.OrdinalIgnoreCase));
            return true;
        }, token);

    internal void OpenDirectory()
    {
        try
        {
            Directory.CreateDirectory(RootDirectory);
            RayscapePackage.CheckDirectory(RootDirectory);
            Process.Start(new ProcessStartInfo(RootDirectory) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) { AppLog.Caught(ex, "Opening RayscapeScenes directory"); }
    }

    internal Task<RayscapeActivation> BeginActivationAsync(RayscapeSceneDefinition scene, CancellationToken token = default) =>
        ExecuteAsync(() =>
        {
            if (!scene.IsReady || !Current.TryGet(scene.Id, out var now) || !ReferenceEquals(now, scene))
                throw new OperationCanceledException("The requested scene is no longer available.");

            var activation = new RayscapeActivation(this, scene);
            var probe = new FoliaPluginProbeEntry
            {
                ActivationId = activation.ActivationId,
                PluginId = scene.Id,
                ContentHash = scene.ContentHash,
                Phase = "rayscape",
                StartedUtc = DateTimeOffset.UtcNow
            };
            if (!_store.TryPersistProbe(probe))
            {
                const string error = "Could not save the scene activation probe.";
                Quarantine(activation, error);
                throw new IOException(error);
            }
            if (token.IsCancellationRequested || _stop.IsCancellationRequested)
            {
                ClearProbe(activation.ActivationId);
                throw new OperationCanceledException();
            }
            _active.Add(activation);
            return activation;
        }, token);

    internal void ClearProbe(string activationId) => _store.ClearProbe(activationId);

    internal void EndActivation(RayscapeActivation activation, string? reason) => Enqueue(() =>
    {
        if (_active.Remove(activation) && reason is not null)
            Quarantine(activation, reason);
        else
            ClearProbe(activation.ActivationId);
    });

    private void Quarantine(RayscapeActivation activation, string reason)
    {
        var scene = activation.Scene;
        _store.Quarantine(scene.Id, scene.ContentHash, reason.Length > 1024 ? reason[..1024] : reason,
            "rayscape", activation.ActivationId);
        Publish();
    }

    internal bool Enqueue(Action action) => _commands.Writer.TryWrite(action);

    private async Task<T> ExecuteAsync<T>(Func<T> work, CancellationToken token)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A canceled preparation must not wait behind an unrelated large catalog scan.
        // Once work starts, only the command may complete the result: it can own a durable probe.
        using var queued = token.Register(() => result.TrySetCanceled(token));
        if (!Enqueue(() =>
        {
            try
            {
                queued.Unregister();
                _stop.Token.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                result.TrySetResult(work());
            }
            catch (OperationCanceledException ex) { result.TrySetCanceled(ex.CancellationToken); }
            catch (Exception ex) { result.TrySetException(ex); }
        }))
            throw new OperationCanceledException("Scene service stopped.");
        return await result.Task.ConfigureAwait(false);
    }

    private async Task WorkerAsync()
    {
        try
        {
            _store.LoadAndCheckPreviousCrash();
            Scan(null);
            _initialized.TrySetResult();
            await foreach (var command in _commands.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try { command(); }
                catch (Exception ex) { AppLog.Caught(ex, "Rayscape scene worker"); }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            _initialized.TrySetCanceled(_stop.Token);
        }
        catch (Exception ex)
        {
            _initialized.TrySetException(ex);
            AppLog.Caught(ex, "Initializing Rayscape scene service");
        }
        finally
        {
            _commands.Writer.TryComplete();
            _watcher?.Dispose();
            _active.Clear();
            _store.ClearAllCurrentSessionProbes();
        }
    }

    private void Publish()
    {
        var resolved = _scanner.Resolve(_store, Current);
        if (ReferenceEquals(resolved, Current) || _stop.IsCancellationRequested) return;
        Volatile.Write(ref _catalog, resolved);
        if (CatalogChanged is not { } subscribers) return;
        foreach (Action<RayscapeSceneCatalog> handler in subscribers.GetInvocationList())
        {
            try { handler(resolved); }
            catch (Exception ex) { AppLog.Caught(ex, "Rayscape catalog subscriber"); }
        }
    }

    private void Scan(HashSet<string>? changedFiles)
    {
        _stop.Token.ThrowIfCancellationRequested();
        bool retry;
        try
        {
            Directory.CreateDirectory(RootDirectory);
            RayscapePackage.CheckDirectory(RootDirectory);
            StartWatcher();
            _scanner.Scan(RootDirectory, changedFiles, _stop.Token);
            retry = _scanner.HasSharingErrors || _watcher is null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _scanner.DirectoryError(RootDirectory, ex);
            retry = ex is IOException or UnauthorizedAccessException;
        }
        Publish();
        lock (_gate)
        {
            if (!retry) _retries = 0;
            else if (!_stop.IsCancellationRequested && _retries < 3)
                _debounce.Change(300 << _retries++, Timeout.Infinite);
        }
    }

    private void StartWatcher()
    {
        if (_watcher is not null) return;
        try
        {
            _watcher = new FileSystemWatcher(RootDirectory)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                    | NotifyFilters.Size | NotifyFilters.Attributes
            };
            _watcher.Created += OnChange;
            _watcher.Deleted += OnChange;
            _watcher.Changed += OnChange;
            _watcher.Renamed += OnChange;
            _watcher.Error += OnError;
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            _watcher?.Dispose();
            _watcher = null;
            AppLog.Caught(ex, "Watching RayscapeScenes directory");
        }
    }

    private void OnChange(object sender, FileSystemEventArgs e)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            bool relevant = MarkChanged(e.FullPath, e.ChangeType);
            if (e is RenamedEventArgs renamed) relevant |= MarkChanged(renamed.OldFullPath, e.ChangeType);
            if (!relevant) return;
            _retries = 0;
            _debounce.Change(300, Timeout.Infinite);
        }
    }

    private bool MarkChanged(string path, WatcherChangeTypes change)
    {
        if (_restartWatcher) return false;
        string? parent = Path.GetDirectoryName(path);
        if (string.Equals(parent, RootDirectory, StringComparison.OrdinalIgnoreCase))
        {
            // Directory last-write events accompany every file replacement. Only invalidate on a real move.
            if (change == WatcherChangeTypes.Changed || Path.GetFileName(path).StartsWith('.')) return false;
        }
        else
        {
            if (parent is null || !string.Equals(Path.GetDirectoryName(parent), RootDirectory, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(parent).StartsWith('.')) return false;
            string name = Path.GetFileName(path);
            if (!name.Equals(RayscapePackage.Manifest, StringComparison.OrdinalIgnoreCase)
                && !name.Equals(RayscapePackage.Geometry, StringComparison.OrdinalIgnoreCase)
                && !name.Equals(RayscapePackage.Script, StringComparison.OrdinalIgnoreCase)
                && !name.Equals(RayscapePackage.Preview, StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (_changes.Count >= 1024) _restartWatcher = true;
        else _changes.Add(path);
        return true;
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            _restartWatcher = true;
            _debounce.Change(300, Timeout.Infinite);
        }
    }

    private void OnDebounced(object? state)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || _scanQueued) return;
            _scanQueued = Enqueue(ScanChanges);
        }
    }

    private void ScanChanges()
    {
        HashSet<string>? files;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            files = _restartWatcher ? null : _changes;
            _restartWatcher = false;
            _changes = new(StringComparer.OrdinalIgnoreCase);
            _scanQueued = false;
        }
        if (files is null) RestartWatcher();
        Scan(files);
    }

    private void RestartWatcher()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_stop.IsCancellationRequested)
            {
                _stop.Cancel();
                _debounce.Dispose();
                _commands.Writer.TryComplete();
            }
            return new(_worker ?? Task.CompletedTask);
        }
    }
}
