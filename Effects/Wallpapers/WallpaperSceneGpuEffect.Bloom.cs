using System;
using System.Numerics;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private BloomPass? _bloom;

    public void BindSceneColor(ID3D12Resource? sceneColor)
    {
        _imageReflection?.Bind(this, sceneColor);
        _bloom?.Bind(this, sceneColor);
    }

    // Only single-buffer direct scenes are eligible. The host replaces its
    // texture even on some same-size reloads. Always refresh the borrowed SRV.
    private sealed class BloomPass(WallpaperBloom plan, ID3D12Device device, int sceneSlot) : IDisposable
    {
        private const int MaxFirstPixels = 2 * 1024 * 1024;
        private readonly record struct Level(ID3D12Resource Texture, CpuDescriptorHandle Handle, int Width, int Height);
        private readonly Level[] _levels = new Level[plan.Levels];
        private ID3D12DescriptorHeap? _targets;
        private ID3D12PipelineState? _filter, _add;
        private int _count;

        internal void Initialize(WallpaperSceneGpuEffect owner)
        {
            _targets = device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView, (uint)plan.Levels));
            _filter = owner.CreatePipeline(device, Pipeline.BloomFilter);
            _add = owner.CreatePipeline(device, Pipeline.BloomAdd);
        }

        internal void Bind(WallpaperSceneGpuEffect owner, ID3D12Resource? scene)
        {
            if (scene == null) throw new NotSupportedException("Bloom requires one FP16 scene target.");
            int divisor = plan.Hdr ? 2 : 4;
            int width = Math.Max(1, owner._size.Width / divisor);
            int height = Math.Max(1, owner._size.Height / divisor);
            // At most 2 Mi pixels at the first level and a geometric series
            // below that. No full-resolution copy or cross-scene storage.
            while ((long)width * height > MaxFirstPixels)
            {
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
            }
            var srv = owner._views.GetCPUDescriptorHandleForHeapStart() + sceneSlot * owner._stride;
            device.CreateShaderResourceView(scene, null, srv);
            if (_count > 0 && _levels[0].Width == width && _levels[0].Height == height) return;
            ReleaseLevels();
            int stride = (int)device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
            try
            {
                while (_count < _levels.Length)
                {
                    var handle = _targets!.GetCPUDescriptorHandleForHeapStart() + _count * stride;
                    var texture = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                        ResourceDescription.Texture2D(Format.R16G16B16A16_Float, (uint)width, (uint)height, 1, 1, 1, 0,
                            ResourceFlags.AllowRenderTarget), ResourceStates.PixelShaderResource);
                    _levels[_count++] = new(texture, handle, width, height);
                    device.CreateRenderTargetView(texture, null, handle);
                    device.CreateShaderResourceView(texture, null, srv + _count * owner._stride);
                    if (plan.Hdr && width == 1 && height == 1) break;
                    width = Math.Max(1, width / 2);
                    height = Math.Max(1, height / 2);
                }
            }
            catch
            {
                ReleaseLevels();
                throw;
            }
        }

        internal void Record(WallpaperSceneGpuEffect owner, ID3D12GraphicsCommandList commands,
            ID3D12Resource? scene, CpuDescriptorHandle target, int insetX, int insetY)
        {
            if (_count == 0 || scene == null) throw new InvalidOperationException("Missing scene colour for bloom.");
            var parameters = plan.Parameters(owner._scripts, owner._seconds, _count);
            if (parameters.X <= 0) return;
            int width = owner._size.Width, height = owner._size.Height;
            int stride = owner._stride;
            var srv = owner._views.GetGPUDescriptorHandleForHeapStart() + sceneSlot * stride;
            Vector4* constants = stackalloc Vector4[ConstantCount / 4];
            new Span<Vector4>(constants, ConstantCount / 4).Clear();
            constants[9] = Vector4.UnitZ;
            constants[0] = new(2, 0, 0, 0);
            constants[1] = new(0, -2, 0, 0);
            constants[2] = new(plan.Tint, 0);
            constants[4] = parameters;
            commands.SetDescriptorHeaps(owner._views);
            commands.SetGraphicsRootSignature(owner._root);
            commands.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleStrip);
            commands.SetPipelineState(_filter!);
            commands.ResourceBarrierTransition(scene, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
            for (int i = 0; i < _count; i++)
            {
                ref readonly var dest = ref _levels[i];
                int pass = i == 0 ? (plan.Hdr ? 1 : 0) : (plan.Hdr ? 2 : 4);
                constants[3] = new(pass, 1f / width, 1f / height, 1);
                commands.ResourceBarrierTransition(dest.Texture, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
                Draw(commands, dest.Handle, dest.Width, dest.Height, srv + i * stride, constants);
                commands.ResourceBarrierTransition(dest.Texture, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
                width = dest.Width;
                height = dest.Height;
            }
            commands.ResourceBarrierTransition(scene, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
            commands.SetPipelineState(_add!);
            if (plan.Hdr)
            {
                for (int i = _count - 1; i > 0; i--)
                {
                    ref readonly var dest = ref _levels[i - 1];
                    constants[3] = new(3, 1f / width, 1f / height, parameters.W);
                    commands.ResourceBarrierTransition(dest.Texture, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
                    Draw(commands, dest.Handle, dest.Width, dest.Height, srv + (i + 1) * stride, constants);
                    commands.ResourceBarrierTransition(dest.Texture, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
                    width = dest.Width;
                    height = dest.Height;
                }
            }
            constants[3] = new(plan.Hdr ? 3 : 5, 1f / width, 1f / height, 1);
            Draw(commands, target, owner._size.Width, owner._size.Height, srv + (plan.Hdr ? 1 : _count) * stride,
                constants, insetX, insetY);
        }

        private static void Draw(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target, int width, int height,
            GpuDescriptorHandle source, Vector4* constants, int x = 0, int y = 0)
        {
            commands.OMSetRenderTargets(target);
            commands.RSSetViewport(0, 0, width, height, 0, 1);
            commands.RSSetScissorRect(new Vortice.RawRect(x, y, width - x, height - y));
            commands.SetGraphicsRootDescriptorTable(1, source);
            commands.SetGraphicsRoot32BitConstants(0, ConstantCount, constants, 0);
            commands.DrawInstanced(4, 1, 0, 0);
        }

        private void ReleaseLevels()
        {
            while (_count > 0)
            {
                _count--;
                GpuGraphics.DisposeResource(_levels[_count].Texture);
                _levels[_count] = default;
            }
        }

        public void Dispose()
        {
            ReleaseLevels();
            GpuGraphics.DisposeResource(_targets);
            GpuGraphics.DisposeResource(_filter);
            GpuGraphics.DisposeResource(_add);
        }
    }
}
