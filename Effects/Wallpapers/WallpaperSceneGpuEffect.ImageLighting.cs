using System;
using System.Collections.Generic;
using System.Numerics;
using Vortice.Direct3D12;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed record LitImage(ID3D12PipelineState? State, Matrix4x4 World, Vector2 Size, Vector2 Anchor,
        Vector4 Emissive, float Metallic, float Roughness, int Channels, int Mask, int Cost,
        int Normal, float Reflectivity);

    private long _lightingSamples;
    internal int ImageLightingSkips { get; private set; }

    private LitImage? PrepareLighting(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded, WallpaperLayer layer)
    {
        if (layer.Lighting is not { } light || _meshes == null || layer.LocalSize is not { } size ||
            layer.Skin != null) return null;
        var depth = layer.ImageDepth;
        var state = layer.Passes.Length == 0 ? DrawState(device, Pipeline.LitImage, depth.Test, depth.Write) : null;
        int slot = light.Mask == null ? -1 : Upload(device, loaded, light.Mask);
        int normal = light.ReflectionNormal == null ? -1 : Upload(device, loaded, light.ReflectionNormal);
        return new(state, light.World, new((float)size.Width, (float)size.Height), layer.Anchor,
            light.Emissive, light.Metallic, light.Roughness, light.Channels | (light.Legacy ? 64 : 0),
            slot, Math.Max(1, _source!.Lights.Length) + (normal < 0 ? 0 : 2), normal, light.Reflectivity);
    }

    private bool ReserveLighting(int width, int height, int lights)
    {
        long cost = (long)width * height * lights;
        if (cost > TerminalSampleLimit - TerminalFilters.ProjectedPixels - AdditionalSkinSamples - _lightingSamples - TextFilterSamples)
        {
            ImageLightingSkips++;
            return false;
        }
        _lightingSamples += cost;
        return true;
    }

    // Called after the previous submission's fence, in the recording phase.
    // Uniform slots 56..59 lie beyond the last per-texture crop (55).
    private void WriteSourceLighting(int offset, LitImage image, in Matrix4x4 world, WallpaperTargetSpec target,
        ref Vector4 tint)
    {
        var dst = _mappedUniforms + offset;
        if (!ReserveLighting(target.Width, target.Height, image.Cost))
        {
            dst[0] = default;
            return;
        }
        var x = Vector3.TransformNormal(Vector3.UnitX, world) * image.Size.X;
        var y = Vector3.TransformNormal(Vector3.UnitY, world) * image.Size.Y;
        var center = world.Translation + x * image.Anchor.X + y * image.Anchor.Y;
        dst[0] = new(center, world.GetDeterminant() < 0 ? -1 : 1);
        dst[1] = new(x, image.Metallic);
        dst[2] = new(y, image.Roughness);
        dst[3] = tint;
        tint = new(Vector3.One, 0);
    }

    private bool RecordLighting(ID3D12GraphicsCommandList commands, GpuDescriptorHandle descriptors, Vector4* data,
        LitImage image, in Matrix4x4 world, bool alternate)
    {
        if (image.State == null || !ReserveLighting(_size.Width, _size.Height, image.Cost)) return false;
        var x = Vector3.TransformNormal(Vector3.UnitX, world) * image.Size.X;
        var y = Vector3.TransformNormal(Vector3.UnitY, world) * image.Size.Y;
        var center = world.Translation + x * image.Anchor.X + y * image.Anchor.Y;
        int flags = image.Channels;
        if (world.GetDeterminant() < 0) flags |= 16;
        if (_sceneCamera.IsPerspective || alternate) flags |= 32;
        data[3] = image.Emissive;
        if (image.Normal >= 0)
        {
            flags |= 128;
            data[3] = new(image.Reflectivity, _imageReflection?.Levels ?? 0, 0, 0);
            commands.SetGraphicsRootDescriptorTable(3, descriptors + image.Normal * _stride);
            if (_imageReflection is { Valid: true } history)
            {
                flags |= 256;
                commands.SetGraphicsRootDescriptorTable(4, descriptors + history.Slot * _stride);
            }
        }
        data[4] = new(x, image.Metallic);
        data[5] = new(y, image.Roughness);
        data[6] = new(center, flags);
        if (image.Mask >= 0) commands.SetGraphicsRootDescriptorTable(2, descriptors + image.Mask * _stride);
        commands.SetGraphicsRootConstantBufferView(7, _meshes!.CameraAddress(alternate));
        commands.SetGraphicsRoot32BitConstants(0, ConstantCount, data, 0);
        commands.SetPipelineState(image.State);
        commands.DrawInstanced(4, 1, 0, 0);
        commands.SetPipelineState(_pipeline);
        return true;
    }
}
