using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct3D12;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Rendering;

internal enum DlssGenerationStatus { Off, Waiting, Unsupported, Timing, NoInputs, Active, Failed, Busy, Suspended }

internal interface IDlssGenerationSource
{
    bool SupplyGenerationInputs { get; set; }
    DlssGenerationFrame GenerationFrame { get; }
}

// Matches DlssGenerationFrame in Native/Reconstruction/DlssFrameGeneration.inl.
// Depth and motion are borrowed until the single ordered DXR frame retires.
[StructLayout(LayoutKind.Sequential)]
internal struct DlssGenerationFrame
{
    internal nint Color, Depth, Motion, Interpolated, Disable;
    internal uint Reset, Hdr;
    internal Vector2 Jitter;
    internal float Near, Far, Fov, Aspect;
    internal Matrix4x4 Projection, InverseProjection, ClipToPrevious, PreviousToClip;
    internal Vector3 Position, Up, Right, Forward;
}

internal sealed unsafe partial class GpuGraphics
{
    private static int s_generationOwner;
    private GenerationSession? _generation;
    private DlssGenerationStatus _generationStatus;
    private bool _resetGeneration = true;
    private DlssGenerationStatus _generationFailure;
    private bool _generationRequested;
    private GpuFramePacer? _generationPacer;
    private WaitHandle? _generationWake;
    private double _generationInterval;
    private long _generationDisplayChecked;
    private int _generationDisplayHz;
    private nint _generationWindow;
    private DlssGenerationStatus _generationPolicy;

    [LibraryImport("Spectrum.Reconstruction")]
    private static partial int DlssGenerationCreate(nint device, nint list, int width, int height,
        int renderWidth, int renderHeight, out nint handle);
    [LibraryImport("Spectrum.Reconstruction")]
    private static partial int DlssGenerationEvaluate(nint handle, nint list, DlssGenerationFrame* frame);
    [LibraryImport("Spectrum.Reconstruction", EntryPoint = "ReconstructionDestroy")]
    private static partial void DestroyGeneration(nint handle);
    [LibraryImport("Spectrum.Reconstruction")]
    private static partial int DlssGenerationDisplayHz(nint window);

    private sealed class GenerationSession : IDisposable
    {
        internal nint Handle;
        internal ID3D12Resource Real = null!, Generated = null!, Disable = null!, Readback = null!;
        internal byte* Veto;
        internal long Evaluations, GeneratedSubmissions, RealSubmissions, Skipped;
        internal int ConsecutiveSkips;
        internal bool Hdr;

        public void Dispose()
        {
            try
            {
                if (Handle != 0) DestroyGeneration(Handle);
                if (Veto != null) Readback.Unmap(0);
            }
            finally
            {
                DisposeResource(Readback);
                DisposeResource(Disable);
                DisposeResource(Generated);
                DisposeResource(Real);
                Interlocked.Exchange(ref s_generationOwner, 0);
            }
        }
    }

    internal void ConfigureGeneration(bool requested, bool suspended, float rate, nint window, GpuFramePacer pacer, WaitHandle wake)
    {
        if (!requested && !_generationRequested) return;
        _generationRequested = requested;
        _generationPacer = pacer;
        _generationWake = wake;
        _generationWindow = window;
        double interval = rate > 0 ? Stopwatch.Frequency / (2d * rate) : 0;
        if (_generationInterval != interval) _resetGeneration = true;
        _generationInterval = interval;
        _generationPolicy = !requested ? DlssGenerationStatus.Off :
            suspended ? DlssGenerationStatus.Suspended :
            _adapterVendorId != 0x10de || !_hardwareRaytracing ? DlssGenerationStatus.Unsupported :
            !VerticalSyncEnabled || rate is < 30 or > 120 ? DlssGenerationStatus.Timing :
            DlssGenerationStatus.Waiting;
        if (!requested) _generationFailure = DlssGenerationStatus.Off;
    }

