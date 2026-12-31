using System;
using System.Numerics;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private VolumePass? _volume;

    private sealed partial class MeshRenderer
    {
        internal uint VolumeMask { get; private set; }
    }

    // Stock quality 3 uses a quarter-resolution light buffer without blur.
    // Share the opaque depth attachment and the main camera's light upload.
    private sealed class VolumePass(int slot) : IDisposable
    {
        private ID3D12Resource? _radiance;
        private ID3D12DescriptorHeap? _heap;
        private CpuDescriptorHandle _target;
        private ID3D12PipelineState? _integrate, _combine;
        private int _width, _height;

        internal void Initialize(WallpaperSceneGpuEffect owner, ID3D12Device device)
        {
            owner.RequireDepth(device);
            _heap = device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView, 1));
            _target = _heap.GetCPUDescriptorHandleForHeapStart();
            const string shader = WallpaperMeshShaderSource.Volume;
            var pipeline = new GraphicsPipelineStateDescription
            {
                RootSignature = owner._root,
                VertexShader = ShaderCompiler.Compile(shader, "VolumeVS", "vs_5_0"),
                PixelShader = ShaderCompiler.Compile(shader, "VolumePS", "ps_5_0"),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [Format.R16G16B16A16_Float],
                SampleDescription = new(1, 0),
                SampleMask = uint.MaxValue,
                BlendState = BlendDescription.Opaque,
                DepthStencilState = new() { DepthEnable = false, StencilEnable = false },
                RasterizerState = new() { CullMode = CullMode.None, FillMode = FillMode.Solid }
            };
            _integrate = GpuPipelineCache.Create(device, pipeline, "WallpaperScene/volume-integrate-v1");
            pipeline.PixelShader = ShaderCompiler.Compile(shader, "VolumeCombinePS", "ps_5_0");
            pipeline.BlendState = new(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha);
            _combine = GpuPipelineCache.Create(device, pipeline, "WallpaperScene/volume-combine-v1");
        }

        internal void Resize(WallpaperSceneGpuEffect owner, ID3D12Device device, ID3D12Resource depth, int width, int height)
        {
            int w = (width + 3) / 4, h = (height + 3) / 4;
            var next = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                ResourceDescription.Texture2D(Format.R16G16B16A16_Float, (uint)w, (uint)h, 1, 1, 1, 0,
                    ResourceFlags.AllowRenderTarget), ResourceStates.PixelShaderResource);
            var srv = owner._views.GetCPUDescriptorHandleForHeapStart() + slot * owner._stride;
            device.CreateRenderTargetView(next, null, _target);
            device.CreateShaderResourceView(depth, new ShaderResourceViewDescription
            {
                Format = Format.R32_Float,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
            }, srv);
            device.CreateShaderResourceView(next, null, srv + owner._stride);
            GpuGraphics.DisposeResource(_radiance);
            _radiance = next;
            _width = w;
            _height = h;
        }

        internal void Record(WallpaperSceneGpuEffect owner, ID3D12GraphicsCommandList commands,
            CpuDescriptorHandle target, ulong camera)
        {
            ref readonly var view = ref owner._sceneCamera;
            var v = view.View;
            int w = owner._size.Width, h = owner._size.Height;
            Vector4* data = stackalloc Vector4[4];
            data[0] = new(new Vector3(v.M11, v.M21, v.M31) / view.Projection.M11, view.Near);
            data[1] = new(new Vector3(v.M12, v.M22, v.M32) / view.Projection.M22, view.Far);
            data[2] = new(view.Forward, 0);
            data[3] = new(_width, _height, 1f / _width, 1f / _height);
            var srv = owner._views.GetGPUDescriptorHandleForHeapStart() + slot * owner._stride;
            commands.SetGraphicsRootSignature(owner._root);
            commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
            commands.SetGraphicsRoot32BitConstants(0, 16, data, 0);
            commands.SetGraphicsRootConstantBufferView(7, camera);
            commands.ResourceBarrierTransition(owner._sceneDepth!, ResourceStates.DepthWrite, ResourceStates.PixelShaderResource);
            commands.ResourceBarrierTransition(_radiance!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
            commands.SetGraphicsRootDescriptorTable(1, srv);
            commands.OMSetRenderTargets(_target);
            commands.RSSetViewport(0, 0, _width, _height, 0, 1);
            commands.RSSetScissorRect(new Vortice.RawRect(0, 0, _width, _height));
            commands.SetPipelineState(_integrate!);
            commands.DrawInstanced(4, 1, 0, 0);
            commands.ResourceBarrierTransition(_radiance!, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
            commands.SetGraphicsRootDescriptorTable(2, srv + owner._stride);
            commands.OMSetRenderTargets(target);
            commands.RSSetViewport(0, 0, w, h, 0, 1);
            commands.RSSetScissorRect(new Vortice.RawRect(0, 0, w, h));
            commands.SetPipelineState(_combine!);
            commands.DrawInstanced(4, 1, 0, 0);
            commands.ResourceBarrierTransition(owner._sceneDepth!, ResourceStates.PixelShaderResource, ResourceStates.DepthWrite);
        }

        public void Dispose()
        {
            GpuGraphics.DisposeResource(_radiance);
            GpuGraphics.DisposeResource(_heap);
            GpuGraphics.DisposeResource(_integrate);
            GpuGraphics.DisposeResource(_combine);
        }
    }
}
