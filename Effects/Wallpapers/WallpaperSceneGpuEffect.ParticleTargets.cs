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

    private readonly Dictionary<(Pipeline, bool, bool), ID3D12PipelineState> _drawStates = [];
    private ID3D12Device? _targetDevice;
    private ID3D12Resource? _sceneDepth;
    private ID3D12DescriptorHeap? _sceneDepthViews;
    private CpuDescriptorHandle _dsv;
    private ID3D12Resource? _refraction;
    private ID3D12Resource? _reflection;
    private int _reflectionSlot = -1;
    private int _refractionCount;
    private int RefractionSlot => _images.Length + TargetPool.Capacity;

    // Models, perspective layers and sprites draw into the same depth space.
    // Local effect passes and the final bloom never bind this attachment.
    private void RequireDepth(ID3D12Device device)
    {
        _targetDevice = device;
        _sceneDepthViews ??= device.CreateDescriptorHeap(new(DescriptorHeapType.DepthStencilView, 1));
        _dsv = _sceneDepthViews.GetCPUDescriptorHandleForHeapStart();
    }

    // An immediate image/sprite capture can share its FP16 snapshot with the
    // next capture. The planar model reflection must survive these copies.
    private void RequireSceneColor(ID3D12Device device)
    {
        if (++_refractionCount > 8) throw new InvalidDataException();
        _targetDevice = device;
    }

    private void CopySceneColor(ID3D12GraphicsCommandList commands, ID3D12Resource? sceneColor,
        bool reflection = false)
    {
        var destination = reflection ? _reflection : _refraction;
        if (sceneColor == null || destination == null) throw new InvalidOperationException();
        commands.ResourceBarrierTransition(sceneColor, ResourceStates.RenderTarget, ResourceStates.CopySource);
        commands.ResourceBarrierTransition(destination, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
        commands.CopyResource(destination, sceneColor);
        commands.ResourceBarrierTransition(sceneColor, ResourceStates.CopySource, ResourceStates.RenderTarget);
        commands.ResourceBarrierTransition(destination, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
    }

    private ID3D12PipelineState? ImageDepthState(ID3D12Device device, WallpaperImageDepth depth, bool skin)
    {
        if (!depth.Enabled) return null;
        RequireDepth(device);
        return DrawState(device, skin ? Pipeline.Skin : Pipeline.Layer, depth.Test, depth.Write);
    }

    private ID3D12PipelineState DrawState(ID3D12Device device, Pipeline pipeline, bool test, bool write)
    {
        var key = (pipeline, test, write);
        if (!_drawStates.TryGetValue(key, out var state))
            _drawStates.Add(key, state = CreatePipeline(device, pipeline, test, write));
        return state;
    }

    private ParticleDraw PrepareParticles(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded,
        WallpaperParticle particle)
    {
        bool depth = particle.DepthTest || particle.DepthWrite;
        if (particle.Rope != null && (depth || particle.Refract)) throw new InvalidDataException();
        if (depth) RequireDepth(device);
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
        var state = DrawState(device, pipeline, particle.DepthTest, particle.DepthWrite);
        return new(state, depth, particle.Refract, normal, particle.NormalFormat, particle.RefractAmount);
    }

    // The host drains the previous frame before calling Resize. These resources are shared by
    // the entire scene at the internal render resolution, independent of the source size.
    private void ResizeSceneTargets(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 32L * 1024 * 1024)
            throw new NotSupportedException();
        var device = _targetDevice!;
        ID3D12Resource? depth = null, snapshot = null, reflection = null;
        ID3D12Resource Snapshot(bool canvas = false) => device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(Format.R16G16B16A16_Float, (uint)width, (uint)height, 1, 1, 1, 0,
                canvas ? ResourceFlags.AllowRenderTarget : ResourceFlags.None),
            ResourceStates.PixelShaderResource);
        try
        {
            if (_sceneDepthViews != null)
                depth = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                    ResourceDescription.Texture2D(_volume == null ? Format.D32_Float : Format.R32_Typeless,
                        (uint)width, (uint)height, 1, 1, 1, 0,
                        ResourceFlags.AllowDepthStencil), ResourceStates.DepthWrite, new ClearValue(Format.D32_Float, 1, 0));
            if (_refractionCount > 0) snapshot = Snapshot(_canvasViews != null);
            if (_reflectionSlot >= 0) reflection = Snapshot();
            if (depth != null)
            {
                _volume?.Resize(this, device, depth, width, height);
                device.CreateDepthStencilView(depth, new DepthStencilViewDescription
                {
                    Format = Format.D32_Float, ViewDimension = DepthStencilViewDimension.Texture2D
                }, _dsv);
            }
            if (snapshot != null) device.CreateShaderResourceView(snapshot, null,
                _views.GetCPUDescriptorHandleForHeapStart() + RefractionSlot * _stride);
            if (snapshot != null && _canvasViews != null) device.CreateRenderTargetView(snapshot, null, _canvasView);
            if (reflection != null) device.CreateShaderResourceView(reflection, null,
                _views.GetCPUDescriptorHandleForHeapStart() + _reflectionSlot * _stride);
        }
        catch
        {
            GpuGraphics.DisposeResource(depth);
            GpuGraphics.DisposeResource(snapshot);
            GpuGraphics.DisposeResource(reflection);
            throw;
        }
        GpuGraphics.DisposeResource(_sceneDepth);
        GpuGraphics.DisposeResource(_refraction);
        GpuGraphics.DisposeResource(_reflection);
        _sceneDepth = depth;
        _refraction = snapshot;
        _reflection = reflection;
        _meshes?.Resize(width, height);
    }

    private void DrawParticles(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target,
        ID3D12Resource? sceneColor, GpuDescriptorHandle descriptors, in Layer layer, ParticleEmitter emitter, int count,
        bool localCanvas)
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
        if (!emitter.IsRope)
        {
            var projection = _sceneCamera.Projection;
            // Canvas sprites use height above the camera's local canvas.
            Vector4 depth = _sceneCamera.IsPerspective
                ? new(projection.M33, projection.M34, projection.M43, projection.M44)
                : new(projection.M33, projection.M43, 0, emitter.CanvasDistance);
            commands.SetGraphicsRoot32BitConstants(0, 4, &depth, 4);
        }
        if (draw.Depth) commands.OMSetRenderTargets(target, _dsv);
        commands.SetPipelineState(localCanvas ? layer.Canvas!.AdditiveState ?? draw.State : draw.State);
        commands.SetGraphicsRootShaderResourceView(5, _instances!.GPUVirtualAddress +
            (uint)(emitter.First * sizeof(ParticleInstance)));
        commands.DrawInstanced(4, (uint)count, 0, 0);
        if (draw.Depth) commands.OMSetRenderTargets(target);
    }

    private void DisposeSceneTargets()
    {
        foreach (var state in _drawStates.Values) GpuGraphics.DisposeResource(state);
        foreach (var state in _coverageStates.Values) GpuGraphics.DisposeResource(state);
        GpuGraphics.DisposeResource(_canvasViews);
        GpuGraphics.DisposeResource(_sceneDepth);
        GpuGraphics.DisposeResource(_sceneDepthViews);
        GpuGraphics.DisposeResource(_refraction);
        GpuGraphics.DisposeResource(_reflection);
        _targetDevice = null;
    }
}
