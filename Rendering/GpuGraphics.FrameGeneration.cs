using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct3D12;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Rendering;

internal enum DlssGenerationStatus { Off, Waiting, Unsupported, NoInputs, Active, Failed, Busy, Suspended }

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
    private int _generationMultiplier;
    internal int SubmittedFrames { get; private set; }
    internal bool GenerationWoken { get; private set; }
    private DlssGenerationStatus _generationPolicy;

    [LibraryImport("Spectrum.Reconstruction")]
    private static partial int DlssGenerationCreate(nint device, nint list, int width, int height,
        int renderWidth, int renderHeight, out nint handle);
    [LibraryImport("Spectrum.Reconstruction")]
    private static partial int DlssGenerationEvaluateMulti(nint handle, nint list, DlssGenerationFrame* frame, int count, int index);
    [LibraryImport("Spectrum.Reconstruction", EntryPoint = "ReconstructionDestroy")]
    private static partial void DestroyGeneration(nint handle);
    [LibraryImport("Spectrum.Reconstruction")]
    private static partial int DlssGenerationGetMaxMultiplier(nint handle);

    private sealed class GenerationSession : IDisposable
    {
        internal nint Handle;
        internal ID3D12Resource Real = null!, Generated = null!, Disable = null!, Readback = null!;
        internal byte* Veto;
        internal long Evaluations, GeneratedSubmissions, RealSubmissions, Skipped;
        internal int ConsecutiveSkips, Multiplier, MaxMultiplier;
        internal bool Hdr;
        internal long FrameStarted;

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

    internal void ConfigureGeneration(bool requested, bool suspended, float rate, int multiplier, GpuFramePacer pacer, WaitHandle wake)
    {
        if (!requested && !_generationRequested) return;
        _generationRequested = requested;
        _generationPacer = pacer;
        _generationWake = wake;
        multiplier = Math.Clamp(multiplier, 2, 6);
        double interval = rate > 0 ? Stopwatch.Frequency / (double)rate : 0;
        if (_generationInterval != interval || _generationMultiplier != multiplier)
        {
            _resetGeneration = true;
            _generationFailure = DlssGenerationStatus.Off;
        }
        _generationMultiplier = multiplier;
        _generationInterval = interval;
        _generationPolicy = !requested ? DlssGenerationStatus.Off :
            suspended ? DlssGenerationStatus.Suspended :
            _adapterVendorId != 0x10de || !_hardwareRaytracing ? DlssGenerationStatus.Unsupported :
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
            _generation.Multiplier = Math.Min(_generationMultiplier, _generation.MaxMultiplier);
            _generation.FrameStarted = Stopwatch.GetTimestamp();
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
            ResourceDescription.Buffer(4, ResourceFlags.AllowUnorderedAccess), ResourceStates.Common);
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
        session.MaxMultiplier = DlssGenerationGetMaxMultiplier(session.Handle);
        AppLog.Info($"DLSS FG initialized max={session.MaxMultiplier}x, {_machiRenderSize.Width}x{_machiRenderSize.Height} -> {Width}x{Height}, HDR={_hdr}");
    }

    private bool GenerateAndPresent(GenerationSession session, DlssGenerationFrame frame, float white, float peak)
    {
        RecordComposition(white, peak, session.Real);
        Submit();
        ulong rendered = SignalGpu();
        CommitAntialiasTiming(rendered);
        // Isolate NGX recording. If it fails we discard only this list and still have the real image.
        frame.Color = session.Real.NativePointer;
        frame.Interpolated = session.Generated.NativePointer;
        frame.Disable = session.Disable.NativePointer;
        frame.Hdr = _hdr ? 1u : 0;
        if (_resetGeneration) frame.Reset = 1;

        // Keep the same inputs for the full 1..N sequence, even on reset or veto.
        // On a busy swap chain, finish evaluating without further generated
        // presents. An interrupted sequence can leave stale motion after reset
        // on 310.9.1, so retire the session if a control wake cuts it short.
        double deadline = 0;
        int evaluated = 0;
        bool skipOutput = false;
        bool retryAvailable = true;
        bool generated = false;
        for (int index = 1; index < session.Multiplier; index++)
        {
            if (index > 1 && (GenerationWoken || _generationWake!.WaitOne(0)))
            {
                GenerationWoken = true;
                break;
            }
            if (!EvaluateGeneration(session, frame, index)) break;
            evaluated = index;
            if (skipOutput || frame.Reset != 0 || *session.Veto != 0) continue;
            if (generated && !WaitForGenerationOutput(deadline)) break;
            deadline = 0;
            if (!CopyGenerationOutput(session.Generated, ResourceStates.UnorderedAccess, true, out bool busy))
            {
                // At most one short non-vblank retry for the entire sequence.
                // Keep most of the remaining budget for the retained real frame.
                if (!busy || !retryAvailable || !RetryGeneratedFrame(session))
                {
                    skipOutput = true;
                    continue;
                }
                retryAvailable = false;
            }
            generated = true;
            session.GeneratedSubmissions++;
            long now = Stopwatch.GetTimestamp();
            // Spend only the remaining real-frame budget, including subsequent
            // evaluations and copies. Never feed the previous frame's waits back
            // into the pacer. Uncapped output follows GPU and swap-chain readiness.
            double remaining = session.FrameStarted + _generationInterval - now;
            deadline = now + Math.Max(0, remaining) / (session.Multiplier - index);
        }
        if (generated && !GenerationWoken && evaluated == session.Multiplier - 1 && deadline > 0)
            WaitForGenerationOutput(deadline);
        if (generated) session.ConsecutiveSkips = 0;
        else
        {
            session.Skipped++;
            if (session.ConsecutiveSkips < 4) session.ConsecutiveSkips++;
        }
        bool submitted = CopyGenerationOutput(session.Real, ResourceStates.NonPixelShaderResource, false, out _);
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
        else if (evaluated < session.Multiplier - 1)
        {
            ReleaseGeneration();
            _generationStatus = DlssGenerationStatus.Waiting;
        }
        else if (generated && submitted) _generationStatus = DlssGenerationStatus.Active;
        else if (frame.Reset != 0 || !submitted || session.ConsecutiveSkips >= 4)
            _generationStatus = DlssGenerationStatus.Waiting;
        return submitted;
    }

    private bool RetryGeneratedFrame(GenerationSession session)
    {
        long now = Stopwatch.GetTimestamp();
        double remaining = session.FrameStarted + _generationInterval - now;
        if (remaining <= 0) return false;
        double retryAt = now + Math.Min(Stopwatch.Frequency * .001, remaining * .25);
        GenerationWoken = !_generationPacer!.WaitUntil(retryAt);
        if (CaptureTimings) LastGpuWaitMilliseconds += Stopwatch.GetElapsedTime(now).TotalMilliseconds;
        return !GenerationWoken && Stopwatch.GetTimestamp() < session.FrameStarted + _generationInterval &&
            PresentFrame(true, out _);
    }

    private bool WaitForGenerationOutput(double deadline)
    {
        long started = Stopwatch.GetTimestamp();
        bool ready = _generationPacer!.WaitUntil(deadline) &&
            WaitForPresentationSlot(_generationWake!, long.MaxValue);
        if (CaptureTimings) LastGpuWaitMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        GenerationWoken = !ready;
        return ready;
    }

    private bool EvaluateGeneration(GenerationSession session, DlssGenerationFrame frame, int index)
    {
        long started = Stopwatch.GetTimestamp();
        BeginCommands();
        if (CaptureTimings) LastGpuWaitMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        // Buffers decay to COMMON at the end of each ExecuteCommandLists batch.
        Transition(session.Disable, ResourceStates.Common, ResourceStates.UnorderedAccess);
        int result;
        try { result = DlssGenerationEvaluateMulti(session.Handle, _commands.NativePointer, &frame, session.Multiplier - 1, index); }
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
            return true;
        }
        else
        {
            _commands.Close();
            AppLog.Info($"DLSS FG evaluation failed 0x{result:X8}, real frames only");
            _generationFailure = DlssGenerationStatus.Failed;
            return false;
        }
    }

    private bool CopyGenerationOutput(ID3D12Resource source, ResourceStates before, bool generated, out bool busy)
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
        bool submitted = PresentFrame(generated, out busy);
        // DO_NOT_WAIT leaves the same buffer current on WAS_STILL_DRAWING.
        // Retry the real frame once, without duplicating simulation or NGX evaluation.
        if (!generated && busy && !GenerationWoken)
        {
            GenerationWoken = !WaitForPresentationSlot(_generationWake!, long.MaxValue, retryReal: true);
            if (!GenerationWoken) submitted = PresentFrame();
        }
        long started = Stopwatch.GetTimestamp();
        WaitForGpu(copied);
        if (CaptureTimings) LastGpuWaitMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return submitted;
    }

    internal void SuspendGeneration()
    {
        ReleaseGeneration();
        if (_generationRequested) _generationStatus = DlssGenerationStatus.Suspended;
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
