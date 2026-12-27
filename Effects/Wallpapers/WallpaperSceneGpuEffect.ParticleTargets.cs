using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private readonly record struct ParticleDraw(ID3D12PipelineState State, bool Depth, bool Refract,
        int Normal, int NormalFormat, float Amount);

    private readonly Dictionary<(Pipeline, bool, bool), ID3D12PipelineState> _particleStates = [];
    private ID3D12Device? _particleDevice;
    private ID3D12Resource? _particleDepth;
    private ID3D12DescriptorHeap? _particleDepthViews;
    private CpuDescriptorHandle _dsv;
    private ID3D12Resource? _refraction;
    private int _refractionCount;
    private int RefractionSlot => _images.Length + TargetPool.Capacity;

    // A single FP16 snapshot is shared by all consumers. Copies and draws are ordered
    // on the same graphics queue; no effect can retain it past its own draw sequence.
    private void RequireSceneColor(ID3D12Device device)
    {
        if (++_refractionCount > 8) throw new InvalidDataException();
        _particleDevice = device;
    }

    private void CopySceneColor(ID3D12GraphicsCommandList commands, ID3D12Resource? sceneColor)
    {
        if (sceneColor == null || _refraction == null) throw new InvalidOperationException();
        commands.ResourceBarrierTransition(sceneColor, ResourceStates.RenderTarget, ResourceStates.CopySource);
        commands.ResourceBarrierTransition(_refraction, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
        commands.CopyResource(_refraction, sceneColor);
        commands.ResourceBarrierTransition(sceneColor, ResourceStates.CopySource, ResourceStates.RenderTarget);
        commands.ResourceBarrierTransition(_refraction, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
    }

    private ParticleDraw PrepareParticles(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded,
        WallpaperParticle particle)
    {
        bool depth = particle.DepthTest || particle.DepthWrite;
        if (particle.Rope != null && (depth || particle.Refract)) throw new InvalidDataException();
        if (depth)
        {
            _particleDevice = device;
            _particleDepthViews ??= device.CreateDescriptorHeap(new(DescriptorHeapType.DepthStencilView, 1));
            _dsv = _particleDepthViews.GetCPUDescriptorHandleForHeapStart();
        }
        int normal = -1;
        if (particle.Refract)
        {
            RequireSceneColor(device);
            if (particle.Normal != null) normal = Upload(device, loaded, particle.Normal);
        }
        Pipeline pipeline = particle.Palette != null ? Pipeline.DistanceSprite :
            particle.Rope != null ? particle.Additive ? Pipeline.RopeAdditive : Pipeline.RopeAlpha
            : particle.Refract ? particle.Additive ? Pipeline.RefractAdditive : Pipeline.RefractAlpha
            : particle.Additive ? Pipeline.ParticleAdditive : Pipeline.ParticleAlpha;
        var key = (pipeline, particle.DepthTest, particle.DepthWrite);
        if (!_particleStates.TryGetValue(key, out var state))
            _particleStates.Add(key, state = CreatePipeline(device, pipeline, particle.DepthTest, particle.DepthWrite));
        return new(state, depth, particle.Refract, normal, particle.NormalFormat, particle.RefractAmount);
    }

    // The host drains the previous frame before calling Resize. Both resources are shared by
    // all emitters and kept at the internal render resolution, independent of the source size.
    private void ResizeParticles(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 32L * 1024 * 1024)
            throw new NotSupportedException();
        var device = _particleDevice!;
        ID3D12Resource? depth = null, snapshot = null;
        try
        {
            if (_particleDepthViews != null)
                depth = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                    ResourceDescription.Texture2D(Format.D32_Float, (uint)width, (uint)height, 1, 1, 1, 0,
                        ResourceFlags.AllowDepthStencil), ResourceStates.DepthWrite, new ClearValue(Format.D32_Float, 1, 0));
            if (_refractionCount > 0)
                snapshot = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                    ResourceDescription.Texture2D(Format.R16G16B16A16_Float, (uint)width, (uint)height, 1, 1),
                    ResourceStates.PixelShaderResource);
            if (depth != null) device.CreateDepthStencilView(depth, null, _dsv);
            if (snapshot != null) device.CreateShaderResourceView(snapshot, null,
                _views.GetCPUDescriptorHandleForHeapStart() + RefractionSlot * _stride);
        }
        catch
        {
            GpuGraphics.DisposeResource(depth);
            GpuGraphics.DisposeResource(snapshot);
            throw;
        }
        GpuGraphics.DisposeResource(_particleDepth);
        GpuGraphics.DisposeResource(_refraction);
        _particleDepth = depth;
        _refraction = snapshot;
    }

    private void DrawParticles(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target,
        ID3D12Resource? sceneColor, GpuDescriptorHandle descriptors, in Layer layer, int first, int count)
    {
        var draw = layer.Draw;
        var texture = descriptors + layer.Passes[0].Source * _stride;
        commands.SetGraphicsRootDescriptorTable(1, texture);
        commands.SetGraphicsRootDescriptorTable(2, draw.Normal < 0 ? texture : descriptors + draw.Normal * _stride);
        commands.SetGraphicsRootDescriptorTable(3, texture);
        if (draw.Refract)
        {
            CopySceneColor(commands, sceneColor);
            commands.SetGraphicsRootDescriptorTable(4, descriptors + RefractionSlot * _stride);
            Vector4 parameters = new(1f / _size.Width, 1f / _size.Height, draw.Amount,
                draw.Normal < 0 ? -1 : draw.NormalFormat);
            commands.SetGraphicsRoot32BitConstants(0, 4, &parameters, 0);
        }
        else commands.SetGraphicsRootDescriptorTable(4, texture);
        if (draw.Depth) commands.OMSetRenderTargets(target, _dsv);
        commands.SetPipelineState(draw.State);
        commands.SetGraphicsRootShaderResourceView(5, _instances!.GPUVirtualAddress +
            (uint)(first * sizeof(ParticleInstance)));
        commands.DrawInstanced(4, (uint)count, 0, 0);
        if (draw.Depth) commands.OMSetRenderTargets(target);
    }

    private void DisposeParticleTargets()
    {
        foreach (var state in _particleStates.Values) GpuGraphics.DisposeResource(state);
        GpuGraphics.DisposeResource(_particleDepth);
        GpuGraphics.DisposeResource(_particleDepthViews);
        GpuGraphics.DisposeResource(_refraction);
        _particleDevice = null;
    }
}
