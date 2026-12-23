using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Rendering;

internal enum DlssGenerationStatus { Off, Waiting, Unsupported, NoInputs, Active, Failed, Busy, Suspended }

internal interface IDlssGenerationSource
{
    bool SupplyGenerationInputs { get; set; }
    double PreviousGenerationSeconds { get; set; }
    DlssGenerationFrame GenerationFrame { get; }
    bool HasGenerationOverlay { get; }
    void RecordGenerationOverlay(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target, float fraction);
}

// Matches DlssGenerationFrame in Native/Reconstruction/DlssFrameGeneration.inl.
// Depth and motion are borrowed through the last evaluation on the DXR queue.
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
    private WaitHandle? _renderWake;
    private double _generationRate;
    private int _generationMultiplier;
    internal int SubmittedFrames { get; private set; }
    internal bool DeferGenerationSlot { get; private set; }
    internal bool RenderWoken { get; private set; }
    private DlssGenerationStatus _generationPolicy;

    [LibraryImport("Spectrum.Reconstruction")]
    private static partial int DlssGenerationCreate(nint device, nint list, uint width, uint height,
        uint renderWidth, uint renderHeight, out nint handle);
    [LibraryImport("Spectrum.Reconstruction")]
    private static partial int DlssGenerationEvaluateMulti(nint handle, nint list, DlssGenerationFrame* frame, uint count, uint index);
    [LibraryImport("Spectrum.Reconstruction", EntryPoint = "ReconstructionDestroy")]
    private static partial void DestroyGeneration(nint handle);
    [LibraryImport("Spectrum.Reconstruction")]
    private static partial uint DlssGenerationGetMaxMultiplier(nint handle);

    private sealed class GenerationSession : IDisposable
    {
        internal nint Handle;
        internal ID3D12Resource Real = null!, Generated = null!, Disable = null!, Readback = null!;
        internal byte* Veto;
        internal long Evaluations, GeneratedSubmissions, RealSubmissions, Skipped;
        internal int ConsecutiveSkips, Multiplier, MaxMultiplier;
        internal bool Hdr;
        internal double PreviousGenerationSeconds;
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            nint handle = Interlocked.Exchange(ref Handle, 0);
            byte* veto = Veto;
            Veto = null;
            var readback = Readback; Readback = null!;
            var disable = Disable; Disable = null!;
            var generated = Generated; Generated = null!;
            var real = Real; Real = null!;
            try
            {
                if (handle != 0) DestroyGeneration(handle);
                if (veto != null && readback != null) readback.Unmap(0);
            }
            finally
            {
                DisposeResource(readback);
                DisposeResource(disable);
                DisposeResource(generated);
                DisposeResource(real);
                Interlocked.Exchange(ref s_generationOwner, 0);
            }
        }
    }

    internal void ConfigureGeneration(bool requested, bool suspended, double rate, int multiplier, GpuFramePacer pacer, WaitHandle wake)
    {
        _renderWake = wake;
        // In a running FG session, DXR and NGX use only offscreen resources.
        // Let them overlap composition of the preceding real frame.
        DeferGenerationSlot = requested && !suspended && _generation != null && HasPresentationThrottle;
        if (!requested && !_generationRequested) return;
        _generationRequested = requested;
        _generationPacer = pacer;
        multiplier = Math.Clamp(multiplier, 2, 6);
        if (_generationRate != rate || _generationMultiplier != multiplier)
        {
            _resetGeneration = true;
            _generationFailure = DlssGenerationStatus.Off;
        }
        _generationMultiplier = multiplier;
        _generationRate = rate;
        _generationPolicy = !requested ? DlssGenerationStatus.Off :
            suspended ? DlssGenerationStatus.Suspended :
            _adapterVendorId != 0x10de || !_hardwareRaytracing ? DlssGenerationStatus.Unsupported :
            DlssGenerationStatus.Waiting;
        if (!requested) _generationFailure = DlssGenerationStatus.Off;
    }

    private void PrepareGeneration()
    {
        var source = _effect as IDlssGenerationSource;
        if (source != null)
        {
            source.SupplyGenerationInputs = false;
            source.PreviousGenerationSeconds = 0;
        }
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
            if (!_resetGeneration) source.PreviousGenerationSeconds = _generation.PreviousGenerationSeconds;
            _generation.PreviousGenerationSeconds = 0;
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
        if (_pipelines.GenerationOverlay == null) throw new InvalidOperationException("DLSS FG weather pipeline unavailable");
        if (sizeof(DlssGenerationFrame) != 376) throw new InvalidOperationException("DLSS FG ABI mismatch");
        session.Real = _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(OutputFormat, (uint)Width, (uint)Height, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget),
            ResourceStates.Common);
        _device.CreateRenderTargetView(session.Real, null, Rtv(6));
        session.Generated = _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(OutputFormat, (uint)Width, (uint)Height, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.UnorderedAccess);
        var descriptors = _srvs.GetCPUDescriptorHandleForHeapStart();
        _device.CreateShaderResourceView(session.Real, null, descriptors + 3 * _srvStride);
        _device.CreateShaderResourceView(session.Generated, null, descriptors + 4 * _srvStride);
        session.Disable = _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Buffer(4, ResourceFlags.AllowUnorderedAccess), ResourceStates.Common);
        session.Readback = _device.CreateCommittedResource(new HeapProperties(HeapType.Readback), HeapFlags.None,
            ResourceDescription.Buffer(4), ResourceStates.CopyDest);
        session.Veto = session.Readback.Map<byte>(0);
        BeginCommands();
        int result;
        try
        {
            result = DlssGenerationCreate(_device.NativePointer, _commands.NativePointer, (uint)Width, (uint)Height,
                (uint)_machiRenderSize.Width, (uint)_machiRenderSize.Height, out session.Handle);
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
        session.MaxMultiplier = (int)DlssGenerationGetMaxMultiplier(session.Handle);
        AppLog.Info($"DLSS FG initialized max={session.MaxMultiplier}x, {_machiRenderSize.Width}x{_machiRenderSize.Height} -> {Width}x{Height}, HDR={_hdr}");
    }

    private bool GenerateAndPresent(GenerationSession session, DlssGenerationFrame frame, float white, float peak,
        PipelineFrame? slot)
    {
        // Reset only the list between submissions. The allocator keeps all recordings
        // alive until the real output retires, including any skipped generated frames.
        var allocator = slot?.PostAllocator ?? _allocator;
        RecordComposition(white, peak, session.Real);
        Submit();
        if (_aaRecorded) CommitAntialiasTiming(SignalGpu());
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
        long firstGenerated = 0;
        bool skipOutput = false;
        bool retryAvailable = true;
        bool generated = false;
        for (int index = 1; index < session.Multiplier; index++)
        {
            if (index > 1 && (RenderWoken || _renderWake!.WaitOne(0)))
            {
                RenderWoken = true;
                break;
            }
            _commands.Reset(allocator);
            bool needOutput = !skipOutput && frame.Reset == 0;
            if (!EvaluateGeneration(session, frame, index, needOutput)) break;
            if (!needOutput) continue;
            // Also retires any previous subframe's use of the weather constants.
            WaitForGpu(SignalGpu());
            if (*session.Veto != 0) continue;
            if ((generated || DeferGenerationSlot) && !WaitForGenerationOutput(deadline)) break;
            deadline = 0;
            _commands.Reset(allocator);
            RecordGenerationOutput(session.Generated, true, (float)index / session.Multiplier, white, peak);
            Submit();
            if (!PresentFrame(true, out bool busy))
            {
                // At most one short non-vblank retry for the entire sequence.
                // Keep most of the remaining budget for the retained real frame.
                if (!busy || !retryAvailable || !RetryGeneratedFrame())
                {
                    skipOutput = true;
                    continue;
                }
                retryAvailable = false;
            }
            if (!generated) firstGenerated = Stopwatch.GetTimestamp();
            generated = true;
            session.GeneratedSubmissions++;
            deadline = _generationPacer!.NextOutputDeadline(session.Multiplier, SubmittedFrames, firstGenerated);
        }
        // Reset, veto and failed evaluation still need a slot for the real
        // frame. If a control wake interrupted the wait, leave the chain alone.
        if (!RenderWoken && (generated || DeferGenerationSlot || skipOutput))
            WaitForGenerationOutput(deadline);
        if (RenderWoken)
        {
            LastFrameRendered = true;
            // A copy or an evaluation without readback may still own the session.
            WaitForGpu(SignalGpu());
            ReleaseGeneration();
            _generationStatus = DlssGenerationStatus.Waiting;
            return false;
        }
        if (generated) session.ConsecutiveSkips = 0;
        else
        {
            session.Skipped++;
            if (session.ConsecutiveSkips < 4) session.ConsecutiveSkips++;
        }
        _commands.Reset(allocator);
        RecordGenerationOutput(session.Real, false, 1, white, peak);
        Submit();
        ulong retire = SignalGpu();
        bool submitted = PresentFrame(false, out bool realBusy);
        // DO_NOT_WAIT leaves the same buffer current on WAS_STILL_DRAWING.
        if (realBusy)
        {
            RenderWoken = !WaitForPresentationSlot(_renderWake!, long.MaxValue, retryReal: true);
            if (!RenderWoken) submitted = PresentFrame();
        }
        if (slot != null && _generationFailure == DlssGenerationStatus.Off)
            RetireBufferedMachi(retire);
        else
            WaitForGpu(retire);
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
        else if (generated && submitted)
        {
            if (!RenderWoken && _generationRate > 0)
                session.PreviousGenerationSeconds = SubmittedFrames / _generationRate;
            _generationStatus = DlssGenerationStatus.Active;
        }
        else if (frame.Reset != 0 || !submitted || session.ConsecutiveSkips >= 4)
            _generationStatus = DlssGenerationStatus.Waiting;
        return submitted;
    }

    private bool RetryGeneratedFrame()
    {
        long now = Stopwatch.GetTimestamp();
        double deadline = _generationPacer!.OutputDeadline(SubmittedFrames + 1);
        double remaining = deadline - now;
        if (remaining <= 0) return false;
        double retryAt = now + Math.Min(Stopwatch.Frequency * .001, remaining * .25);
        RenderWoken = !WaitForGenerationTimer(retryAt);
        return !RenderWoken && Stopwatch.GetTimestamp() < deadline &&
            PresentFrame(true, out _);
    }

    private bool WaitForGenerationTimer(double deadline)
    {
        long started = CaptureTimings ? Stopwatch.GetTimestamp() : 0;
        bool ready = _generationPacer!.WaitUntil(deadline);
        if (CaptureTimings) LastPacingMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return ready;
    }

    private bool WaitForGenerationOutput(double deadline)
    {
        bool ready = WaitForGenerationTimer(deadline) &&
            WaitForPresentationSlot(_renderWake!, long.MaxValue);
        RenderWoken = !ready;
        return ready;
    }

    private bool EvaluateGeneration(GenerationSession session, DlssGenerationFrame frame, int index, bool readVeto)
    {
        // Buffers decay to COMMON at the end of each ExecuteCommandLists batch.
        Transition(session.Disable, ResourceStates.Common, ResourceStates.UnorderedAccess);
        int result;
        try { result = DlssGenerationEvaluateMulti(session.Handle, _commands.NativePointer, &frame, (uint)(session.Multiplier - 1), (uint)index); }
        catch (Exception error)
        {
            AppLog.Caught(error);
            result = -1;
        }
        if (result == 0)
        {
            if (readVeto)
            {
                Transition(session.Disable, ResourceStates.UnorderedAccess, ResourceStates.CopySource);
                _commands.CopyResource(session.Readback, session.Disable);
            }
            _commands.ResourceBarrierUnorderedAccessView(session.Generated);
            Submit();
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

    private void RecordGenerationOutput(ID3D12Resource source, bool generated, float fraction, float white, float peak)
    {
        int index = (int)_swapChain.CurrentBackBufferIndex;
        var target = _backBuffers[index]!;
        var before = generated ? ResourceStates.UnorderedAccess : ResourceStates.NonPixelShaderResource;
        var after = generated ? ResourceStates.UnorderedAccess : ResourceStates.Common;
        if (_effect is IDlssGenerationSource { HasGenerationOverlay: true } overlay)
        {
            // The retained RGB10 background has replaced the FP16 scene.
            // Reuse that scene for a fresh transparent layer, even on a real-only fallback.
            Transition(_scene!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
            _commands.ClearRenderTargetView(Rtv(2), default);
            overlay.RecordGenerationOverlay(_commands, Rtv(2), fraction);
            Transition(_scene!, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
            Transition(source, before, ResourceStates.PixelShaderResource);
            Transition(target, ResourceStates.Common, ResourceStates.RenderTarget);
            _commands.SetDescriptorHeaps(_srvs);
            _commands.SetGraphicsRootSignature(_pipelines.Root);
            var start = _srvs.GetGPUDescriptorHandleForHeapStart();
            _commands.SetGraphicsRootDescriptorTable(0, start + (generated ? 4 : 3) * _srvStride);
            _commands.SetGraphicsRootDescriptorTable(2, start);
            float* constants = stackalloc float[6] { _hdr ? 1 : 0, white, peak, 1, 1f / Width, 1f / Height };
            _commands.SetGraphicsRoot32BitConstants(1, 6, constants, 0);
            _commands.RSSetViewport(0, 0, Width, Height, 0, 1);
            _commands.RSSetScissorRect(Width, Height);
            _commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _commands.OMSetRenderTargets(Rtv(index), null);
            _commands.SetPipelineState(_pipelines.GenerationOverlay);
            _commands.DrawInstanced(3, 1, 0, 0);
            Transition(target, ResourceStates.RenderTarget, ResourceStates.Common);
            Transition(source, ResourceStates.PixelShaderResource, after);
        }
        else
        {
            Transition(source, before, ResourceStates.CopySource);
            Transition(target, ResourceStates.Common, ResourceStates.CopyDest);
            _commands.CopyResource(target, source);
            Transition(target, ResourceStates.CopyDest, ResourceStates.Common);
            Transition(source, ResourceStates.CopySource, after);
        }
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
        if (!_disposed) FinishBufferedMachi();
        _generation = null;
        DisposeResource(session);
        AppLog.Info($"DLSS FG retired: evaluations={session.Evaluations}, generatedSubmitted={session.GeneratedSubmissions}, realSubmitted={session.RealSubmissions}, skipped={session.Skipped}");
    }
}