    private void PrepareGeneration()
    {
        var source = _effect as IDlssGenerationSource;
        if (source != null) source.SupplyGenerationInputs = false;
        if (!_generationRequested || source == null || _generationPolicy != DlssGenerationStatus.Waiting ||
            _reconstructionDeferred || !_stageOwnsReconstruction || !_attached || _resized)
        {
            ReleaseGeneration();
            _generationStatus = source == null ? DlssGenerationStatus.Off :
                _generationPolicy == DlssGenerationStatus.Waiting && !_stageOwnsReconstruction
                    ? DlssGenerationStatus.NoInputs : _generationPolicy;
            return;
        }
        if (_generationFailure != DlssGenerationStatus.Off)
        {
            _generationStatus = _generationFailure;
            return;
        }
        if (_effect is IMachiRenderEffect { MachiStatus: MachiRenderStatus.Raw or MachiRenderStatus.Unavailable })
        {
            ReleaseGeneration();
            _generationStatus = DlssGenerationStatus.NoInputs;
            return;
        }
        try
        {
            long now = Environment.TickCount64;
            if (_generationDisplayChecked == 0 || now - _generationDisplayChecked >= 1000)
            {
                int hz = DlssGenerationDisplayHz(_generationWindow);
                if (_generationDisplayHz != hz) _resetGeneration = true;
                _generationDisplayHz = hz;
                _generationDisplayChecked = now;
            }
            // EnumDisplaySettings rounds fractional display rates (e.g. 119.88 Hz).
            if (_generationDisplayHz + 1.001 < Stopwatch.Frequency / _generationInterval)
            {
                ReleaseGeneration();
                _generationStatus = DlssGenerationStatus.Timing;
                return;
            }
            if (_generation != null && _generation.Hdr != _hdr) ReleaseGeneration();
            if (_generation == null)
            {
                if (Interlocked.CompareExchange(ref s_generationOwner, 1, 0) != 0)
                {
                    _generationStatus = DlssGenerationStatus.Busy;
                    return;
                }
                _generation = new GenerationSession { Hdr = _hdr };
                InitializeGeneration(_generation);
                _generationStatus = DlssGenerationStatus.Waiting;
            }
            source.SupplyGenerationInputs = true;
        }
        catch (Exception error)
        {
            AppLog.Caught(error, "DLSS FG initialization failed");
            ReleaseGeneration();
            _generationStatus = _generationFailure = error is NotSupportedException ? DlssGenerationStatus.Unsupported : DlssGenerationStatus.Failed;
        }
    }

