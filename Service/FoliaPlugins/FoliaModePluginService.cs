using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Service.FoliaPlugins;

/// <summary>Process-wide manager for Folia community mode plugins: background bootstrap, debounced hot reload, and crash/TDR quarantine.</summary>
internal sealed class FoliaModePluginService : IAsyncDisposable
{
    private const int DebounceMs = 300;
    private static readonly int[] RetryDelaysMs = [100, 300, 1000];

    internal static FoliaModePluginService Shared { get; } = new();

    private readonly string _rootDirectory;
    private readonly FoliaPluginQuarantineStore _quarantine;
    private readonly FoliaPluginProbeCoordinator _probes;
    private readonly FoliaPluginTextureDecoder _textureDecoder = new();
    private readonly FoliaPluginDirectoryScanner _scanner;
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly object _lifecycleLock = new();
    private readonly object _refreshLock = new();
    private readonly List<TaskCompletionSource> _pendingRefreshes = [];
    private readonly TaskCompletionSource _bootstrapCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _initialScanCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _debounceCts;
    private Task? _worker;
    private FileSystemWatcher? _watcher;
    private FoliaPluginCatalog _catalog = FoliaPluginCatalog.Empty;
    private long _catalogVersion;
    private bool _started;
    private bool _quarantineLoaded;
    private int _disposed;
    private int _retryAttempt;

    internal string RootDirectory => _rootDirectory;
    internal FoliaPluginCatalog Current => Volatile.Read(ref _catalog);
    internal FoliaPluginProbeCoordinator Probes => _probes;
    internal FoliaPluginQuarantineStore Quarantine => _quarantine;
    internal FoliaPluginTextureDecoder TextureDecoder => _textureDecoder;
    internal IReadOnlyList<FoliaPluginQuarantineEntry> StartupQuarantinedEntries { get; private set; } = [];
    internal event Action<FoliaPluginCatalog>? CatalogChanged;

    internal FoliaModePluginService() : this(UserDataPaths.FoliaModesDirectory, GetHostVersion()) { }

    internal FoliaModePluginService(string rootDirectory, Version hostVersion)
    {
        _rootDirectory = rootDirectory;
        _quarantine = new FoliaPluginQuarantineStore(Path.Combine(rootDirectory, ".state"));
        _probes = new FoliaPluginProbeCoordinator(_quarantine, EnsureBootstrappedAsync);
        _probes.PluginQuarantined += OnPluginQuarantined;
        _scanner = new FoliaPluginDirectoryScanner(hostVersion, _quarantine, _textureDecoder);
    }

    private void OnPluginQuarantined(string pluginId, string contentHash, string reason)
    {
        AppLog.Info($"Folia plugin quarantined: {pluginId} ({contentHash}) reason={reason}");
        RequestScan();
    }

    private static Version GetHostVersion()
    {
        try
        {
            var v = Windows.ApplicationModel.Package.Current.Id.Version;
            return new Version(v.Major, v.Minor, v.Build, v.Revision);
        }
        catch
        {
            return typeof(FoliaModePluginService).Assembly.GetName().Version ?? new Version(1, 0, 0, 0);
        }
    }

