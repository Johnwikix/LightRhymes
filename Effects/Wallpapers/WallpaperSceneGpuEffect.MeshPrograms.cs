using System;
using System.IO;
using System.Numerics;
using Vortice.Direct3D12;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed partial class MeshRenderer
    {
        private readonly record struct ShaderPair(WallpaperDialectCompiler.Program Vertex,
            WallpaperDialectCompiler.Program Pixel);
        private readonly record struct ProgramStates(ID3D12PipelineState Main, ID3D12PipelineState? Mirror,
            ulong Uniforms);

        private ID3D12Resource? _coverage, _spent;
        private uint* _mappedSpent;
        // MeshGuard accumulates lower bounds at 10 and 20 fractional bits
        // before charging the final upper bound at 27 fractional bits.
        private const int MaxScreens = 24;
        private const int MaxMeshPixels = 192 * 1024 * 1024;
        private const double MaxMeshSamples = 384d * 1024 * 1024;
        private const double MaxMeshWork = 16d * 1024 * 1024 * 1024;
        private double _programSamples, _programWork;
        private const uint CoverageScale = 1u << 27;
        private const int CoverageBytes = 3 * sizeof(uint);
        private uint _coverageLimit;
        private int _uniformOffset;
        internal int Programs { get; private set; }
        internal int Fallbacks { get; private set; }
        internal bool CoverageExceeded { get; private set; }

        private ProgramStates PrepareStates(WallpaperSceneGpuEffect owner, ID3D12Device device, PipelineKey key,
            PipelineKey? mirror, WallpaperMeshMaterial material)
        {
            if (material.Program is { } program)
            {
                if (program.VertexCost is < 1 or > WallpaperDialectHlsl.MaxVertexInstructions ||
                    program.PixelCost is < 1 or > WallpaperDialectHlsl.MaxInstructions ||
                    (uint)program.Samples > WallpaperDialectHlsl.MaxSamples)
                    throw new InvalidDataException("Invalid model shader cost.");
                owner._dialectAvailable ??= device.CheckHighestShaderModel(ShaderModel.Model6_0) >= ShaderModel.Model6_0;
                var pixel = key.Canvas ? program.CanvasPixel : program.Pixel;
                if (pixel != null && owner._dialectAvailable.Value &&
                    TryProgram(device, key, mirror, new(program.Vertex, pixel), out var main, out var other))
                {
                    RequireCoverage(device);
                    int offset = _uniformOffset;
                    _uniformOffset += ShaderCompiler.DialectUniformSize;
                    PrepareUniforms(owner, material, program.Bindings, offset);
                    Programs++;
                    return new(main!, other, _address + (ulong)offset);
                }
                Fallbacks++;
            }
            return new(State(device, key), mirror.HasValue ? State(device, mirror.Value) : null, 0);
        }

        private bool TryProgram(ID3D12Device device, PipelineKey key, PipelineKey? mirror, ShaderPair pair,
            out ID3D12PipelineState? main, out ID3D12PipelineState? other)
        {
            try
            {
                main = State(device, key, pair);
                other = mirror.HasValue ? State(device, mirror.Value, pair) : null;
                return true;
            }
            catch (SharpGen.Runtime.SharpGenException ex) when ((ex.HResult is
                unchecked((int)0x80070057) or unchecked((int)0x80004001) or unchecked((int)0x887A0004)
                or unchecked((int)0x80004005)) && !device.DeviceRemovedReason.Failure)
            {
                AppLog.Caught(ex, "Unsupported model program on this device.");
                main = other = null;
                return false;
            }
        }

        private void PrepareUniforms(WallpaperSceneGpuEffect owner, WallpaperMeshMaterial material,
            WallpaperDialect bindings, int offset)
        {
            if (bindings.Constants.Length > WallpaperDialectHlsl.MaxConstants)
                throw new InvalidDataException("Model uniform limit exceeded.");
            Span<Vector4> data = stackalloc Vector4[UniformStride];
            data.Clear();
            bindings.Constants.AsSpan().CopyTo(data);
            for (int i = 0; i < Math.Min(4, material.Textures.Length); i++)
            {
                if (material.Textures[i] is not { } pixels) continue;
                var size = pixels.MipSource ?? (pixels.Width, pixels.Height);
                data[ResolutionStart + i] = new(size.Width, size.Height, size.Width, size.Height);
            }
            WriteUniforms(offset, data);
            if (!bindings.HasDynamicInputs) return;
            var inputs = bindings with { Textures = [], Instructions = [], NativeFallback = null, Graph = null, Program = null };
            (owner._materialUpdates ??= []).Add(new(offset, inputs, new Vector4[inputs.Constants.Length], Mesh: true));
        }

        internal void WriteUniforms(int offset, ReadOnlySpan<Vector4> data) =>
            data.CopyTo(new Span<Vector4>(_mapped + offset, data.Length));

        private void RequireCoverage(ID3D12Device device)
        {
            if (_coverage != null) return;
            _coverage = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                ResourceDescription.Buffer(CoverageBytes, ResourceFlags.AllowUnorderedAccess), ResourceStates.CopyDest);
            _spent = device.CreateCommittedResource(new HeapProperties(HeapType.Readback), HeapFlags.None,
                ResourceDescription.Buffer(CoverageBytes), ResourceStates.CopyDest);
            _mappedSpent = _spent.Map<uint>(0);
        }

        private void BeginCoverage(ID3D12GraphicsCommandList commands, int width, int height, in Matrix4x4 vp)
        {
            if (_coverage == null && _sprites == null) return;
            // Split total fill when rigid and scripted vertex projections coexist.
            // Bound texture reads as well as fragments on high resolution targets.
            int samples = 1, pixelCost = 0;
            bool rigid = false;
            double spritePixels = 0;
            foreach (var draw in _draws)
            {
                if (draw.Hidden) continue;
                if (draw.Sprite is { } sprite)
                {
                    sprite.Pixels = BillboardPixels(draw, sprite, vp, width, height);
                    spritePixels += sprite.Pixels;
                    continue;
                }
                if (draw.Uniforms == 0)
                {
                    rigid = true;
                    continue;
                }
                samples = Math.Max(samples, draw.Samples);
                pixelCost = Math.Max(pixelCost, draw.PixelCost);
            }
            if (_coverage == null) return;
            // A small or offscreen query alone must not halve an otherwise
            // fully programmable scene's allowance. Charge it in scene order.
            double native = rigid ? _remaining * .5 : Math.Min(_remaining * .5, Math.Ceiling(spritePixels));
            double reserved = pixelCost == 0 ? 0 : _remaining - native;
            _remaining -= reserved;
            double pixels = Math.Min(reserved, MaxMeshSamples / samples);
            pixels = Math.Min(pixels, MaxMeshWork / Math.Max(1, pixelCost));
            _programSamples = pixels * samples;
            _programWork = pixels * pixelCost;
            _coverageLimit = (uint)(pixels * CoverageScale / ((double)width * height));
            // Camera padding is zeroed on initialization. A single reset covers
            // both the reflected and ordinary draws that actually run this frame.
            commands.CopyBufferRegion(_coverage, 0, _constants!, CameraBytes - CoverageBytes, CoverageBytes);
            commands.ResourceBarrierTransition(_coverage, ResourceStates.CopyDest, ResourceStates.UnorderedAccess);
        }

        internal void EndCoverage(ID3D12GraphicsCommandList commands)
        {
            if (_coverage == null) return;
            commands.ResourceBarrierTransition(_coverage, ResourceStates.UnorderedAccess, ResourceStates.CopySource);
            commands.CopyBufferRegion(_spent!, 0, _coverage, 0, CoverageBytes);
            commands.ResourceBarrierTransition(_coverage, ResourceStates.CopySource, ResourceStates.CopyDest);
        }

        internal void CompleteCoverage()
        {
            // The normal completion callback has already observed the GPU fence.
            // Reading this counter never adds a wait to the producer or the UI.
            CoverageExceeded = _mappedSpent != null && (_mappedSpent[0] > (_coverageLimit >> 17) ||
                _mappedSpent[1] > (_coverageLimit >> 7) || _mappedSpent[2] > _coverageLimit);
        }

        private void DisposeCoverage()
        {
            if (_mappedSpent != null)
            {
                _spent!.Unmap(0);
                _mappedSpent = null;
            }
            GpuGraphics.DisposeResource(_spent);
            GpuGraphics.DisposeResource(_coverage);
        }
    }
}