    private void InitializeGeneration(GenerationSession session)
    {
        if (sizeof(DlssGenerationFrame) != 376) throw new InvalidOperationException("DLSS FG ABI mismatch");
        session.Real = _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(OutputFormat, (uint)Width, (uint)Height, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget),
            ResourceStates.Common);
        _device.CreateRenderTargetView(session.Real, null, Rtv(6));
        session.Generated = _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(OutputFormat, (uint)Width, (uint)Height, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.UnorderedAccess);
        session.Disable = _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Buffer(4, ResourceFlags.AllowUnorderedAccess), ResourceStates.UnorderedAccess);
        session.Readback = _device.CreateCommittedResource(new HeapProperties(HeapType.Readback), HeapFlags.None,
            ResourceDescription.Buffer(4), ResourceStates.CopyDest);
        session.Veto = session.Readback.Map<byte>(0);
        BeginCommands();
        int result;
        try
        {
            result = DlssGenerationCreate(_device.NativePointer, _commands.NativePointer, Width, Height,
                _machiRenderSize.Width, _machiRenderSize.Height, out session.Handle);
        }
        catch
        {
            _commands.Close();
            throw;
        }
        if (result != 0)
        {
            _commands.Close();
            if (result == -2) throw new NotSupportedException("NGX FrameGeneration unavailable");
            throw new InvalidOperationException($"NGX FrameGeneration creation: 0x{result:X8}");
        }
        Submit();
        WaitForGpu(SignalGpu());
        AppLog.Info($"DLSS FG initialized {_machiRenderSize.Width}x{_machiRenderSize.Height} -> {Width}x{Height}, HDR={_hdr}");
    }

    private bool GenerateAndPresent(GenerationSession session, DlssGenerationFrame frame, float white, float peak)
    {
        RecordComposition(white, peak, session.Real);
        Submit();
        ulong rendered = SignalGpu();
        CommitAntialiasTiming(rendered);
        // Isolate NGX recording. If it fails we discard only this list and still have the real image.
        long started = Stopwatch.GetTimestamp();
        BeginCommands();
        if (CaptureTimings) LastGpuWaitMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        frame.Color = session.Real.NativePointer;
        frame.Interpolated = session.Generated.NativePointer;
        frame.Disable = session.Disable.NativePointer;
        frame.Hdr = _hdr ? 1u : 0;
        if (_resetGeneration) frame.Reset = 1;
        int result;
        try { result = DlssGenerationEvaluate(session.Handle, _commands.NativePointer, &frame); }
        catch (Exception error)
        {
            AppLog.Caught(error);
            result = -1;
        }
        if (result == 0)
        {
            Transition(session.Disable, ResourceStates.UnorderedAccess, ResourceStates.CopySource);
            _commands.CopyResource(session.Readback, session.Disable);
            Transition(session.Disable, ResourceStates.CopySource, ResourceStates.UnorderedAccess);
            _commands.ResourceBarrierUnorderedAccessView(session.Generated);
            Submit();
            started = Stopwatch.GetTimestamp();
            WaitForGpu(SignalGpu());
            if (CaptureTimings) LastGpuWaitMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            session.Evaluations++;
        }
        else
        {
            _commands.Close();
            AppLog.Info($"DLSS FG evaluation failed 0x{result:X8}, real frames only");
            _generationFailure = DlssGenerationStatus.Failed;
        }

        bool generated = false;
        if (result == 0 && frame.Reset == 0 && *session.Veto == 0)
        {
            generated = CopyGenerationOutput(session.Generated, ResourceStates.UnorderedAccess, true);
            if (generated)
            {
                session.GeneratedSubmissions++;
                session.ConsecutiveSkips = 0;
                // Leave enough time between presents for composition. Control changes interrupt this wait.
                double deadline = Stopwatch.GetTimestamp() + _generationInterval;
                if (_generationPacer!.WaitUntil(deadline))
                    WaitForPresentationSlot(_generationWake!, (long)(deadline + _generationInterval));
            }
        }
        if (!generated)
        {
            session.Skipped++;
            if (session.ConsecutiveSkips < 4) session.ConsecutiveSkips++;
        }
        bool submitted = CopyGenerationOutput(session.Real, ResourceStates.NonPixelShaderResource, false);
        if (submitted)
        {
            session.RealSubmissions++;
            ((IMachiRenderEffect)_effect).MachiFramePresented();
        }
        _resetGeneration = !submitted;
        if (_generationFailure != DlssGenerationStatus.Off)
        {
            ReleaseGeneration();
            _generationStatus = DlssGenerationStatus.Failed;
        }
        else if (generated && submitted) _generationStatus = DlssGenerationStatus.Active;
        else if (frame.Reset != 0 || !submitted || session.ConsecutiveSkips >= 4)
            _generationStatus = DlssGenerationStatus.Waiting;
        return submitted;
    }

    private bool CopyGenerationOutput(ID3D12Resource source, ResourceStates before, bool generated)
    {
        BeginCommands();
        var target = _backBuffers[(int)_swapChain.CurrentBackBufferIndex]!;
        Transition(source, before, ResourceStates.CopySource);
        Transition(target, ResourceStates.Common, ResourceStates.CopyDest);
        _commands.CopyResource(target, source);
        Transition(target, ResourceStates.CopyDest, ResourceStates.Common);
        Transition(source, ResourceStates.CopySource, generated ? ResourceStates.UnorderedAccess : ResourceStates.Common);
        Submit();
        ulong copied = SignalGpu();
        bool submitted = PresentFrame(generated, out bool busy);
        // DO_NOT_WAIT leaves the same buffer current on WAS_STILL_DRAWING.
        // Retry the real frame once, without duplicating simulation or NGX evaluation.
        if (!generated && busy &&
            WaitForPresentationSlot(_generationWake!, (long)(Stopwatch.GetTimestamp() + _generationInterval)))
            submitted = PresentFrame();
        long started = Stopwatch.GetTimestamp();
        WaitForGpu(copied);
        if (CaptureTimings) LastGpuWaitMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return submitted;
    }

    internal void SuspendGeneration()
    {
        ReleaseGeneration();
        if (_generationRequested) _generationStatus = DlssGenerationStatus.Suspended;
        _generationDisplayChecked = 0;
    }

    private void ReleaseGeneration()
    {
        _resetGeneration = true;
        var session = _generation;
        if (session == null) return;
        _generation = null;
        DisposeResource(session);
        AppLog.Info($"DLSS FG retired: evaluations={session.Evaluations}, generatedSubmitted={session.GeneratedSubmissions}, realSubmitted={session.RealSubmissions}, skipped={session.Skipped}");
    }
}
