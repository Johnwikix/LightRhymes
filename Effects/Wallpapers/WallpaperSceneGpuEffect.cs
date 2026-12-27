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
internal sealed unsafe partial class WallpaperSceneGpuEffect(WallpaperScene scene, WallpaperPointer? pointer = null,
    string? projectPath = null, System.Threading.CancellationToken cancellation = default)
    : IGpuVisualizerEffect, IGpuFrameCompletionObserver, IGpuSceneTargetEffect
{
    private const Format PixelFormat = Format.B8G8R8A8_UNorm;
    private const int ConstantCount = 32;
    private WallpaperScene? _source = scene;
    private readonly int _width = scene.Width;
    private readonly int _height = scene.Height;
    private readonly WallpaperCamera? _camera = scene.Parallax?.CreateCamera(pointer, scene.Width, scene.Height);
    private Layer[] _layers = [];
    private Image[] _images = [];
    private readonly List<ID3D12Resource> _scratch = [];
    private ID3D12DescriptorHeap? _rtvs;
    private readonly Dictionary<(Pipeline, WallpaperTargetFormat), ID3D12PipelineState> _targetPipelines = [];
    private ID3D12Resource? _instances;
    private ParticleInstance* _mappedInstances;
    private bool _particleNeedsCursor;
    private readonly WallpaperPointer? _pointer = pointer;
    private Vector2 _cursorWorld = new(scene.Width * .5f, scene.Height * .5f);
    private bool _cursorValid;
    private WallpaperScriptPlayer? _scripts;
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
    public bool CanRetainScene { get; private set; }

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
        Vector4 Crop, ParticleDraw Draw, WallpaperText? Text, ProjectedFilter? Filter);

    private readonly record struct Target(ID3D12Resource Texture, int Slot, CpuDescriptorHandle Handle, WallpaperTargetSpec Spec);
    private readonly record struct Pass(int Source, int Mask, int PhaseMap, int OpacityMap, Target? Output,
        Vector4 Effect, Vector4 Motion, Vector4 Low, Vector4 High, double Speed, Vector2 PulseBounds, Vector3 Pulse,
        WallpaperAnimation? Track, bool TerminalMask, WallpaperScript? Script,
        Pipeline Program = Pipeline.Intermediate, bool ReadOriginal = false, History? History = null,
        float AddressFlags = 0, ID3D12PipelineState? TargetPipeline = null, DialectBinding? Dialect = null);

    private static RootParameter1 TextureRegister(uint register) =>
        new(new RootDescriptorTable1([new DescriptorRange1(DescriptorRangeType.ShaderResourceView,
            1, register, 0, 0, DescriptorRangeFlags.None)]), ShaderVisibility.Pixel);

    public void Initialize(in GpuEffectServices services)
    {
        var device = services.Device;
        cancellation.ThrowIfCancellationRequested();
        if (!PrepareDialectPipelines(device, _source!) && projectPath != null)
            SelectNativePlan(projectPath, cancellation);
        cancellation.ThrowIfCancellationRequested();
        _layers = new Layer[_source!.Layers.Length];
        _images = new Image[WallpaperUploadLayout.ImageCapacity(_layers.Length)];
        if (_source.Scripts.Length != 0) _scripts = new(_source.Scripts);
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
        _views = device.CreateDescriptorHeap(new(heap, (uint)_images.Length + TargetPool.Capacity + 1, DescriptorHeapFlags.ShaderVisible));
        var loaded = new Dictionary<WallpaperPixels, int>(ReferenceEqualityComparer.Instance);
        var targets = new TargetPool(this, device);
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
            var passes = BuildLayerPlan(device, loaded, targets, layer, image, out var filter);
            var pixels = layer.Pixels;
            Vector4 crop = new(pixels.X, pixels.Y, -pixels.Width, pixels.Height);
            _layers[i] = new(layer.CenterX, layer.CenterY, layer.Width, layer.Height, layer.Rotation,
                layer.Opacity, layer.RotationAnimation, layer.OpacityAnimation, layer.TranslateXAnimation,
                layer.TranslateYAnimation, new(layer.Tint, 0), layer.Pixels.Width, layer.Pixels.Height, layer.Pixels.Atlas,
                passes, layer.ParallaxDepth, emitter, layer.Scripts, layer.Brightness, layer.Layout, crop, particleDraw,
                layer.Text, filter);
        }
        if (capacity > 0)
        {
            _instances = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
                ResourceDescription.Buffer((ulong)(capacity * sizeof(ParticleInstance))), ResourceStates.GenericRead);
            _mappedInstances = _instances.Map<ParticleInstance>(0);
        }
        _source = null;
        if (NativeSubstitutions != 0 || UnavailableLayers != 0)
            AppLog.Info($"Wallpaper shader fallback: {NativeSubstitutions} native operations, {UnavailableLayers} skipped layers.");
    }

    private enum Pipeline { Layer, Intermediate, Rays, Filter, Capture, Copy, ParticleAlpha, ParticleAdditive, RopeAlpha, RopeAdditive,
        RefractAlpha, RefractAdditive }

    private static Format StorageFormat(WallpaperTargetFormat format) => format switch
    {
        WallpaperTargetFormat.R8 => Format.R8_UNorm,
        WallpaperTargetFormat.Rg8 => Format.R8G8_UNorm,
        WallpaperTargetFormat.R16Float => Format.R16_Float,
        WallpaperTargetFormat.Rg16Float => Format.R16G16_Float,
        WallpaperTargetFormat.Rgba8 => Format.R8G8B8A8_UNorm,
        _ => throw new InvalidDataException("Unsupported render target format.")
    };

    private ID3D12PipelineState TargetPipeline(ID3D12Device device, Pipeline pipeline, WallpaperTargetFormat format)
    {
        if (!_targetPipelines.TryGetValue((pipeline, format), out var state))
        {
            state = CreatePipeline(device, pipeline, format: StorageFormat(format));
            _targetPipelines.Add((pipeline, format), state);
        }
        return state;
    }

    private ID3D12PipelineState CreatePipeline(ID3D12Device device, Pipeline pipeline, bool test = false,
        bool write = false, Format format = Format.R16G16B16A16_Float)
    {
        bool intermediate = pipeline is Pipeline.Intermediate or Pipeline.Rays or Pipeline.Filter or Pipeline.Capture;
        var (entry, key) = pipeline switch
        {
            Pipeline.RefractAdditive => ("RefractPS", "WallpaperScene/refract-additive-v1"),
            Pipeline.RefractAlpha => ("RefractPS", "WallpaperScene/refract-alpha-v1"),
            Pipeline.RopeAdditive => ("RopePS", "WallpaperScene/rope-additive-v2"),
            Pipeline.RopeAlpha => ("RopePS", "WallpaperScene/rope-alpha-v2"),
            Pipeline.ParticleAdditive => ("ParticlePS", "WallpaperScene/particle-additive-v2"),
            Pipeline.ParticleAlpha => ("ParticlePS", "WallpaperScene/particle-alpha-v2"),
            Pipeline.Rays => ("RayPS", "WallpaperScene/rays-v5"),
            Pipeline.Filter => ("FilterPS", "WallpaperScene/filter-v2"),
            Pipeline.Capture => ("CapturePS", "WallpaperScene/capture-v2"),
            Pipeline.Intermediate => ("EffectPS", "WallpaperScene/effect-v10"),
            _ => ("LayerPS", "WallpaperScene/linear-premultiplied-v10")
        };
        if (intermediate) key += "/rt-" + (int)format;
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
            RenderTargetFormats = [format],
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

    private Target CreateTarget(ID3D12Device device, WallpaperTargetSpec spec)
    {
        _rtvs ??= device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView, TargetPool.Capacity));
        int index = _scratch.Count;
        int slot = _images.Length + index;
        int stride = (int)device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
        var handle = _rtvs.GetCPUDescriptorHandleForHeapStart() + index * stride;
        var resource = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(StorageFormat(spec.Format), (uint)spec.Width, (uint)spec.Height, 1, 1, 1, 0,
                ResourceFlags.AllowRenderTarget), ResourceStates.PixelShaderResource);
        _scratch.Add(resource);
        device.CreateRenderTargetView(resource, null, handle);
        device.CreateShaderResourceView(resource, null, _views.GetCPUDescriptorHandleForHeapStart() + slot * _stride);
        return new(resource, slot, handle, spec);
    }

    private Pass BuildPass(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded, int source,
        WallpaperPass? pass, Target? output, float aspect)
    {
        int mask = pass?.Mask == null ? source : Upload(device, loaded, pass.Mask);
        int time = pass?.TimeOffset == null ? source : Upload(device, loaded, pass.TimeOffset);
        int opacity = pass?.OpacityMask == null ? source : Upload(device, loaded, pass.OpacityMask);
        // LayerPS consumes a folded terminal mask at the output UV. Only an
        // operator's own third mask belongs in its local sampling calculation.
        float localOpacityMask = pass is { OpacityMask: not null, TerminalMask: false } ? 1 : 0;
        Vector4 effect = new(0, 0, pass?.Mask == null ? 0 : 1, pass?.TimeOffset == null ? 0 : 1);
        Vector4 motion = default, low = default, high = default;
        Vector2 bounds = default;
        Vector3 pulse = default;
        WallpaperAnimation? track = null;
        switch (pass)
        {
            case WallpaperGlitterPrepare noise:
                if (noise.TimeOffset == null || !(noise.Density is > 0 and <= 1))
                    throw new InvalidDataException("Missing noise map or invalid spark density.");
                effect = new(20, 0, 0, 0);
                motion.X = noise.Density * noise.Density;
                break;
            case WallpaperGlitterCombine glitter:
                effect.X = 21;
                motion = new(aspect * glitter.Scale, glitter.Scale, glitter.Mode, glitter.Alpha);
                low = new(glitter.Color, 0);
                break;
            case WallpaperBlend blend:
                int overlay = blend.Overlay == null ? source : Upload(device, loaded, blend.Overlay);
                int gradient = blend.Gradient == null ? source : Upload(device, loaded, blend.Gradient);
                var overlayPixels = blend.Overlay;
                return new(source, overlay, gradient, mask, output,
                    new(18, 0, blend.Mask == null ? 0 : 1, blend.Gradient == null ? 0 : 1),
                    new(blend.Multiply, 0, blend.Mode, blend.WriteAlpha ? 1 : 0),
                    new(blend.GradientScale, 0, 0, 0),
                    overlayPixels == null ? default :
                        new(overlayPixels.X, overlayPixels.Y, -overlayPixels.Width, overlayPixels.Height),
                    0, default, default, blend.MultiplyTrack, false, blend.MultiplyScript);
            case WallpaperWaves wave:
                effect.X = 1;
                track = wave.StrengthTrack;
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
                low = new(shake.Direction, localOpacityMask,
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
                motion = new((float)alpha.Alpha, localOpacityMask, 0, 0);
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
            case null or WallpaperSample or WallpaperCopy or WallpaperAccumulation or WallpaperGodRays or WallpaperBlur or WallpaperDialect:
                break; // Graph-specific instructions receive their bindings in BuildLayerPlan.
            default:
                throw new InvalidDataException("Unsupported wallpaper operation.");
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
        var layout = WallpaperUploadLayout.For(pixels);
        var (rowBytes, rows, pitch) = layout;
        _uploadBytes += layout.Bytes;
        if (_uploadBytes > WallpaperUploadLayout.ByteLimit) throw new InvalidDataException();

        if (_imageCount >= _images.Length) throw new InvalidDataException();
        int slot = _imageCount++;
        ref Image image = ref _images[slot];
        image.Layout = new() { Footprint = new(format, (uint)width, (uint)height, 1, pitch) };
        image.Upload = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer((ulong)layout.Bytes), ResourceStates.GenericRead);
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
        if (_size != size)
        {
            CompleteHistory(false, reset: true);
            _pointerContinuous = false;
        }
        if ((_size.Width != size.Width || _size.Height != size.Height) && _particleDevice != null)
            ResizeParticles(size.Width, size.Height);
        _size = size;
        SelectTerminalFilters(size.Width, size.Height);
    }

    public void PrepareFrame(double elapsedSeconds, int detail)
    {
        // The loaded graph is immutable. On a zero time step no input, clock,
        // script or pointer advances. Re-running a feedback graph here would
        // preview one extra simulation step, even without committing a copy.
        CanRetainScene = elapsedSeconds == 0 && _fit == (detail == 1) &&
            _histories != null && _streamPlan == null;
        if (_fit != (detail == 1))
        {
            _fit = detail == 1;
            _pointerContinuous = false;
            CompleteHistory(false, reset: true);
            SelectTerminalFilters(_size.Width, _size.Height);
        }
        _camera?.Advance(elapsedSeconds, _size.OutputWidth, _size.OutputHeight, _fit);
        if (!(elapsedSeconds > 0 && double.IsFinite(elapsedSeconds))) elapsedSeconds = 0;
        _advanceHistory = elapsedSeconds > 0;
        _frameTime = (float)elapsedSeconds;
        _seconds += elapsedSeconds;
        var output = new Vector2(_size.OutputWidth, _size.OutputHeight);
        bool inside = false;
        if ((_particleNeedsCursor || _shaderNeedsCursor || _scripts?.Cursor == true) && elapsedSeconds > 0 && _pointer != null &&
            output.X > 0 && output.Y > 0)
        {
            var ratio = output / new Vector2(_width, _height);
            float scale = _fit ? Math.Min(ratio.X, ratio.Y) : Math.Max(ratio.X, ratio.Y);
            var center = new Vector2(_width, _height) * .5f;
            var uv = _pointer(_size.OutputWidth, _size.OutputHeight);
            var delta = new Vector2(uv.X - .5f, .5f - uv.Y) * output / scale;
            inside = Math.Abs(delta.X) <= center.X && Math.Abs(delta.Y) <= center.Y;
            _cursorValid = float.IsFinite(delta.X) && float.IsFinite(delta.Y);
            if (_shaderNeedsCursor)
            {
                // Keep absolute positions valid, but don't draw a stroke from
                // the old cursor after a leave, invalid sample or new viewport.
                bool current = _cursorValid && uv.X is >= 0 and <= 1 && uv.Y is >= 0 and <= 1;
                var next = _cursorValid ? Vector2.Clamp(uv, Vector2.Zero, Vector2.One) : _shaderPointer;
                _previousPointer = _pointerContinuous && current ? _shaderPointer : next;
                _shaderPointer = next;
                _pointerContinuous = current;
            }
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
            throw new NotSupportedException("Scene color is required for layer capture or particle refraction.");
        // BeginCommands has already drained the previous submission. A pending copy
        // without a completion notice belongs to a failed or skipped presentation.
        CompleteHistory(false);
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
        RecordHistoryClears(commands);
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
        Vector4* constants = stackalloc Vector4[ShaderCompiler.DialectRootVectors];
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            var passes = layer.Filter is { OverBudget: true } filter ? filter.Fallback : layer.Passes;
            if (passes.Length == 0) continue;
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
            if (!visible || !(opacity > 0 && double.IsFinite(opacity) && double.IsFinite(x) && double.IsFinite(y) &&
                double.IsFinite(angle) && Math.Abs(w) is > 0 and <= 1e8 && Math.Abs(h) is > 0 and <= 1e8))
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
            var frameUv = layer.Atlas?.FrameAt(_seconds) ?? layer.Crop;
            if (_dialectRoot != null)
            {
                // Invert the actual layer transform, even for passes drawn to
                // local FBOs. Both clip and projected layer space use +Y up.
                double rx = 2 / w, ry = 2 / h;
                constants[8] = new((float)(cos * rx / clipX), (float)(sin * rx / clipY), 0,
                    (float)(-(x * cos + y * sin) * rx));
                constants[9] = new((float)(sin * ry / clipX), (float)(-cos * ry / clipY), 0,
                    (float)((y * cos - x * sin) * ry));
            }
            foreach (ref readonly var pass in passes.AsSpan())
            {
                if (pass.Program == Pipeline.Copy)
                {
                    RecordCopy(commands, pass);
                    continue;
                }
                // A later draw can still read the original input alongside a reduced target.
                constants[7] = pass.ReadOriginal ? frameUv : default;
                if (pass.Output is { } output)
                {
                    if (pass.Program == Pipeline.Capture) CopySceneColor(commands, sceneColor);
                    commands.ResourceBarrierTransition(output.Texture, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
                    commands.OMSetRenderTargets(output.Handle);
                    commands.RSSetViewport(0, 0, output.Spec.Width, output.Spec.Height, 0, 1);
                    commands.RSSetScissorRect(output.Spec.Width, output.Spec.Height);
                    commands.SetPipelineState(pass.TargetPipeline!);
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
                if (pass.Dialect is { } dialect)
                {
                    RecordDialect(commands, descriptors, pass, dialect, frameUv, constants);
                    continue;
                }
                constants[2].W = pass.AddressFlags;
                constants[3] = pass.Effect;
                constants[4] = pass.Motion;
                constants[5] = pass.Low;
                constants[6] = pass.High;
                // Avoid interpolated UV error at native resolution, including odd-sized atlas frames.
                if (pass.Program == Pipeline.Capture)
                {
                    // The local quad is the same one used when compositing the layer back.
                    constants[5] = new((float)(clipX * cos * w), (float)(-clipX * sin * h),
                        (float)(clipX * x), 0);
                    constants[6] = new((float)(clipY * sin * w), (float)(clipY * cos * h),
                        (float)(clipY * y), 0);
                }
                else if (pass.ReadOriginal && pass.Effect.X == 0 && x == 0 && y == 0 && angle == 0 &&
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
                else if (pass.Effect.X == 18)
                {
                    if (pass.Track != null) constants[4].X = (float)pass.Track.Sample(_seconds);
                    else if (pass.Script is { Index: >= 0 } multiply)
                        constants[4].X = (float)Math.Clamp(_scripts![multiply].X, 0, 1);
                }
                else if (pass.Effect.X == 20) phase = (phase * pass.Motion.X) % 1;
                else if (pass.History is { } history)
                {
                    // First use and resize seed with the current image. Paused frames
                    // retain the committed image and do not advance the recurrence.
                    phase = !history.Valid ? 1 : _advanceHistory ? 0 : -1;
                }
                else if (pass.Effect.X == 10)
                {
                    var (s, c) = Math.SinCos(phase + pass.High.W);
                    constants[5].Z = (float)c;
                    constants[5].W = (float)s;
                }
                else if (pass.Effect.X == 1)
                {
                    if (pass.Track != null || pass.Script is { Index: >= 0 })
                    {
                        double wave = Math.Clamp(pass.Track?.Sample(_seconds) ?? _scripts![pass.Script!].X, 0, 1);
                        constants[5].W = (float)(wave * wave);
                    }
                    phase %= Math.Tau;
                    constants[5].X = (float)(((_seconds + pass.Low.Z) * pass.Low.Y) % Math.Tau);
                }
                else if (pass.Effect.X == 2 && pass.Low.Z == 0) phase %= Math.Tau;
                constants[3].Y = (float)phase;
                commands.SetGraphicsRootDescriptorTable(1, descriptors + pass.Source * _stride);
                int mask = pass.History is { Valid: false } ? pass.Source : pass.Mask;
                commands.SetGraphicsRootDescriptorTable(2, descriptors + mask * _stride);
                commands.SetGraphicsRootDescriptorTable(3, descriptors + pass.PhaseMap * _stride);
                commands.SetGraphicsRootDescriptorTable(4, descriptors + pass.OpacityMap * _stride);
                if (layer.Text is { } text)
                {
                    DrawText(commands, text, constants);
                    continue;
                }
                commands.SetGraphicsRoot32BitConstants(0, ConstantCount, constants, 0);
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
        CompleteHistory(true);
        if (_copied && !_releasedUploads) ReleaseUploads();
    }

    public void OnGpuFrameFailed(Exception error) => CompleteHistory(false, reset: true);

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
        DisposeDialects();
        _source = null;
        if (!_releasedUploads) ReleaseUploads();
        for (int i = 0; i < _imageCount; i++) GpuGraphics.DisposeResource(_images[i].Texture);
        foreach (var resource in _scratch) GpuGraphics.DisposeResource(resource);
        GpuGraphics.DisposeResource(_rtvs);
        foreach (var state in _targetPipelines.Values) GpuGraphics.DisposeResource(state);
        _targetPipelines.Clear();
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
