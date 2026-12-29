using System;
using System.Numerics;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private BloomPass? _bloom;
    internal int BloomLevels => _bloom?.Count ?? 0;
    internal bool BloomReduced => _bloom?.Reduced == true;

    public void BindSceneColor(ID3D12Resource? sceneColor)
    {
        BindBackdrop(sceneColor);
        _imageReflection?.Bind(this, sceneColor);
        _bloom?.Bind(this, sceneColor);
    }

    // Only single-buffer direct scenes are eligible. The host replaces its
    // texture even on some same-size reloads. Always refresh the borrowed SRV.
    private sealed class BloomPass(WallpaperBloom plan, ID3D12Device device, int sceneSlot) : IDisposable
    {
        private const int MaxFirstPixels = 2 * 1024 * 1024;
        // The six former levels at the maximum first extent. Downsample
        // writes every mip, additive upsample all but the last. Both read
        // four texels per destination pixel. Final scene cost is unchanged.
        private const int MaxHdrPixels = MaxFirstPixels / 1024 * (1024 + 256 + 64 + 16 + 4 + 1);
        private const int MaxHdrSamples = 4 * (2 * MaxHdrPixels - MaxFirstPixels / 1024);
        private readonly record struct Level(ID3D12Resource Texture, CpuDescriptorHandle Handle,
            int Width, int Height, uint Mip);
        private readonly Level[] _levels = new Level[plan.Levels];
        private ID3D12DescriptorHeap? _targets;
        private ID3D12PipelineState? _filter, _add, _blur;
        private int _count;
        internal int Count => _count;
        internal bool Reduced { get; private set; }

        internal void Initialize(WallpaperSceneGpuEffect owner)
        {
            _targets = device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView, (uint)plan.Levels));
            _filter = owner.CreatePipeline(device, Pipeline.BloomFilter);
            if (plan.Hdr) _add = owner.CreatePipeline(device, Pipeline.BloomAdd);
            else _blur = owner.CreatePipeline(device, Pipeline.BloomFilter, format: Format.R8G8B8A8_UNorm);
        }

        internal void Bind(WallpaperSceneGpuEffect owner, ID3D12Resource? scene)
        {
            if (scene == null) throw new NotSupportedException("Bloom requires one FP16 scene target.");
            int divisor = plan.Hdr ? 2 : 4;
            int width = Math.Max(1, owner._size.Width / divisor);
            int height = Math.Max(1, owner._size.Height / divisor);
            // At most 2 Mi pixels at the first level and a geometric series
            // below that. No full-resolution copy or cross-scene storage.
            Reduced = (long)width * height > MaxFirstPixels;
            while ((long)width * height > MaxFirstPixels)
            {
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
            }
            var srv = owner._views.GetCPUDescriptorHandleForHeapStart() + sceneSlot * owner._stride;
            device.CreateShaderResourceView(scene, null, srv);
            int count = plan.Hdr ? HdrLevels(width, height, plan.Levels) : plan.Levels;
            Reduced |= count < plan.Levels;
            if (_count == count && _levels[0].Width == width && _levels[0].Height == height) return;
            ReleaseLevels();
            int stride = (int)device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
            try
            {
                while (_count < count)
                {
                    var handle = _targets!.GetCPUDescriptorHandleForHeapStart() + _count * stride;
                    // LDR keeps both separable passes at 1/8. Two RGBA8 surfaces
                    // have the same texel storage as the former single FP16 level.
                    var format = plan.Hdr || _count == 0 ? Format.R16G16B16A16_Float : Format.R8G8B8A8_UNorm;
                    // HDR uses one mip chain. Each descriptor exposes exactly
                    // one subresource, never an active RTV through the SRV.
                    uint mip = plan.Hdr ? (uint)_count : 0;
                    var texture = mip > 0 ? _levels[0].Texture :
                        device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                            ResourceDescription.Texture2D(format, (uint)width, (uint)height, 1,
                                plan.Hdr ? (ushort)count : (ushort)1, 1, 0, ResourceFlags.AllowRenderTarget),
                            ResourceStates.PixelShaderResource);
                    _levels[_count++] = new(texture, handle, width, height, mip);
                    device.CreateRenderTargetView(texture, new RenderTargetViewDescription
                    {
                        Format = format,
                        ViewDimension = RenderTargetViewDimension.Texture2D,
                        Texture2D = new Texture2DRenderTargetView { MipSlice = mip }
                    }, handle);
                    device.CreateShaderResourceView(texture, new ShaderResourceViewDescription
                    {
                        Format = format,
                        ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                        Shader4ComponentMapping = ShaderComponentMapping.Default,
                        Texture2D = new Texture2DShaderResourceView { MostDetailedMip = mip, MipLevels = 1 }
                    }, srv + _count * owner._stride);
                    if (!plan.Hdr && _count == 2) continue;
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

        internal static int HdrLevels(int width, int height, int requested)
        {
            int levels = 0, pixels = 0;
            while (levels < requested)
            {
                int next = width * height;
                if (next > MaxHdrPixels - pixels || 4 * (2 * pixels + next) > MaxHdrSamples) break;
                pixels += next;
                levels++;
                if (width == 1 && height == 1) break;
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
            }
            return levels;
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
            constants[5] = new(1f / width, 1f / height, 0, 0);
            commands.SetDescriptorHeaps(owner._views);
            commands.SetGraphicsRootSignature(owner._root);
            commands.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleStrip);
            commands.SetPipelineState(_filter!);
            commands.ResourceBarrierTransition(scene, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
            for (int i = 0; i < _count; i++)
            {
                ref readonly var dest = ref _levels[i];
                int pass = plan.Hdr ? (i == 0 ? 1 : 2) : (i == 0 ? 0 : i + 3);
                if (!plan.Hdr && i == 1) commands.SetPipelineState(_blur!);
                constants[3] = new(pass, 1f / width, 1f / height, 1);
                commands.ResourceBarrierTransition(dest.Texture, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget, dest.Mip);
                Draw(commands, dest.Handle, dest.Width, dest.Height, srv + i * stride, constants);
                commands.ResourceBarrierTransition(dest.Texture, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource, dest.Mip);
                width = dest.Width;
                height = dest.Height;
            }
            commands.ResourceBarrierTransition(scene, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
            if (!plan.Hdr)
            {
                CombineLdr(owner, commands, scene, target, srv, constants, insetX, insetY);
                return;
            }
            commands.SetPipelineState(_add!);
            for (int i = _count - 1; i > 0; i--)
            {
                ref readonly var dest = ref _levels[i - 1];
                constants[3] = new(3, 1f / width, 1f / height, parameters.W);
                commands.ResourceBarrierTransition(dest.Texture, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget, dest.Mip);
                Draw(commands, dest.Handle, dest.Width, dest.Height, srv + (i + 1) * stride, constants);
                commands.ResourceBarrierTransition(dest.Texture, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource, dest.Mip);
                width = dest.Width;
                height = dest.Height;
            }
            constants[3] = new(3, 1f / width, 1f / height, 1);
            Draw(commands, target, owner._size.Width, owner._size.Height, srv + stride,
                constants, insetX, insetY);
        }

        private void CombineLdr(WallpaperSceneGpuEffect owner, ID3D12GraphicsCommandList commands,
            ID3D12Resource scene, CpuDescriptorHandle target, GpuDescriptorHandle srv, Vector4* constants,
            int insetX, int insetY)
        {
            // Adding sRGB glow to linear FP16 via the blend unit would dim
            // midtones. A layer capture is dead after the last scene draw.
            // Otherwise recycle the quarter-resolution bright pass as a tile
            // scratch. Each output pixel reads only its own unfiltered base.
            int width = owner._size.Width, height = owner._size.Height;
            commands.SetPipelineState(_filter!);
            commands.OMSetRenderTargets(target);
            commands.RSSetViewport(0, 0, width, height, 0, 1);
            commands.SetGraphicsRootDescriptorTable(1, srv + _count * owner._stride);
            constants[3] = new(6, 0, 0, 0);
            if (owner._refraction != null)
            {
                owner.CopySceneColor(commands, scene);
                commands.SetGraphicsRootDescriptorTable(2, owner._views.GetGPUDescriptorHandleForHeapStart() +
                    owner.RefractionSlot * owner._stride);
                commands.RSSetScissorRect(new Vortice.RawRect(insetX, insetY, width - insetX, height - insetY));
                commands.SetGraphicsRoot32BitConstants(0, ConstantCount, constants, 0);
                commands.DrawInstanced(4, 1, 0, 0);
                return;
            }

            ref readonly var tile = ref _levels[0];
            commands.SetGraphicsRootDescriptorTable(2, srv + owner._stride);
            for (int y = insetY; y < height - insetY; y += tile.Height)
            for (int x = insetX; x < width - insetX; x += tile.Width)
            {
                int right = Math.Min(x + tile.Width, width - insetX);
                int bottom = Math.Min(y + tile.Height, height - insetY);
                commands.ResourceBarrierTransition(scene, ResourceStates.RenderTarget, ResourceStates.CopySource);
                commands.ResourceBarrierTransition(tile.Texture, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
                commands.CopyTextureRegion(new TextureCopyLocation(tile.Texture, 0), 0, 0, 0,
                    new TextureCopyLocation(scene, 0), new Box(x, y, 0, right, bottom, 1));
                commands.ResourceBarrierTransition(scene, ResourceStates.CopySource, ResourceStates.RenderTarget);
                commands.ResourceBarrierTransition(tile.Texture, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
                constants[3] = new(6, x, y, 0);
                commands.RSSetScissorRect(new Vortice.RawRect(x, y, right, bottom));
                commands.SetGraphicsRoot32BitConstants(0, ConstantCount, constants, 0);
                commands.DrawInstanced(4, 1, 0, 0);
            }
            commands.RSSetScissorRect(new Vortice.RawRect(insetX, insetY, width - insetX, height - insetY));
        }

        private static void Draw(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target, int width, int height,
            GpuDescriptorHandle source, Vector4* constants, int x = 0, int y = 0)
        {
            commands.OMSetRenderTargets(target);
            commands.RSSetViewport(0, 0, width, height, 0, 1);
            commands.RSSetScissorRect(new Vortice.RawRect(x, y, width - x, height - y));
            commands.SetGraphicsRootDescriptorTable(1, source);
            commands.SetGraphicsRootDescriptorTable(2, source);
            commands.SetGraphicsRoot32BitConstants(0, ConstantCount, constants, 0);
            commands.DrawInstanced(4, 1, 0, 0);
        }

        private void ReleaseLevels()
        {
            while (_count > 0)
            {
                _count--;
                if (_levels[_count].Mip == 0) GpuGraphics.DisposeResource(_levels[_count].Texture);
                _levels[_count] = default;
            }
        }

        public void Dispose()
        {
            ReleaseLevels();
            GpuGraphics.DisposeResource(_targets);
            GpuGraphics.DisposeResource(_filter);
            GpuGraphics.DisposeResource(_add);
            GpuGraphics.DisposeResource(_blur);
        }
    }
}
