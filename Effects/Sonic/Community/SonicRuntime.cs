using System;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct3D12;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.Service.SonicModes;

namespace WinExSpectrumTest.Effects.Sonic.Community;

/// <summary>Render worker state. One in-flight compiler per window, newest selection wins.</summary>
internal sealed class SonicRuntime(ID3D12Device device, AppSettings settings) : IDisposable
{
    private Task<SonicComposition>? _job;
    private CancellationTokenSource? _cancel;
    private SonicSelection? _requested;
    private SonicSelection? _failed;
    private SonicComposition? _ready;
    private SonicCatalog? _checkedCatalog;
    private GpuRenderSize _size;
    private int _frames;
    private bool _temporal;
    internal SonicComposition? Active { get; private set; }
    internal SonicComposition? Configuring => _ready ?? Active;
    internal bool RestoreRequired { get; private set; }

    private static bool VersionsCurrent(SonicCatalog catalog, SonicSelection selection)
    {
        if (selection.Scene is { } scene && !catalog.IsCurrent(scene.Package)) return false;
        foreach (var layer in selection.RenderLayers)
            if (!catalog.IsCurrent(layer.Package)) return false;
        return true;
    }

    private void Start(SonicSelection selection)
    {
        _requested = selection;
        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        _job = Task.Run(() => SonicComposition.PrepareAsync(device, selection, token), token);
    }

    private SonicComposition? Finish()
    {
        try { return _job!.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { return null; }
        catch (Exception error)
        {
            if (!_cancel!.IsCancellationRequested)
            {
                Report(_requested!, error.Message);
                AppLog.Caught(error, "Preparing Sonic community programs");
            }
            return null;
        }
        finally
        {
            _job = null;
            _requested = null;
            _cancel!.Dispose();
            _cancel = null;
        }
    }

    // True requests a drained boundary before the host selects temporal capabilities or a frame slot.
    internal bool Poll(SonicSelection next)
    {
        var catalog = SonicModeService.Shared.Current;
        bool retire = false;
        if (Active != null)
        {
            if (Active.Faulted) _failed = Active.Selection;
            retire = !Active.CanContinue(next) ||
                (!ReferenceEquals(_checkedCatalog, catalog) && !Active.CheckLiveVersions(catalog));
            _checkedCatalog = catalog;
        }
        if (_job != null)
        {
            if (!next.SameRenderVersions(_requested) || !VersionsCurrent(catalog, next)) _cancel!.Cancel();
            if (!_job.IsCompleted) return retire;
            var prepared = Finish();
            if (prepared != null)
            {
                if (next.SameRenderVersions(prepared.Selection) && VersionsCurrent(catalog, next))
                {
                    prepared.Selection = next;
                    _ready = prepared;
                    return true;
                }
                prepared.Dispose();
            }
        }
        if (_failed != null && !next.SameRenderVersions(_failed)) ClearFailure();
        if (!retire && Active != null && next.SameRenderVersions(Active.Selection))
        {
            Active.Selection = next;
            return false;
        }
        if (_failed != null) return retire || Active is { HasMutedLayers: true };
        if (!next.IsBuiltIn && VersionsCurrent(catalog, next)) Start(next);
        return retire;
    }

    // The device is drained. Only retire an unusable or explicitly deselected program here.
    // A hot replacement does not own the scene until its complete graph has been allocated.
    internal void BeginSwitch(SonicSelection next)
    {
        var catalog = SonicModeService.Shared.Current;
        if (_ready != null && (!next.SameRenderVersions(_ready.Selection) || !VersionsCurrent(catalog, next)))
        {
            GpuGraphics.DisposeResource(_ready);
            _ready = null;
        }
        if (Active != null && (!Active.CanContinue(next) || !Active.CheckLiveVersions(catalog)
            || (Active.HasMutedLayers && next.SameRenderVersions(_failed))))
        {
            GpuGraphics.DisposeResource(Active);
            Active = null;
        }
        _checkedCatalog = null;
    }

    internal void Configure(GpuRenderSize size, int frames, bool temporal)
    {
        // A rollback can change SR and queue depth itself. Only an independent reconfiguration
        // should retry the candidate, or an over-budget graph would be compiled every frame.
        if (!RestoreRequired && (_size != size || _frames != frames || _temporal != temporal)) ClearFailure();
        RestoreRequired = false;
        _size = size;
        _frames = frames;
        _temporal = temporal;
        var candidate = Configuring;
        if (candidate == null) return;
        try
        {
            candidate.Configure(size, frames, temporal);
            if (_ready == null) return;
            if (!VersionsCurrent(SonicModeService.Shared.Current, candidate.Selection))
                throw new OperationCanceledException();
            var previous = Active;
            Active = candidate;
            _ready = null;
            ClearFailure();
            GpuGraphics.DisposeResource(previous);
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException)
            {
                AppLog.Caught(error, "Creating Sonic resources");
                Report(candidate.Selection, error.Message);
            }
            if (ReferenceEquals(candidate, Active))
            {
                Active = null;
                _checkedCatalog = null;
            }
            _ready = null;
            GpuGraphics.DisposeResource(candidate);
            RestoreRequired = true;
        }
    }

    private void Report(SonicSelection selection, string message)
    {
        _failed = selection.RenderedOnly();
        settings.SetSonicRuntimeMessage(_failed, message);
    }

    private void ClearFailure()
    {
        if (_failed == null) return;
        _failed = null;
        settings.SetSonicRuntimeMessage(null, "");
    }

    // Runs on the rendering worker. While paused there is no Poll to observe and release a result.
    internal bool Suspend()
    {
        _checkedCatalog = null;
        if (_job != null)
        {
            _cancel!.Cancel();
            // The background worker borrows this device. Cancellation alone cannot retire a driver call.
            GpuGraphics.DisposeResource(Finish());
        }
        GpuGraphics.DisposeResource(_ready);
        _ready = null;
        // Both queues are drained. A partially activated graph cannot earn more completed
        // frames while paused, and must not leave a crash marker until the window resumes.
        if (Active == null || (!Active.Probing && !Active.HasMutedLayers)) return false;
        GpuGraphics.DisposeResource(Active);
        Active = null;
        return true;
    }

    public void Dispose()
    {
        Suspend();
        GpuGraphics.DisposeResource(Active);
        ClearFailure();
        Active = null;
    }
}
