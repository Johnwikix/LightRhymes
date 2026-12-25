using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace WinExSpectrumTest.Service.SonicModes;

/// <summary>One worker owns the directory snapshot, permissions, activation probes and healthy versions for all windows.</summary>
internal sealed class SonicModeService : IAsyncDisposable
{
    internal static SonicModeService Shared { get; } = new(UserDataPaths.SonicModesDirectory,
        Path.Combine(UserDataPaths.SettingsDirectory, "SonicModes"));

    private readonly string _root;
    private readonly SonicTrustStore _store;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<Action> _commands = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly Lock _gate = new();
    private readonly Timer _debounce;
    private FileSystemWatcher? _watcher;
    private HashSet<string> _changed = new(StringComparer.OrdinalIgnoreCase);
    private bool _restartWatcher;
    private bool _queued;
    private int _retries;
    private Task? _worker;

    private readonly Dictionary<string, SonicPackage> _healthy = new(StringComparer.Ordinal);
    private readonly Dictionary<SonicPackage, int> _leases = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, RuntimeDiagnostic> _diagnostics = new(ReferenceEqualityComparer.Instance);
    private SonicEntry[] _candidates = [];
    private SonicCatalog _catalog = SonicCatalog.Empty;
    internal SonicCatalog Current => Volatile.Read(ref _catalog);
    internal event Action<SonicCatalog>? CatalogChanged;

