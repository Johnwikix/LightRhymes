using System;
using Vortice.Direct3D12;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed unsafe partial class MachiDxrBackend
{
    // Key, accumulation and resolved data occupy 8 + 16 + 16 bytes per entry.
    private const uint SharcEntries = 1u << 20;
    private bool _sharcRequested, _sharcNeedsClear;
    private uint _sharcCellSize;
    private ID3D12Resource? _gridKeys, _gridAccumulation, _gridResolved;
    internal bool SharcActive => _gridResolved != null;

    // Called only when attaching a pipeline or reconfiguring after a queue drain.
    private void ConfigureSharc()
    {
        if (!_sharcRequested || _tracePipeline?.SupportsSharc != true)
        {
            ReleaseSharc();
            return;
        }

        _sharcCellSize = (uint)Math.Max(6, Math.Max((_width + 319) / 320, (_height + 179) / 180));
        _sharcNeedsClear = true;
        if (SharcActive) return;
        try
        {
            _gridKeys = CreateBuffer(SharcEntries * 8, HeapType.Default, Write, ResourceFlags.AllowUnorderedAccess);
            _gridAccumulation = CreateBuffer(SharcEntries * 16, HeapType.Default, Write, ResourceFlags.AllowUnorderedAccess);
            _gridResolved = CreateBuffer(SharcEntries * 16, HeapType.Default, Write, ResourceFlags.AllowUnorderedAccess);
        }
        catch (SharpGen.Runtime.SharpGenException error) when (error.HResult == unchecked((int)0x8007000E))
        {
            ReleaseSharc();
            AppLog.Caught(error, "Insufficient memory for SHaRC, using ordinary path tracing");
        }
    }

    private void ReleaseSharc()
    {
        _gridResolved?.Dispose();
        _gridResolved = null;
        _gridAccumulation?.Dispose();
        _gridAccumulation = null;
        _gridKeys?.Dispose();
        _gridKeys = null;
    }

    private void RecordSharc(ID3D12GraphicsCommandList4 list, TracePipeline pipeline, uint cellSize, bool reset)
    {
        // Shaders branch on SharcCellSize. Keep root descriptors valid even with the cache disabled.
        list.SetComputeRootUnorderedAccessView(16, (_gridKeys ?? _primaryHits!).GPUVirtualAddress);
        list.SetComputeRootUnorderedAccessView(17, (_gridAccumulation ?? _primaryHits!).GPUVirtualAddress);
        list.SetComputeRootUnorderedAccessView(18, (_gridResolved ?? _primaryHits!).GPUVirtualAddress);
        if (cellSize == 0) return; // Also skip a second update when an RR dispatch is retraced.

        // Each pass accesses several UAVs, shared in submission order across all frame slots.
        list.ResourceBarrierUnorderedAccessView(null!);
        if (reset || _sharcNeedsClear)
        {
            list.SetPipelineState(pipeline.ClearSharc!);
            list.Dispatch(SharcEntries / 64, 1, 1);
            list.ResourceBarrierUnorderedAccessView(null!);
            _sharcNeedsClear = false;
        }
        uint step = 8 * cellSize;
        list.SetPipelineState(pipeline.UpdateSharc!);
        list.Dispatch(((uint)_width + step - 1) / step, ((uint)_height + step - 1) / step, 1);
        list.ResourceBarrierUnorderedAccessView(null!);
        list.SetPipelineState(pipeline.ResolveSharc!);
        list.Dispatch(SharcEntries / 64, 1, 1);
        list.ResourceBarrierUnorderedAccessView(null!);
    }
}