    private void EnsureStarted()
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _started) return;
            _started = true;
            _cts = new CancellationTokenSource();
            var lifeToken = _cts.Token;
            _worker = Task.Run(() => WorkerLoopAsync(lifeToken), CancellationToken.None);
            _signals.Writer.TryWrite(true);
        }
    }

    internal Task EnsureBootstrappedAsync(CancellationToken token = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return Task.CompletedTask;
        EnsureStarted();
        return token.CanBeCanceled ? _bootstrapCompleted.Task.WaitAsync(token) : _bootstrapCompleted.Task;
    }

    internal Task InitializeAsync(CancellationToken token = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return Task.CompletedTask;
        // Never link the caller's token to the service lifetime CTS; timeouts must not kill watcher/future scans.
        EnsureStarted();
        return token.CanBeCanceled ? _initialScanCompleted.Task.WaitAsync(token) : _initialScanCompleted.Task;
    }

    internal Task RefreshAsync(CancellationToken token = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return Task.CompletedTask;
        EnsureStarted();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return Task.CompletedTask;
            _pendingRefreshes.Add(completion);
            _debounceCts?.Cancel();
        }
        Interlocked.Exchange(ref _retryAttempt, 0);
        _signals.Writer.TryWrite(true);
        return token.CanBeCanceled ? completion.Task.WaitAsync(token) : completion.Task;
    }

    internal async Task RetryAsync(string id, string contentHash, CancellationToken token = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await EnsureBootstrappedAsync(token).ConfigureAwait(false);
        if (Volatile.Read(ref _disposed) != 0) return;
        _quarantine.ClearQuarantine(id, contentHash);
        await RefreshAsync(token).ConfigureAwait(false);
    }

    internal void OpenPluginDirectory()
    {
        try
        {
            UserDataPaths.EnsurePluginDirectory(_rootDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_rootDirectory)
            {
                UseShellExecute = true
            })?.Dispose();
        }
        catch (Exception ex)
        {
            AppLog.Caught(ex, "Opening FoliaModes directory");
        }
    }

    private void RequestScan()
    {
        if (Volatile.Read(ref _disposed) == 0)
            _signals.Writer.TryWrite(true);
    }

    // Worker only. A refresh can be the first safe access after the user fixes a directory.
    private void PrepareDirectory()
    {
        try
        {
            UserDataPaths.EnsurePluginDirectory(_rootDirectory);
            if (!_quarantineLoaded)
            {
                StartupQuarantinedEntries = _quarantine.LoadAndCheckPreviousCrash();
                _quarantineLoaded = true;
            }
            EnsureWatcher();
        }
        catch (Exception ex)
        {
            AppLog.Caught(ex, "Preparing FoliaModes directory");
        }
    }

    private void EnsureWatcher()
    {
        lock (_lifecycleLock)
        {
            if (_watcher != null || Volatile.Read(ref _disposed) != 0 || !Directory.Exists(_rootDirectory))
                return;
            try
            {
                var watcher = new FileSystemWatcher(_rootDirectory)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };
                watcher.Created += OnWatcherEvent;
                watcher.Changed += OnWatcherEvent;
                watcher.Deleted += OnWatcherEvent;
                watcher.Renamed += OnWatcherRenamed;
                watcher.Error += OnWatcherError;
                _watcher = watcher;
            }
            catch (Exception ex)
            {
                AppLog.Caught(ex, "Starting FoliaModes FileSystemWatcher");
            }
        }
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (IsInsideStateDirectory(e.FullPath)) return;
        Interlocked.Exchange(ref _retryAttempt, 0);
        RequestScan();
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (IsInsideStateDirectory(e.FullPath) && IsInsideStateDirectory(e.OldFullPath)) return;
        Interlocked.Exchange(ref _retryAttempt, 0);
        RequestScan();
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        AppLog.Caught(e.GetException(), "FoliaModes watcher overflow");
        Interlocked.Exchange(ref _retryAttempt, 0);
        RequestScan();
    }

    private bool IsInsideStateDirectory(string path)
    {
        try
        {
            string statePrefix = Path.GetFullPath(Path.Combine(_rootDirectory, ".state"))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(path);
            return full.StartsWith(statePrefix, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private List<TaskCompletionSource>? TakePendingRefreshes()
    {
        lock (_refreshLock)
        {
            if (_pendingRefreshes.Count == 0) return null;
            var batch = new List<TaskCompletionSource>(_pendingRefreshes);
            _pendingRefreshes.Clear();
            return batch;
        }
    }

    private static void CompleteRefreshes(List<TaskCompletionSource>? batch)
    {
        if (batch is null) return;
        foreach (var tcs in batch) tcs.TrySetResult();
    }

    private async Task WaitDebounceOrExplicitRefreshAsync(CancellationToken lifeToken)
    {
        using var debounceCts = CancellationTokenSource.CreateLinkedTokenSource(lifeToken);
        lock (_refreshLock)
        {
            if (_pendingRefreshes.Count > 0) return;
            _debounceCts = debounceCts;
        }
        try
        {
            await Task.Delay(DebounceMs, debounceCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!lifeToken.IsCancellationRequested)
        {
            // Interrupted by an explicit RefreshAsync request.
        }
        finally
        {
            lock (_refreshLock)
            {
                if (ReferenceEquals(_debounceCts, debounceCts)) _debounceCts = null;
            }
        }
    }

    private async Task WorkerLoopAsync(CancellationToken token)
    {
        var batch = new List<TaskCompletionSource>();
        try
        {
            // Bootstrap runs off the UI thread before any scan or new probe write.
            PrepareDirectory();
            _bootstrapCompleted.TrySetResult();

            bool first = true;
            while (await _signals.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (_signals.Reader.TryRead(out _)) { }
                batch.Clear();
                if (TakePendingRefreshes() is { } early) batch.AddRange(early);

                if (!first && batch.Count == 0)
                    await WaitDebounceOrExplicitRefreshAsync(token).ConfigureAwait(false);

                while (_signals.Reader.TryRead(out _)) { }
                if (TakePendingRefreshes() is { } late) batch.AddRange(late);

                bool explicitRefresh = batch.Count > 0;
                if (explicitRefresh) PrepareDirectory();

                bool retryNeeded;
                try
                {
                    retryNeeded = await RunScanAsync(forcePublish: first || explicitRefresh, token).ConfigureAwait(false);
                }
                finally
                {
                    CompleteRefreshes(batch);
                    batch.Clear();
                }

                if (first)
                {
                    first = false;
                    _initialScanCompleted.TrySetResult();
                }
                if (retryNeeded)
                {
                    int attempt = Interlocked.Increment(ref _retryAttempt) - 1;
                    if (attempt >= 0 && attempt < RetryDelaysMs.Length)
                    {
                        await Task.Delay(RetryDelaysMs[attempt], token).ConfigureAwait(false);
                        _signals.Writer.TryWrite(true);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { AppLog.Caught(ex, "FoliaModePluginService worker loop"); }
        finally
        {
            CompleteRefreshes(batch);
            CompleteRefreshes(TakePendingRefreshes());
            _bootstrapCompleted.TrySetResult();
            _initialScanCompleted.TrySetResult();
        }
    }

    private async Task<bool> RunScanAsync(bool forcePublish, CancellationToken token)
    {
        await _scanGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var previous = Current;
            var result = await _scanner.ScanAsync(_rootDirectory, previous.ById, token).ConfigureAwait(false);

            if (result.DirectoryUnavailable)
            {
                // Preserve existing catalog when root is temporarily inaccessible.
                if (forcePublish || !previous.DirectoryUnavailable || !previous.GlobalDiagnostics.SequenceEqual(result.GlobalDiagnostics))
                {
                    var keep = new FoliaPluginCatalog(
                        Interlocked.Increment(ref _catalogVersion),
                        initialScanCompleted: true,
                        directoryUnavailable: true,
                        previous.AllPlugins,
                        previous.ById,
                        result.GlobalDiagnostics);
                    Volatile.Write(ref _catalog, keep);
                    CatalogChanged?.Invoke(keep);
                }
                return result.HasRetryableIoErrors;
            }

            var byId = new Dictionary<string, FoliaPluginDefinition>(result.Plugins.Count, StringComparer.Ordinal);
            foreach (var p in result.Plugins)
            {
                if (!byId.ContainsKey(p.Id) || p.Status == FoliaPluginStatus.Ready)
                    byId[p.Id] = p;
            }

            // A folder error can appear or clear without changing any runnable plugin.
            bool changed = forcePublish || !previous.InitialScanCompleted || previous.DirectoryUnavailable
                || previous.AllPlugins.Count != result.Plugins.Count
                || !previous.GlobalDiagnostics.SequenceEqual(result.GlobalDiagnostics);
            if (!changed)
            {
                for (int i = 0; i < result.Plugins.Count; i++)
                {
                    var a = previous.AllPlugins[i];
                    var b = result.Plugins[i];
                    if (a.Id != b.Id || a.ContentHash != b.ContentHash || a.Status != b.Status || a.DirectoryPath != b.DirectoryPath
                        || !a.Diagnostics.SequenceEqual(b.Diagnostics))
                    {
                        changed = true;
                        break;
                    }
                }
            }

            if (changed)
            {
                var next = new FoliaPluginCatalog(
                    Interlocked.Increment(ref _catalogVersion),
                    initialScanCompleted: true,
                    directoryUnavailable: false,
                    result.Plugins,
                    byId,
                    result.GlobalDiagnostics);
                Volatile.Write(ref _catalog, next);
                CatalogChanged?.Invoke(next);
            }
            return result.HasRetryableIoErrors;
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _probes.PluginQuarantined -= OnPluginQuarantined;
        CancellationTokenSource? cts;
        Task? worker;
        FileSystemWatcher? watcher;
        lock (_lifecycleLock)
        {
            cts = _cts; _cts = null;
            worker = _worker; _worker = null;
            watcher = _watcher; _watcher = null;
        }
        if (watcher != null)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnWatcherEvent;
            watcher.Changed -= OnWatcherEvent;
            watcher.Deleted -= OnWatcherEvent;
            watcher.Renamed -= OnWatcherRenamed;
            watcher.Error -= OnWatcherError;
            watcher.Dispose();
        }
        _signals.Writer.TryComplete();
        lock (_refreshLock)
        {
            _debounceCts?.Cancel();
        }
        cts?.Cancel();
        if (worker != null)
        {
            try { await worker.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        CompleteRefreshes(TakePendingRefreshes());
        _bootstrapCompleted.TrySetResult();
        _initialScanCompleted.TrySetResult();
        cts?.Dispose();
        _probes.Dispose();
        _textureDecoder.Clear();
    }
}