    internal SonicModeService(string rootDirectory, string stateDirectory)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        _store = new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDirectory)));
        _debounce = new Timer(QueueScan);
    }

    internal Task InitializeAsync()
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return Task.FromCanceled(_stop.Token);
            _worker ??= Task.Run(WorkerAsync);
            return _initialized.Task;
        }
    }

    internal Task RefreshAsync() => ExecuteAsync(() =>
    {
        Scan(null);
        return true;
    });

    internal void OpenDirectory()
    {
        try
        {
            using var app = SonicDirectoryScanner.PinAppRoot(_root);
            UserDataPaths.EnsurePluginDirectory(_root);
            Process.Start(new ProcessStartInfo(_root) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) { AppLog.Caught(ex, "Opening SonicModes directory"); }
    }

    internal Task<bool> TrustAsync(string id, string hash, bool trusted) => ExecuteAsync(() =>
    {
        Current.TryGet(id, out var entry);
        if (trusted)
        {
            if (entry?.Package?.Hash != hash) return false;
            _store.Authorize(entry.Package, Current);
        }
        else
        {
            // A hot edit may race a click. Always revoke the exact version shown to the user.
            if (!_store.Revoke(id, hash)) return false;
            if (_healthy.GetValueOrDefault(id)?.Hash == hash) _healthy.Remove(id);
            if (entry?.Package?.Hash == hash) Retire(entry.Package);
        }
        Publish();
        return true;
    });

    internal Task<bool> RetryAsync(string id, string hash) => ExecuteAsync(() =>
    {
        if (!Current.TryGet(id, out var entry) || !entry.Trusted || !entry.Quarantined || entry.Package?.Hash != hash) return false;
        _store.Retry(entry.Package);
        Retire(entry.Package);
        Publish();
        return true;
    });

    private void Retire(SonicPackage package)
    {
        for (int i = 0; i < _candidates.Length; i++)
        {
            if (!ReferenceEquals(_candidates[i].Package, package)) continue;
            _candidates[i] = _candidates[i] with { Package = package with { } };
            break;
        }
    }

    internal Task<IDisposable> BeginActivationAsync(SonicPackage package, CancellationToken token) =>
        ExecuteAsync<IDisposable>(() =>
        {
            if (!Current.TryGetReady(package.Manifest.Id, out var selected) || !ReferenceEquals(selected, package))
                throw new OperationCanceledException("Sonic version no longer authorized.");
            long id;
            try { id = _store.Begin(package); }
            catch (Exception ex)
            {
                Fail(package, $"Cannot persist Sonic activation probe. {ex.Message}");
                throw;
            }
            if (token.IsCancellationRequested || _stop.IsCancellationRequested)
            {
                _store.End(package.Hash, id);
                throw new OperationCanceledException();
            }
            _leases[package] = _leases.GetValueOrDefault(package) + 1;
            return new Activation(this, package, id);
        }, token);

    // Confirming a first frame ends just the crash probe. The rendering window
    // retains its version until it disposes this lease at the drained switch.
    private sealed class Activation(SonicModeService service, SonicPackage package, long id) : IDisposable
    {
        private int _ended;
        internal void Confirm() => service._store.End(package.Hash, id);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
                service._commands.Writer.TryWrite(() =>
                {
                    Confirm();
                    service.Release(package);
                });
        }
    }

    private void Release(SonicPackage package)
    {
        if (!_leases.TryGetValue(package, out int count)) return;
        if (count > 1)
        {
            _leases[package] = count - 1;
            return;
        }
        _leases.Remove(package);
        if (Current.RetainsHash(package.Hash)) Publish();
    }

    internal void MarkHealthy(SonicPackage package, IDisposable? activation = null) => _commands.Writer.TryWrite(() =>
    {
        if (activation is Activation lease) lease.Confirm();
        string id = package.Manifest.Id;
        if (!Current.TryGet(id, out var entry) || !entry.Ready || !ReferenceEquals(entry.Package, package)) return;
        _healthy[id] = package;
        if (entry.Fallback is not null) Publish();
    });

    internal void ReportFailure(SonicPackage package, string diagnostic) =>
        _commands.Writer.TryWrite(() => Fail(package, diagnostic));

    // Resource pressure belongs to one window and must not revoke a package in other windows.
    private sealed record RuntimeDiagnostic(SonicSelection Selection, string Message)
    {
        internal bool Affects(SonicPackage package)
        {
            if (ReferenceEquals(Selection.Scene?.Package, package)) return true;
            foreach (var layer in Selection.Layers)
                if (ReferenceEquals(layer.Package, package)) return true;
            return false;
        }
    }

    internal void ReportDiagnostic(object owner, SonicSelection selection, string message) =>
        _commands.Writer.TryWrite(() =>
        {
            _diagnostics[owner] = new(selection, message.Length > 1024 ? message[..1024] : message);
            Publish();
        });

    internal void ClearDiagnostic(object owner) => _commands.Writer.TryWrite(() =>
    {
        if (_diagnostics.Remove(owner)) Publish();
    });

    private void Fail(SonicPackage package, string diagnostic)
    {
        if (!Current.IsAuthorized(package)) return;
        _store.Fail(package, diagnostic);
        if (_healthy.GetValueOrDefault(package.Manifest.Id)?.Hash == package.Hash)
            _healthy.Remove(package.Manifest.Id);
        Publish();
    }

    private async Task<T> ExecuteAsync<T>(Func<T> work, CancellationToken token = default)
    {
        await InitializeAsync().WaitAsync(token).ConfigureAwait(false);
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Cancellation may remove a queued request. Once begun, the worker owns any durable probe.
        using var registration = token.Register(() => result.TrySetCanceled(token));
        if (!_commands.Writer.TryWrite(() =>
        {
            try
            {
                registration.Unregister();
                _stop.Token.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                result.TrySetResult(work());
            }
            catch (OperationCanceledException ex) { result.TrySetCanceled(ex.CancellationToken); }
            catch (Exception ex) { result.TrySetException(ex); }
        })) throw new OperationCanceledException("Sonic service closed.");
        return await result.Task.ConfigureAwait(false);
    }

    private async Task WorkerAsync()
    {
        try
        {
            Scan(null);
            _initialized.TrySetResult();
            await foreach (var command in _commands.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try { command(); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
                catch (Exception ex) { AppLog.Caught(ex, "Sonic catalog command"); }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            _initialized.TrySetCanceled(_stop.Token);
        }
        catch (Exception ex)
        {
            _initialized.TrySetException(ex);
            AppLog.Caught(ex, "Sonic catalog worker");
        }
        finally
        {
            _commands.Writer.TryComplete();
            _watcher?.Dispose();
            _store.Close();
            _healthy.Clear();
            _leases.Clear();
            _diagnostics.Clear();
            _candidates = [];
            Volatile.Write(ref _catalog, SonicCatalog.Empty);
        }
    }

    private void Scan(HashSet<string>? changed)
    {
        _stop.Token.ThrowIfCancellationRequested();
        bool retry;
        try
        {
            _store.Load();
            using var app = SonicDirectoryScanner.PinAppRoot(_root);
            UserDataPaths.EnsurePluginDirectory(_root);
            if (_watcher is null) changed = null;
            if (changed is null) StartWatcher();
            _candidates = SonicDirectoryScanner.Scan(_root, Current, changed, _stop.Token, out retry);
            retry |= _watcher is null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _candidates = [new("", Path.GetFileName(_root), _root, null, false, false, ex.Message)];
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

    private void Publish()
    {
        if (_stop.IsCancellationRequested) return;
        var prior = Current;
        var entries = new SonicEntry[_candidates.Length];
        bool changed = entries.Length != prior.Entries.Count;
        int fallbackBytes = 0;
        for (int i = 0; i < entries.Length; ++i)
        {
            var entry = _candidates[i];
            if (entry.Package is { } candidate)
            {
                var permission = _store.Get(candidate);
                entry = entry with { Trusted = permission.Trusted, Quarantined = permission.Failure.Length != 0,
                    Diagnostic = _store.ReadError ?? permission.Failure };
            }

            if (_healthy.TryGetValue(entry.Id, out var healthy) && !ReferenceEquals(healthy, entry.Package))
            {
                // Keep at most one bounded, previously successful version for the same installation.
                if (_store.Get(healthy) is { Trusted: true, Failure.Length: 0 }
                    && prior.TryGet(entry.Id, out var old) && old.DirectoryPath == entry.DirectoryPath
                    && (entry.Package is null || entry.Package.Manifest.Kind == healthy.Manifest.Kind)
                    && fallbackBytes + healthy.InputBytes <= 128 * 1024 * 1024)
                {
                    entry = entry with { Fallback = healthy };
                    fallbackBytes += healthy.InputBytes;
                }
                else _healthy.Remove(entry.Id);
            }

            if ((entry.Ready ? entry.Package : entry.Fallback) is { } selected)
            {
                foreach (var diagnostic in _diagnostics.Values)
                {
                    if (!diagnostic.Affects(selected)) continue;
                    string message = entry.Diagnostic.Length == 0 ? diagnostic.Message
                        : $"{entry.Diagnostic}\n{diagnostic.Message}";
                    entry = entry with { Diagnostic = message };
                    break;
                }
            }

            if (i < prior.Entries.Count && prior.Entries[i] == entry)
                entries[i] = prior.Entries[i];
            else
            {
                changed = true;
                entries[i] = entry;
            }
        }
        var retained = new HashSet<SonicPackage>(ReferenceEqualityComparer.Instance);
        foreach (var package in _leases.Keys)
        {
            string id = package.Manifest.Id;
            if (!prior.TryGet(id, out var old) || _store.Get(package) is not { Trusted: true, Failure.Length: 0 }
                || Array.Find(entries, e => e.Id == id) is not { } current
                || old.DirectoryPath != current.DirectoryPath
                || (current.Package is not null && current.Package.Manifest.Kind != package.Manifest.Kind))
            {
                // Removal, quarantine and explicit revocation override every window's lease.
                _leases.Remove(package);
                continue;
            }
            if (!ReferenceEquals(package, current.Package) && !ReferenceEquals(package, current.Fallback))
                retained.Add(package);
        }
        if (!changed && prior.SameRetained(retained)) return;
        var next = new SonicCatalog(entries, retained);
        foreach (string id in _healthy.Keys)
            if (!next.TryGet(id, out _)) _healthy.Remove(id);

        Volatile.Write(ref _catalog, next);
        if (CatalogChanged is not { } subscribers) return;
        foreach (Action<SonicCatalog> handler in subscribers.GetInvocationList())
        {
            try { handler(next); }
            catch (Exception ex) { AppLog.Caught(ex, "Sonic catalog subscriber"); }
        }
    }

    private void StartWatcher()
    {
        _watcher?.Dispose();
        try
        {
            _watcher = new FileSystemWatcher(_root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size
                    | NotifyFilters.LastWrite | NotifyFilters.Attributes
            };
            _watcher.Changed += OnChange;
            _watcher.Created += OnChange;
            _watcher.Deleted += OnChange;
            _watcher.Renamed += OnChange;
            _watcher.Error += OnError;
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            _watcher?.Dispose();
            _watcher = null;
            AppLog.Caught(ex, "Watching SonicModes");
        }
    }

    private void OnChange(object sender, FileSystemEventArgs args)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            MarkChanged(args.FullPath);
            if (args is RenamedEventArgs rename) MarkChanged(rename.OldFullPath);
            _retries = 0;
            _debounce.Change(300, Timeout.Infinite);
        }
    }

    private void MarkChanged(string path)
    {
        if (_changed.Count >= 256) _restartWatcher = true;
        string? parent = Path.GetDirectoryName(path);
        if (!_restartWatcher && parent is not null)
            _changed.Add(string.Equals(parent, _root, StringComparison.OrdinalIgnoreCase) ? path : parent);
    }

    private void OnError(object sender, ErrorEventArgs args)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            _restartWatcher = true;
            _debounce.Change(300, Timeout.Infinite);
        }
    }

    private void QueueScan(object? state)
    {
        lock (_gate)
        {
            if (_queued || _stop.IsCancellationRequested) return;
            _queued = _commands.Writer.TryWrite(() =>
            {
                HashSet<string>? changed;
                lock (_gate)
                {
                    changed = _restartWatcher ? null : _changed;
                    _changed = new(StringComparer.OrdinalIgnoreCase);
                    _queued = false;
                    _restartWatcher = false;
                }
                Scan(changed);
            });
        }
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
