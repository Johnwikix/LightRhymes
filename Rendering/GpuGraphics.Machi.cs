using Vortice.Direct3D12;

namespace WinExSpectrumTest.Rendering;

internal sealed unsafe partial class GpuGraphics : IMachiTraceSubmission
{
    private bool _machiSlots;
    private ulong _machiRetire;
    private bool CanBufferMachi => _hardwareRaytracing && _adapterVendorId == 0x10de;

    private void FinishBufferedMachi()
    {
        if (_machiRetire == 0) return;
        WaitForGpu(_machiRetire);
        _machiRetire = 0;
    }

    private bool TryRecordBufferedMachi(double elapsed)
    {
        if (!_machiSlots || (_generation == null && (_generationRequested || VerticalSyncEnabled)) || !_hasPresentedEffectFrame ||
            _effect is not IMachiRenderEffect { CanBufferMachiFrame: true } stage)
            return false;

        var slot = _frames[_nextFrameIndex]!;
        WaitForGpu(slot.RetireFenceValue);
        if (!stage.TryPrepareBufferedFrame(elapsed, _nextFrameIndex)) return false;

        // Only uploads and command memory rotate. All GPU-only targets are ordered
        // on the same direct queue, including the single host scene at RTV 2.
        slot.SceneAllocator.Reset();
        _commands = slot.SceneCommands;
        _commands.Reset(slot.SceneAllocator);
        Transition(_scene!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
        stage.RecordScene(_commands, Rtv(2), new(_aaMeasureFrame ? _aaQueries : null), this);
        Transition(_scene!, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        return true;
    }

    ID3D12GraphicsCommandList4 IMachiTraceSubmission.SubmitTrace()
    {
        var slot = _frames[_nextFrameIndex]!;
        Submit();
        // The post fence retires both lists on this queue. If recording aborts,
        // the worker drains the queue before disposing either allocator.
        // Allow the new trace to run while protecting the previous NRD or
        // reconstruction dispatch. Never wait inside the shared NGX lock.
        FinishBufferedMachi();
        slot.PostAllocator.Reset();
        _commands = slot.PostCommands;
        _commands.Reset(slot.PostAllocator);
        return (ID3D12GraphicsCommandList4)_commands;
    }

    private void SubmitBufferedMachi(float white, float peak)
    {
        RecordComposition(white, peak);
        Submit();
        ulong rendered = SignalGpu();
        CommitAntialiasTiming(rendered);
        RetireBufferedMachi(rendered);
    }

    private void RetireBufferedMachi(ulong fence)
    {
        _machiRetire = fence;
        _frames[_nextFrameIndex]!.RetireFenceValue = _machiRetire;
        _nextFrameIndex = (_nextFrameIndex + 1) % PipelineDepth;
        // A failed denoiser or upscaler can have recorded fallback work. Retire it
        // before the next frame releases or rebinds any associated resources.
        if (_effect is not IMachiRenderEffect { CanBufferMachiFrame: true })
            FinishBufferedMachi();
    }
}
