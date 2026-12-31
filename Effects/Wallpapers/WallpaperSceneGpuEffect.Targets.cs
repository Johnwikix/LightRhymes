using System;
using Vortice.Direct3D12;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed class TargetHeap(ID3D12Device device, HeapDescription description)
    {
        internal readonly ID3D12Heap Storage = device.CreateHeap<ID3D12Heap>(description);
        internal ID3D12Resource? Active;

        // A skipped layer, visibility bypass or preview may change which resource
        // was last written. Activate on the actual command, never on graph order.
        internal bool Activate(ID3D12GraphicsCommandList commands, ID3D12Resource resource)
        {
            if (ReferenceEquals(Active, resource)) return false;
            // D3D12 permits a null before-resource for the first activation.
            commands.ResourceBarrierAliasing(Active!, resource);
            Active = resource;
            return true;
        }
    }

    private struct GroupAllocation
    {
        internal UInt128 Layers;
        internal ulong Bytes;
        internal int Pixels;
        internal int Count;
        internal WallpaperTargetFormat Format;
    }

    private TargetHeap?[]? _targetHeaps;

    private static ResourceDescription TargetDescription(WallpaperTargetSpec spec) =>
        ResourceDescription.Texture2D(StorageFormat(spec.Format), (uint)spec.Width, (uint)spec.Height,
            1, 1, 1, 0, ResourceFlags.AllowRenderTarget);

    // Select an entire graph before any uploads, worker bindings or histories.
    // A failed optional PSO can also change the format needed by the old terminal.
    private bool PrepareGraph(ID3D12Device device)
    {
        if (_source!.TargetPlan is { } plan)
        {
            bool? available = _dialectAvailable;
            if (_source.VerifyTargetPlan() &&
                PrepareDialectPipelines(device, _source) && PrepareTargets(device, plan)) return true;
            DisposeDialects();
            _dialectAvailable = available;
            _source = _source.WithoutTargetAliases();
            AppLog.Info("Wallpaper targets: using the original graph without cross-size reuse.");
        }
        return PrepareDialectPipelines(device, _source);
    }

    private bool PrepareTargets(ID3D12Device device, WallpaperTargetPlan plan, bool expanded = false)
    {
        var slots = plan.Slots;
        if (slots.Length < (expanded ? 1 : 2) || slots.Length > TargetPool.Capacity) return false;
        Span<GroupAllocation> groups = stackalloc GroupAllocation[slots.Length];
        groups.Clear();
        var descriptions = new ResourceDescription[slots.Length];
        // Normal non-MSAA RT heaps have 64 KiB alignment. Reject any layout
        // outside that class. Include unshared and persistent targets in totals.
        const ulong alignment = 65536;
        ulong bytes = 0;
        long pixels = 0;
        try
        {
            for (int i = 0; i < slots.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var slot = slots[i];
                var spec = slot.Spec;
                if ((uint)slot.Group >= (uint)groups.Length || slot.Layers == 0 ||
                    spec.Width is <= 0 or > 16384 || spec.Height is <= 0 or > 16384 ||
                    spec.BytesPerPixel <= 0) return false;
                ref var group = ref groups[slot.Group];
                if ((group.Layers & slot.Layers) != 0 ||
                    group.Count > 0 && group.Format != spec.Format) return false;
                var description = TargetDescription(spec);
                descriptions[i] = description;
                var allocation = device.GetResourceAllocationInfo(description);
                if (allocation.Alignment != alignment || allocation.SizeInBytes == 0 ||
                    allocation.SizeInBytes > (ulong)(expanded ? WallpaperSceneCapacity.TargetBytes : WallpaperTargetPool.ByteLimit) ||
                    allocation.SizeInBytes % alignment != 0) return false;
                int area = spec.Width * spec.Height;
                group.Format = spec.Format;
                group.Layers |= slot.Layers;
                group.Count++;
                group.Pixels = Math.Max(group.Pixels, area);
                group.Bytes = Math.Max(group.Bytes, allocation.SizeInBytes);
            }
            bool shared = false;
            foreach (ref readonly var group in groups)
            {
                pixels += group.Pixels;
                bytes += group.Bytes;
                shared |= group.Count > 1;
            }
            if (!expanded && !shared ||
                pixels > (expanded ? WallpaperSceneCapacity.TargetPixels : WallpaperTargetPool.PixelLimit) ||
                bytes > (ulong)(expanded ? WallpaperSceneCapacity.TargetBytes : WallpaperTargetPool.ByteLimit)) return false;

            _targetHeaps = new TargetHeap?[groups.Length];
            _scratch.EnsureCapacity(slots.Length);
            for (int i = 0; i < groups.Length; i++)
            {
                if (groups[i].Count < 2) continue;
                cancellation.ThrowIfCancellationRequested();
                var desc = new HeapDescription(groups[i].Bytes, HeapType.Default, alignment,
                    HeapFlags.AllowOnlyRtDomainShaderTextures);
                _targetHeaps[i] = new(device, desc);
            }
            for (int i = 0; i < slots.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var heap = _targetHeaps[slots[i].Group];
                _scratch.Add(heap == null
                    ? device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                        descriptions[i], ResourceStates.PixelShaderResource)
                    : device.CreatePlacedResource<ID3D12Resource>(heap.Storage, 0, descriptions[i],
                        ResourceStates.PixelShaderResource, null));
            }
            return true;
        }
        catch (SharpGen.Runtime.SharpGenException e) when (!device.DeviceRemovedReason.Failure)
        {
            DisposeTargets();
            AppLog.Caught(e, "Cannot place optional wallpaper render targets.");
            return false;
        }
    }

    private void DisposeTargets()
    {
        foreach (var resource in _scratch) GpuGraphics.DisposeResource(resource);
        _scratch.Clear();
        if (_targetHeaps == null) return;
        foreach (var heap in _targetHeaps) GpuGraphics.DisposeResource(heap?.Storage);
        _targetHeaps = null;
    }
}
