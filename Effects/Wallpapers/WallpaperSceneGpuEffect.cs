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
    string? projectPath = null, System.Threading.CancellationToken cancellation = default,
    WallpaperScriptInputs? inputs = null)
    : IGpuVisualizerEffect, IGpuFrameCompletionObserver, IGpuSceneTargetEffect, IGpuFrameRateAware
{
    private bool _pathHalfSteps;
    private readonly Dictionary<WallpaperParticlePath, WallpaperParticlePath> _pathInstances = [];
    public void SetFrameRate(double framesPerSecond) => _pathHalfSteps = framesPerSecond is >= 1 and <= 20;

    private const Format PixelFormat = Format.B8G8R8A8_UNorm;
    private const int ConstantCount = 40;
    private WallpaperScene? _source = scene;
    private readonly int _width = scene.Width;
    private readonly int _height = scene.Height;
    private readonly WallpaperCamera? _camera = scene.Parallax?.CreateCamera(pointer, scene.Width, scene.Height);
    private double _zoom = scene.Zoom;
    private readonly WallpaperCameraTrack? _cameraTrack = scene.CameraTrack;
    private readonly WallpaperCameraShake _cameraShake = scene.CameraShake;
    private WallpaperCameraRig? _cameraRig;
    private WallpaperCameraFrame? _cameraFrame;
    private double _perspectiveScale = scene.PerspectiveScale;
    private WallpaperSceneCamera _sceneCamera, _overrideCamera;
    private bool _mixedDepth;
    private Layer[] _layers = [];
    private Image[] _images = [];
    private readonly List<ID3D12Resource> _scratch = [];
    private ID3D12DescriptorHeap? _rtvs;
    private readonly Dictionary<(Pipeline, WallpaperTargetFormat), ID3D12PipelineState> _targetPipelines = [];
    private ID3D12Resource? _instances;
    private ParticleInstance* _mappedInstances;
    private bool _particleNeedsCursor;
    private readonly WallpaperPointer? _pointer = pointer;
    private WallpaperScriptInputs.Binding? _binding;
    private bool _materialAudio;
    private WallpaperSceneSpectrum? _spectrum;
    private Vector2 _cursorWorld = new(scene.Width * .5f, scene.Height * .5f);
    private bool _cursorValid;
    private WallpaperScriptPlayer? _scripts;
    private WallpaperPropertyStream? _properties;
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
    private Color4 _clear = new(0, 0, 0, 1);
    private readonly Vortice.RawRect[] _clearRect = new Vortice.RawRect[1];
    public bool CanRetainScene { get; private set; }

    private struct Image
    {
        internal ID3D12Resource Texture;
        internal ID3D12Resource? Upload;
        internal PlacedSubresourceFootPrint Layout;
        internal VideoUpload? Video;
    }

    // Keep timing and transforms only. The host can release the CPU pixel buffers after Initialize.
    private readonly record struct Layer(double X, double Y, double Width, double Height, double Rotation,
        double Opacity, WallpaperAnimation? Rotate, WallpaperAnimation? Fade, WallpaperAnimation? MoveX,
        WallpaperAnimation? MoveY, Vector4 Tint, int PixelWidth, int PixelHeight, WallpaperAtlas? Atlas, Pass[] Passes,
        Vector2 Depth, ParticleEmitter? Emitter, WallpaperScript[] Scripts, float Brightness, WallpaperScriptLayout? Layout,
        Vector4 Crop, ParticleDraw Draw, WallpaperText? Text, ProjectedFilter? Filter,
        double Shear, Vector2? ParallaxOrigin, bool Fullscreen, SkinDraw? Skin = null, WallpaperImagePlane Plane = default,
        ID3D12PipelineState? ImageDepth = null, int ColorBlendMode = 0, int QuadOffset = -1,
        LitImage? Lighting = null, VideoUpload? Video = null, bool RasterizedFill = false,
        bool IsGroup = false, CanvasDraw? Canvas = null, int Link = 0, ImageOption? Option = null,
        bool CullBack = false, WallpaperAdditiveImage? AdditiveImage = null, bool RepeatImage = false);

    private readonly record struct Target(ID3D12Resource Texture, int Slot, CpuDescriptorHandle Handle,
        WallpaperTargetSpec Spec, TargetHeap? Heap);
    private readonly record struct Pass(int Source, int Mask, int PhaseMap, int OpacityMap, Target? Output,
        Vector4 Effect, Vector4 Motion, Vector4 Low, Vector4 High, double Speed, Vector2 PulseBounds, Vector3 Pulse,
        WallpaperAnimation? Track, bool TerminalMask, WallpaperScript? Script,
        Pipeline Program = Pipeline.Intermediate, bool ReadOriginal = false, History? History = null,
        float AddressFlags = 0, ID3D12PipelineState? TargetPipeline = null, DialectBinding? Dialect = null,
        EffectGate? Gate = null, WallpaperTextFilter? TextFilter = null, bool SinePhase = false, bool SkipUntinted = false,
        WallpaperPatch? Patch = null);

    private static Color4 LinearClear(Vector3 c)
    {
        static float Linear(float encoded) => encoded <= .04045f ? encoded / 12.92f :
            MathF.Pow((encoded + .055f) / 1.055f, 2.4f);
        return new(Linear(c.X), Linear(c.Y), Linear(c.Z), 1);
    }

    private void ClearCanvas(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target, Vortice.RawRect canvas)
    {
        Color4 black = new(0, 0, 0, 1);
        if ((canvas.Left == 0 && canvas.Top == 0) || _clear == black)
        {
            commands.ClearRenderTargetView(target, _clear);
            return;
        }

        // RTV clears ignore the rasterizer scissor. Keep FIT bars outside the scene black.
        commands.ClearRenderTargetView(target, black);
        _clearRect[0] = canvas;
        commands.ClearRenderTargetView(target, _clear, _clearRect);
    }

    private static RootParameter1 TextureRegister(uint register) =>
        new(new RootDescriptorTable1([new DescriptorRange1(DescriptorRangeType.ShaderResourceView,
            1, register, 0, 0, DescriptorRangeFlags.None)]), ShaderVisibility.Pixel);

    public void Initialize(in GpuEffectServices services)
    {
        if (_source is not { Expanded: false, KernelReads: 0, ParticleSlots: WallpaperScene.BaseParticleSlots })
            throw new InvalidDataException();
        InitializeResources(services);
    }

    internal void PrepareExpanded(in GpuEffectServices services, WallpaperSceneGpuHost.Lease lease)
    {
        if (_source == null || !lease.Owns(services.Device) || _source.ParticleSlots > lease.Capacity.ParticleSlots ||
            _source.KernelReads < 0 || _source.KernelReads > lease.Capacity.VariableReads ||
            (_source.Expanded ? !_source.SupportsExpandedPlan :
                _source.KernelReads == 0 && _source.ParticleSlots == WallpaperScene.BaseParticleSlots))
            throw new InvalidDataException();
        ReadCapacity = lease.Capacity;
        AllowCaptureTargets = true;
        InitializeResources(services);
        if (NativeSubstitutions != 0 || UnavailableLayers != 0 || UnavailableTemplates != 0)
            throw new InvalidDataException("Incomplete optional scene.");
    }

    internal void ActivateExpanded(in GpuEffectServices services)
    {
        cancellation.ThrowIfCancellationRequested();
        StartInputs(services, _source!);
        _source = null;
    }

    private void StartInputs(in GpuEffectServices services, WallpaperScene source)
    {
        if (source.Scripts.Length != 0) _scripts = new(source.Scripts);
        if (_scripts?.Session != null && source.PropertyPlan is { } plan) _properties = new(plan);
        _materialAudio = source.NeedsMaterialAudio;
        if (_scripts != null || _materialAudio)
        {
            _scriptAudio = services.Analyzer;
            _spectrum = new(_scriptAudio, source.AudioGain);
        }
        _binding = inputs?.Attach(_scripts, _materialAudio, source.Sounds, source.NeedsMediaTexture,
            source.Limitations != WallpaperSceneLimitations.None);
    }

    private void InitializeResources(in GpuEffectServices services)
    {
        var device = services.Device;
        cancellation.ThrowIfCancellationRequested();
        _mixedDepth = _source!.MixedDepth;
        _kernelReads = _source.KernelReads;
        bool trial = _source.Expanded || _kernelReads != 0 || _source.ParticleSlots > WallpaperScene.BaseParticleSlots;
        if (_source.Expanded)
        {
            if (!_source.VerifyTargetPlan() || !PrepareDialectPipelines(device, _source) ||
                !PrepareTargets(device, _source.TargetPlan!, expanded: true))
                throw new InvalidDataException("Cannot place optional scene.");
        }
        else if (!PrepareGraph(device))
        {
            if (trial) throw new InvalidDataException("Cannot preserve the graph during optional expansion.");
            if (projectPath != null && !TrySeparatePrograms(device, projectPath, cancellation))
            {
                SelectNativePlan(projectPath, cancellation);
                // A device fallback must stay independent of optional placed targets.
                _source = _source!.WithoutTargetAliases();
                _mixedDepth = _source.MixedDepth;
            }
        }
        cancellation.ThrowIfCancellationRequested();
        _layers = new Layer[_source!.Layers.Length];
        if (_source is { TargetPlan: null, TextSamples: { } planText } &&
            ReferenceEquals(planText.Layers, _source.Layers) &&
            ReferenceEquals(planText.Templates, _source.DynamicPlan))
            _textLocalLimit = planText.Available;
        _images = new Image[_source.ImageCapacity];
        _cameraRig = _source.CameraRig;
        if (_cameraRig != null || _cameraShake.Enabled) _cameraFrame = new();
        // A rejected placement must not start an interpreter or replace the
        // active window's input binding. Templates use the parsed topology.
        if (!trial) StartInputs(services, _source);
        _root = device.CreateRootSignature(new RootSignatureDescription1(RootSignatureFlags.None,
            [new RootParameter1(new RootConstants(0, 0, ConstantCount), ShaderVisibility.All),
             TextureRegister(0), TextureRegister(1), TextureRegister(2), TextureRegister(3),
             new RootParameter1(RootParameterType.ShaderResourceView, new RootDescriptor1(4, 0), ShaderVisibility.Vertex),
             TextureRegister(5),
             new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(1, 0), ShaderVisibility.Pixel)],
            [new StaticSamplerDescription(0, Filter.MinMagMipLinear, TextureAddressMode.Clamp, TextureAddressMode.Clamp,
                TextureAddressMode.Clamp, 0, 0, ComparisonFunction.Never, StaticBorderColor.TransparentBlack,
                0, float.MaxValue, ShaderVisibility.Pixel, 0),
             new StaticSamplerDescription(1, Filter.MinMagMipLinear, TextureAddressMode.Wrap, TextureAddressMode.Wrap,
                TextureAddressMode.Wrap, 0, 0, ComparisonFunction.Never, StaticBorderColor.TransparentBlack,
                0, float.MaxValue, ShaderVisibility.Pixel, 0)]));
        _pipeline = CreatePipeline(device, Pipeline.Layer);
        const DescriptorHeapType heap = DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView;
        _stride = (int)device.GetDescriptorHandleIncrementSize(heap);
        int views = RefractionSlot + 1;
        if (Array.Exists(_source.Layers, static layer => layer.ReadBackdrop))
        {
            _backdropSlot = views++;
            _targetDevice = device;
        }
        if (Array.Exists(_source.Layers, static layer => layer.Lighting?.ReflectionNormal != null))
        {
            _imageReflection = new(device, views, _source.Hdr);
            _imageReflection.Initialize(this);
            views += ImageReflection.DescriptorCount;
        }
        if (_source.Bloom is { } bloom)
        {
            _bloom = new(bloom, device, views);
            _bloom.Initialize(this);
            views += bloom.Levels + 1;
        }
        int emptyMeshSlot = views;
        if (_source.Meshes.Length > 0) views += 5; // null map, reflection, shadow depth, transmission SRV/UAV
        if (Array.Exists(_source.Lights, static light => light.Volume != null))
        {
            _volume = new(views);
            _volume.Initialize(this, device);
            views += VolumePass.DescriptorCount;
        }
        int cookieSlot = -1;
        if (_volume != null || Array.Exists(_source.Lights, static l => l.Cookie != null))
        {
            cookieSlot = views;
            views += WallpaperMesh.MaxLights;
        }
        int captureSlot = views;
        if (AllowCaptureTargets) views += CaptureSlots;
        _views = device.CreateDescriptorHeap(new(heap, (uint)views, DescriptorHeapFlags.ShaderVisible));
        var loaded = new Dictionary<WallpaperPixels, int>(ReferenceEqualityComparer.Instance);
        if (_volume != null || _source.Meshes.Length > 0 || Array.Exists(_source.Layers, static layer => layer.Lighting != null))
        {
            _meshes = new();
            _meshes.Initialize(this, device, _source, loaded, emptyMeshSlot, cookieSlot, cancellation);
        }
        var targets = new TargetPool(this, device);
        _spareLocalReads = WallpaperScene.LocalSampleLimit;
        int capacity = 0, particles = 0, ropes = 0, graphIndex = 0, recoveredCaptures = 0, insertedChildren = 0;
        for (int i = 0; i < _layers.Length; i++)
        {
            var layer = _source!.Layers[i];
            // Late retries must not reseed previously admitted emitters.
            if (layer.RecoveredCapture) recoveredCaptures++;
            int image = Upload(device, loaded, layer.Pixels);
            ParticleEmitter? emitter = null;
            ParticleDraw particleDraw = default;
            if (layer.Particle is { } particle)
            {
                if (particle.Count <= 0 || particle.InstanceSlots > _source.ParticleSlots - particles)
                    throw new InvalidDataException();
                particles += particle.InstanceSlots;
                _particleNeedsCursor |= particle.UsesCursor || particle.Rope is { Cursor: true };
                bool variableRate = particle.Rope is { Cursor: true } ||
                    Array.Exists(layer.Scripts, static s => s.Field is WallpaperField.ParticleCount or WallpaperField.ParticlePlayback);
                // Optional children have a separate seed range. Their insertion
                // must not change a later root's random stream.
                int seed = particle.InsertedChild ? int.MinValue + insertedChildren : i - recoveredCaptures - insertedChildren;
                if (particle.InsertedChild) insertedChildren++;
                emitter = new(particle, seed, capacity, variableRate, _pathInstances);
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
                    capacity += particle.InstanceSlots;
                }
                particleDraw = PrepareParticles(device, loaded, particle);
            }
            // Mirror FitsWithCandidate even when a graph is initially hidden.
            var original = layer.BasePasses == null ? layer : layer with { Passes = layer.BasePasses, BasePasses = null };
            if (original.Passes.Length != 0) targets.BeginLayer(graphIndex++);
            var passes = BuildLayerPlan(device, loaded, targets, original, image, out var filter, out int link);
            ImageOption? option = null;
            if (layer.BasePasses != null)
            {
                if (!_source.Expanded || link != 0 || layer.Source != WallpaperLayerSource.Image ||
                    layer.ExpandedLayer || layer.Text != null || layer.Particle != null ||
                    layer.Lighting != null && (original.Passes is not [WallpaperDialect { LitInput: true }, _, ..] ||
                        !ReferenceEquals(original.Passes[0], layer.Passes[0])))
                    throw new InvalidDataException("Invalid alternative image stack.");
                targets.BeginLayer(graphIndex++);
                var enhanced = BuildLayerPlan(device, loaded, targets, layer, image, out var terminal, out int dependency);
                if (terminal == null || dependency != 0) throw new InvalidDataException("Incomplete image alternative.");
                option = new(enhanced, ExpandedReads(layer, enhanced), terminal.Samples, terminal.HeightReads);
            }
            if (layer.ExpandedLayer)
            {
                if (!_source.Expanded || link != 0 || filter == null || layer.Skin != null ||
                    layer.Text != null || layer.Particle != null || layer.Lighting != null ||
                    layer.Source is not (WallpaperLayerSource.Fill or WallpaperLayerSource.Fullscreen or WallpaperLayerSource.Compose))
                    throw new InvalidDataException("Unsupported optional layer.");
                filter.ExpandedReads = ExpandedReads(layer, passes);
            }
            if (layer.ColorBlendMode != 0) RequireSceneColor(device);
            var pixels = layer.Pixels;
            Vector4 crop = new(pixels.X, pixels.Y, -pixels.Width, pixels.Height);
            _layers[i] = new(layer.CenterX, layer.CenterY, layer.Width, layer.Height, layer.Rotation,
                layer.Opacity, layer.RotationAnimation, layer.OpacityAnimation, layer.TranslateXAnimation,
                layer.TranslateYAnimation, new(layer.Tint, 0), layer.Pixels.Width, layer.Pixels.Height, layer.Pixels.Atlas,
                passes, layer.ParallaxDepth, emitter, layer.Scripts, layer.Brightness, layer.Layout, crop, particleDraw,
                layer.Text, filter, layer.Shear, layer.ParallaxOrigin, layer.Source == WallpaperLayerSource.Fullscreen,
                Plane: layer.Plane, ImageDepth: ImageDepthState(device, layer.ImageDepth, layer.Skin != null),
                ColorBlendMode: layer.ColorBlendMode, Lighting: PrepareLighting(device, loaded, layer),
                Video: _images[image].Video, RasterizedFill: layer.Source == WallpaperLayerSource.Fill,
                IsGroup: layer.Source == WallpaperLayerSource.Group, Link: link, Option: option,
                CullBack: layer.CullBack, AdditiveImage: layer.AdditiveImage, RepeatImage: (pixels.TextureFlags & 2) == 0);
            if (layer.Skin != null) _layers[i] = _layers[i] with { Skin = PrepareSkin(layer.Skin, layer.CullBack) };
        }
        if (!targets.Complete) throw new InvalidDataException("Unexpected wallpaper target layout.");
        PrepareDynamicLayers(device, loaded, targets, _source, ref capacity, particles);
        PrepareGroups(device, _source);
        // A fixed draw order lets the final emitter reuse coverage that
        // earlier emitters held back for the rest of the frame.
        if (_order == null && particles != 0)
        {
            for (int draw = _layers.Length - 1; draw >= 0; draw--)
            {
                int index = _canvasOrder?[draw] ?? draw;
                if (_layers[index].Emitter is not { } last || _source.Layers[index].Particle!.InsertedChild) continue;
                last.FinalInOrder = true;
                break;
            }
        }
        _clear = LinearClear(_source.ClearColor);
        int firstQuad = _cornerCount;
        for (int i = 0; i < _layers.Length; i++)
        {
            if (_source.Layers[i].Quad == null || _layers[i].Passes.Length == 0) continue;
            if (_cornerCount <= 131072 - 4) _cornerCount += 4;
            else
            {
                _layers[i] = _layers[i] with { Passes = [], Filter = null };
                UnavailableLayers++;
            }
        }
        AllocateSkinBuffer(device);
        for (int i = 0; i < _layers.Length; i++)
        {
            if (_source.Layers[i].Quad is not { } points || _layers[i].Passes.Length == 0) continue;
            if (points.Length != 4 || _layers[i].Skin != null) throw new InvalidDataException();
            _layers[i] = _layers[i] with { QuadOffset = firstQuad };
            // The declaration goes around the perimeter. Store a triangle strip.
            foreach (int corner in (ReadOnlySpan<int>)[0, 1, 3, 2])
            {
                var uv = points[corner];
                _corners[firstQuad++] = new(new(uv.X - .5f, uv.Y - .5f, uv.X, uv.Y), 1);
            }
        }
        if (capacity > 0)
        {
            _instances = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
                ResourceDescription.Buffer((ulong)(capacity * sizeof(ParticleInstance))), ResourceStates.GenericRead);
            _mappedInstances = _instances.Map<ParticleInstance>(0);
        }
        FinishLocalBudget();
        if (AllowCaptureTargets) PrepareCaptureTargets(device, loaded, captureSlot);
        StartStreams();
        if (!trial) _source = null;
        if (NativeSubstitutions != 0 || UnavailableLayers != 0)
            AppLog.Info($"Wallpaper shader fallback: {NativeSubstitutions} native operations, {UnavailableLayers} skipped layers.");
        if (UnavailableTemplates != 0 || MaskedTemplateFallbacks != 0)
            AppLog.Info($"Dynamic template pipeline or capacity unavailable. {UnavailableTemplates} skipped templates, {MaskedTemplateFallbacks} static masks retained.");
    }

    private enum Pipeline { Layer, Skin, Intermediate, Rays, Filter, Capture, Copy, ParticleAlpha, ParticleAdditive, RopeAlpha, RopeAdditive,
        RefractAlpha, RefractAdditive, DistanceSprite, BloomFilter, BloomAdd, LitImage, ReflectionMip,
        DirectIntermediate, EffectLayer, EffectSkin, TextCoverage, ChannelShift, TextShadow, AxisFilter, PairedGaussian, CaptureBlend }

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
        bool write = false, Format format = Format.R16G16B16A16_Float, bool additiveCoverage = false)
    {
        bool intermediate = pipeline is Pipeline.Intermediate or Pipeline.Rays or Pipeline.Filter or Pipeline.Capture or
            Pipeline.BloomFilter or Pipeline.ReflectionMip or Pipeline.DirectIntermediate or Pipeline.ChannelShift or
            Pipeline.AxisFilter;
        var (entry, key) = pipeline switch
        {
            Pipeline.RefractAdditive => ("RefractPS", "WallpaperScene/refract-additive-v3"),
            Pipeline.RefractAlpha => ("RefractPS", "WallpaperScene/refract-alpha-v3"),
            Pipeline.RopeAdditive => ("RopePS", "WallpaperScene/rope-additive-v2"),
            Pipeline.RopeAlpha => ("RopePS", "WallpaperScene/rope-alpha-v2"),
            Pipeline.ParticleAdditive => ("ParticlePS", "WallpaperScene/particle-additive-v4"),
            Pipeline.DistanceSprite => ("DistanceSpritePS", "WallpaperScene/distance-sprite-v3"),
            Pipeline.BloomFilter => ("BloomPS", "WallpaperScene/bloom-filter-v2"),
            Pipeline.BloomAdd => ("BloomPS", "WallpaperScene/bloom-add-v2"),
            Pipeline.ParticleAlpha => ("ParticlePS", "WallpaperScene/particle-alpha-v4"),
            Pipeline.Rays => ("RayPS", "WallpaperScene/rays-v5"),
            Pipeline.Filter => ("FilterPS", "WallpaperScene/filter-v2"),
            Pipeline.Capture => ("CapturePS", "WallpaperScene/capture-v2"),
            Pipeline.Intermediate => ("EffectPS", "WallpaperScene/effect-v13"),
            Pipeline.DirectIntermediate => ("DirectEffectPS", "WallpaperScene/direct-intermediate-v1"),
            Pipeline.TextCoverage => ("TextCoveragePS", "WallpaperScene/text-coverage-rgba8-v1"),
            Pipeline.ChannelShift => ("ChannelShiftPS", "WallpaperScene/channel-shift-v1"),
            Pipeline.AxisFilter => ("AxisFilterPS", "WallpaperScene/axis-filter-v2"),
            Pipeline.TextShadow => ("TextShadowPS", "WallpaperScene/text-shadow-v1"),
            Pipeline.Skin => ("DirectLayerPS", "WallpaperScene/direct-skin-v2"),
            Pipeline.EffectSkin => ("LayerPS", "WallpaperScene/effect-skin-v1"),
            Pipeline.EffectLayer => ("LayerPS", "WallpaperScene/effect-layer-v1"),
            Pipeline.PairedGaussian => ("PairedGaussianPS", "WallpaperScene/paired-gaussian-v1"),
            Pipeline.CaptureBlend => ("CaptureBlendPS", "WallpaperScene/capture-blend-v1"),
            Pipeline.LitImage => ("LitLayerPS", "WallpaperScene/image-lighting-v3"),
            Pipeline.ReflectionMip => ("ReflectionMipPS", "WallpaperScene/image-reflection-v1"),
            Pipeline.Layer => ("DirectLayerPS", "WallpaperScene/direct-layer-v2"),
            _ => throw new InvalidDataException("Unsupported scene pipeline.")
        };
        key += "/projection-v5/composition-v2";
        if (additiveCoverage) key += "/additive-coverage-v1";
        if (pipeline is Pipeline.EffectLayer or Pipeline.EffectSkin or Pipeline.Intermediate)
            key += "/motion-v2/layer-mix-v1";
        string pixels = pipeline is Pipeline.LitImage or Pipeline.ReflectionMip
            ? WallpaperShaderSource.LitImage : WallpaperShaderSource.Code;
        if (_mixedDepth && (test || write))
        {
            key += "/canvas-depth-v2";
            entry = "Canvas" + entry;
            pixels = pipeline == Pipeline.LitImage ? WallpaperShaderSource.CanvasLit : WallpaperShaderSource.Canvas;
        }
        if (intermediate) key += "/rt-" + (int)format;
        if (test || write) key += test ? write ? "/depth-test-write" : "/depth-test" : "/depth-write";
        return GpuPipelineCache.Create(device, new GraphicsPipelineStateDescription
        {
            RootSignature = _root,
            VertexShader = pipeline is Pipeline.Skin or Pipeline.EffectSkin
                ? ShaderCompiler.Compile(WallpaperShaderSource.SkinVertex, "SkinVS", "vs_5_0")
                : ShaderCompiler.Compile(WallpaperShaderSource.Code, pipeline switch
            {
                Pipeline.RopeAlpha or Pipeline.RopeAdditive => "RopeVS",
                Pipeline.ParticleAlpha or Pipeline.ParticleAdditive or Pipeline.RefractAlpha or Pipeline.RefractAdditive or Pipeline.DistanceSprite
                    => "ParticleVS",
                _ => "LayerVS"
            }, "vs_5_0"),
            PixelShader = ShaderCompiler.Compile(pixels, entry, "ps_5_0"),
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [format],
            SampleDescription = new SampleDescription(1, 0),
            SampleMask = uint.MaxValue,
            BlendState = intermediate ? BlendDescription.Opaque :
                additiveCoverage ? new BlendDescription(Blend.One, Blend.One, Blend.One, Blend.InverseSourceAlpha) :
                pipeline is Pipeline.ParticleAdditive or Pipeline.RopeAdditive or Pipeline.RefractAdditive or Pipeline.DistanceSprite or Pipeline.BloomAdd
                    ? new BlendDescription(Blend.One, Blend.One, Blend.Zero, Blend.One) :
                new BlendDescription(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha),
            RasterizerState = new RasterizerDescription { CullMode = CullMode.None, FillMode = FillMode.Solid,
                DepthClipEnable = pipeline is Pipeline.ParticleAlpha or Pipeline.ParticleAdditive or
                    Pipeline.RefractAlpha or Pipeline.RefractAdditive or Pipeline.DistanceSprite },
            DepthStencilFormat = test || write ? Format.D32_Float : Format.Unknown,
            DepthStencilState = new DepthStencilDescription
            {
                DepthEnable = test || write, StencilEnable = false,
                DepthWriteMask = write ? DepthWriteMask.All : DepthWriteMask.Zero,
                DepthFunc = test ? ComparisonFunction.LessEqual : ComparisonFunction.Always
            }
        }, key);
    }

    private Target CreateTarget(ID3D12Device device, int index, WallpaperTargetSpec spec)
    {
        _rtvs ??= device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView, TargetPool.Capacity + CaptureSlots));
        int slot = _images.Length + index;
        int stride = (int)device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
        var handle = _rtvs.GetCPUDescriptorHandleForHeapStart() + index * stride;
        if (_targetHeaps == null)
            _scratch.Add(device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                TargetDescription(spec), ResourceStates.PixelShaderResource));
        var resource = _scratch[index];
        device.CreateRenderTargetView(resource, null, handle);
        device.CreateShaderResourceView(resource, null, _views.GetCPUDescriptorHandleForHeapStart() + slot * _stride);
        var heap = _source!.TargetPlan is { } plan ? _targetHeaps![plan.Slots[index].Group] : null;
        return new(resource, slot, handle, spec, heap);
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
                else if (wave.LegacyPerspective is float perspective)
                {
                    // high.w == 0 excludes the secondary wave. high.y
                    // distinguishes a legacy zero slope from modern waves.
                    high = new(perspective, 1, 0, 0);
                    low.W = (float)wave.Strength * (float)wave.Strength;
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
                motion = new((float)alpha.Alpha, localOpacityMask, alpha.FusedFill ? 1 : 0, 0);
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
            case WallpaperScroll tiled:
                effect.X = 22;
                motion = tiled.Parameters;
                break;
            case WallpaperLayerMix mix:
                var coverage = mix.Mask ?? throw new InvalidDataException("Missing layer mix coverage.");
                effect.X = 23;
                motion.X = mix.Amount;
                if (coverage.StoredWidth != coverage.Width || coverage.StoredHeight != coverage.Height)
                    high = new(coverage.X, coverage.Y, -coverage.Width, coverage.Height);
                break;
            case WallpaperSpin spin:
                effect.X = 10;
                var (axisY, axisX) = Math.SinCos(spin.Angle);
                motion = new(spin.Center, aspect, (float)spin.Ratio);
                low = new((float)axisX, (float)axisY, 0, 0);
                high = new((float)(spin.Size - spin.Feather), (float)(spin.Size + spin.Feather + .00001),
                    spin.Repeat ? 1 : 0, (float)(spin.Phase * Math.Tau));
                break;
            case null or WallpaperSample or WallpaperCopy or WallpaperAccumulation or WallpaperGodRays or WallpaperBlur or WallpaperDialect or WallpaperTextFilter:
                break; // Graph-specific instructions receive their bindings in BuildLayerPlan.
            default:
                throw new InvalidDataException("Unsupported wallpaper operation.");
        }
        return new(source, mask, time, opacity, output, effect, motion, low, high, pass?.Speed ?? 0, bounds, pulse, track,
            pass?.TerminalMask ?? false, (pass as WallpaperOpacity)?.Script ?? (pass as WallpaperWaves)?.StrengthScript,
            SinePhase: pass is WallpaperPulse { SinePhase: true });
    }

    private int Upload(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded, WallpaperPixels pixels)
    {
        if (loaded.TryGetValue(pixels, out int existing)) return existing;
        if (pixels.Stream != null) return UploadStream(device, loaded, pixels);
        int width = pixels.StoredWidth, height = pixels.StoredHeight;
        Format format = pixels.BlockCompressed ? pixels.BlockBytes switch
        {
            8 => pixels.AlphaBlocks ? Format.BC4_UNorm : Format.BC1_UNorm,
            16 => Format.BC3_UNorm,
            _ => throw new InvalidDataException()
        } : pixels.Channels switch
        {
            1 => Format.R8_UNorm,
            2 => Format.R8G8_UNorm,
            4 => PixelFormat,
            _ => throw new InvalidDataException()
        };
        var layout = WallpaperUploadLayout.For(pixels);
        var (rowBytes, rows, pitch) = layout;
        _uploadBytes += layout.Bytes;
        bool expanded = pixels.GlyphCoverage && _source!.NeedsWideGlyphs;
        if (expanded) _uploadBytes += WallpaperGlyphs.StagingBytes;
        if (_uploadBytes > WallpaperUploadLayout.ByteLimit) throw new InvalidDataException();

        if (_imageCount >= _images.Length) throw new InvalidDataException();
        int slot = _imageCount++;
        if (expanded)
        {
            if (_glyphCache != null) throw new InvalidDataException();
            _glyphCache = new(slot, height);
            _glyphCache.Initialize(device);
            if (_scripts != null) _scripts.LiveText = _glyphCache.Runs;
            // Rolling fallback tiles follow the immutable ASCII and face rows.
            height += (WallpaperText.Rows - WallpaperText.AsciiRows) * WallpaperGlyphs.WideHeight;
        }
        if (pixels.GlyphCoverage)
        {
            _glyphRows = height / WallpaperGlyphs.WideHeight;
            _glyphTexel = new(1f / width, 1f / height, 1f / width, 1f / height);
        }
        ref Image image = ref _images[slot];
        image.Layout = new() { Footprint = new(format, (uint)width, (uint)pixels.StoredHeight, 1, pitch) };
        image.Upload = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer((ulong)layout.Bytes), ResourceStates.GenericRead);
        if (pixels.Media != WallpaperMediaSlot.None)
            AttachArtwork(slot, pixels, ref image);
        else if (pixels.Video is { } clip)
        {
            image.Video = new VideoUpload(slot, clip, image.Upload);
            image.Upload = null;
            _hasVideo = true;
        }
        else
        {
            byte* mapped = image.Upload.Map<byte>(0);
            try
            {
                for (int y = 0; y < rows; y++)
                    pixels.Data.AsSpan(y * rowBytes, rowBytes).CopyTo(new Span<byte>(mapped + y * pitch, rowBytes));
            }
            finally { image.Upload.Unmap(0); }
        }
        image.Texture = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(format, (uint)width, (uint)height, 1, 1), ResourceStates.CopyDest);
        // Preserve the old expanded grayscale interpretation without storing three redundant bytes.
        ShaderResourceViewDescription? view = format is Format.R8_UNorm or Format.BC4_UNorm ? new ShaderResourceViewDescription
        {
            Format = format, ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            // Glyph coverage is premultiplied white, ordinary R8 textures are opaque.
            Shader4ComponentMapping = ShaderComponentMapping.Encode(0, 0, 0,
                pixels.GlyphCoverage || pixels.AlphaBlocks ? 0 : ShaderComponentMappingSource.ForceValue1),
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
        } : null;
        if (pixels.Video != null)
            view = new ShaderResourceViewDescription
            {
                Format = format, ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Encode(ShaderComponentMappingSource.FromMemoryComponent0,
                    ShaderComponentMappingSource.FromMemoryComponent1, ShaderComponentMappingSource.FromMemoryComponent2,
                    ShaderComponentMappingSource.ForceValue1),
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
            };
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
        if ((_size.Width != size.Width || _size.Height != size.Height) && _targetDevice != null)
            ResizeSceneTargets(size.Width, size.Height);
        _size = size;
        UpdateCamera();
        SelectTerminalFilters(size.Width, size.Height);
    }

    private void UpdateCamera()
    {
        int width = Math.Max(_size.Width, 1), height = Math.Max(_size.Height, 1);
        var live = _cameraRig?.Resolve(_scripts, _seconds, _cameraTrack);
        // Sample once after resolving the path or scripted view. Never write
        // this offset back to the static camera exposed to scripts.
        var offset = _cameraShake.Offset(_seconds, _height, _cameraTrack != null);
        if (_cameraTrack != null)
        {
            float aspect = (float)width / height;
            _sceneCamera = _overrideCamera = live is { } view
                ? WallpaperSceneCamera.Perspective(view.Pose, view.Fov, aspect, view.Near, view.Far, offset)
                : _cameraTrack.Sample(_seconds, aspect, offset);
            if (_cameraFrame != null) _cameraFrame.Scene = _cameraFrame.Override = _sceneCamera;
            return;
        }
        if (live is { } canvas)
        {
            _zoom = canvas.Pose.Zoom;
            _perspectiveScale = .5 / Math.Tan(canvas.OverrideFov * Math.PI / 360);
        }
        double sx = (double)width / _width, sy = (double)height / _height;
        double scale = _fit ? Math.Min(sx, sy) : Math.Max(sx, sy);
        double spanX = width / (scale * _zoom), spanY = height / (scale * _zoom);
        double focal = (_fit ? _height : height / scale) * _perspectiveScale;
        _sceneCamera = WallpaperSceneCamera.Canvas(_width, _height, spanX, spanY, 0, live?.Pose, offset);
        _overrideCamera = WallpaperSceneCamera.Canvas(_width, _height, spanX, spanY, focal, live?.Pose, offset);
        if (_cameraFrame != null)
        {
            _cameraFrame.Scene = _sceneCamera;
            _cameraFrame.Override = _overrideCamera;
            _cameraFrame.ClipScale = new((float)(2 / spanX), (float)(-2 / spanY));
        }
    }

    public void PrepareFrame(double elapsedSeconds, int detail)
    {
        // The loaded graph is immutable. On a zero time step no input, clock,
        // script or pointer advances. Re-running a feedback graph here would
        // preview one extra simulation step, even without committing a copy.
        CanRetainScene = elapsedSeconds == 0 && _fit == (detail == 1) &&
            (_histories != null || _imageReflection != null) && _streams.Count == 0 && !_hasVideo && _mediaUploads == null;
        if (_fit != (detail == 1))
        {
            _fit = detail == 1;
            UpdateCamera();
            _pointerContinuous = false;
            CompleteHistory(false, reset: true);
            SelectTerminalFilters(_size.Width, _size.Height);
        }
        if (!(elapsedSeconds > 0 && double.IsFinite(elapsedSeconds))) elapsedSeconds = 0;
        _advanceHistory = elapsedSeconds > 0;
        _frameTime = (float)elapsedSeconds;
        _seconds += elapsedSeconds;
        // Publish a single completed snapshot before projecting input. A new
        // response arriving during this frame belongs to the next frame.
        if (_cameraRig != null && elapsedSeconds > 0) _scripts?.ApplyCompleted();
        if (_cameraTrack != null || _cameraFrame != null) UpdateCamera();
        _camera?.Advance(elapsedSeconds, _size.OutputWidth, _size.OutputHeight, _fit, _zoom);
        var output = new Vector2(_size.OutputWidth, _size.OutputHeight);
        bool inside = false;
        var access = _binding?.Granted;
        var channels = _scripts?.Capabilities ?? WallpaperScriptCapabilities.None;
        if (_binding != null) channels &= access?.Channels ?? WallpaperScriptCapabilities.None;
        Vector2? eventPosition = null;
        bool? button = (channels & WallpaperScriptCapabilities.Button) != 0 &&
            access?.Buttons is { Enabled: true } buttons
            ? elapsedSeconds > 0 && buttons.Sample(out eventPosition) : null;
        var scriptCursor = _cursorWorld;
        Vector2 cursorClip = default;
        Vector2 fullscreenUv = default;
        bool scriptCursorEnabled = (channels & (WallpaperScriptCapabilities.Cursor | WallpaperScriptCapabilities.Button)) != 0;
        if ((_particleNeedsCursor || _shaderNeedsCursor || scriptCursorEnabled) && elapsedSeconds > 0 &&
            (_pointer != null || eventPosition.HasValue) &&
            output.X > 0 && output.Y > 0)
        {
            var ratio = output / new Vector2(_width, _height);
            float scale = _fit ? Math.Min(ratio.X, ratio.Y) : Math.Max(ratio.X, ratio.Y);
            var center = new Vector2(_width, _height) * .5f;
            var uv = _pointer?.Invoke(_size.OutputWidth, _size.OutputHeight) ?? new Vector2(float.NaN);
            var delta = new Vector2(uv.X - .5f, .5f - uv.Y) * output / scale;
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
            if (_cursorValid)
                _cursorWorld = CursorPosition(delta, center);
            // Queued click coordinates belong to scripts only. A slow frame must
            // not rewind the continuous pointer used for particles and shaders.
            scriptCursor = _cursorWorld;
            if (eventPosition is { } edge)
            {
                delta = new Vector2(edge.X - .5f, .5f - edge.Y) * output / scale;
                if (float.IsFinite(delta.X) && float.IsFinite(delta.Y))
                    scriptCursor = CursorPosition(delta, center);
            }
            cursorClip = delta * (2 * scale) / output;
            inside = _sceneCamera.IsPerspective
                ? Math.Abs(cursorClip.X) <= 1 && Math.Abs(cursorClip.Y) <= 1
                : Math.Abs(delta.X) <= center.X && Math.Abs(delta.Y) <= center.Y;
            // A fullscreen pass covers the unzoomed canvas in 2D and the
            // whole viewport in 3D. Use the queued edge, if any, in UV-down space.
            if (inside && scriptCursorEnabled)
                fullscreenUv = new Vector2(.5f) + new Vector2(.5f, -.5f) *
                    (_sceneCamera.IsPerspective ? cursorClip : delta / center);
        }
        if (_scripts == null && _materialUpdates == null && !_materialAudio) return;
        if (elapsedSeconds == 0 && (_scripts == null || _scripts.Started) &&
            (_materialUpdates == null || _materialsStarted)) return;
        bool scriptAudio = (channels & WallpaperScriptCapabilities.Audio) != 0;
        bool materialAudio = _materialAudio && (_binding == null ||
            (access?.Channels & WallpaperScriptCapabilities.Audio) == WallpaperScriptCapabilities.Audio);
        _spectrum?.SetEnabled(scriptAudio || materialAudio);
        using (var audio = (scriptAudio || materialAudio) && _scriptAudio != null ? _scriptAudio.ReadFrame() : default)
            _spectrum?.Advance(audio, access?.Epoch, elapsedSeconds);
        ReadOnlySpan<float> left = _spectrum != null ? _spectrum.Left : default;
        ReadOnlySpan<float> right = _spectrum != null ? _spectrum.Right : default;
        if (_scripts != null)
        {
            long submitted = _scripts.SubmittedFrame;
            var changes = _properties != null && _scripts.Session is { CanSendProperties: true }
                ? _properties.Read() : default;
            _scripts.Advance(new(_seconds, elapsedSeconds, _scripts.Clock ? DateTime.Now : default,
                new(_width, _height), output, scriptCursorEnabled ? scriptCursor : default,
                scriptAudio ? _spectrum!.Average : default, inside && scriptCursorEnabled, _camera,
                leftButton: button, media: (channels & WallpaperScriptCapabilities.Media) != 0 ? access?.ReadMedia?.Invoke() : null,
                left: scriptAudio ? left : default, right: scriptAudio ? right : default,
                changes: changes, language: _properties?.Language, granted: channels, inputEpoch: access?.Epoch,
                projectionHeight: _fit ? _height : Math.Min(_height, (double)_size.Height * _width / Math.Max(_size.Width, 1)),
                cameraTrack: _cameraTrack, cursorClip: cursorClip, view: _cameraFrame, fullscreenUv: fullscreenUv,
                textCrop: TextCrop),
                applyCompleted: _cameraRig == null);
            _binding?.PublishSounds();
            if (!changes.IsEmpty && _scripts.SubmittedFrame != submitted) _properties!.Commit();
        }
        AdvanceMaterials(materialAudio ? left : default, materialAudio ? right : default);
    }

    private Vector2 CursorPosition(Vector2 delta, Vector2 center)
    {
        var point = Vector2.Clamp(delta, -center, center) / (float)_zoom;
        return _cameraFrame != null && !_sceneCamera.IsPerspective ? _cameraFrame.OnCanvas(point) : center + point;
    }

    public void RecordScene(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target) =>
        RecordScene(commands, target, null);

    public void RecordScene(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target, ID3D12Resource? sceneColor)
    {
        if ((_refractionCount != 0 || _reflection != null) && sceneColor == null)
            throw new NotSupportedException("Scene color is required for layer capture or particle refraction.");
        // BeginCommands has already drained the previous submission. A pending copy
        // without a completion notice belongs to a failed or skipped presentation.
        CompleteHistory(false);
        // A discarded recording may not have executed. Start each frame with
        // an unspecified previous owner, even after a skipped completion notice.
        if (_targetHeaps != null)
            foreach (var heap in _targetHeaps)
                if (heap != null) heap.Active = null;
        UploadMaterials();
        if (!_copied)
        {
            _meshes?.Upload(commands);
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
        _glyphCache?.Begin(commands, _images);
        _remainingGlyphs = WallpaperScene.GlyphLimit;
        _remainingTextArea = 32;
        TextBudgetSkips = 0;
        GlyphSubstitutions = 0;
        MissingGlyphs = 0;
        TextFilterSamples = 0;
        TextLocalSamples = 0;
        TextEffectBudgetSkips = 0;
        RecordStreams(commands);
        RecordArtwork(commands);
        _videoFrame++;
        RecordHistoryClears(commands);
        if (_sceneDepth != null) commands.ClearDepthStencilView(_dsv, ClearFlags.Depth, 1, 0);
        commands.OMSetRenderTargets(target);
        commands.SetDescriptorHeaps(_views);
        commands.SetGraphicsRootSignature(_root);
        commands.SetPipelineState(_pipeline);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        int width = _size.Width, height = _size.Height;
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        double sx = (double)width / _width, sy = (double)height / _height;
        double scale = _fit ? Math.Min(sx, sy) : Math.Max(sx, sy);
        var textCrop = TextCrop;
        int insetX = _fit && !_sceneCamera.IsPerspective ? (int)((width - _width * scale) * .5) : 0;
        int insetY = _fit && !_sceneCamera.IsPerspective ? (int)((height - _height * scale) * .5) : 0;
        var canvas = new Vortice.RawRect(insetX, insetY, width - insetX, height - insetY);
        ClearCanvas(commands, target, canvas);
        commands.RSSetScissorRect(canvas);

        var descriptors = _views.GetGPUDescriptorHandleForHeapStart();
        _meshes?.BeginFrame(this, commands, target, sceneColor, canvas);
        bool drawingScene = true;
        double remainingParticleArea = 16;
        ParticleFillSkips = 0;
        float materialTime = (float)(_seconds % (5 * 86400));
        Vector4* constants = stackalloc Vector4[ShaderCompiler.DialectRootVectors];
        _skinPixelBudget = 64L * 1024 * 1024;
        AdditionalSkinSamples = 0;
        _lightingSamples = 0;
        ImageLightingSkips = 0;
        DynamicBudgetSkips = 0;
        BackdropSkips = 0;
        double remainingDynamicArea = 16;
        long remainingTemplatePixels = WallpaperScene.TemplatePixelLimit;
        ReadOnlySpan<WallpaperDynamicLayer> live = _order == null ? default : _scripts!.DynamicLayers;
        int draws = _order?.Resolve(_scripts!, live) ?? _layers.Length;
        TerminalFilters = _viewportFilters;
        var upgrades = _upgradeLimit;
        long frameReads = TerminalFilters.ProjectedPixels + TerminalFilters.BorrowedSamples;
        bool recheckProjection = _projectionLimit > 0 &&
            (TerminalFilters.OmittedLayers != 0 || TerminalFilters.OmittedGraphs != 0);
        if (_dynamicEmitters.Length != 0) RetireEmitters(live);
        var sceneTarget = target;
        var sceneBounds = canvas;
        WallpaperCanvas? activeCanvas = null;
        Vector2 canvasCursor = default;
        Vector2 canvasExtent = default;
        // Tokens are positive for producers, negative for their consumers.
        // A skipped, reordered or collapsed producer never exposes an old frame.
        UInt128 published = 0;
        // A negative visit prices the same static poses, script snapshot
        // and glyph blocks without recording commands or advancing emitters.
        using var frameRead = new WallpaperScriptPlayer.FrameRead(_measureProjection ? _scripts : null);
        long textReads = 0;
        long measuredReads = frameReads;
        bool reserved = false;
        for (int visit = _measureProjection ? -draws : 0; visit < draws; visit++)
        {
            bool measure = visit < 0;
            if (visit == 0 && _measureProjection)
            {
                reserved = ReserveFrameCaptures(draws, measuredReads, textReads);
                if (reserved) recheckProjection = false;
            }
            int draw = measure ? visit + draws : visit;
            int index = _order == null ? _canvasOrder?[draw] ?? draw : _order.Draws[draw];
            if (measure)
            {
                if (index < 0 || _layers[index].Filter is not { ExpandedReads: null } pending) continue;
                pending.CaptureThisFrame = false;
                pending.MeasuredReads = 0;
            }
            else _meshes?.BeforeLayer(this, commands, target, index, index < 0 ? live[~index].Order : int.MaxValue);
            int template = index < 0 ? live[~index].Template : -1;
            ref readonly var layer = ref (index < 0 ? ref _templates[template] : ref _layers[index]);
            if (layer.Link < 0 && (published & (UInt128.One << (-layer.Link - 1))) == 0)
            {
                BackdropSkips++;
                continue;
            }
            if (layer.Canvas is { First: true } first && CanDrawGroup(first.Group.Parent))
            {
                activeCanvas = first.Group;
                if (_particleNeedsCursor) canvasCursor = CanvasCursor(activeCanvas);
                target = _canvasView;
                // Reuse the bounded snapshot, with no extra upsampling when
                // the authored canvas is smaller than the current viewport.
                width = Math.Min(width, (int)Math.Ceiling(activeCanvas.Width));
                height = Math.Min(height, (int)Math.Ceiling(activeCanvas.Height));
                canvasExtent = new((float)width / _size.Width, (float)height / _size.Height);
                canvas = new(0, 0, width, height);
                BeginCanvas(commands, canvas);
            }
            if (layer.IsGroup)
            {
                if (activeCanvas == null) continue;
                if (activeCanvas.Parent != index) throw new InvalidDataException();
                activeCanvas = null;
                canvas = sceneBounds;
                target = sceneTarget;
                width = _size.Width;
                height = _size.Height;
                commands.OMSetRenderTargets(target);
                commands.RSSetViewport(0, 0, width, height, 0, 1);
                commands.RSSetScissorRect(canvas);
                commands.ResourceBarrierTransition(_refraction!, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
            }
            var passes = layer.Passes;
            if (!measure && layer.Filter is { } filter && !(reserved && filter.CaptureThisFrame) &&
                (filter.RestorePrefix || filter.OverBudget))
            {
                bool hidden = filter.Terminal?.Hidden(_scripts) == true;
                if (filter.RestorePrefix ? filter.OverBudget || hidden : !hidden) passes = filter.Fallback;
                // The authored bypass is the requested output this frame.
                if (hidden && filter.OverBudget && index >= 0 && layer.Skin == null && layer.Text == null)
                    TerminalFilters = filter.Fallback.Length == 0
                        ? TerminalFilters with { OmittedLayers = TerminalFilters.OmittedLayers - 1 }
                        : TerminalFilters with { OmittedGraphs = TerminalFilters.OmittedGraphs - 1 };
            }
            if (passes.Length == 0 && (!(recheckProjection || ExpandedBudget) || layer.Filter == null)) continue;
            double opacity = layer.Fade?.Sample(_seconds) ?? layer.Opacity;
            double x = layer.X + (layer.MoveX?.Sample(_seconds) ?? 0);
            double y = layer.Y + (layer.MoveY?.Sample(_seconds) ?? 0);
            double angle = layer.Rotate?.Sample(_seconds) ?? layer.Rotation;
            var controls = layer.Emitter?.Defaults ?? default;
            double atlasSeconds = _seconds;
            double w = layer.Width, h = layer.Height;
            double shear = layer.Shear;
            var reference = layer.ParallaxOrigin;
            var plane = layer.Plane;
            var tint = layer.Tint;
            var depth = layer.Depth;
            var emitter = layer.Emitter;
            WallpaperProjectedQuad? quad = null;
            Matrix4x4 imageWorld = layer.Lighting?.World ?? default;
            WallpaperParticlePlayback? playback = null;
            bool visible = true;
            if (index < 0)
            {
                ref readonly var item = ref live[~index];
                angle = -item.Angles.Z;
                reference = new(item.Origin.X, _height - item.Origin.Y);
                if (_dynamicEmitters.Length != 0 && _dynamicEmitters[template] is { } pool)
                {
                    if (!item.Visible || item.Alpha <= 0) continue;
                    emitter = BindEmitter(pool, item);
                    controls = item.Instance ?? WallpaperParticleControls.Default;
                    playback = item.Playback;
                    if (emitter == null)
                    {
                        DynamicBudgetSkips++;
                        continue;
                    }
                    x = item.Origin.X;
                    y = _height - item.Origin.Y;
                    w = item.Scale.X;
                    h = item.Scale.Y;
                }
                else if (!ProjectDynamic(item, _metrics[template], layer.ImageDepth != null, scale, ref remainingDynamicArea,
                    ref remainingTemplatePixels, out x, out y, out w, out h, out quad, out var pose))
                    continue;
                else if (_metrics[template].Parent != null)
                {
                    angle = -pose.Angle * (180 / Math.PI);
                    shear = pose.Shear;
                    reference = pose.Reference(_height, item.Anchor != Vector2.Zero);
                }
                opacity = item.Alpha;
                tint = new(Vector3.Clamp(item.Color, Vector3.Zero, Vector3.One) * layer.Brightness, 0);
                depth = item.ParallaxDepth;
            }
            else if ((activeCanvas == null ? layer.Layout : layer.Canvas!.Layout) is { } layout)
            {
                x -= layer.X;
                y -= layer.Y;
                angle -= layer.Rotation;
                var pose = layout.ResolvePose(_scripts, activeCanvas == null ? _height : 0, _seconds, ref x, ref y, ref w, ref h, ref angle,
                    ref visible, out shear, out reference);
                if (emitter != null && !emitter.SetPose(pose)) continue;
                if (layer.Lighting != null)
                {
                    if (pose.Collapsed) continue;
                    imageWorld = pose.World;
                }
                plane = plane with { Z = pose.Z };
                if (emitter == null && activeCanvas == null && (pose.Spatial || _sceneCamera.IsPerspective ||
                    _cameraFrame != null || layer.ImageDepth != null))
                {
                    quad = WallpaperProjectedQuad.Create(pose.World, layout.Width, layout.Height, layout.Anchor,
                        plane.Enabled ? _overrideCamera : _sceneCamera);
                    if (!quad.Value.Valid) continue;
                }
            }
            foreach (var binding in layer.Scripts)
            {
                if (binding.ExternalLayerTrack && _scripts?.HasResult(binding) != true) continue;
                var value = binding.Index < 0 ? binding.Initial : _scripts![binding];
                switch (binding.Field)
                {
                    case WallpaperField.Visible: visible &= value.Truth; break;
                    case WallpaperField.Alpha: opacity = Math.Clamp(value.X, 0, 1); break;
                    case WallpaperField.Rate or WallpaperField.ParticleCount or WallpaperField.ParticleSize
                        or WallpaperField.ParticleColor or WallpaperField.ParticleBrightness:
                        if (binding.HasParticleValue(_scripts))
                            controls.Set(binding.Field, binding.ParticleValue(_scripts, _seconds));
                        break;
                    case WallpaperField.ParticlePlayback when _scripts?.HasResult(binding) == true:
                        playback = new WallpaperParticlePlayback((int)value.X, (int)value.Y, (int)value.Z);
                        break;
                    case WallpaperField.TextureAnimation when _scripts?.HasResult(binding) == true:
                        atlasSeconds = value.X;
                        break;
                    case WallpaperField.Origin or WallpaperField.Angles or WallpaperField.Scale when layer.Layout == null:
                        binding.ApplyPlanarTransform(value, ref x, ref y, ref w, ref h, ref angle, ref plane);
                        break;
                    case WallpaperField.Color:
                        tint = new(Vector3.Clamp(new((float)value.X, (float)value.Y, (float)value.Z),
                            Vector3.Zero, Vector3.One) * layer.Brightness, 0);
                        break;
                }
            }
            WallpaperTextFlow textFlow = default;
            if (layer.Text is { } label)
            {
                textFlow = label.Resolve(_scripts);
                if (textFlow.Value.TextLength == 0) continue;
                opacity *= label.OpacityFactor(_scripts, _seconds);
                w *= textFlow.Scale;
                h *= textFlow.Scale;
            }
            if (emitter != null && index >= 0)
            {
                // Static particle alpha is an instance initializer. A dynamic
                // layer additionally has its own overall compositing opacity.
                controls.Alpha = (float)opacity;
                opacity = 1;
            }
            // Only a root with a single export draw may ignore its authored
            // scene visibility. Preserve the layout guard for animated poses.
            if (layer.Link > 0) visible = Math.Abs(x) <= 1e7 && Math.Abs(y) <= 1e7;
            if (!visible || !(opacity > 0 && double.IsFinite(opacity) && double.IsFinite(x) && double.IsFinite(y) &&
                double.IsFinite(angle) && Math.Abs(shear) <= 1e6 &&
                Math.Abs(w) is > 0 and <= 1e8 && Math.Abs(h) is > 0 and <= 1e8))
            {
                if (measure && layer.Text == null) measuredReads -= layer.Filter!.Reserved;
                continue;
            }
            if (layer.Video != null && !layer.Video.Record(this, commands)) continue;
            double magnification = layer.Fullscreen ? 1 : _zoom;
            double clipX = scale * magnification * 2 / width, clipY = -scale * magnification * 2 / height;
            var shift = layer.Fullscreen || activeCanvas != null ? Vector2.Zero :
                _camera?.Offset(reference?.X ?? (float)x, reference?.Y ?? (float)y, depth) ?? Vector2.Zero;
            if (textCrop != default && (layer.Text != null || index < 0 && _metrics[template].Cell.X > 0))
            {
                var offset = layer.Text != null ? layer.Text.ScreenOffset(_scripts, textCrop) :
                    live[~index].TextAnchor.Offset(textCrop);
                if (activeCanvas == null) shift += offset;
                else if (offset != default)
                {
                    var local = LocalTextOffset(activeCanvas, offset);
                    x += local.X;
                    y += local.Y;
                }
            }
            if (!float.IsFinite(shift.X) || !float.IsFinite(shift.Y)) continue;
            if (!quad.HasValue && emitter == null && plane.NeedsProjection &&
                !plane.Project(_width, _height, _fit ? _height : height / scale,
                    ref x, ref y, ref w, ref h)) continue;
            if (activeCanvas != null)
            {
                // Local Y-up origin is the parent's pivot. Its alignment
                // moves the clipping rectangle, never its children's poses.
                x -= activeCanvas.CenterX;
                y += activeCanvas.CenterY;
                clipX = 2 / activeCanvas.Width;
                clipY = -2 / activeCanvas.Height;
            }
            else
            {
                x += shift.X - _width * .5;
                y += shift.Y - _height * .5;
            }
            var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
            // The Y-up model's second basis column is reflected in screen coordinates.
            double basisX = -sin - shear * cos, basisY = cos - shear * sin;
            if (emitter != null)
            {
                if (playback is { } commandsForEmitter)
                {
                    emitter.ApplyPlayback(commandsForEmitter, _seconds - Math.Clamp(_frameTime, 1e-6f, .25f));
                    if (commandsForEmitter.State != 1) controls.Count = 0;
                }
                Vector3 localCursor = default;
                if (emitter.Cursor || emitter.RopeCursor)
                {
                    if (emitter.RopeCursor && !emitter.TrackPointer(_cursorValid)) controls.Count = 0;
                    double dx = (activeCanvas == null ? _cursorWorld.X - _width * .5 : canvasCursor.X) - x;
                    double dy = (activeCanvas == null ? _height * .5 - _cursorWorld.Y : -canvasCursor.Y) - y;
                    localCursor = new((float)((basisY * dx - basisX * dy) / w),
                        (float)((sin * dx - cos * dy) / h), 0);
                }
                emitter.SetProjection(activeCanvas?.Height ?? (_fit ? _height : height / scale),
                    activeCanvas == null && _cameraFrame != null ? _perspectiveScale : 0);
                emitter.SetCameraShift(shift);
                emitter.SetSceneCamera(_sceneCamera, _overrideCamera, _width, _height, activeCanvas == null && _cameraFrame != null);
                var transform = layer with { Width = w, Height = h, Shear = shear };
                int count = emitter.Write(_mappedInstances, transform, localCursor, _seconds - emitter.StartedAt, clipX, clipY, x, y, sin, cos,
                    opacity, ref remainingParticleArea, controls, _materialAudio ? _spectrum!.Left : default,
                    _scripts, _seconds, _pathHalfSteps);
                ParticleFillSkips += emitter.FillSkips;
                if (count == 0) continue;
                DrawParticles(commands, target, sceneColor, descriptors, layer, emitter, count, activeCanvas != null);
                commands.SetPipelineState(_pipeline);
                continue;
            }
            Vector4 rowX = new((float)(clipX * cos * w), (float)(clipX * basisX * h),
                (float)(clipX * x), (float)opacity);
            Vector4 rowY = new((float)(clipY * sin * w), (float)(clipY * basisY * h), (float)(clipY * y), 0);
            Vector4 rowZ = default, rowW = Vector4.UnitZ;
            if (quad is { } projective)
            {
                rowW = projective.W;
                rowZ = projective.Z;
                rowX = projective.X + (float)(shift.X * clipX) * rowW;
                rowY = projective.Y + (float)(shift.Y * clipY) * rowW;
                rowX.W = (float)opacity;
                if (layer.Text != null)
                {
                    var textScale = new Vector4((float)textFlow.Scale, (float)textFlow.Scale, 1, 1);
                    rowX *= textScale;
                    rowY *= textScale;
                    rowZ *= textScale;
                    rowW *= textScale;
                }
            }
            else if (_sceneCamera.IsPerspective && layer.Fullscreen)
            {
                rowX = new(2, 0, 0, (float)opacity);
                rowY = new(0, -2, 0, 0);
            }
            var glyphProjection = new WallpaperProjectedQuad(rowX, rowY, rowZ, rowW);
            if (measure)
            {
                var plan = layer.Filter!;
                if (layer.Text is { } labelForPlan)
                {
                    if (TryProjectText(passes, plan, textFlow, labelForPlan, glyphProjection,
                        out _, out var measured, out _, measureOnly: true))
                        textReads += (long)measured.PixelBound(width, height) * plan.Samples;
                }
                else if (plan is { Probes: 0, ProjectedReads: null })
                {
                    long pixels = plan.ProjectedArea;
                    if (layer.QuadOffset < 0 && glyphProjection.Valid)
                        pixels = Math.Min(pixels, (long)glyphProjection.PixelBound(width, height));
                    plan.MeasuredReads = pixels * plan.Samples + plan.CapturePrefixReads;
                    if (!plan.OverBudget || !plan.LateCapture)
                        measuredReads += plan.MeasuredReads - plan.Reserved;
                }
                continue;
            }
            bool recovered = false;
            if (layer.Filter?.ExpandedReads is { } extra)
            {
                long area = glyphProjection.Valid ? (long)glyphProjection.PixelBound(width, height) : (long)width * height;
                long terminal = area * layer.Filter.Samples;
                if (!SpendLayer(extra, terminal, visit == draws - 1))
                {
                    TerminalFilters = TerminalFilters with { OmittedLayers = TerminalFilters.OmittedLayers + 1 };
                    continue;
                }
            }
            ID3D12PipelineState? pairedGaussian = null;
            long skinCoverage = 0;
            // The skin's triangles can overlap. Never reprice a deformed
            // layer using the projected rectangle of its undeformed source.
            if (layer.Skin is { } puppet)
            {
                if (!PrepareSkinFrame(puppet, layer.Filter, rowX, rowY, rowW, width, height,
                    ref passes, ref frameReads, out recovered, out skinCoverage)) continue;
            }
            else if (recheckProjection && layer.Filter is { } projectedFilter && layer.Text == null && glyphProjection.Valid)
            {
                // A validated convex quad can extend outside the unit image.
                // Retain its full viewport charge at every projection.
                long pixels = projectedFilter.ProjectedArea;
                // Group children use the same viewport and the already
                // resolved canvas transform in these final shader constants.
                if (layer.QuadOffset < 0)
                    pixels = Math.Min(pixels, (long)glyphProjection.PixelBound(width, height));
                recovered = TryAdjustProjection(projectedFilter, pixels, ref frameReads) && projectedFilter.OverBudget;
                // Preserve the ordinary seven-tap path whenever it fits.
                // The cheaper kernel needs adjacent output rows exactly one
                // input texel apart, including after camera or script changes.
                if (!recovered && projectedFilter is { OverBudget: true, PairedGaussian: { } paired } &&
                    rowX.X == 2 && rowX.Y == 0 && rowX.Z == 0 && rowY == new Vector4(0, -2, 0, 0) &&
                    rowW == Vector4.UnitZ && layer.Passes[^2].Output!.Value.Spec == new WallpaperTargetSpec(width, height) &&
                    TryAdjustProjection(projectedFilter, pixels, ref frameReads, pairedGaussian: true))
                {
                    // Five taps are already reserved. Pay only the two
                    // remaining native reads to keep the original kernel.
                    if (!TryUpgrade(ref upgrades, 2 * pixels, 0))
                    {
                        pairedGaussian = paired;
                        TerminalFilters = TerminalFilters with { ApproximateGraphs = TerminalFilters.ApproximateGraphs + 1 };
                    }
                    recovered = true;
                }
            }
            int extraProbes = 0;
            if (!recovered && ExpandedBudget && passes.Length == 0 && layer.Skin == null && layer.Text == null &&
                layer.Filter is { OverBudget: true, ProjectedArea: > 0, RestorePrefix: false,
                    ProjectedReads: null, Terminal: null, ExpandedReads: null } missing &&
                (missing.LateCapture || missing.Samples > 8))
            {
                long area = missing.ProjectedArea;
                long cost = missing.CapturePrefixReads + area * missing.Samples;
                recovered = SpendExtra(cost, missing.FixedGaussian ? 0 : cost);
                if (!recovered && missing.LateCapture && missing.InterpolatedSteps > 0 &&
                    SpendExtra(missing.CapturePrefixReads + area * (missing.Samples - missing.InterpolatedSteps + 2)))
                {
                    extraProbes = -4;
                    recovered = true;
                }
                if (recovered) TerminalFilters = TerminalFilters with { OmittedLayers = TerminalFilters.OmittedLayers - 1 };
            }
            // Both the native replacement and the height traversal reuse
            // an already charged local prefix. Price the whole terminal,
            // including its opacity mask, before replacing the fallback.
            if (!recovered && ExpandedBudget && layer.Skin == null && layer.Text == null &&
                layer.Filter is { OverBudget: true, Terminal: null, ProjectedReads: null,
                    ProjectedArea: > 0, Fallback.Length: > 0 } upgrade &&
                (upgrade.NativeReplacement || upgrade.InterpolatedSteps > 0) &&
                ReferenceEquals(passes, upgrade.Fallback))
            {
                long cost = upgrade.ProjectedArea * upgrade.Samples;
                recovered = TryUpgrade(ref upgrades, cost, cost) ||
                    TryHeightUpgrade(ref upgrades, cost, cost, upgrade.ProjectedArea * upgrade.HeightReads);
                if (!recovered && upgrade.InterpolatedSteps > 0)
                {
                    cost = upgrade.ProjectedArea * (upgrade.Samples - upgrade.InterpolatedSteps + 2);
                    recovered = TryUpgrade(ref upgrades, cost, cost);
                    if (recovered) extraProbes = -4;
                }
                if (recovered) TerminalFilters = TerminalFilters with { OmittedGraphs = TerminalFilters.OmittedGraphs - 1 };
            }
            if (recovered) passes = pairedGaussian != null && layer.Filter?.PairedFallback is { } pairedFallback
                ? pairedFallback : layer.Passes;
            if (ExpandedBudget && layer.Option is { } option &&
                ReferenceEquals(passes, layer.Passes) && pairedGaussian == null)
            {
                // The option uses the same deformed triangle list. Bill all
                // overlapping faces, even beyond the undeformed quad bounds.
                long area = layer.Skin != null ? skinCoverage :
                    glyphProjection.Valid ? (long)glyphProjection.PixelBound(width, height) : (long)width * height;
                long terminal = area * option.Samples;
                long variable = option.Cost.Variable + (option.Cost.NativeTerminal ? 0 : terminal);
                if (TryUpgrade(ref upgrades, option.Cost.Local + terminal, variable) ||
                    TryHeightUpgrade(ref upgrades, option.Cost.Local + terminal, variable, area * option.HeightReads))
                    passes = option.Draws;
            }
            if (layer.Option is { } offered && !ReferenceEquals(passes, offered.Draws))
                _binding?.ReportFallback();
            if (ExpandedBudget && layer.Filter?.LocalCapture is { } capture &&
                ReferenceEquals(passes, layer.Passes) && (capture.Reads == 0 || TryUpgrade(ref upgrades, capture.Reads, 0)))
                passes = capture.Draws;
            if (passes.Length == 0) continue;
            bool fullTraversal = layer.Filter is { LateCapture: true, Probes: < 0, HeightReads: > 0 } ray &&
                ReferenceEquals(passes, layer.Passes) && TryHeightRefinement(ray);
            if (passes[0].Program == Pipeline.Capture && passes[0].Source == _backdropSlot)
            {
                // No change to an opaque destination when the sampled
                // colour is untouched, including during worker startup.
                if (passes[0].SkipUntinted && tint == new Vector4(1, 1, 1, 0)) continue;
                if (sceneColor == null || !ReferenceEquals(sceneColor, _backdrop) ||
                    passes[0].Output!.Value.Texture.NativePointer == sceneColor.NativePointer)
                {
                    BackdropSkips++;
                    continue;
                }
            }
            WallpaperTextBlock block = default;
            WallpaperProjectedQuad textMvp = default;
            if (layer.Text is { } title && layer.Filter is { } textFilter)
            {
                if (TryProjectText(passes, textFilter, textFlow, title, glyphProjection, out block, out var projected, out textMvp))
                    (rowX, rowY, rowZ, rowW) = projected;
                else passes = textFilter.Fallback;
            }
            var frameUv = layer.Atlas?.FrameAt(atlasSeconds) ?? layer.Crop;
            if (layer.Filter?.LocalCapture is { Reads: 0 } fullCapture && ReferenceEquals(passes, fullCapture.Draws))
                frameUv = default;
            if (_dialectRoot != null && (quad.HasValue || _sceneCamera.IsPerspective || block.Width > 0))
            {
                // A vertex rotation changes coverage, not the authored MVP
                // seen by inverse-transform uniforms in the effect stack.
                (block.Width > 0 ? textMvp : new WallpaperProjectedQuad(rowX, rowY, rowZ, rowW)).Invert(
                    out constants[10], out constants[11], out constants[12]);
            }
            else if (_dialectRoot != null)
            {
                // Invert the actual layer transform, even for passes drawn to
                // local FBOs. Both clip and projected layer space use +Y up.
                double rx = 2 / w, ry = 2 / h;
                constants[10] = new((float)(basisY * rx / clipX), (float)(-basisX * rx / clipY), 0,
                    (float)(-(x * basisY - y * basisX) * rx));
                constants[11] = new((float)(sin * ry / clipX), (float)(-cos * ry / clipY), 0,
                    (float)((y * cos - x * sin) * ry));
                constants[12] = Vector4.UnitW;
            }
            for (int instruction = 0; instruction < passes.Length; instruction++)
            {
                ref readonly var pass = ref passes[instruction];
                // Once a disabled terminal is selected over an over-budget
                // fallback, even a worker failure cannot re-enable it mid-frame.
                if (pass.Gate is { } gate && (gate.Hidden(_scripts) ||
                    !recovered && layer.Filter is { OverBudget: true } limited && ReferenceEquals(limited.Terminal, gate)))
                {
                    instruction += gate.Length - 1;
                    if (layer.QuadOffset >= 0 || pass.Program == Pipeline.Capture) continue;
                    pass = ref gate.Bypass;
                    if (pass.Output?.Slot == pass.Source) continue;
                }
                if (pass.Program == Pipeline.Copy)
                {
                    RecordCopy(commands, pass);
                    continue;
                }
                // A later draw can still read the original input alongside a reduced target.
                constants[7] = pass.ReadOriginal ? frameUv : default;
                if (pass.Output is { } output)
                {
                    if (pass.Program == Pipeline.Capture && pass.Source == RefractionSlot && !layer.IsGroup)
                        CopySceneColor(commands, sceneColor);
                    bool activate = output.Heap?.Activate(commands, output.Texture) == true;
                    commands.ResourceBarrierTransition(output.Texture, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
                    // Initialize compression metadata and every texel after an alias change.
                    if (activate || pass.Program == Pipeline.TextCoverage)
                        commands.ClearRenderTargetView(output.Handle, new Color4());
                    commands.OMSetRenderTargets(output.Handle);
                    commands.RSSetViewport(0, 0, output.Spec.Width, output.Spec.Height, 0, 1);
                    if (pass.Patch is { } region)
                        commands.RSSetScissorRect(new Vortice.RawRect(region.Left, region.Top, region.Right, region.Bottom));
                    else commands.RSSetScissorRect(output.Spec.Width, output.Spec.Height);
                    commands.SetPipelineState(pass.TargetPipeline!);
                    constants[0] = new(2, 0, 0, 1);
                    constants[1] = new(0, -2, 0, 0);
                    constants[8] = default;
                    constants[9] = Vector4.UnitZ;
                    drawingScene = false;
                }
                else
                {
                    if (!drawingScene)
                    {
                        commands.OMSetRenderTargets(target);
                        commands.RSSetViewport(0, 0, width, height, 0, 1);
                        commands.RSSetScissorRect(canvas);
                        commands.SetPipelineState(_pipeline);
                        drawingScene = true;
                    }
                    // Local effects and history writes are independent of the
                    // final face. SkinDraw tests each deformed triangle instead.
                    if (layer.CullBack && layer.Skin == null &&
                        WallpaperImageFacing.Determinant(rowX, rowY, rowW) >= 0) continue;
                    constants[0] = rowX;
                    constants[1] = rowY;
                    constants[8] = rowZ;
                    constants[9] = rowW;
                    constants[1].W = pass.TerminalMask ? 1 : 0;
                }
                constants[2] = (block.Width > 0 || layer.RasterizedFill) && pass.Program != Pipeline.TextCoverage
                    ? Vector4.Max(new(1, 1, 1, 0), tint) : tint;
                // Only the projected final draw participates in the shared
                // depth attachment. Local effect passes have their own extent.
                bool imageDepth = pass.Output == null && layer.ImageDepth != null;
                if (imageDepth)
                {
                    // In a mixed canvas rowZ.w can carry the negated focal
                    // length because the perspective near plane is fixed at 5.
                    // Never change the CPU clip rows used for bounds or hits.
                    if (_mixedDepth && rowW.W > 0) constants[8].W = -_overrideCamera.CanvasDistance;
                    commands.OMSetRenderTargets(target, _dsv);
                }
                // Both terminal pipelines consume the same snapshot. Local
                // steps never sample the scene and bind a valid t5 alias.
                int background = pass.Source;
                if (pass.Output == null && layer.ColorBlendMode != 0)
                {
                    CopySceneColor(commands, sceneColor);
                    background = RefractionSlot;
                    constants[1].W += layer.ColorBlendMode << 1;
                }
                if (pass.Output == null && pass.Source == RefractionSlot)
                    CopySceneColor(commands, sceneColor);
                // Rescaling a cropped UV can round to a neighboring subtexel.
                // Count this and the other approximations once per live terminal.
                if (pass.Output == null && (pass.Source == RefractionSlot || pass.Dialect is { Cropped: true } ||
                    extraProbes < 0 || !fullTraversal && layer.Filter is { LateCapture: true, Probes: < 0 }))
                {
                    TerminalFilters = TerminalFilters with
                    {
                        ApproximateGraphs = TerminalFilters.ApproximateGraphs + 1
                    };
                }
                if (pass.Dialect is { } dialect)
                {
                    if (dialect.LightingOffset >= 0)
                        WriteSourceLighting(dialect.LightingOffset, layer.Lighting!, imageWorld,
                            pass.Output!.Value.Spec, ref tint);
                    RecordDialect(commands, descriptors, pass, dialect, frameUv, constants, layer.Skin,
                        pass.Output != null || fullTraversal ? 0 : extraProbes != 0 ? extraProbes : layer.Filter?.Probes ?? 0,
                        layer.QuadOffset, background, dialect.CloneData is { } clone
                            ? WriteCloneUniforms(clone, ~index, live[~index].Material) : dialect.UniformAddress);
                    if (pass.Patch != null) CopyPatch(commands, pass);
                    if (imageDepth) commands.OMSetRenderTargets(target);
                    continue;
                }
                if (pass.Output == null)
                    commands.SetGraphicsRootDescriptorTable(6, descriptors + background * _stride);
                constants[2].W = pass.AddressFlags;
                constants[3] = pass.Effect;
                constants[4] = pass.Motion;
                constants[5] = pass.Low;
                constants[6] = pass.High;
                // Avoid interpolated UV error at native resolution, including odd-sized atlas frames.
                if (pass.Program == Pipeline.Capture)
                {
                    // An isolated surface already covers the parent UV extent.
                    // Only a scene snapshot needs the world-space projection.
                    constants[4] = layer.IsGroup ? Vector4.UnitZ : rowW;
                    constants[5] = layer.IsGroup ? new(2 * canvasExtent.X, 0, canvasExtent.X - 1, 0) : rowX;
                    constants[6] = layer.IsGroup ? new(0, -2 * canvasExtent.Y, 1 - canvasExtent.Y, 0) : rowY;
                }
                else if (layer.AdditiveImage is { } additive && pass.Output == null)
                {
                    constants[0].W *= additive.Alpha;
                    constants[2].W = layer.RepeatImage ? 10 : 8;
                    constants[4] = new(additive.Offset(materialTime, layer.RepeatImage), 0, 0);
                }
                else if (activeCanvas == null && !quad.HasValue && pass.ReadOriginal && pass.Effect.X == 0 && x == 0 && y == 0 && angle == 0 &&
                    layer.Skin == null && shear == 0 && scale * magnification * w == width &&
                    scale * magnification * h == height)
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
                    double signal = pass.SinePhase ? MathF.Sin(materialTime * (float)pass.Speed + pass.Pulse.X)
                        : -Math.Cos(phase + pass.Pulse.X);
                    double t = (.5 + .5 * signal - pass.PulseBounds.X) /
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
                else if (pass.Effect.X == 13 && (pass.Track != null || pass.Script is { Index: >= 0 }))
                {
                    double intensity = pass.Track?.Sample(_seconds) ?? _scripts![pass.Script!].X;
                    if (double.IsFinite(intensity))
                        constants[5].W = (float)(3 * Math.Clamp(intensity, -1e6, 1e6) / pass.Effect.Z);
                }
                else if (pass.Effect.X == 18)
                {
                    if (pass.Track != null) constants[4].X = (float)pass.Track.Sample(_seconds);
                    else if (pass.Script is { Index: >= 0 } multiply)
                        constants[4].X = (float)Math.Clamp(_scripts![multiply].X, 0, 1);
                }
                else if (pass.Effect.X == 20) phase = (phase * pass.Motion.X) % 1;
                else if (pass.Effect.X == 22) phase = materialTime;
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
                    phase = pass.High.W == 0 && pass.High.Y == 1
                        ? materialTime * (float)pass.Speed : phase % Math.Tau;
                    constants[5].X = (float)(((_seconds + pass.Low.Z) * pass.Low.Y) % Math.Tau);
                }
                else if (pass.Effect.X == 2)
                {
                    phase = (float)pass.Speed * materialTime;
                    if (pass.Low.Z == 0 && pass.Effect.W == 0)
                    {
                        // Match strict single-precision division before frac.
                        // FXC can multiply by a reciprocal on long timelines.
                        float turns = (float)phase / MathF.Tau;
                        constants[6].Y = (turns - MathF.Floor(turns)) * MathF.Tau;
                    }
                }
                if (pass.Effect.X == 4 && pass.Motion.Z != 0) constants[5] = tint;
                constants[3].Y = (float)phase;
                pass.TextFilter?.Write(new Span<Vector4>(constants, ConstantCount / 4), _seconds, _shaderPointer, _scripts);
                commands.SetGraphicsRootDescriptorTable(1, descriptors + pass.Source * _stride);
                int mask = pass.History is { Valid: false } ? pass.Source : pass.Mask;
                commands.SetGraphicsRootDescriptorTable(2, descriptors + mask * _stride);
                commands.SetGraphicsRootDescriptorTable(3, descriptors + pass.PhaseMap * _stride);
                commands.SetGraphicsRootDescriptorTable(4, descriptors + pass.OpacityMap * _stride);
                if (layer.Lighting is { } light && RecordLighting(commands, descriptors, constants,
                    light, imageWorld, plane.Enabled))
                {
                    if (imageDepth) commands.OMSetRenderTargets(target);
                    continue;
                }
                var terminalState = pass.Output == null
                    ? pairedGaussian ?? pass.TargetPipeline ?? layer.ImageDepth ?? (layer.Skin != null ? _skinPipeline : null)
                    : null;
                if (terminalState != null) commands.SetPipelineState(terminalState);
                if (layer.Text is { } text && (block.Width == 0 || pass.Program == Pipeline.TextCoverage))
                {
                    if (pass.Program == Pipeline.TextCoverage)
                    {
                        constants[0] = new(2 / block.Width, 0, -2 * block.X / block.Width, 1);
                        constants[1] = new(0, -2 / block.Height, 2 * block.Y / block.Height, 0);
                    }
                    DrawText(commands, textFlow, new(text.CellWidth, text.CellHeight), constants, glyphProjection);
                }
                else if (index < 0 && _metrics[template].Cell.X > 0)
                {
                    ref readonly var item = ref live[~index];
                    double advance = _metrics[template].AdvancePerPoint.X * item.PointSize;
                    var limits = item.TextLimits with { Justify = _metrics[template].Justify };
                    DrawText(commands, new(item.Text, item.AlignX, item.AlignY, 1, advance, limits,
                        _metrics[template].Font, _glyphCache?.Runs),
                        _metrics[template].Cell, constants, glyphProjection);
                }
                else
                {
                    commands.SetGraphicsRoot32BitConstants(0, ConstantCount, constants, 0);
                    if (pass.Program == Pipeline.Capture && pass.Source == _backdropSlot)
                        DrawBackdrop(commands, sceneColor!);
                    else if (pass.Output == null && layer.Skin is { } skin) DrawSkin(commands, skin, 5);
                    else commands.DrawInstanced(4, 1, 0, 0);
                }
                if (imageDepth) commands.OMSetRenderTargets(target);
                if (terminalState != null) commands.SetPipelineState(_pipeline);
                if (pass.Output is { } written)
                    commands.ResourceBarrierTransition(written.Texture, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
                if (pass.Patch != null) CopyPatch(commands, pass);
            }
            if (layer.Link > 0)
            {
                published |= UInt128.One << (layer.Link - 1);
                // This producer deliberately ends with a local target. Restore
                // the main canvas before any subsequent particle or mesh draw.
                commands.OMSetRenderTargets(target);
                commands.RSSetViewport(0, 0, width, height, 0, 1);
                commands.RSSetScissorRect(canvas);
                commands.SetPipelineState(_pipeline);
                drawingScene = true;
            }
        }
        _meshes?.BeforeLayer(this, commands, target, -1);
        _meshes?.EndCoverage(commands);
        _imageReflection?.Record(this, commands, sceneColor, target, insetX, insetY);
        if (_volume != null && _meshes!.VolumeMask != 0)
            _volume.Record(this, commands, target, _meshes.CameraAddress(false));
        _bloom?.Record(this, commands, sceneColor, target, insetX, insetY);
    }

    public void OnGpuFrameCompleted()
    {
        _meshes?.CompleteCoverage();
        _meshes?.CompleteQueries(_size.Height);
        CompleteHistory(true);
        if (_binding is { Limited: false } status &&
            (NativeSubstitutions != 0 || UnavailableLayers != 0 || UnavailableTemplates != 0 ||
             TerminalFilters.OmittedLayers != 0 || TerminalFilters.OmittedGraphs != 0 ||
             TerminalFilters.ApproximateGraphs != 0 || TextBudgetSkips != 0 || TextEffectFallbacks != 0 ||
             TextEffectBudgetSkips != 0 || MissingGlyphs != 0 || GlyphSubstitutions != 0 ||
             MeshBudgetSkips != 0 || MeshProgramFallbacks != 0 || ShadowBudgetSkips != 0 ||
             CookieBudgetSkips != 0 || DynamicBudgetSkips != 0 || MaskedTemplateFallbacks != 0 ||
             ImageLightingSkips != 0 || BackdropSkips != 0 || RejectedSkinFrames != 0 ||
             OmittedSkinFilters != 0 || ParticleFillSkips != 0 || _spectrum is { UnsupportedRate: true }))
            status.ReportFallback();
        if (_copied && !_releasedUploads) ReleaseUploads();
    }

    public void OnGpuFrameFailed(Exception error)
    {
        _meshes?.ResetQueries();
        CompleteHistory(false, reset: true);
    }

    private void ReleaseUploads()
    {
        _meshes?.ReleaseUpload();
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
        _spectrum?.Dispose();
        _binding?.Dispose();
        _binding = null;
        _scripts?.Dispose();
        _glyphCache?.Dispose();
        _glyphCache = null;
        DisposeStreams();
        DisposeArtwork();
        DisposeSkin();
        _meshes?.Dispose();
        _meshes = null;
        _volume?.Dispose();
        _volume = null;
        DisposeDialects();
        _imageReflection?.Dispose();
        _imageReflection = null;
        _bloom?.Dispose();
        _bloom = null;
        _source = null;
        if (!_releasedUploads) ReleaseUploads();
        for (int i = 0; i < _imageCount; i++)
        {
            _images[i].Video?.Dispose();
            GpuGraphics.DisposeResource(_images[i].Texture);
        }
        DisposeTargets();
        GpuGraphics.DisposeResource(_rtvs);
        foreach (var state in _targetPipelines.Values) GpuGraphics.DisposeResource(state);
        _targetPipelines.Clear();
        if (_mappedInstances != null)
        {
            _instances!.Unmap(0);
            _mappedInstances = null;
        }
        GpuGraphics.DisposeResource(_instances);
        DisposeSceneTargets();
        _backdrop = null;
        GpuGraphics.DisposeResource(_views);
        GpuGraphics.DisposeResource(_pipeline);
        GpuGraphics.DisposeResource(_root);
    }
}
