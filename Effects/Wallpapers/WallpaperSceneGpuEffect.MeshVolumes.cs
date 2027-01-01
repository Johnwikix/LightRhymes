using System;
using System.Numerics;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private VolumePass? _volume;

    private sealed partial class MeshRenderer
    {
        internal uint VolumeMask { get; private set; }
        internal int VolumeShadowSlot => _shadows?.Slot ?? -1;
        internal int VolumeShadowHeight => _shadows == null ? 0 : ((_shadows.FaceCapacity + 1) / 2) * TileSize;
        internal ulong VolumeShadowAddress => _shadows?.Constants?.GPUVirtualAddress ?? 0;
    }

    // Share the opaque depth attachment and the main camera's light upload.
    private sealed class VolumePass(int slot) : IDisposable
    {
        // Depth, radiance, two null atlas descriptors and optional blur scratch.
        internal const int DescriptorCount = 5;
        private ID3D12RootSignature? _signature;
        private ID3D12Resource? _radiance, _scratch;
        private ID3D12DescriptorHeap? _heap;
        private CpuDescriptorHandle _target, _scratchTarget;
        private ID3D12PipelineState? _integrate, _blur, _combine;
        private WallpaperVolumeSettings _settings;
        private int _width, _height;
        internal long ShadowSamples => (long)_width * _height * _settings.ProjectedSteps;

        internal void Initialize(WallpaperSceneGpuEffect owner, ID3D12Device device)
        {
            owner.RequireDepth(device);
            _settings = owner._source!.VolumeSettings;
            _signature = device.CreateRootSignature(new RootSignatureDescription1(RootSignatureFlags.None,
                [new RootParameter1(new RootConstants(0, 0, 30), ShaderVisibility.Pixel),
                 TextureRegister(0), TextureRegister(1),
                 new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(1, 0), ShaderVisibility.Pixel),
                 new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(3, 0), ShaderVisibility.Pixel),
                 new RootParameter1(new RootDescriptorTable1([new DescriptorRange1(DescriptorRangeType.ShaderResourceView,
                     2, 6)]), ShaderVisibility.Pixel),
                 CookieBufferParameter(), CookieTableParameter()],
                [Sampler(0, TextureAddressMode.Clamp), Sampler(1, TextureAddressMode.Wrap),
                 new StaticSamplerDescription(2, Filter.ComparisonMinMagLinearMipPoint, TextureAddressMode.Clamp,
                     TextureAddressMode.Clamp, TextureAddressMode.Clamp, 0, 0, ComparisonFunction.LessEqual,
                     StaticBorderColor.TransparentBlack, 0, 0, ShaderVisibility.Pixel, 0)]));
            _heap = device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView, 2));
            _target = _heap.GetCPUDescriptorHandleForHeapStart();
            _scratchTarget = _target + (int)device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
            const string shader = WallpaperMeshShaderSource.Volume;
            var pipeline = new GraphicsPipelineStateDescription
            {
                RootSignature = _signature,
                VertexShader = ShaderCompiler.Compile(shader, "VolumeVS", "vs_5_0"),
                PixelShader = ShaderCompiler.Compile(shader, "VolumePS", "ps_5_1"),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [Format.R16G16B16A16_Float],
                SampleDescription = new(1, 0),
                SampleMask = uint.MaxValue,
                BlendState = BlendDescription.Opaque,
                DepthStencilState = new() { DepthEnable = false, StencilEnable = false },
                RasterizerState = new() { CullMode = CullMode.None, FillMode = FillMode.Solid }
            };
            _integrate = GpuPipelineCache.Create(device, pipeline, "WallpaperScene/volume-integrate-v4");
            if (_settings.BlurPasses != 0)
            {
                pipeline.PixelShader = ShaderCompiler.Compile(shader, "VolumeBlurPS", "ps_5_0");
                _blur = GpuPipelineCache.Create(device, pipeline, "WallpaperScene/volume-blur-v2");
            }
            pipeline.PixelShader = ShaderCompiler.Compile(shader, "VolumeCombinePS", "ps_5_0");
            pipeline.BlendState = new(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha);
            _combine = GpuPipelineCache.Create(device, pipeline, "WallpaperScene/volume-combine-v4");

            static StaticSamplerDescription Sampler(uint index, TextureAddressMode mode) =>
                new(index, Filter.MinMagMipLinear, mode, mode, mode, 0, 0, ComparisonFunction.Never,
                    StaticBorderColor.TransparentBlack, 0, 0, ShaderVisibility.Pixel, 0);
        }

        internal void PrepareNullAtlas(WallpaperSceneGpuEffect owner, ID3D12Device device)
        {
            var start = owner._views.GetCPUDescriptorHandleForHeapStart() + (slot + 2) * owner._stride;
            var view = new ShaderResourceViewDescription
            {
                Format = Format.R32_Float,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
            };
            device.CreateShaderResourceView(null, view, start);
            device.CreateShaderResourceView(null, new ShaderResourceViewDescription
            {
                Format = Format.R32G32B32A32_UInt,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView { NumElements = 1 }
            }, start + owner._stride);
        }

        internal void Resize(WallpaperSceneGpuEffect owner, ID3D12Device device, ID3D12Resource depth, int width, int height)
        {
            int scale = _settings.Scale;
            int w = Math.Max(2, width / scale), h = Math.Max(2, height / scale);
            // Limit cookie reads even if every cone covers the whole screen.
            while ((long)w * h * _settings.ProjectedSteps * owner._meshes!.VolumeCookies > 128L * 1024 * 1024)
            {
                w = (w + 1) / 2;
                h = (h + 1) / 2;
            }
            ID3D12Resource Buffer() => device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                ResourceDescription.Texture2D(Format.R16G16B16A16_Float, (uint)w, (uint)h, 1, 1, 1, 0,
                    ResourceFlags.AllowRenderTarget), ResourceStates.PixelShaderResource);
            var next = Buffer();
            ID3D12Resource? scratch = null;
            try
            {
                if (_blur != null) scratch = Buffer();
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
                if (scratch != null)
                {
                    device.CreateRenderTargetView(scratch, null, _scratchTarget);
                    device.CreateShaderResourceView(scratch, null, srv + 4 * owner._stride);
                }
            }
            catch
            {
                GpuGraphics.DisposeResource(scratch);
                GpuGraphics.DisposeResource(next);
                throw;
            }
            GpuGraphics.DisposeResource(_radiance);
            GpuGraphics.DisposeResource(_scratch);
            _radiance = next;
            _scratch = scratch;
            _width = w;
            _height = h;
        }

        internal void Record(WallpaperSceneGpuEffect owner, ID3D12GraphicsCommandList commands,
            CpuDescriptorHandle target, ulong camera)
        {
            ref readonly var view = ref owner._sceneCamera;
            var v = view.View;
            int w = owner._size.Width, h = owner._size.Height;
            Vector4* data = stackalloc Vector4[8];
            data[0] = new(new Vector3(v.M11, v.M21, v.M31) / view.Projection.M11, view.Near);
            data[1] = new(new Vector3(v.M12, v.M22, v.M32) / view.Projection.M22, view.Far);
            int atlas = owner._meshes!.VolumeShadowSlot;
            data[2] = new(view.Forward, owner._meshes.VolumeShadowHeight);
            data[3] = new(_width, _height, 1f / _width, 1f / _height);
            data[4] = _settings.Sampling;
            data[5] = _settings.Distance?.Parameters(owner._scripts, owner._seconds) ?? default;
            data[6] = _settings.Height?.Parameters(owner._scripts, owner._seconds) ?? default;
            ((uint*)data)[28] = 0;
            ((uint*)data)[29] = _settings.FogMask;
            var views = owner._views.GetGPUDescriptorHandleForHeapStart();
            var srv = views + slot * owner._stride;
            commands.SetGraphicsRootSignature(_signature!);
            commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
            commands.SetGraphicsRoot32BitConstants(0, 30, data, 0);
            commands.SetGraphicsRootConstantBufferView(3, camera);
            // A disabled shadow lookup never accesses b3. Keep all bindings
            // valid even for scenes containing only a camera and lights.
            commands.SetGraphicsRootConstantBufferView(4, atlas >= 0 ? owner._meshes.VolumeShadowAddress : camera);
            commands.SetGraphicsRootDescriptorTable(5, views + (atlas >= 0 ? atlas : slot + 2) * owner._stride);
            owner._meshes.BindCookies(commands, views, owner._stride, 6);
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
            if (_blur != null)
            {
                commands.SetPipelineState(_blur);
                Blur(commands, _scratch!, _scratchTarget, srv + 4 * owner._stride);
                if (_settings.BlurPasses == 2)
                {
                    uint vertical = 1;
                    commands.SetGraphicsRoot32BitConstants(0, 1, &vertical, 28);
                    Blur(commands, _radiance!, _target, srv + owner._stride);
                }
            }
            commands.OMSetRenderTargets(target);
            commands.RSSetViewport(0, 0, w, h, 0, 1);
            commands.RSSetScissorRect(new Vortice.RawRect(0, 0, w, h));
            commands.SetPipelineState(_combine!);
            commands.DrawInstanced(4, 1, 0, 0);
            commands.ResourceBarrierTransition(owner._sceneDepth!, ResourceStates.PixelShaderResource, ResourceStates.DepthWrite);
        }

        private static void Blur(ID3D12GraphicsCommandList commands, ID3D12Resource output,
            CpuDescriptorHandle target, GpuDescriptorHandle result)
        {
            commands.ResourceBarrierTransition(output, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
            commands.OMSetRenderTargets(target);
            commands.DrawInstanced(4, 1, 0, 0);
            commands.ResourceBarrierTransition(output, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
            commands.SetGraphicsRootDescriptorTable(2, result);
        }

        public void Dispose()
        {
            GpuGraphics.DisposeResource(_radiance);
            GpuGraphics.DisposeResource(_scratch);
            GpuGraphics.DisposeResource(_heap);
            GpuGraphics.DisposeResource(_integrate);
            GpuGraphics.DisposeResource(_blur);
            GpuGraphics.DisposeResource(_combine);
            GpuGraphics.DisposeResource(_signature);
        }
    }
}
