using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Service.FoliaPlugins;

/// <summary>Coordinates per-window plugin activation probes; clears only after 10 completed GPU submissions.</summary>
internal sealed class FoliaPluginProbeCoordinator : IDisposable
{
    internal const int HealthyFrameThreshold = 10;

    private readonly FoliaPluginQuarantineStore _store;
    private readonly Func<CancellationToken, Task>? _ensureBootstrapped;
    private readonly Channel<Action> _ops = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _worker;
    private readonly ConcurrentDictionary<string, ProbeState> _states = new(StringComparer.Ordinal);
    private int _disposed;

    internal event Action<string, string, string>? PluginQuarantined;

    private sealed class ProbeState
    {
        internal required string ActivationId { get; init; }
        internal required string WindowId { get; init; }
        internal required string PluginId { get; init; }
        internal required string ContentHash { get; init; }
        internal string Phase = "prepare";
        internal int CompletedFrames;
        internal bool Persisted;
        internal bool Cleared;
    }

    internal FoliaPluginProbeCoordinator(FoliaPluginQuarantineStore store, Func<CancellationToken, Task>? ensureBootstrapped = null)
    {
        _store = store;
        _ensureBootstrapped = ensureBootstrapped;
        _worker = Task.Run(DrainOpsAsync);
    }

    private async Task DrainOpsAsync()
    {
        await foreach (var op in _ops.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { op(); }
            catch (Exception ex) { AppLog.Caught(ex, "Folia plugin probe worker"); }
        }
    }

    internal async Task<bool> BeginPrepareAsync(
        string activationId,
        Guid windowId,
        string pluginId,
        string contentHash,
        string adapterLuid = "",
        string driverVersion = "",
        bool hdr = false)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        if (_ensureBootstrapped is { } bootstrap)
            await bootstrap(CancellationToken.None).ConfigureAwait(false);
        if (Volatile.Read(ref _disposed) != 0) return false;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = new FoliaPluginProbeEntry
        {
            ActivationId = activationId,
            WindowId = windowId.ToString("N"),
            PluginId = pluginId,
            ContentHash = contentHash,
            AdapterLuid = adapterLuid,
            DriverVersion = driverVersion,
            Hdr = hdr,
            Phase = "prepare",
            StartedUtc = DateTimeOffset.UtcNow
        };
        if (!_ops.Writer.TryWrite(() =>
        {
            bool ok = _store.TryPersistProbe(entry);
            if (ok)
            {
                _states[activationId] = new ProbeState
                {
                    ActivationId = activationId,
                    WindowId = entry.WindowId,
                    PluginId = pluginId,
                    ContentHash = contentHash,
                    Phase = "prepare",
                    Persisted = true
                };
            }
            tcs.TrySetResult(ok);
        })) return false;
        return await tcs.Task.ConfigureAwait(false);
    }

    internal Task<bool> PromoteToGpuAsync(string activationId, bool hdr, string adapterLuid = "", string driverVersion = "")
    {
        if (Volatile.Read(ref _disposed) != 0) return Task.FromResult(false);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ops.Writer.TryWrite(() =>
        {
            if (!_states.TryGetValue(activationId, out var state))
            {
                tcs.TrySetResult(false);
                return;
            }
            state.Phase = "gpu";
            state.CompletedFrames = 0;
            bool ok = _store.TryPersistProbe(new FoliaPluginProbeEntry
            {
                ActivationId = activationId,
                WindowId = state.WindowId,
                PluginId = state.PluginId,
                ContentHash = state.ContentHash,
                AdapterLuid = adapterLuid,
                DriverVersion = driverVersion,
                Hdr = hdr,
                Phase = "gpu",
                StartedUtc = DateTimeOffset.UtcNow
            });
            tcs.TrySetResult(ok);
        })) return Task.FromResult(false);
        return tcs.Task;
    }

    internal void RecordCompletedGpuFrame(string activationId)
    {
        if (!_states.TryGetValue(activationId, out var state) || state.Cleared || state.Phase != "gpu")
            return;
        int count = Interlocked.Increment(ref state.CompletedFrames);
        if (count >= HealthyFrameThreshold)
        {
            state.Cleared = true;
            _states.TryRemove(activationId, out _);
            _ops.Writer.TryWrite(() => _store.ClearProbe(activationId));
        }
    }

    internal void EndActivationCleanly(string activationId)
    {
        _states.TryRemove(activationId, out _);
        _ops.Writer.TryWrite(() => _store.ClearProbe(activationId));
    }

    internal void ReportFailure(string activationId, string pluginId, string contentHash, string reason, string phase, bool quarantine)
    {
        _states.TryRemove(activationId, out _);
        _ops.Writer.TryWrite(() =>
        {
            if (quarantine)
            {
                _store.Quarantine(pluginId, contentHash, reason, phase, activationId);
                PluginQuarantined?.Invoke(pluginId, contentHash, reason);
            }
            else
            {
                _store.ClearProbe(activationId);
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ops.Writer.TryWrite(() => _store.ClearAllCurrentSessionProbes());
        _ops.Writer.TryComplete();
        try { _worker.Wait(TimeSpan.FromSeconds(2)); }
        catch { }
    }
}
