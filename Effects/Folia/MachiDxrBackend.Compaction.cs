using System;
using SharpGen.Runtime;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed unsafe partial class MachiDxrBackend
{
    private const uint MinimumCompactTriangles = 65_536;
    private const ulong AllocationPage = 64 * 1024;

    private struct BlasMove
    {
        internal Mesh Mesh;
        internal ID3D12Resource? Destination, Source;
    }

    private sealed class BlasCompaction(int count, ID3D12Resource sizes, ID3D12Resource readback)
    {
        internal readonly ulong[] Addresses = new ulong[count];
        internal readonly BlasMove[] Moves = new BlasMove[count];
        internal readonly ID3D12Resource Sizes = sizes, Readback = readback;
        internal bool Ready;
        internal int CopySlot = -1;
    }

    private IDXGIAdapter3? _memoryAdapter;
    private BlasCompaction? _blasCompaction;

    private static RaytracingAccelerationStructureBuildFlags RigidBlasFlags(uint indexCount) =>
        indexCount >= MinimumCompactTriangles * 3
            ? RaytracingAccelerationStructureBuildFlags.AllowCompaction
            : RaytracingAccelerationStructureBuildFlags.None;

    private void InitializeBlasCompaction()
    {
        const RaytracingAccelerationStructureBuildFlags flag = RaytracingAccelerationStructureBuildFlags.AllowCompaction;
        int count = 0;
        foreach (var mesh in _instances)
            if ((mesh.Inputs.Flags & flag) != 0) count++;
        if (count == 0) return;

        ID3D12Resource? sizes = null;
        try
        {
            if (_memoryAdapter == null)
            {
                using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory4>(false);
                _memoryAdapter = Keep(factory.EnumAdapterByLuid<IDXGIAdapter3>(
                    System.Runtime.CompilerServices.Unsafe.BitCast<long, Vortice.Luid>(_device.AdapterLuid)));
            }
            ulong bytes = (ulong)count * sizeof(ulong);
            sizes = SceneBuffer(bytes, HeapType.Default, Write, ResourceFlags.AllowUnorderedAccess);
            var readback = SceneBuffer(bytes, HeapType.Readback, ResourceStates.CopyDest);
            var plan = new BlasCompaction(count, sizes, readback);
            int index = 0;
            foreach (var mesh in _instances)
            {
                if ((mesh.Inputs.Flags & flag) == 0) continue;
                plan.Moves[index].Mesh = mesh;
                plan.Addresses[index++] = mesh.Blas.GPUVirtualAddress;
            }
            _blasCompaction = plan;
        }
        catch (SharpGenException error) when (_device.DeviceRemovedReason.Success)
        {
            if (sizes != null) ReleaseUpload(sizes);
            Service.AppLog.Caught(error);
        }
    }

    // The original BLAS builds have already issued their UAV barriers.
    private void RecordBlasSizes(ID3D12GraphicsCommandList4 commands)
    {
        if (_blasCompaction is not { } plan) return;
        commands.EmitRaytracingAccelerationStructurePostbuildInfo(new RaytracingAccelerationStructurePostBuildInfoDescription
        {
            DestBuffer = plan.Sizes.GPUVirtualAddress,
            InfoType = RaytracingAccelerationStructurePostBuildInfoType.CompactedSize
        }, plan.Addresses);
        commands.ResourceBarrierTransition(plan.Sizes, Write, ResourceStates.CopySource);
        commands.CopyBufferRegion(plan.Readback, 0, plan.Sizes, 0, (ulong)plan.Moves.Length * sizeof(ulong));
    }

    // The host has retired this slot, or the entire queue on the serial path.
    // A switch to serial rendering can otherwise strand a copy from slot 1.
    internal void RetireGeometryUploads(int slot = -1, bool prepareTargets = true)
    {
        var plan = _blasCompaction;
        if (plan is { CopySlot: >= 0 } && (slot < 0 || plan.CopySlot == slot))
        {
            foreach (var move in plan.Moves)
                if (move.Source != null) ReleaseUpload(move.Source);
            _blasCompaction = null;
            return;
        }
        if (_initialUploadSlot < 0 || (slot >= 0 && _initialUploadSlot != slot)) return;
        ReleaseInitialUploads();
        if (plan == null) return;
        try
        {
            plan.Ready = prepareTargets && PrepareCompactTargets(plan);
        }
        catch (SharpGenException error) when (_device.DeviceRemovedReason.Success)
        {
            // Nothing has been submitted or rebound. Keep tracing the original trees.
            Service.AppLog.Caught(error);
        }
        finally
        {
            ReleaseUpload(plan.Sizes);
            ReleaseUpload(plan.Readback);
            if (!plan.Ready)
            {
                foreach (var move in plan.Moves)
                    if (move.Destination != null) ReleaseUpload(move.Destination);
                _blasCompaction = null;
            }
        }
    }

    private bool PrepareCompactTargets(BlasCompaction plan)
    {
        // Old and new trees coexist until the copy submission retires. Leave
        // room for the next frame and for other processes changing the budget.
        var memory = _memoryAdapter!.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
        ulong reserve = Math.Max(64UL * 1024 * 1024, memory.Budget / 32);
        if (memory.CurrentUsage >= memory.Budget || memory.Budget - memory.CurrentUsage <= reserve) return false;
        ulong available = memory.Budget - memory.CurrentUsage - reserve;
        bool any = false;
        ulong* sizes = plan.Readback.Map<ulong>(0);
        try
        {
            for (int i = 0; i < plan.Moves.Length; i++)
            {
                ref var move = ref plan.Moves[i];
                ulong original = move.Mesh.Blas.Description.Width;
                ulong bytes = sizes[i];
                if (bytes == 0 || bytes >= original || original - bytes < AllocationPage) continue;
                ulong committed = (bytes + AllocationPage - 1) & ~(AllocationPage - 1);
                if (committed > available) continue;
                move.Destination = SceneBuffer((bytes + 255) & ~255UL, HeapType.Default,
                    ResourceStates.RaytracingAccelerationStructure, ResourceFlags.AllowUnorderedAccess);
                available -= committed;
                any = true;
            }
        }
        finally { plan.Readback.Unmap(0); }
        return any;
    }

    private bool RecordBlasCompaction(ID3D12GraphicsCommandList4 commands, int slot)
    {
        if (_blasCompaction is not { Ready: true } plan) return false;
        foreach (ref var move in plan.Moves.AsSpan())
        {
            if (move.Destination == null) continue;
            move.Source = move.Mesh.Blas;
            commands.CopyRaytracingAccelerationStructure(move.Destination.GPUVirtualAddress,
                move.Source.GPUVirtualAddress, RaytracingAccelerationStructureCopyMode.Compact);
            commands.ResourceBarrierUnorderedAccessView(move.Destination);
            move.Mesh.Blas = move.Destination;
        }
        // WriteInstance must see the new addresses before building this frame's TLAS.
        plan.Ready = false;
        plan.CopySlot = slot;
        return true;
    }
}
