using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Service.FoliaPlugins;

/// <summary>Process-wide manager for Folia community mode plugins: initial scan, debounced hot reload, and crash/TDR quarantine.</summary>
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
    private readonly TaskCompletionSource _initialScanCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CancellationTokenSource? _cts;
    private Task? _worker;
    private FileSystemWatcher? _watcher;
    private FoliaPluginCatalog _catalog = FoliaPluginCatalog.Empty;
    private long _catalogVersion;
    private bool _started;
    private int _disposed;
    private int _retryAttempt;

    internal string RootDirectory => _rootDirectory;
    internal FoliaPluginCatalog Current => Volatile.Read(ref _catalog);
    internal FoliaPluginProbeCoordinator Probes => _probes;
    internal FoliaPluginQuarantineStore Quarantine => _quarantine;
    internal IReadOnlyList<FoliaPluginQuarantineEntry> StartupQuarantinedEntries { get; private set; } = [];
    internal event Action<FoliaPluginCatalog>? CatalogChanged;

    internal FoliaModePluginService() : this(UserDataPaths.FoliaModesDirectory, GetHostVersion()) { }

    internal FoliaModePluginService(string rootDirectory, Version hostVersion)
    {
        _rootDirectory = rootDirectory;
        _quarantine = new FoliaPluginQuarantineStore(Path.Combine(rootDirectory, ".state"));
        _probes = new FoliaPluginProbeCoordinator(_quarantine);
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

    internal Task InitializeAsync(CancellationToken token = default)
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return Task.CompletedTask;
            if (!_started)
            {
                _started = true;
                _cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                EnsureDirectory();
                StartupQuarantinedEntries = _quarantine.LoadAndCheckPreviousCrash();
                EnsureWatcher();
                var lifeToken = _cts.Token;
                _worker = Task.Run(() => WorkerLoopAsync(lifeToken), CancellationToken.None);
                _signals.Writer.TryWrite(true);
            }
        }
        return token.CanBeCanceled ? _initialScanCompleted.Task.WaitAsync(token) : _initialScanCompleted.Task;
    }

    internal Task RefreshAsync(CancellationToken token = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return Task.CompletedTask;
        EnsureDirectory();
        EnsureWatcher();
        Interlocked.Exchange(ref _retryAttempt, 0);
        return RunScanAsync(forcePublish: true, token);
    }

    internal async Task RetryAsync(string id, string contentHash, CancellationToken token = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _quarantine.ClearQuarantine(id, contentHash);
        await RefreshAsync(token).ConfigureAwait(false);
    }

    internal void OpenPluginDirectory()
    {
        try
        {
            EnsureDirectory();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_rootDirectory)
            {
                UseShellExecute = true
            });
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

    private void EnsureDirectory()
    {
        try { Directory.CreateDirectory(_rootDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Caught(ex, "Creating FoliaModes directory");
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

    private async Task WorkerLoopAsync(CancellationToken token)
    {
        try
        {
            bool first = true;
            while (await _signals.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (_signals.Reader.TryRead(out _)) { }
                int delay = first ? 0 : DebounceMs;
                if (delay > 0)
                    await Task.Delay(delay, token).ConfigureAwait(false);
                while (_signals.Reader.TryRead(out _)) { }

                bool retryNeeded = await RunScanAsync(forcePublish: first, token).ConfigureAwait(false);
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
        finally { _initialScanCompleted.TrySetResult(); }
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
                if (forcePublish || !previous.InitialScanCompleted)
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

            bool changed = forcePublish || !previous.InitialScanCompleted || previous.AllPlugins.Count != result.Plugins.Count;
            if (!changed)
            {
                for (int i = 0; i < result.Plugins.Count; i++)
                {
                    var a = previous.AllPlugins[i];
                    var b = result.Plugins[i];
                    if (a.Id != b.Id || a.ContentHash != b.ContentHash || a.Status != b.Status || a.DirectoryPath != b.DirectoryPath)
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
        cts?.Cancel();
        _initialScanCompleted.TrySetResult();
        if (worker != null)
        {
            try { await worker.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        cts?.Dispose();
        _probes.Dispose();
        _textureDecoder.Clear();
    }
}
