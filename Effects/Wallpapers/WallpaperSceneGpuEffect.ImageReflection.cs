using System;
using System.Numerics;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private ImageReflection? _imageReflection;
    internal bool ImageReflectionReduced => _imageReflection?.Reduced == true;

    // The previous frame before bloom, sampled in the author's RGB space.
    // It is independent of both immediate background capture and planar mirrors.
    private sealed class ImageReflection(ID3D12Device device, int first, bool hdr) : IDisposable
    {
        private const int MaxLevels = 9;
        private const int MaxBaseBytes = 32 * 1024 * 1024;
        internal const int DescriptorCount = MaxLevels + 2;
        private readonly Format _format = hdr ? Format.R16G16B16A16_Float : Format.R8G8B8A8_UNorm;
        private ID3D12DescriptorHeap? _targets;
        private ID3D12PipelineState? _filter;
        private ID3D12Resource? _snapshot;
        private int _width, _height, _stride;
        private bool _pending;
        internal bool Valid { get; private set; }
        internal bool Reduced { get; private set; }
        internal int Levels { get; private set; }
        internal int Slot => first + MaxLevels + 1;

        internal void Initialize(WallpaperSceneGpuEffect owner)
        {
            _targets = device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView, MaxLevels));
            _stride = (int)device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
            _filter = owner.CreatePipeline(device, Pipeline.ReflectionMip, format: _format);
        }

        internal void Bind(WallpaperSceneGpuEffect owner, ID3D12Resource? scene)
        {
            Complete(false, true);
            Reduced = false;
            if (scene == null)
            {
                ReleaseTexture();
                return;
            }
            var start = owner._views.GetCPUDescriptorHandleForHeapStart();
            device.CreateShaderResourceView(scene, null, start + first * owner._stride);
            int width = owner._size.Width, height = owner._size.Height;
            // The mip chain occupies < 4/3 of the base for ordinary aspect
            // ratios. Limit the base separately from shared graph targets.
            while ((long)width * height * (hdr ? 8 : 4) > MaxBaseBytes)
            {
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
                Reduced = true;
            }
            if (_snapshot != null && _width == width && _height == height) return;
            ReleaseTexture();
            _width = width;
            _height = height;
            Levels = Math.Clamp(BitOperations.Log2((uint)Math.Min(width, height) - 1) - 2, 1, MaxLevels);
            try
            {
                _snapshot = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                    ResourceDescription.Texture2D(_format, (uint)width, (uint)height, 1, (ushort)Levels, 1, 0,
                        ResourceFlags.AllowRenderTarget), ResourceStates.PixelShaderResource);
                device.CreateShaderResourceView(_snapshot, null, start + Slot * owner._stride);
                for (int i = 0; i < Levels; i++)
                {
                    device.CreateShaderResourceView(_snapshot, new ShaderResourceViewDescription
                    {
                        Format = _format,
                        ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                        Shader4ComponentMapping = ShaderComponentMapping.Default,
                        Texture2D = new Texture2DShaderResourceView { MostDetailedMip = (uint)i, MipLevels = 1 }
                    }, start + (first + i + 1) * owner._stride);
                    device.CreateRenderTargetView(_snapshot, new RenderTargetViewDescription
                    {
                        Format = _format,
                        ViewDimension = RenderTargetViewDimension.Texture2D,
                        Texture2D = new Texture2DRenderTargetView { MipSlice = (uint)i }
                    }, _targets!.GetCPUDescriptorHandleForHeapStart() + i * _stride);
                }
            }
            catch
            {
                ReleaseTexture();
                throw;
            }
        }

        internal void Record(WallpaperSceneGpuEffect owner, ID3D12GraphicsCommandList commands,
            ID3D12Resource? scene, CpuDescriptorHandle target, int insetX, int insetY)
        {
            if (_snapshot == null || scene == null || !owner._advanceHistory) return;
            Vector4* data = stackalloc Vector4[ConstantCount / 4];
            new Span<Vector4>(data, ConstantCount / 4).Clear();
            data[0] = new(2, 0, 0, 1);
            data[1] = new(0, -2, 0, 0);
            data[9] = Vector4.UnitZ;
            var start = owner._views.GetGPUDescriptorHandleForHeapStart();
            commands.SetGraphicsRootSignature(owner._root);
            commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
            commands.SetPipelineState(_filter!);
            commands.ResourceBarrierTransition(scene, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
            for (int i = 0; i < Levels; i++)
            {
                // t0 sees only the preceding mip. No descriptor exposes the
                // current RTV subresource to this pass.
                int width = Math.Max(1, _width >> i), height = Math.Max(1, _height >> i);
                data[3].X = i;
                commands.ResourceBarrierTransition(_snapshot, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget, (uint)i);
                commands.OMSetRenderTargets(_targets!.GetCPUDescriptorHandleForHeapStart() + i * _stride);
                commands.RSSetViewport(0, 0, width, height, 0, 1);
                commands.RSSetScissorRect(width, height);
                commands.SetGraphicsRootDescriptorTable(1, start + (first + i) * owner._stride);
                commands.SetGraphicsRoot32BitConstants(0, ConstantCount, data, 0);
                commands.DrawInstanced(4, 1, 0, 0);
                commands.ResourceBarrierTransition(_snapshot, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource, (uint)i);
            }
            commands.ResourceBarrierTransition(scene, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
            commands.OMSetRenderTargets(target);
            commands.RSSetViewport(0, 0, owner._size.Width, owner._size.Height, 0, 1);
            commands.RSSetScissorRect(new Vortice.RawRect(insetX, insetY, owner._size.Width - insetX, owner._size.Height - insetY));
            _pending = true;
        }

        internal void Complete(bool success, bool reset)
        {
            if (_pending || reset) Valid = success && !reset;
            _pending = false;
        }

        private void ReleaseTexture()
        {
            GpuGraphics.DisposeResource(_snapshot);
            _snapshot = null;
            Levels = 0;
        }

        public void Dispose()
        {
            ReleaseTexture();
            GpuGraphics.DisposeResource(_filter);
            GpuGraphics.DisposeResource(_targets);
        }
    }
}
