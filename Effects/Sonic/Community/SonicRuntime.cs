using System;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct3D12;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.Service.SonicModes;

namespace WinExSpectrumTest.Effects.Sonic.Community;

/// <summary>Render worker state. One in-flight compiler per window, newest selection wins.</summary>
internal sealed class SonicRuntime(ID3D12Device device) : IDisposable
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
    private readonly object _diagnosticOwner = new();
    internal SonicComposition? Active { get; private set; }
    internal SonicComposition? Configuring => _ready ?? Active;
    internal bool RestoreRequired { get; private set; }

    private static bool SameVersions(SonicSelection? left, SonicSelection right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left == null || !ReferenceEquals(left.Scene?.Package, right.Scene?.Package)
            || left.Layers.Length != right.Layers.Length) return false;
        for (int i = 0; i < left.Layers.Length; i++)
            if (!ReferenceEquals(left.Layers[i].Package, right.Layers[i].Package)) return false;
        return true;
    }

    private static bool Authorized(SonicCatalog catalog, SonicSelection selection)
    {
        if (selection.Scene is { } scene && !catalog.IsAuthorized(scene.Package)) return false;
        foreach (var layer in selection.Layers)
            if (!catalog.IsAuthorized(layer.Package)) return false;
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
                (!ReferenceEquals(_checkedCatalog, catalog) && !Active.CheckAuthorization(catalog));
            _checkedCatalog = catalog;
        }
        if (_job != null)
        {
            if (!SameVersions(_requested, next) || !Authorized(catalog, next)) _cancel!.Cancel();
            if (!_job.IsCompleted) return retire;
            var prepared = Finish();
            if (prepared != null)
            {
                if (SameVersions(prepared.Selection, next) && Authorized(catalog, next))
                {
                    prepared.Selection = next;
                    _ready = prepared;
                    return true;
                }
                prepared.Dispose();
            }
        }
        if (_failed != null && !SameVersions(_failed, next)) ClearFailure();
        if (!retire && Active != null && SameVersions(Active.Selection, next))
        {
            Active.Selection = next;
            return false;
        }
        if (!SameVersions(_failed, next))
        {
            _failed = null;
            if (!next.IsBuiltIn && Authorized(catalog, next)) Start(next);
        }
        return retire;
    }

    // The device is drained. Only retire an unusable or explicitly deselected program here.
    // A hot replacement does not own the scene until its complete graph has been allocated.
    internal void BeginSwitch(SonicSelection next)
    {
        var catalog = SonicModeService.Shared.Current;
        if (_ready != null && (!SameVersions(_ready.Selection, next) || !Authorized(catalog, next)))
        {
            GpuGraphics.DisposeResource(_ready);
            _ready = null;
        }
        if (Active != null && (!Active.CanContinue(next) || !Active.CheckAuthorization(catalog)))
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
            if (!Authorized(SonicModeService.Shared.Current, candidate.Selection))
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
            if (ReferenceEquals(candidate, Active)) Active = null;
            _ready = null;
            GpuGraphics.DisposeResource(candidate);
            RestoreRequired = true;
        }
    }

    private void Report(SonicSelection selection, string message)
    {
        _failed = selection;
        SonicModeService.Shared.ReportDiagnostic(_diagnosticOwner, selection, message);
    }

    private void ClearFailure()
    {
        if (_failed == null) return;
        _failed = null;
        SonicModeService.Shared.ClearDiagnostic(_diagnosticOwner);
    }

    public void Dispose()
    {
        if (_job != null)
        {
            _cancel!.Cancel();
            // The background worker borrows this device. Cancellation alone cannot retire a driver call.
            GpuGraphics.DisposeResource(Finish());
        }
        GpuGraphics.DisposeResource(_ready);
        GpuGraphics.DisposeResource(Active);
        ClearFailure();
        Active = _ready = null;
    }
}
