using System;
using System.Collections.Generic;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service.SonicModes;
using PrimitiveTopology = Vortice.Direct3D.PrimitiveTopology;

namespace WinExSpectrumTest.Effects.Sonic.Community;

/// <summary>Package-local resources. The host owns both command queues, pipelines and render targets.</summary>
internal sealed class SonicGraph : IDisposable
{
    private const ResourceStates Read = ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource;
    private const DescriptorHeapType HeapTypeViews = DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView;
    private const Format LocalFormat = Format.R32G32B32A32_Float;
    private const int SrvCount = 10;
    private const int TableSize = SrvCount + 1;

    private readonly ID3D12Device _device;
    private readonly SonicPipelines _pipelines;
    private readonly GpuRenderSize _size;
    private readonly bool _temporal;
    private readonly int _frames;
    private readonly Texture[] _textures;
    private readonly SonicPass[] _passes;
    private readonly Texture?[] _outputs;
    private readonly int _sceneCount;
    private readonly bool _hasHistory;
    private readonly ID3D12DescriptorHeap _views;
    private readonly int _stride;
    private readonly ID3D12Resource? _sceneColor;
    private readonly ID3D12Resource? _overlayColor;
    private int _uploadSlot = -1;
    private int _phase = -1;
    private int _tableOffset;
    private bool _disposed;

