using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

/// <summary>Composites image layers into the host's linear FP16 target on the render thread.</summary>
internal sealed unsafe partial class WallpaperSceneGpuEffect(WallpaperScene scene, WallpaperPointer? pointer = null)
    : IGpuVisualizerEffect, IGpuFrameCompletionObserver, IGpuSceneTargetEffect
{
    private const Format PixelFormat = Format.B8G8R8A8_UNorm;
    private const int ConstantCount = 32;
    private const Format ScratchFormat = Format.R8G8B8A8_UNorm;
    private WallpaperScene? _source = scene;
    private readonly int _width = scene.Width;
    private readonly int _height = scene.Height;
    private readonly WallpaperCamera? _camera = scene.Parallax?.CreateCamera(pointer, scene.Width, scene.Height);
    private readonly Layer[] _layers = new Layer[scene.Layers.Length];
    private readonly Image[] _images = new Image[scene.Layers.Length + 128 * 3 + 8];
    private readonly List<ID3D12Resource> _scratch = [];
    private ID3D12DescriptorHeap? _rtvs;
    private ID3D12PipelineState? _intermediate;
    private ID3D12PipelineState? _rays;
    private ID3D12Resource? _instances;
    private ParticleInstance* _mappedInstances;
    private bool _particleNeedsCursor;
    private readonly WallpaperPointer? _pointer = pointer;
    private Vector2 _cursorWorld = new(scene.Width * .5f, scene.Height * .5f);
    private bool _cursorValid;
    private readonly WallpaperScriptPlayer? _scripts = scene.Scripts.Length == 0 ? null : new(scene.Scripts);
    private Audio.SpectrumAnalyzer? _scriptAudio;
    private int _imageCount;
    private int _stride;
    private bool _copied;
    private bool _releasedUploads;
    private bool _disposed;
    private long _uploadBytes;
    private ID3D12DescriptorHeap _views = null!;
    private ID3D12RootSignature _root = null!;
    private ID3D12PipelineState _pipeline = null!;
    private GpuRenderSize _size;
    private double _seconds;
    private bool _fit;

    private struct Image
    {
        internal ID3D12Resource Texture;
        internal ID3D12Resource? Upload;
        internal PlacedSubresourceFootPrint Layout;
    }

    // Keep timing and transforms only. The host can release the CPU pixel buffers after Initialize.
    private readonly record struct Layer(double X, double Y, double Width, double Height, double Rotation,
        double Opacity, WallpaperAnimation? Rotate, WallpaperAnimation? Fade, WallpaperAnimation? MoveX,
        WallpaperAnimation? MoveY, Vector4 Tint, int PixelWidth, int PixelHeight, WallpaperAtlas? Atlas, Pass[] Passes,
        Vector2 Depth, ParticleEmitter? Emitter, WallpaperScript[] Scripts, float Brightness, WallpaperScriptLayout? Layout,
        Vector4 Crop, ParticleDraw Draw, WallpaperText? Text);

    private readonly record struct Target(ID3D12Resource Texture, int Slot, CpuDescriptorHandle Handle, int Width, int Height);
    private readonly record struct Pass(int Source, int Mask, int PhaseMap, int OpacityMap, Target? Output,
        Vector4 Effect, Vector4 Motion, Vector4 Low, Vector4 High, double Speed, Vector2 PulseBounds, Vector3 Pulse,
        WallpaperAnimation? Track, bool TerminalMask, WallpaperScript? Script);

    private static RootParameter1 TextureRegister(uint register) =>
        new(new RootDescriptorTable1([new DescriptorRange1(DescriptorRangeType.ShaderResourceView,
            1, register, 0, 0, DescriptorRangeFlags.None)]), ShaderVisibility.Pixel);

    public void Initialize(in GpuEffectServices services)
    {
        var device = services.Device;
        if (_scripts?.Audio == true) _scriptAudio = services.Analyzer;
        _root = device.CreateRootSignature(new RootSignatureDescription1(RootSignatureFlags.None,
            [new RootParameter1(new RootConstants(0, 0, ConstantCount), ShaderVisibility.All),
             TextureRegister(0), TextureRegister(1), TextureRegister(2), TextureRegister(3),
             new RootParameter1(RootParameterType.ShaderResourceView, new RootDescriptor1(4, 0), ShaderVisibility.Vertex)],
            [new StaticSamplerDescription(0, Filter.MinMagMipLinear, TextureAddressMode.Clamp, TextureAddressMode.Clamp,
                TextureAddressMode.Clamp, 0, 0, ComparisonFunction.Never, StaticBorderColor.TransparentBlack,
                0, float.MaxValue, ShaderVisibility.Pixel, 0),
             new StaticSamplerDescription(1, Filter.MinMagMipLinear, TextureAddressMode.Wrap, TextureAddressMode.Wrap,
                TextureAddressMode.Wrap, 0, 0, ComparisonFunction.Never, StaticBorderColor.TransparentBlack,
                0, float.MaxValue, ShaderVisibility.Pixel, 0)]));
        _pipeline = CreatePipeline(device, Pipeline.Layer);
        const DescriptorHeapType heap = DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView;
        _stride = (int)device.GetDescriptorHandleIncrementSize(heap);
        _views = device.CreateDescriptorHeap(new(heap, (uint)_images.Length + 129, DescriptorHeapFlags.ShaderVisible));
        var loaded = new Dictionary<WallpaperPixels, int>(ReferenceEqualityComparer.Instance);
        var targets = new Dictionary<(int, int, int), Target>();
        int capacity = 0, particles = 0, ropes = 0;
        for (int i = 0; i < _layers.Length; i++)
        {
            var layer = _source!.Layers[i];
            int image = Upload(device, loaded, layer.Pixels);
            ParticleEmitter? emitter = null;
            ParticleDraw particleDraw = default;
            if (layer.Particle is { } particle)
            {
                if (particle.Count <= 0 || particle.Count > 4096 - particles) throw new InvalidDataException();
                particles += particle.Count;
                _particleNeedsCursor |= particle.Attraction is { Cursor: true } || particle.Rope is { Cursor: true };
                bool variableRate = particle.Rope is { Cursor: true } ||
                    Array.Exists(layer.Scripts, static s => s.Field == WallpaperField.Rate);
                emitter = new(particle, i, capacity, variableRate);
                if (particle.Parent >= 0)
                {
                    if (particle.Parent >= i || _layers[particle.Parent].Emitter is not { } parent)
                        throw new InvalidDataException();
                    emitter.SetParent(parent);
                }
                if (particle.Rope is { } rope)
                {
                    int slots = checked(rope.QuadsPerParticle * particle.Count);
                    if (slots <= 0 || slots > WallpaperScene.MaxRopeQuads - ropes) throw new InvalidDataException();
                    emitter.InitializeRope(rope, layer, _height);
                    capacity += slots;
                    ropes += slots;
                }
                else
                {
                    capacity += particle.Count;
                }
                particleDraw = PrepareParticles(device, loaded, particle);
            }
            int width = layer.Pixels.Atlas?.Width ?? layer.Pixels.Width;
            int height = layer.Pixels.Atlas?.Height ?? layer.Pixels.Height;
            int draws = Math.Max(1, layer.Passes.Length);
            foreach (var pass in layer.Passes)
                if (pass is WallpaperGodRays) draws += 4;
            var passes = new Pass[draws];
            int nextDraw = 0;
            for (int j = 0; j < Math.Max(1, layer.Passes.Length); j++)
            {
                Target? output = null;
                if (j < layer.Passes.Length - 1)
                {
                    // Consecutive passes alternate two targets. Layers of equal size can reuse the same pair.
                    output = GetTarget(width, height, j & 1);
                }
                var source = layer.Passes.Length == 0 ? null : layer.Passes[j];
                var draw = BuildPass(device, loaded, image, source, output, (float)width / height);
                if (source is WallpaperGodRays rays)
                {
                    _rays ??= CreatePipeline(device, Pipeline.Rays);
                    // Preserve the full-size input while a separate half-resolution pair accumulates rays.
                    int halfWidth = Math.Max(1, width / 2), halfHeight = Math.Max(1, height / 2);
                    BuildRays(passes.AsSpan(nextDraw, 5), draw, rays,
                        GetTarget(halfWidth, halfHeight, 2), GetTarget(halfWidth, halfHeight, 3), j == 0);
                    nextDraw += 5;
                }
                else passes[nextDraw++] = draw;
                if (output is { } next) image = next.Slot;
            }
            var pixels = layer.Pixels;
            Vector4 crop = new(pixels.X, pixels.Y, -pixels.Width, pixels.Height);
            _layers[i] = new(layer.CenterX, layer.CenterY, layer.Width, layer.Height, layer.Rotation,
                layer.Opacity, layer.RotationAnimation, layer.OpacityAnimation, layer.TranslateXAnimation,
                layer.TranslateYAnimation, new(layer.Tint, 0), layer.Pixels.Width, layer.Pixels.Height, layer.Pixels.Atlas,
                passes, layer.ParallaxDepth, emitter, layer.Scripts, layer.Brightness, layer.Layout, crop, particleDraw,
                layer.Text);
        }
        if (capacity > 0)
        {
            _instances = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
                ResourceDescription.Buffer((ulong)(capacity * sizeof(ParticleInstance))), ResourceStates.GenericRead);
            _mappedInstances = _instances.Map<ParticleInstance>(0);
        }
        _source = null;

        Target GetTarget(int width, int height, int index)
        {
            var key = (width, height, index);
            if (!targets.TryGetValue(key, out var target))
                targets[key] = target = CreateTarget(device, width, height);
            return target;
        }
    }

    private static void BuildRays(Span<Pass> draws, Pass original, WallpaperGodRays rays, Target a, Target b, bool first)
    {
        draws[0] = original with
        {
            Output = a,
            Effect = new(12, 0, original.Effect.Z, original.Effect.W),
            Motion = new((float)rays.Threshold, (float)rays.Scale, (float)rays.Amount, (float)rays.Smoothness)
        };
        draws[1] = original with
        {
            Source = a.Slot, Output = b, Effect = new(13, 0, rays.Samples, 0),
            Motion = new(rays.Origin, (float)rays.Length, rays.Directional ? 1 : 0),
            Low = new(rays.Color, (float)(3 * rays.Intensity / rays.Samples))
        };
        draws[2] = original with
        {
            Source = b.Slot, Output = a, Effect = new(14, 0, rays.HorizontalKernel, 0),
            Motion = new(rays.Blur.X / a.Width, 0, 0, 0)
        };
        draws[3] = original with
        {
            Source = a.Slot, Output = b, Effect = new(14, 0, rays.VerticalKernel, 0),
            Motion = new(0, rays.Blur.Y / b.Height, 0, 0)
        };
        draws[4] = original with
        {
            Mask = b.Slot, Effect = new(11, 0, 1, first ? 1 : 0), Motion = new(rays.Mode, 0, 0, 0)
        };
    }

    private enum Pipeline { Layer, Intermediate, Rays, ParticleAlpha, ParticleAdditive, RopeAlpha, RopeAdditive,
        RefractAlpha, RefractAdditive }

    private ID3D12PipelineState CreatePipeline(ID3D12Device device, Pipeline pipeline, bool test = false, bool write = false)
    {
        bool intermediate = pipeline is Pipeline.Intermediate or Pipeline.Rays;
        var (entry, key) = pipeline switch
        {
            Pipeline.RefractAdditive => ("RefractPS", "WallpaperScene/refract-additive-v1"),
            Pipeline.RefractAlpha => ("RefractPS", "WallpaperScene/refract-alpha-v1"),
            Pipeline.RopeAdditive => ("RopePS", "WallpaperScene/rope-additive-v2"),
            Pipeline.RopeAlpha => ("RopePS", "WallpaperScene/rope-alpha-v2"),
            Pipeline.ParticleAdditive => ("ParticlePS", "WallpaperScene/particle-additive-v2"),
            Pipeline.ParticleAlpha => ("ParticlePS", "WallpaperScene/particle-alpha-v2"),
            Pipeline.Rays => ("RayPS", "WallpaperScene/rays-rgba8-v3"),
            Pipeline.Intermediate => ("EffectPS", "WallpaperScene/effect-rgba8-v7"),
            _ => ("LayerPS", "WallpaperScene/linear-premultiplied-v7")
        };
        if (test || write) key += test ? write ? "/depth-test-write" : "/depth-test" : "/depth-write";
        return GpuPipelineCache.Create(device, new GraphicsPipelineStateDescription
        {
            RootSignature = _root,
            VertexShader = ShaderCompiler.Compile(WallpaperShaderSource.Code, pipeline switch
            {
                Pipeline.RopeAlpha or Pipeline.RopeAdditive => "RopeVS",
                Pipeline.ParticleAlpha or Pipeline.ParticleAdditive or Pipeline.RefractAlpha or Pipeline.RefractAdditive
                    => "ParticleVS",
                _ => "LayerVS"
            }, "vs_5_0"),
            PixelShader = ShaderCompiler.Compile(WallpaperShaderSource.Code, entry, "ps_5_0"),
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [intermediate ? ScratchFormat : Format.R16G16B16A16_Float],
            SampleDescription = new SampleDescription(1, 0),
            SampleMask = uint.MaxValue,
            BlendState = intermediate ? BlendDescription.Opaque :
                pipeline is Pipeline.ParticleAdditive or Pipeline.RopeAdditive or Pipeline.RefractAdditive
                    ? new BlendDescription(Blend.One, Blend.One, Blend.Zero, Blend.One) :
                new BlendDescription(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha),
            RasterizerState = new RasterizerDescription { CullMode = CullMode.None, FillMode = FillMode.Solid,
                DepthClipEnable = pipeline is Pipeline.ParticleAlpha or Pipeline.ParticleAdditive or
                    Pipeline.RefractAlpha or Pipeline.RefractAdditive },
            DepthStencilFormat = test || write ? Format.D32_Float : Format.Unknown,
            DepthStencilState = new DepthStencilDescription
            {
                DepthEnable = test || write, StencilEnable = false,
                DepthWriteMask = write ? DepthWriteMask.All : DepthWriteMask.Zero,
                DepthFunc = test ? ComparisonFunction.LessEqual : ComparisonFunction.Always
            }
        }, key);
    }

    private Target CreateTarget(ID3D12Device device, int width, int height)
    {
        _intermediate ??= CreatePipeline(device, Pipeline.Intermediate);
        _rtvs ??= device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView, 128));
        int index = _scratch.Count;
        int slot = _images.Length + index;
        int stride = (int)device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
        var handle = _rtvs.GetCPUDescriptorHandleForHeapStart() + index * stride;
        var resource = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(ScratchFormat, (uint)width, (uint)height, 1, 1, 1, 0,
                ResourceFlags.AllowRenderTarget), ResourceStates.PixelShaderResource);
        _scratch.Add(resource);
        device.CreateRenderTargetView(resource, null, handle);
        device.CreateShaderResourceView(resource, null, _views.GetCPUDescriptorHandleForHeapStart() + slot * _stride);
        return new(resource, slot, handle, width, height);
    }

    private Pass BuildPass(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded, int source,
        WallpaperPass? pass, Target? output, float aspect)
    {
        int mask = pass?.Mask == null ? source : Upload(device, loaded, pass.Mask);
        int time = pass?.TimeOffset == null ? source : Upload(device, loaded, pass.TimeOffset);
        int opacity = pass?.OpacityMask == null ? source : Upload(device, loaded, pass.OpacityMask);
        Vector4 effect = new(0, 0, pass?.Mask == null ? 0 : 1, pass?.TimeOffset == null ? 0 : 1);
        Vector4 motion = default, low = default, high = default;
        Vector2 bounds = default;
        Vector3 pulse = default;
        WallpaperAnimation? track = null;
        switch (pass)
        {
            case WallpaperWaves wave:
                effect.X = 1;
                var (sin, cos) = Math.SinCos(wave.Direction);
                motion = new((float)-sin, (float)cos, (float)wave.Scale, (float)wave.Exponent);
                low.W = (float)(wave.Strength * wave.Strength);
                if (wave.Secondary is { } second)
                {
                    var (sy, cx) = Math.SinCos(second.Direction);
                    high = new((float)-sy, (float)cx, (float)second.Scale, (float)second.Exponent);
                    low.Y = (float)second.Speed;
                    low.Z = (float)second.Offset;
                }
                break;
            case WallpaperShake shake:
                effect.X = 2;
                motion = new(shake.Friction, shake.Bounds.X, shake.Bounds.Y);
                low = new(shake.Direction, shake.OpacityMask == null || shake.TerminalMask ? 0 : 1,
                    shake.Noise ? 1 : 0, (float)(shake.Strength * shake.Strength));
                break;
            case WallpaperPulse p:
                effect.X = 3;
                low = new(p.Low, p.Alpha ? 1 : 0);
                high = new(p.High, p.Color ? 1 : 0);
                bounds = p.Bounds;
                pulse = new((float)p.Phase, (float)p.Amount, (float)p.Power);
                motion = new((float)p.NoiseAmount, (float)p.NoiseSpeed, (float)p.Power, p.Mode);
                break;
            case WallpaperOpacity alpha:
                effect.X = 4;
                motion = new((float)alpha.Alpha, alpha.OpacityMask == null ? 0 : 1, 0, 0);
                track = alpha.Track;
                break;
            case WallpaperTint tint:
                effect.X = 5;
                low = new(tint.Color, (float)tint.Alpha);
                motion.X = tint.Mode;
                break;
            case WallpaperIris iris:
                effect.X = 6;
                motion = new(iris.Scale * .001f, (float)iris.Roughness, (float)iris.Noise);
                low.X = (float)iris.Phase;
                break;
            case WallpaperFlow flow:
                effect.X = 7;
                motion = new((float)(flow.Strength * .1), (float)flow.PhaseScale, (float)flow.Feather, 0);
                break;
            case WallpaperRipple ripple:
                effect.X = 8;
                var (dy, dx) = Math.SinCos(ripple.Direction);
                double scroll = ripple.ScrollSpeed * ripple.ScrollSpeed;
                motion = new((float)ripple.Scale * aspect, (float)(ripple.Scale * ripple.Ratio),
                    (float)(ripple.Strength * ripple.Strength), 0);
                low = new((float)(-dy * scroll), (float)(dx * scroll), (float)(ripple.Speed * ripple.Speed), 0);
                break;
            case WallpaperFoliage foliage:
                effect.X = 9;
                var (s, c) = Math.SinCos(foliage.Direction);
                double ratio = aspect * foliage.Ratio;
                double amplitude = .005 * foliage.Strength * foliage.Strength;
                motion = new((float)((c / ratio - s * ratio) * amplitude), (float)((s / ratio + c * ratio) * amplitude),
                    (float)foliage.Scale, (float)foliage.Power);
                low = new((float)(10 * c + 5 * s), (float)(5 * c - 10 * s), (float)foliage.Phase, 0);
                break;
            case WallpaperSpin spin:
                effect.X = 10;
                var (axisY, axisX) = Math.SinCos(spin.Angle);
                motion = new(spin.Center, aspect, (float)spin.Ratio);
                low = new((float)axisX, (float)axisY, 0, 0);
                high = new((float)(spin.Size - spin.Feather), (float)(spin.Size + spin.Feather + .00001),
                    spin.Repeat ? 1 : 0, (float)(spin.Phase * Math.Tau));
                break;
        }
        return new(source, mask, time, opacity, output, effect, motion, low, high, pass?.Speed ?? 0, bounds, pulse, track,
            pass?.TerminalMask ?? false, (pass as WallpaperOpacity)?.Script ?? (pass as WallpaperWaves)?.StrengthScript);
    }

    private int Upload(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded, WallpaperPixels pixels)
    {
        if (loaded.TryGetValue(pixels, out int existing)) return existing;
        if (pixels.Stream != null) return UploadStream(device, loaded, pixels);
        int width = pixels.StoredWidth, height = pixels.StoredHeight;
        bool bc1 = pixels.BlockCompressed;
        Format format = bc1 ? Format.BC1_UNorm : pixels.Channels switch
        {
            1 => Format.R8_UNorm,
            2 => Format.R8G8_UNorm,
            4 => PixelFormat,
            _ => throw new InvalidDataException()
        };
        if (pixels.Encoded || pixels.Width is <= 0 or > 16384 || pixels.Height is <= 0 or > 16384 ||
            width <= 0 || height <= 0 || pixels.X < 0 || pixels.Y < 0 || pixels.X > pixels.Width - width ||
            pixels.Y > pixels.Height - height)
            throw new InvalidDataException();
        // A BC1 upload row spans four texel rows. D3D12's footprint retains the logical
        // texture dimensions, but pitch, source spans and staging allocation use blocks.
        if (bc1 && (pixels.Atlas == null || width != pixels.Width || height != pixels.Height ||
            (width | height) % 4 != 0)) throw new InvalidDataException();
        int rowBytes = bc1 ? width / 4 * 8 : width * pixels.Channels;
        int rows = bc1 ? height / 4 : height;
        if (pixels.Data.Length != rowBytes * rows) throw new InvalidDataException();
        uint pitch = (uint)((rowBytes + 255) & ~255);
        _uploadBytes += (long)pitch * rows;
        if (_uploadBytes > 256L * 1024 * 1024) throw new InvalidDataException();

        int slot = _imageCount++;
        ref Image image = ref _images[slot];
        image.Layout = new() { Footprint = new(format, (uint)width, (uint)height, 1, pitch) };
        image.Upload = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer(pitch * (ulong)rows), ResourceStates.GenericRead);
        byte* mapped = image.Upload.Map<byte>(0);
        try
        {
            for (int y = 0; y < rows; y++)
                pixels.Data.AsSpan(y * rowBytes, rowBytes).CopyTo(new Span<byte>(mapped + y * pitch, rowBytes));
        }
        finally
        {
            image.Upload.Unmap(0);
        }
        image.Texture = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(format, (uint)width, (uint)height, 1, 1), ResourceStates.CopyDest);
        // Preserve the old expanded grayscale interpretation without storing three redundant bytes.
        ShaderResourceViewDescription? view = format == Format.R8_UNorm ? new ShaderResourceViewDescription
        {
            Format = format, ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            // Glyph coverage is premultiplied white, ordinary R8 textures are opaque.
            Shader4ComponentMapping = ShaderComponentMapping.Encode(0, 0, 0,
                pixels.GlyphCoverage ? 0 : ShaderComponentMappingSource.ForceValue1),
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
        } : null;
        device.CreateShaderResourceView(image.Texture, view, _views.GetCPUDescriptorHandleForHeapStart() + slot * _stride);
        loaded.Add(pixels, slot);
        return slot;
    }

    public void Resize(in GpuRenderSize size)
    {
        if ((_size.Width != size.Width || _size.Height != size.Height) && _particleDevice != null)
            ResizeParticles(size.Width, size.Height);
        _size = size;
    }

    public void PrepareFrame(double elapsedSeconds, int detail)
    {
        _fit = detail == 1;
        _camera?.Advance(elapsedSeconds, _size.OutputWidth, _size.OutputHeight, _fit);
        if (!(elapsedSeconds > 0 && double.IsFinite(elapsedSeconds))) elapsedSeconds = 0;
        _seconds += elapsedSeconds;
        var output = new Vector2(_size.OutputWidth, _size.OutputHeight);
        bool inside = false;
        if ((_particleNeedsCursor || _scripts?.Cursor == true) && elapsedSeconds > 0 && _pointer != null &&
            output.X > 0 && output.Y > 0)
        {
            var ratio = output / new Vector2(_width, _height);
            float scale = _fit ? Math.Min(ratio.X, ratio.Y) : Math.Max(ratio.X, ratio.Y);
            var center = new Vector2(_width, _height) * .5f;
            var uv = _pointer(_size.OutputWidth, _size.OutputHeight);
            var delta = new Vector2(uv.X - .5f, .5f - uv.Y) * output / scale;
            inside = Math.Abs(delta.X) <= center.X && Math.Abs(delta.Y) <= center.Y;
            _cursorValid = float.IsFinite(delta.X) && float.IsFinite(delta.Y);
            if (_cursorValid) _cursorWorld = center + Vector2.Clamp(delta, -center, center);
        }
        if (_scripts == null || (_scripts.Started && elapsedSeconds == 0)) return;
        using var audio = _scriptAudio != null ? _scriptAudio.ReadFrame() : default;
        _scripts.Advance(new(_seconds, elapsedSeconds, _scripts.Clock ? DateTime.Now : default,
            new(_width, _height), output, _cursorWorld, audio.CurrentBands, inside, _camera));
    }

    public void RecordScene(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target) =>
        RecordScene(commands, target, null);

    public void RecordScene(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target, ID3D12Resource? sceneColor)
    {
        if (_refractionCount != 0 && sceneColor == null)
            throw new NotSupportedException("Refractive particles require access to the current scene color.");
        if (!_copied)
        {
            for (int i = 0; i < _imageCount; i++)
            {
                ref readonly var image = ref _images[i];
                if (image.Upload == null) continue;
                commands.CopyTextureRegion(new TextureCopyLocation(image.Texture, 0), 0, 0, 0,
                    new TextureCopyLocation(image.Upload!, image.Layout), null);
                commands.ResourceBarrierTransition(image.Texture, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
            }
            _copied = true;
        }
        RecordStreams(commands);
        commands.ClearRenderTargetView(target, new Color4(0, 0, 0, 1));
        if (_particleDepth != null) commands.ClearDepthStencilView(_dsv, ClearFlags.Depth, 1, 0);
        commands.OMSetRenderTargets(target);
        commands.SetDescriptorHeaps(_views);
        commands.SetGraphicsRootSignature(_root);
        commands.SetPipelineState(_pipeline);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        int width = _size.Width, height = _size.Height;
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        double sx = (double)width / _width, sy = (double)height / _height;
        double scale = _fit ? Math.Min(sx, sy) : Math.Max(sx, sy);
        int insetX = _fit ? (int)((width - _width * scale) * .5) : 0;
        int insetY = _fit ? (int)((height - _height * scale) * .5) : 0;
        commands.RSSetScissorRect(new Vortice.RawRect(insetX, insetY, width - insetX, height - insetY));

        double clipX = scale * 2 / width, clipY = -scale * 2 / height;
        var descriptors = _views.GetGPUDescriptorHandleForHeapStart();
        bool drawingScene = true;
        double remainingParticleArea = 16;
        Vector4* constants = stackalloc Vector4[8];
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            double opacity = layer.Fade?.Sample(_seconds) ?? layer.Opacity;
            double x = layer.X + (layer.MoveX?.Sample(_seconds) ?? 0);
            double y = layer.Y + (layer.MoveY?.Sample(_seconds) ?? 0);
            double angle = layer.Rotate?.Sample(_seconds) ?? layer.Rotation;
            double rateMultiplier = 1;
            double w = layer.Width, h = layer.Height;
            var tint = layer.Tint;
            bool visible = true;
            if (layer.Layout is { } layout)
            {
                x -= layer.X;
                y -= layer.Y;
                angle -= layer.Rotation;
                layout.Resolve(_scripts, _height, ref x, ref y, ref w, ref h, ref angle, ref visible);
            }
            foreach (var binding in layer.Scripts)
            {
                var value = binding.Index < 0 ? binding.Initial : _scripts![binding];
                switch (binding.Field)
                {
                    case WallpaperField.Visible: visible &= value.Truth; break;
                    case WallpaperField.Alpha: opacity = Math.Clamp(value.X, 0, 1); break;
                    case WallpaperField.Rate: rateMultiplier = Math.Clamp(value.X, 0, 100); break;
                    case WallpaperField.Origin when layer.Layout == null:
                        x += value.X - binding.Initial.X;
                        y -= value.Y - binding.Initial.Y;
                        break;
                    case WallpaperField.Angles when layer.Layout == null && binding.Index >= 0: angle = -value.Z; break;
                    case WallpaperField.Scale when layer.Layout == null:
                        w *= value.X / binding.Initial.X;
                        h *= value.Y / binding.Initial.Y;
                        break;
                    case WallpaperField.Color:
                        tint = new(Vector3.Clamp(new((float)value.X, (float)value.Y, (float)value.Z),
                            Vector3.Zero, Vector3.One) * layer.Brightness, 0);
                        break;
                }
            }
            if (!visible || opacity <= 0 || !(Math.Abs(w) is > 0 and <= 1e8 && Math.Abs(h) is > 0 and <= 1e8))
                continue;
            var shift = _camera?.Offset((float)x, (float)y, layer.Depth) ?? Vector2.Zero;
            x += shift.X - _width * .5;
            y += shift.Y - _height * .5;
            var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
            if (layer.Emitter is { } emitter)
            {
                Vector3 localCursor = default;
                if (emitter.Cursor || emitter.RopeCursor)
                {
                    if (emitter.RopeCursor && !emitter.TrackPointer(_cursorValid)) rateMultiplier = 0;
                    double dx = _cursorWorld.X - _width * .5 - x;
                    double dy = _height * .5 - _cursorWorld.Y - y;
                    localCursor = new((float)((cos * dx + sin * dy) / w),
                        (float)((sin * dx - cos * dy) / h), 0);
                }
                emitter.SetProjection(_fit ? _height : height / scale);
                emitter.SetCameraShift(shift);
                var transform = layer with { Width = w, Height = h };
                int count = emitter.Write(_mappedInstances, transform, localCursor, _seconds, clipX, clipY, x, y, sin, cos,
                    opacity, ref remainingParticleArea, rateMultiplier);
                if (count == 0) continue;
                DrawParticles(commands, target, sceneColor, descriptors, layer, emitter.First, count);
                commands.SetPipelineState(_pipeline);
                continue;
            }
            // Geometry and effects always use the original canvas. Only reads of the original
            // texture need to translate to the retained rectangle or selected atlas frame.
            constants[7] = layer.Atlas?.FrameAt(_seconds) ?? layer.Crop;
            foreach (ref readonly var pass in layer.Passes.AsSpan())
            {
                if (pass.Output is { } output)
                {
                    commands.ResourceBarrierTransition(output.Texture, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
                    commands.OMSetRenderTargets(output.Handle);
                    commands.RSSetViewport(0, 0, output.Width, output.Height, 0, 1);
                    commands.RSSetScissorRect(output.Width, output.Height);
                    commands.SetPipelineState(pass.Effect.X >= 12 ? _rays! : _intermediate!);
                    constants[0] = new(2, 0, 0, 1);
                    constants[1] = new(0, -2, 0, 0);
                    drawingScene = false;
                }
                else
                {
                    if (!drawingScene)
                    {
                        commands.OMSetRenderTargets(target);
                        commands.RSSetViewport(0, 0, width, height, 0, 1);
                        commands.RSSetScissorRect(new Vortice.RawRect(insetX, insetY, width - insetX, height - insetY));
                        commands.SetPipelineState(_pipeline);
                        drawingScene = true;
                    }
                    constants[0] = new((float)(clipX * cos * w), (float)(-clipX * sin * h),
                        (float)(clipX * x), (float)opacity);
                    constants[1] = new((float)(clipY * sin * w), (float)(clipY * cos * h),
                        (float)(clipY * y), pass.TerminalMask ? 1 : 0);
                }
                constants[2] = tint;
                constants[3] = pass.Effect;
                constants[4] = pass.Motion;
                constants[5] = pass.Low;
                constants[6] = pass.High;
                // Avoid interpolated UV error at native resolution, including odd-sized atlas frames.
                if (pass.Effect.X == 0 && x == 0 && y == 0 && angle == 0 &&
                    scale * w == width && scale * h == height)
                {
                    var frame = constants[7];
                    if (layer.Atlas == null && layer.PixelWidth == width && layer.PixelHeight == height)
                    {
                        constants[2].W = 1;
                        constants[4].X = -layer.Crop.X;
                        constants[4].Y = -layer.Crop.Y;
                    }
                    else if (layer.Atlas != null && MathF.Round(frame.Z * layer.PixelWidth) == width &&
                        MathF.Round(frame.W * layer.PixelHeight) == height)
                    {
                        constants[2].W = 1;
                        constants[4].X = MathF.Round(frame.X * layer.PixelWidth);
                        constants[4].Y = MathF.Round(frame.Y * layer.PixelHeight);
                    }
                }
                double phase = pass.Speed * _seconds;
                if (pass.Effect.X == 3)
                {
                    double t = (.5 - .5 * Math.Cos(phase + pass.Pulse.X) - pass.PulseBounds.X) /
                        (pass.PulseBounds.Y - pass.PulseBounds.X);
                    t = Math.Clamp(t, 0, 1);
                    phase = t * t * (3 - 2 * t) * pass.Pulse.Y;
                    if (pass.Motion.X == 0) phase = Math.Pow(phase, pass.Pulse.Z);
                    else constants[4].Y = (float)((_seconds * pass.Motion.Y / 36) % 1);
                }
                else if (pass.Effect.X == 4) phase = pass.Script is { } script
                    ? Math.Clamp(script.Index < 0 ? script.Initial.X : _scripts![script].X, 0, 1)
                    : pass.Track?.Sample(_seconds) ?? 1;
                else if (pass.Effect.X == 6) phase += pass.Low.X;
                else if (pass.Effect.X == 7) phase %= 1;
                else if (pass.Effect.X == 8) phase = _seconds;
                else if (pass.Effect.X == 11 && pass.Effect.W != 0)
                    constants[7] = layer.Atlas?.FrameAt(_seconds) ?? layer.Crop;
                else if (pass.Effect.X == 10)
                {
                    var (s, c) = Math.SinCos(phase + pass.High.W);
                    constants[5].Z = (float)c;
                    constants[5].W = (float)s;
                }
                else if (pass.Effect.X == 1)
                {
                    if (pass.Script is { Index: >= 0 } strength)
                    {
                        double wave = Math.Clamp(_scripts![strength].X, 0, 1);
                        constants[5].W = (float)(wave * wave);
                    }
                    phase %= Math.Tau;
                    constants[5].X = (float)(((_seconds + pass.Low.Z) * pass.Low.Y) % Math.Tau);
                }
                else if (pass.Effect.X == 2 && pass.Low.Z == 0) phase %= Math.Tau;
                constants[3].Y = (float)phase;
                commands.SetGraphicsRootDescriptorTable(1, descriptors + pass.Source * _stride);
                commands.SetGraphicsRootDescriptorTable(2, descriptors + pass.Mask * _stride);
                commands.SetGraphicsRootDescriptorTable(3, descriptors + pass.PhaseMap * _stride);
                commands.SetGraphicsRootDescriptorTable(4, descriptors + pass.OpacityMap * _stride);
                if (layer.Text is { } text)
                {
                    DrawText(commands, text, constants);
                    continue;
                }
                commands.SetGraphicsRoot32BitConstants(0, ConstantCount, constants, 0);
                constants[7] = Vector4.Zero;
                commands.DrawInstanced(4, 1, 0, 0);
                if (pass.Output is { } written)
                    commands.ResourceBarrierTransition(written.Texture, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
            }
        }
    }

    private void DrawText(ID3D12GraphicsCommandList commands, WallpaperText text, Vector4* constants)
    {
        if (text.Script.Index < 0 || _scripts == null) return;
        var value = _scripts[text.Script];
        var x = constants[0];
        var y = constants[1];
        constants[0].X *= text.CellWidth;
        constants[1].X *= text.CellWidth;
        constants[0].Y *= text.CellHeight;
        constants[1].Y *= text.CellHeight;
        // The base matrix describes one character advance, centered at the layer origin.
        // Advance along its local X axis, retaining parent rotation, scale and reflection.
        int lines = 1;
        for (int i = 0; i < value.TextLength; i++)
            if (value.Character(i) == '\n') lines++;
        int start = 0;
        for (int line = 0; line < lines; line++)
        {
            int end = start;
            while (end < value.TextLength && value.Character(end) != '\n') end++;
            float dy = line + .5f + lines * (text.AlignY - .5f);
            for (int i = start; i < end; i++)
            {
                char ch = value.Character(i);
                if (ch is <= ' ' or > '~') continue;
                float dx = i - start + .5f - (end - start) * text.AlignX;
                constants[0].Z = x.Z + dx * x.X + dy * x.Y;
                constants[1].Z = y.Z + dx * y.X + dy * y.Y;
                constants[7] = WallpaperText.Frame(ch);
                commands.SetGraphicsRoot32BitConstants(0, ConstantCount, constants, 0);
                commands.DrawInstanced(4, 1, 0, 0);
            }
            start = end + 1;
        }
    }

    public void OnGpuFrameCompleted()
    {
        if (_copied && !_releasedUploads) ReleaseUploads();
    }

    public void OnGpuFrameFailed(Exception error) { } // The host tears down the failed device.

    private void ReleaseUploads()
    {
        for (int i = 0; i < _imageCount; i++)
        {
            GpuGraphics.DisposeResource(_images[i].Upload);
            _images[i].Upload = null;
        }
        _releasedUploads = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeStreams();
        _source = null;
        if (!_releasedUploads) ReleaseUploads();
        for (int i = 0; i < _imageCount; i++) GpuGraphics.DisposeResource(_images[i].Texture);
        foreach (var resource in _scratch) GpuGraphics.DisposeResource(resource);
        GpuGraphics.DisposeResource(_rtvs);
        GpuGraphics.DisposeResource(_intermediate);
        GpuGraphics.DisposeResource(_rays);
        if (_mappedInstances != null)
        {
            _instances!.Unmap(0);
            _mappedInstances = null;
        }
        GpuGraphics.DisposeResource(_instances);
        DisposeParticleTargets();
        GpuGraphics.DisposeResource(_views);
        GpuGraphics.DisposeResource(_pipeline);
        GpuGraphics.DisposeResource(_root);
    }
}
