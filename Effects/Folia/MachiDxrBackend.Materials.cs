using System;
using System.IO;
using System.Numerics;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed unsafe partial class MachiDxrBackend
{
    // Each set survives scene replacement while its referenced layers match.
    // A layer always includes both BC7 slices and their complete mip chains.
    private sealed class MaterialMaps(uint layers, ID3D12Resource texture, ID3D12Resource upload,
        PlacedSubresourceFootPrint[] layouts) : IDisposable
    {
        internal readonly uint Layers = layers;
        private ID3D12Resource? _staging = upload;
        private bool _recorded;

        internal void Record(ID3D12GraphicsCommandList4 commands)
        {
            if (_recorded) return;
            for (int i = 0; i < layouts.Length; i++)
                commands.CopyTextureRegion(new TextureCopyLocation(texture, (uint)i), 0, 0, 0,
                    new TextureCopyLocation(_staging!, layouts[i]));
            commands.ResourceBarrierTransition(texture, ResourceStates.CopyDest, Read);
            _recorded = true;
        }

        internal void ReleaseStaging()
        {
            _staging?.Dispose();
            _staging = null;
        }

        public void Dispose()
        {
            ReleaseStaging();
            texture.Dispose();
        }
    }

    private MaterialMaps _surfaces = null!;
    private MaterialMaps _setDressing = null!;

    private void PrepareMaterialMaps(ulong materials)
    {
        // Mirror SurfaceTexture and WeatherFinish. Include both projections
        // of the same material even when only one faces the current camera.
        uint surfaces = (1u << 6) | (1u << 7);
        if ((materials & ((1UL << 4) | (1UL << 22) | (1UL << 39))) != 0) surfaces |= 1;
        if ((materials & (1UL << 15)) != 0) surfaces |= (1u << 1) | (1u << 3);
        if ((materials & (1UL << 14)) != 0) surfaces |= (1u << 2) | (1u << 4);
        if ((materials & (1UL << 9)) != 0) surfaces |= (1u << 5) | (1u << 8);
        uint props = (uint)((materials >> 24) & 0x7fff);
        if (props == 0) props = 1; // Keep a valid array SRV in prop-free scenes.
        if (_surfaces?.Layers != surfaces)
        {
            var next = LoadMaterialMaps("Surfaces.bc7", 2048, 18, 10, MaterialStart, surfaces);
            _surfaces?.Dispose();
            _surfaces = next;
        }
        if (_setDressing?.Layers != props)
        {
            var next = LoadMaterialMaps("SetDressing.bc7", 1024, 30, 9, MaterialStart + 1, props);
            _setDressing?.Dispose();
            _setDressing = next;
        }
    }

    private MaterialMaps LoadMaterialMaps(string asset, uint edge, ushort sourceSlices, ushort levels, int descriptor, uint layers)
    {
        using Stream stream = typeof(MachiDxrBackend).Assembly.GetManifestResourceStream("Spectrum.Folia.Machi." + asset)
            ?? throw new InvalidDataException($"Missing Machi texture array {asset}.");
        using var header = new BinaryReader(stream);
        if (header.ReadUInt32() != 0x31524250 || header.ReadUInt32() != edge
            || header.ReadUInt32() != sourceSlices || header.ReadUInt32() != levels)
            throw new InvalidDataException($"Unexpected Machi texture layout in {asset}.");

        int sliceBytes = 0;
        for (int mip = 0; mip < levels; mip++)
        {
            int size = (int)(edge >> mip);
            sliceBytes += size * size;
        }
        long start = stream.Position;
        if (stream.Length != start + (long)sliceBytes * sourceSlices || (layers >> (sourceSlices / 2)) != 0)
            throw new InvalidDataException($"Invalid Machi texture layers in {asset}.");

        const Format format = Format.BC7_UNorm;
        ushort slices = (ushort)(2 * BitOperations.PopCount(layers));
        // The final mip is exactly one 4 x 4 BC7 block. The on-disk rows have
        // no padding. Only the staging copy needs D3D12's 256/512-byte alignment.
        var layouts = new PlacedSubresourceFootPrint[slices * levels];
        ulong end = 0;
        for (int i = 0; i < layouts.Length; i++)
        {
            uint size = edge >> (i % levels);
            uint rowPitch = (size * 4 + 255) & ~255u;
            ulong offset = (end + 511) & ~511ul;
            layouts[i] = new PlacedSubresourceFootPrint
            {
                Offset = offset,
                Footprint = new SubresourceFootPrint(format, size, size, 1, rowPitch)
            };
            end = offset + rowPitch * (size / 4);
        }

        var upload = CreateBuffer(end, HeapType.Upload, ResourceStates.GenericRead, ResourceFlags.None);
        ID3D12Resource? texture = null;
        try
        {
            byte* mapped = upload.Map<byte>(0);
            try
            {
                int target = 0;
                for (uint bits = layers; bits != 0; bits &= bits - 1)
                {
                    stream.Position = start + 2L * BitOperations.TrailingZeroCount(bits) * sliceBytes;
                    for (int j = 0; j < 2 * levels; j++)
                        ReadMip(stream, mapped, layouts[target++]);
                }
            }
            finally { upload.Unmap(0); }

            texture = _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                ResourceDescription.Texture2D(format, edge, edge, slices, levels), ResourceStates.CopyDest);
            var view = new ShaderResourceViewDescription
            {
                Format = format, ViewDimension = ShaderResourceViewDimension.Texture2DArray,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2DArray = new Texture2DArrayShaderResourceView { MipLevels = levels, ArraySize = slices }
            };
            var maps = new MaterialMaps(layers, texture, upload, layouts);
            for (int slot = 0; slot < FrameSlots; slot++)
                _device.CreateShaderResourceView(texture, view, Cpu(slot, descriptor));
            return maps;
        }
        catch
        {
            texture?.Dispose();
            upload.Dispose();
            throw;
        }
    }

    private static void ReadMip(Stream stream, byte* mapped, in PlacedSubresourceFootPrint layout)
    {
        int width = (int)layout.Footprint.Width;
        byte* destination = mapped + layout.Offset;
        if (layout.Footprint.RowPitch == width * 4)
            stream.ReadExactly(new Span<byte>(destination, width * width));
        else
            for (int row = 0; row < width / 4; row++)
                stream.ReadExactly(new Span<byte>(destination + row * layout.Footprint.RowPitch, width * 4));
    }
}