    internal SonicGraph(ID3D12Device device, SonicPackage package, SonicPipelines pipelines,
        GpuRenderSize size, int frames, bool temporal)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frames, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(frames, 2);
        _device = device;
        _pipelines = pipelines;
        _frames = frames;
        _temporal = temporal;
        _size = size;
        _textures = new Texture[package.Manifest.Textures.Length];
        _passes = package.Manifest.Passes;
        _outputs = new Texture?[_passes.Length];
        try
        {
            var names = new Dictionary<string, Texture>(StringComparer.Ordinal);
            for (int i = 0; i < _textures.Length; i++)
            {
                var spec = package.Manifest.Textures[i];
                _hasHistory |= spec.History;
                var texture = _textures[i] = new Texture(spec);
                texture.Initialize(device, package, frames);
                names.Add(spec.Id, texture);
            }
            for (int i = 0; i < _passes.Length; i++)
            {
                var pass = _passes[i];
                bool overlay = pass.Stage == "overlay";
                if (!overlay) _sceneCount++;
                if (pass.Write != null) _outputs[i] = names[pass.Write];
                if (!pass.Color) continue;
                // Each stage executes in order on its own queue, so one copy per stage suffices.
                if (overlay) _overlayColor ??= CreateColor(true);
                else _sceneColor ??= CreateColor(false);
            }

            _stride = (int)device.GetDescriptorHandleIncrementSize(HeapTypeViews);
            int variants = _hasHistory ? 4 : frames;
            _views = device.CreateDescriptorHeap(new(HeapTypeViews,
                (uint)(variants * _passes.Length * TableSize), DescriptorHeapFlags.ShaderVisible));
            for (int variant = 0; variant < variants; variant++)
                CreateTables(names, variant);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private ID3D12Resource CreateColor(bool overlay) => _device.CreateCommittedResource(
        new HeapProperties(HeapType.Default), HeapFlags.None,
        ResourceDescription.Texture2D(Format.R16G16B16A16_Float, (uint)Width(overlay), (uint)Height(overlay), 1, 1), Read);

    private int Width(bool overlay) => overlay && _temporal ? _size.OutputWidth : _size.Width;
    private int Height(bool overlay) => overlay && _temporal ? _size.OutputHeight : _size.Height;

    private static ShaderResourceViewDescription View(Format format, bool zero = false)
    {
        const ShaderComponentMappingSource z = ShaderComponentMappingSource.ForceValue0;
        return new()
        {
            Format = format,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = zero ? ShaderComponentMapping.Encode(z, z, z, z) : ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
        };
    }

    private void CreateTables(Dictionary<string, Texture> names, int variant)
    {
        int phase = variant & 1;
        for (int i = 0; i < _passes.Length; i++)
        {
            var pass = _passes[i];
            var table = _views.GetCPUDescriptorHandleForHeapStart() + (variant * _passes.Length + i) * TableSize * _stride;
            var color = i < _sceneCount ? _sceneColor : _overlayColor;
            _device.CreateShaderResourceView(pass.Color ? color : null, View(Format.R16G16B16A16_Float), table);
            _device.CreateShaderResourceView(null, View(Format.R32_Float), table + _stride);
            for (int j = 0; j < SrvCount - 2; j++)
            {
                ID3D12Resource? input = null;
                bool previous = false;
                if (j < pass.Reads.Length)
                {
                    string name = pass.Reads[j];
                    previous = name.StartsWith("previous.", StringComparison.Ordinal);
                    if (previous) name = name["previous.".Length..];
                    input = names[name].At(previous ? phase ^ 1 : phase);
                }
                // The previous overlay may still read this texture. A zero swizzle preserves
                // GetDimensions on reset without clearing an in-flight resource on another queue.
                _device.CreateShaderResourceView(input, View(LocalFormat, previous && variant >= 2), table + (j + 2) * _stride);
            }
            if (_outputs[i] is { } output)
                _device.CreateUnorderedAccessView(output.At(phase), null, null, table + SrvCount * _stride);
        }
    }

    internal void Record(ID3D12GraphicsCommandList commands, bool overlay, int slot, ulong frameAddress, ulong audioAddress,
        ID3D12Resource target, CpuDescriptorHandle rtv, ID3D12Resource? depth, CpuDescriptorHandle dsv,
        CpuDescriptorHandle motionRtv, CpuDescriptorHandle reactiveRtv, bool reset)
    {
        if (!overlay)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)slot, (uint)_frames);
            if (_phase < 0)
            {
                foreach (var texture in _textures) texture.Upload(commands);
                _uploadSlot = slot;
                reset = true;
            }
            else if (_uploadSlot == slot)
            {
                // The host only reselects a slot after its last GPU consumer retires.
                foreach (var texture in _textures) texture.ReleaseUpload();
                _uploadSlot = -1;
            }
            // Two slots alternate under the host's post fence. A single slot still needs
            // two distinct history textures when a dispatch reads its previous output.
            if (_frames == 1 && _hasHistory) _phase = _phase == 0 ? 1 : 0;
            else _phase = slot;
            int variant = _phase + (reset && _hasHistory ? 2 : 0);
            _tableOffset = variant * _passes.Length;
        }
        int first = overlay ? _sceneCount : 0;
        int end = overlay ? _passes.Length : _sceneCount;
        if (first == end) return;
        commands.SetDescriptorHeaps(_views);
        commands.RSSetViewport(0, 0, Width(overlay), Height(overlay), 0, 1);
        commands.RSSetScissorRect(Width(overlay), Height(overlay));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ReadOnlySpan<CpuDescriptorHandle> targets = stackalloc CpuDescriptorHandle[3] { rtv, motionRtv, reactiveRtv };
        for (int i = first; i < end; i++)
        {
            var pass = _passes[i];
            int offset = (_tableOffset + i) * TableSize * _stride;
            var table = _views.GetGPUDescriptorHandleForHeapStart() + offset;
            commands.SetPipelineState(_pipelines.States[i]);
            if (_outputs[i] is { } output)
            {
                Dispatch(commands, output, table, frameAddress, audioAddress);
                continue;
            }
            if (pass.Color) CopyColor(commands, target, overlay ? _overlayColor! : _sceneColor!);
            if (pass.Depth)
            {
                ArgumentNullException.ThrowIfNull(depth);
                _device.CreateShaderResourceView(depth, View(Format.R32_Float),
                    _views.GetCPUDescriptorHandleForHeapStart() + offset + _stride);
                commands.ResourceBarrierTransition(depth, ResourceStates.DepthWrite, Read);
            }
            if (_temporal && pass.DepthWrite) commands.OMSetRenderTargets(3, targets, false, dsv);
            else commands.OMSetRenderTargets(rtv, pass.DepthTest ? dsv : null);
            commands.SetGraphicsRootSignature(_pipelines.Root);
            commands.SetGraphicsRootConstantBufferView(0, frameAddress);
            commands.SetGraphicsRootConstantBufferView(1, audioAddress);
            commands.SetGraphicsRootDescriptorTable(2, table);
            commands.DrawInstanced((uint)pass.Vertices, (uint)pass.Instances, 0, 0);
            if (pass.Depth) commands.ResourceBarrierTransition(depth!, Read, ResourceStates.DepthWrite);
        }
    }

    private void Dispatch(ID3D12GraphicsCommandList commands, Texture output, GpuDescriptorHandle table,
        ulong frameAddress, ulong audioAddress)
    {
        var texture = output.At(_phase);
        var uav = table + SrvCount * _stride;
        commands.ResourceBarrierTransition(texture, Read, ResourceStates.UnorderedAccess);
        // SonicCS writes every texel, including a zero for non-finite author output.
        commands.SetComputeRootSignature(_pipelines.Root);
        commands.SetComputeRootConstantBufferView(0, frameAddress);
        commands.SetComputeRootConstantBufferView(1, audioAddress);
        commands.SetComputeRootDescriptorTable(2, table);
        commands.SetComputeRootDescriptorTable(3, uav);
        commands.Dispatch(output.GroupsX, output.GroupsY, 1);
        commands.ResourceBarrierTransition(texture, ResourceStates.UnorderedAccess, Read);
    }

    private static void CopyColor(ID3D12GraphicsCommandList commands, ID3D12Resource target, ID3D12Resource copy)
    {
        commands.ResourceBarrierTransition(target, ResourceStates.RenderTarget, ResourceStates.CopySource);
        commands.ResourceBarrierTransition(copy, Read, ResourceStates.CopyDest);
        commands.CopyResource(copy, target);
        commands.ResourceBarrierTransition(copy, ResourceStates.CopyDest, Read);
        commands.ResourceBarrierTransition(target, ResourceStates.CopySource, ResourceStates.RenderTarget);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        GpuGraphics.DisposeResource(_views);
        GpuGraphics.DisposeResource(_sceneColor);
        GpuGraphics.DisposeResource(_overlayColor);
        foreach (var texture in _textures) GpuGraphics.DisposeResource(texture);
    }

    private sealed class Texture(SonicTexture spec) : IDisposable
    {
        private ID3D12Resource _first = null!;
        private ID3D12Resource? _second;
        private ID3D12Resource? _upload;
        private PlacedSubresourceFootPrint _layout;
        internal readonly uint GroupsX = (uint)(spec.Width + 7) / 8;
        internal readonly uint GroupsY = (uint)(spec.Height + 7) / 8;
        internal ID3D12Resource At(int phase) => phase == 0 ? _first : _second ?? _first;

        internal unsafe void Initialize(ID3D12Device device, SonicPackage package, int frames)
        {
            var description = ResourceDescription.Texture2D(LocalFormat, (uint)spec.Width, (uint)spec.Height, 1, 1,
                1, 0, spec.Source == null ? ResourceFlags.AllowUnorderedAccess : ResourceFlags.None);
            _first = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                description, spec.Source == null ? Read : ResourceStates.CopyDest);
            if (spec.Source == null)
            {
                if (spec.History || frames == 2)
                    _second = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None, description, Read);
                return;
            }
            var bytes = package.Data[spec.Source];
            int row = spec.Width * 16;
            int pitch = (row + 255) & ~255;
            _layout.Footprint = new SubresourceFootPrint(LocalFormat, (uint)spec.Width, (uint)spec.Height, 1, (uint)pitch);
            _upload = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
                ResourceDescription.Buffer((ulong)(pitch * spec.Height)), ResourceStates.GenericRead);
            byte* mapped = _upload.Map<byte>(0);
            try
            {
                for (int y = 0; y < spec.Height; y++)
                    bytes.AsSpan(y * row, row).CopyTo(new Span<byte>(mapped + y * pitch, row));
            }
            finally { _upload.Unmap(0); }
        }

        internal void Upload(ID3D12GraphicsCommandList commands)
        {
            if (_upload == null) return;
            commands.CopyTextureRegion(new TextureCopyLocation(_first, 0), 0, 0, 0,
                new TextureCopyLocation(_upload, _layout), null);
            commands.ResourceBarrierTransition(_first, ResourceStates.CopyDest, Read);
        }

        internal void ReleaseUpload()
        {
            GpuGraphics.DisposeResource(_upload);
            _upload = null;
        }

        public void Dispose()
        {
            ReleaseUpload();
            GpuGraphics.DisposeResource(_first);
            GpuGraphics.DisposeResource(_second);
        }
    }
}
