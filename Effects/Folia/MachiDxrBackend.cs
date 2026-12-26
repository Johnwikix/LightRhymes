using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;

namespace WinExSpectrumTest.Effects.Folia;

internal enum MachiSnowShelters : uint { None = 0, Viaduct = 1, Market = 2 }

internal readonly record struct MachiDxrFrame(MachiCamera Camera, Vector3 Sky, Vector3 SunDirection,
    Vector3 SunRadiance, float Wetness, float DeltaSeconds, bool ResetHistory, bool RequestRayReconstruction)
{
    internal Vector3 MoonDirection { get; init; }
    internal Vector3 MoonRadiance { get; init; }
    internal Vector3? SkyBottom { get; init; }
    internal float Artificial { get; init; } = 1;
    internal float SnowCover { get; init; }
    internal float Mist { get; init; }
    internal float Haze { get; init; }
    internal Vector3? HemiSky { get; init; }
    internal Vector3? HemiGround { get; init; }
    internal Vector3 CityGlow { get; init; }
    internal Vector3 Puddles { get; init; }
    internal float PuddleFill { get; init; }
    internal float RainTime { get; init; }
    internal Matrix4x4 RainShelters { get; init; }
    internal Vector4 ShelterHeights { get; init; }
    internal Vector2 RainSlope { get; init; }
    internal float Fog { get; init; }
    internal Vector4 SkyWeather { get; init; }
    internal float SkyFlash { get; init; }
    internal float GroundY { get; init; }
    internal MachiSnowShelters SnowShelters { get; init; }
    internal float AmbientTime { get; init; }
    internal float Rain { get; init; }
    internal bool NoVacancy { get; init; }
    internal bool SpectrumEnabled { get; init; }
    internal bool NeonPeakEnabled { get; init; }
    internal float DepthOfFieldStrength { get; init; }
    internal float SteadyBoardDiffuseLimit { get; init; }
    internal Vector4 CruiseNeonColorShift { get; init; }
    internal int SamplesPerPixel { get; init; } = 1;
    internal int MaxBounces { get; init; } = 4;
    internal float? Headlights { get; init; }
    internal Vector4 OceanParams { get; init; }
    internal FoliaMachi.CruiseSea Sea { get; init; }
    internal Vector4 CruiseEndSpectrum { get; init; }
    internal MachiSpectrumLevels Spectrum { get; init; }
    internal float KowloonWindowLoudness { get; init; }
}

/// <summary>Records Machi path tracing and reconstruction on the caller's ordered direct queue.</summary>
internal sealed unsafe partial class MachiDxrBackend : IDisposable
{
    internal const int FrameSlots = GpuGraphics.PipelineDepth;
    private const int TraceOutputs = (int)MachiDxrSignal.Count;
    private const int ResolveDenoiserInputs = 15;
    private const int MaterialStart = TraceOutputs + 2;
    private const int ResolveStart = MaterialStart + 2;
    private const int ResolveScaledSource = ResolveStart + ResolveDenoiserInputs;
    private const int ResolveRawSource = ResolveScaledSource + 1;
    private const int ResolveProxy = ResolveRawSource + 1;
    private const int ResolveOutput = ResolveProxy + 1;
    private const int DescriptorsPerFrame = ResolveOutput + 1;
    // Immutable views following the shared RR UAV range. All slots use the same ordered direct queue.
    private const int ReflectionSkySrv = FrameSlots * DescriptorsPerFrame + TraceOutputs;
    private const int ReflectionSkyUav = ReflectionSkySrv + 1;
    private const int ReflectionSkyLevels = 6;
    private const int ReflectionSkyMipSrv = ReflectionSkyUav + ReflectionSkyLevels;
    private const uint ReflectionSkyWidth = 512, ReflectionSkyHeight = 128;
    // Only the UAV table is shared by RR frames. The trace may already be in
    // flight when a failed dispatch needs to populate the ordinary NRD tables.
    private const int RayReconstructionUavSlot = FrameSlots;
    private static readonly int ConstantsStride = (sizeof(Constants) + 255) & ~255;
    // Values are shared with ShadeScene's TraceGuideMode.
    private enum TraceGuides { Nrd, Raw, RawWithMotion, RayReconstruction, NrdWithSuperResolution }
    private enum ShadowSource : uint { None, Sun, Moon }
    private const Format HdrFormat = Format.R16G16B16A16_Float;
    private const ResourceStates Read = ResourceStates.NonPixelShaderResource;
    private const ResourceStates Write = ResourceStates.UnorderedAccess;
    private static Format SignalFormat(int index) => (MachiDxrSignal)index switch
    {
        MachiDxrSignal.Penumbra => Format.R16_Float,
        MachiDxrSignal.ShadowTranslucency => Format.R8G8B8A8_UNorm,
        var signal => MachiDxrShaders.SignalComponents(signal) switch
        {
            1 => Format.R32_Float,
            2 => Format.R16G16_Float,
            _ => HdrFormat
        }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Constants
    {
        public Matrix4x4 RayBasis, ViewProjection, PreviousViewProjection, View;
        public Vector4 SkyWetness, SunDirectionFrame, SunRadianceFar, SizeJitter, Lighting, SkyBottom, AnalyticLightControl;
        public Vector4 HemiSkyRain, HemiGroundTime, CityGlow, Puddles;
        public Matrix4x4 RainShelters;
        public uint SamplesPerPixel, MaxBounces;
        public float PixelWidthAtUnitDepth;
        public uint NeonPeakEnabled;
        public Vector4 CruiseNeonColorShift;
        public float HeadlightIntensity;
        public Vector2 ShadingSize;
        public float KowloonWindowLoudness;
        public Vector4 OceanParams;
        public Vector4 CruiseEndSpectrum;
        public MachiSpectrumLevels Spectrum;
        public Vector4 MoonDirection, MoonRadiance;
        public ShadowSource ShadowLight;
        public uint DirectionalNrd, RestirMode, LightSampleCount;
        public Vector2 PreviousRayJitter;
        public uint CabinInstance, CabinLightCount;
        public float CabinPdfScale;
        public float FogAmount, FogFocus;
        public uint FogEmitterCount;
        public Vector4 ShelterHeights;
        public Vector2 RainSlope;
        public float SkyFlash, SkyHalfPixel;
        public Vector4 SkyWeather;
        public float GroundY;
        public MachiSnowShelters SnowShelters;
        public uint FogTableCount;
        public FogMode FogReuse;
        public uint FogCellOffset, SurfaceLayers, PropLayers, CenterPostDepth;
        public uint ReflectionSkyStride;
        public uint UseReblur, SharcCellSize, SharcCapacity;
        public Vector3 SharcPreviousEye;
    }

    private int _width, _height;
    private readonly int _stride;
    private readonly ID3D12Device5 _device;
    private readonly List<IDisposable> _owned = [];
    private readonly ID3D12Resource[] _signals = new ID3D12Resource[TraceOutputs];
    private readonly ID3D12Resource[] _denoised = new ID3D12Resource[6];
    private readonly ID3D12GraphicsCommandList4?[] _commandLists = new ID3D12GraphicsCommandList4?[FrameSlots];
    private readonly nint[] _commandPointers = new nint[FrameSlots];
    private readonly nint[] _outputs = new nint[FrameSlots], _lyrics = new nint[FrameSlots];
    private readonly nint[] _nrd = new nint[3];
    private nint _shadow;
    private ID3D12Resource? _shadowMask;
    private ShadowSource _previousShadow;
    private Vector3 _previousLightDirection;
    internal int ShadowResult { get; private set; }
    private readonly bool[] _nrdBound = new bool[FrameSlots];
    private bool _preferRayReconstruction;
    private GpuRenderSize _renderSize;
    private ReconstructionMode _superResolutionMode;
    // Bind the NRD layout to the configured mode. SR can fail after its resources were created.
    // Keep the selected RELAX layout even if temporal upscaling falls back for this frame.
    private bool DirectionalNrd => _superResolutionMode >= ReconstructionMode.XeSS;
    private string _preset = "k";
    private readonly ID3D12DescriptorHeap _descriptors;
    private TracePipeline? _tracePipeline;
    private readonly ID3D12RootSignature _resolveRoot;
    private readonly ID3D12PipelineState _resolve, _resolveRaw, _resolveScale;
    private readonly ID3D12PipelineState _buildReflectionSky, _filterReflectionSky;
    private readonly ID3D12Resource _reflectionSky;
    private float _reflectionSkyTime = float.NegativeInfinity;
    private Vector4 _reflectionSkyWeather;
    private ID3D12Resource? _resolveInput;
    private ID3D12Resource? _primaryHits, _reservoirs;
    private ulong _opticalQueueOffset;
    private uint _lightSampleCount;
    private bool _reservoirsValid;
    private float _reservoirLightScale;
    private readonly ID3D12Resource _constantBuffer;
    private DispatchRaysDescription _dispatch;
    private byte* _mapped;
    private MachiCamera _previous;
    private Vector2 _previousJitter;
    private bool _sceneBuilt, _historyValid, _sizeReady, _disposed;
    private bool _denoiserAttempted;
    private uint _frameIndex;
    private int _previousSamplesPerPixel, _previousMaxBounces;
    private bool _previousSpectrumEnabled;

    private bool _preferReblur, _reblurFailed;
    internal bool ReblurActive { get; private set; }
    internal bool RelaxRetryPending => ReblurActive && !DenoiserAvailable;
    internal bool DenoiserAvailable { get; private set; }
    internal bool DenoisingDisabled { get; private set; }
    internal bool TraceReady => _tracePipeline != null;
    internal bool RayReconstructionAvailable { get; private set; }
    internal bool RayReconstructionActive { get; private set; }
    internal bool AtmospherePrepared { get; private set; }
    internal bool HasBeamFog { get; private set; }
    internal DlssGenerationFrame GenerationFrame { get; private set; }
    internal ID3D12Resource SurfaceDepth => Signal(MachiDxrSignal.Depth);
    internal ID3D12Resource NeonPeak => Signal(MachiDxrSignal.NeonPeak);
    internal ID3D12Resource FogLight => Signal(MachiDxrSignal.FogLight);
    internal ID3D12Resource BeamFogLight => Signal(MachiDxrSignal.BeamFogLight);
    private uint FogWidth => (uint)(_width + 3) / 4;
    private uint FogHeight => (uint)(_height + 3) / 4;
    private uint BeamFogWidth => (uint)(_width + 1) / 2;
    private uint BeamFogHeight => (uint)(_height + 1) / 2;
    // Match the ray grid even when ResolveScale replaces a failed SDK dispatch.
    internal Vector2 LightingUvOffset => new(-_previousJitter.X / _width, -_previousJitter.Y / _height);
    private ID3D12Resource Signal(MachiDxrSignal slot) => _signals[(int)slot];

    internal const string ResolvePipelineKeyPrefix = "Machi/Resolve/root-v15/celestial-v4/scale-v2/snow-shelters-v1/mist-v2/reflection-sky-v2/";

    internal static ID3D12RootSignature CreateResolveRootSignature(ID3D12Device device) =>
        device.CreateRootSignature(new RootSignatureDescription1(RootSignatureFlags.None,
            [Table(DescriptorRangeType.ShaderResourceView, ResolveDenoiserInputs, 0),
                Table(DescriptorRangeType.ShaderResourceView, 1, ResolveDenoiserInputs),
                Table(DescriptorRangeType.ShaderResourceView, 1, ResolveDenoiserInputs + 1),
                Table(DescriptorRangeType.UnorderedAccessView, 1, 0),
                new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(0, 0), ShaderVisibility.All)]));

    internal MachiDxrBackend(ID3D12Device device, int width, int height,
        ReadOnlySpan<FoliaMachi.Vertex> vertices, ReadOnlySpan<uint> indices,
        ReadOnlySpan<byte> signPixels = default, int signWidth = 0, int signHeight = 0,
        int staticIndexCount = 0, ReadOnlySpan<FoliaMachi.Actor> actors = default, bool preferRayReconstruction = false,
        ReadOnlySpan<FoliaMachi.Light> lights = default, int outputWidth = 0, int outputHeight = 0,
        ReconstructionMode superResolutionMode = ReconstructionMode.Off, string preset = "k", bool disableDenoising = false,
        TracePipeline? tracePipeline = null, ReadOnlySpan<FoliaMachi.DynamicLight> dynamicLights = default,
        FoliaMachi.VertexLayout? layout = null, bool deferVendorInitialization = false,
        bool preferReblur = false, bool sharc = false)
    {
        _device = device.QueryInterface<ID3D12Device5>();
        try
        {
            _stride = (int)device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
            _descriptors = Keep(device.CreateDescriptorHeap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView,
                ReflectionSkyMipSrv + ReflectionSkyLevels - 1, DescriptorHeapFlags.ShaderVisible)));
            _tracePipeline = tracePipeline;
            _dispatch = tracePipeline?.Dispatch ?? default;
            _resolveRoot = Keep(CreateResolveRootSignature(device));
            string resolveShader = MachiDxrShaders.Resolve;
            _resolve = ResolvePipeline("Resolve");
            _resolveRaw = ResolvePipeline("ResolveRaw");
            _resolveScale = ResolvePipeline("ResolveScale");
            _buildReflectionSky = ResolvePipeline("BuildReflectionSky");
            _filterReflectionSky = ResolvePipeline("FilterReflectionSky");
            _reflectionSky = Keep(device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                ResourceDescription.Texture2D(HdrFormat, ReflectionSkyWidth, ReflectionSkyHeight, 1, ReflectionSkyLevels, 1, 0,
                    ResourceFlags.AllowUnorderedAccess), Read));
            device.CreateShaderResourceView(_reflectionSky, null, Cpu(0, ReflectionSkySrv));
            for (int mip = 0; mip < ReflectionSkyLevels; mip++)
            {
                device.CreateUnorderedAccessView(_reflectionSky, null, new UnorderedAccessViewDescription
                {
                    Format = HdrFormat, ViewDimension = UnorderedAccessViewDimension.Texture2D,
                    Texture2D = new Texture2DUnorderedAccessView { MipSlice = (uint)mip }
                }, Cpu(0, ReflectionSkyUav + mip));
                if (mip == ReflectionSkyLevels - 1) break;
                device.CreateShaderResourceView(_reflectionSky, new ShaderResourceViewDescription
                {
                    Format = HdrFormat, ViewDimension = ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView { MostDetailedMip = (uint)mip, MipLevels = 1 }
                }, Cpu(0, ReflectionSkyMipSrv + mip));
            }
            ID3D12PipelineState ResolvePipeline(string entry) => Keep(GpuPipelineCache.Create(device, new ComputePipelineStateDescription
            {
                RootSignature = _resolveRoot,
                ComputeShader = ShaderCompiler.Compile(resolveShader, entry, "cs_6_0")
            }, ResolvePipelineKeyPrefix + entry));
            _constantBuffer = Buffer((ulong)(FrameSlots * 2 * ConstantsStride));
            _mapped = _constantBuffer.Map<byte>(0);
            ReplaceScene(vertices, indices, signPixels, signWidth, signHeight, staticIndexCount, actors, lights, dynamicLights, layout);
            Resize(new(outputWidth > 0 ? outputWidth : width, outputHeight > 0 ? outputHeight : height, width, height),
                superResolutionMode, preset, preferRayReconstruction, disableDenoising, deferVendorInitialization, preferReblur, sharc);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // The effect owns the borrowed pipeline. Scene resources and SDKs are prepared
    // on the render worker while the separate pipeline build is still running.
    internal void InstallTracePipeline(TracePipeline pipeline)
    {
        if (pipeline.UsesInlineTraversal)
        {
            _primaryHits ??= CreatePrimaryHits();
            CreateInlineEmitterBuffers();
        }
        _dispatch = pipeline.Dispatch;
        _dispatch.Width = (uint)_width;
        _dispatch.Height = (uint)_height;
        _tracePipeline = pipeline;
        ConfigureSharc();
        _fogStored = false;
    }

    // TracePrimary resolves two 24-sample phases per fixture. Larger rigs
    // use the same sampling function directly for any remaining fixtures.
    private const uint FogTableCapacity = 128;
    private const uint FogSamplesPerLight = 2 * 24;

    private ID3D12Resource CreatePrimaryHits()
    {
        // The hit buffer holds visibility, both ReSTIR tables and fog
        // samples. The optical pixel queue has its own disjoint view.
        ulong pixels = (ulong)_width * (uint)_height;
        _lightSampleCount = (uint)Math.Min(32768UL, pixels / 2);
        ulong samples = 2 * _lightSampleCount + FogTableCapacity * FogSamplesPerLight;
        uint fogOffset = checked((uint)(pixels + samples * 3));
        ulong cacheBytes = _canCacheFog ? FogWidth * (ulong)FogHeight * FogCellBytes : 0;
        ulong beamCacheBytes = _canCacheFog ? BeamFogWidth * (ulong)BeamFogHeight * 16UL : 0;
        ulong queueOffset = checked(fogOffset * 16UL + cacheBytes + beamCacheBytes);
        ulong bytes = checked(queueOffset + (pixels + 1) * sizeof(uint));
        var buffer = CreateBuffer(bytes, HeapType.Default, Write, ResourceFlags.AllowUnorderedAccess);
        _fogCellOffset = fogOffset;
        _opticalQueueOffset = queueOffset;
        _hasFogStorage = _canCacheFog;
        return buffer;
    }

    /// <summary>Recreates screen-space resources after the caller drains the queue. Scene acceleration structures survive.</summary>
    internal void Resize(int width, int height) =>
        Resize(new(width, height, width, height), _superResolutionMode, _preset, _preferRayReconstruction, DenoisingDisabled,
            preferReblur: _preferReblur, sharc: _sharcRequested);

    internal void Resize(in GpuRenderSize size, ReconstructionMode mode, string preset, bool preferRayReconstruction,
        bool disableDenoising = false, bool deferVendorInitialization = false,
        bool preferReblur = false, bool sharc = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int width = size.Width, height = size.Height;
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        if (!deferVendorInitialization && _renderSize == size && _superResolutionMode == mode && _preset == preset &&
            _preferRayReconstruction == preferRayReconstruction && DenoisingDisabled == disableDenoising &&
            _preferReblur == preferReblur && _sharcRequested == sharc && _sizeReady) return;

        bool reuseTraceTargets = _sizeReady && _width == width && _height == height && DenoisingDisabled == disableDenoising;
        bool outputChanged = _renderSize.OutputWidth != size.OutputWidth || _renderSize.OutputHeight != size.OutputHeight;
        bool rayReconstructionChanged = _preferRayReconstruction != preferRayReconstruction;
        bool rayReconstructionSupported = RayReconstructionAvailable;
        // The stage dispatches NRD, reconstruction and graphics postprocessing
        // on one list. Its SDK context must be recreated when trace targets change.
        bool reuseSuperResolution = reuseTraceTargets && !outputChanged && !rayReconstructionChanged &&
            !_superResolutionFailed && _superResolution?.TryReconfigure(mode, preset, size) == true;
        if (!reuseTraceTargets) ReleaseSizeResources();
        else
        {
            if (DirectionalNrd != (mode >= ReconstructionMode.XeSS) || _preferReblur != preferReblur ||
                (rayReconstructionChanged && _reblurFailed))
                ReleaseDenoisers();
            if (!reuseSuperResolution) DisposeSuperResolution();
            if (outputChanged || rayReconstructionChanged || !preferRayReconstruction || !RayReconstructionAvailable)
            {
                DisposeRayReconstruction();
                RayReconstructionAvailable = RayReconstructionActive = _rayReconstructionChecked = false;
                RayReconstructionResult = 0;
            }
        }
        _renderSize = size;
        _superResolutionMode = mode;
        _preset = preset;
        _preferRayReconstruction = preferRayReconstruction;
        _preferReblur = preferReblur;
        _sharcRequested = sharc;
        if (!_denoiserAttempted || rayReconstructionChanged) _reblurFailed = false;
        DenoisingDisabled = disableDenoising;
        _width = width;
        _height = height;
        _dispatch.Width = (uint)width;
        _dispatch.Height = (uint)height;
        _sizeReady = false;
        ResetHistory();
        _frameIndex = 0;
        Array.Clear(_outputs);
        Array.Clear(_lyrics);
        Array.Clear(_nrdBound);
        try
        {
            if (_tracePipeline?.UsesInlineTraversal == true) _primaryHits ??= CreatePrimaryHits();
            if (deferVendorInitialization) return;
            if (!disableDenoising && _preferRayReconstruction && !_rayReconstructionChecked)
            {
                if (rayReconstructionSupported && width >= 32 && height >= 32)
                    _rayReconstructionChecked = RayReconstructionAvailable = true;
                else InitializeRayReconstruction();
            }
            bool prepareRr = !disableDenoising && _preferRayReconstruction && RayReconstructionAvailable;
            if (prepareRr)
            {
                if (_denoiserAttempted) ReleaseDenoisers();
                if (reuseSuperResolution) DisposeSuperResolution();
                ReleaseReservoirs();
            }
            // A new RR provider creates its own guides inside the same failure
            // boundary as the SDK context. Retain any reused upscaler's inputs.
            var guides = disableDenoising ? (mode >= ReconstructionMode.XeSS ? TraceGuides.RawWithMotion : TraceGuides.Raw)
                : prepareRr ? (_rayReconstruction != 0 ? TraceGuides.RayReconstruction : TraceGuides.Raw)
                : reuseSuperResolution ? TraceGuides.NrdWithSuperResolution : TraceGuides.Nrd;
            for (int i = 0; i < _signals.Length; i++)
            {
                var signal = (MachiDxrSignal)i;
                if (AllocateTraceSignal(signal, guides))
                {
                    _signals[i] ??= Texture(SignalFormat(i), signal);
                }
                else
                {
                    GpuGraphics.DisposeResource(_signals[i]);
                    _signals[i] = null!;
                }
            }
            if (width != size.OutputWidth || height != size.OutputHeight || mode >= ReconstructionMode.XeSS)
                _resolveInput ??= Texture(HdrFormat);
            else
            {
                GpuGraphics.DisposeResource(_resolveInput);
                _resolveInput = null;
            }
            for (int slot = 0; slot < FrameSlots; slot++)
            {
                for (int i = 0; i < TraceOutputs; i++)
                    BindTraceOutput(slot, i);
                BindResolveInputs(slot);
                var noisy = Signal(MachiDxrSignal.Noisy);
                _device.CreateShaderResourceView(_resolveInput ?? noisy, null, Cpu(slot, ResolveScaledSource));
                _device.CreateShaderResourceView(noisy, null, Cpu(slot, ResolveRawSource));
                if (_resolveInput != null)
                    _device.CreateUnorderedAccessView(_resolveInput, null, null, Cpu(slot, ResolveProxy));
            }
            if (!disableDenoising && !prepareRr && !DenoiserAvailable)
            {
                if (_denoiserAttempted) ReleaseDenoisers();
                InitializeDenoisers();
                if (DenoiserAvailable) InitializeShadows();
            }
            if (!DenoisingDisabled && _reservoirs == null && DenoiserAvailable)
            {
                // Two disjoint frame regions, one 48-byte RestirRecord per 2x2 tile.
                ulong tiles = ((ulong)width + 1) / 2 * (((ulong)height + 1) / 2);
                try
                {
                    _reservoirs = CreateBuffer(tiles * 2 * 48, HeapType.Default, Write, ResourceFlags.AllowUnorderedAccess);
                }
                catch (SharpGen.Runtime.SharpGenException error) when (error.HResult == unchecked((int)0x8007000E))
                {
                    // The classic estimator needs no reservoir storage.
                    Service.AppLog.Caught(error);
                }
            }
            ConfigureSharc();
            _sizeReady = true;
        }
        catch
        {
            ReleaseSizeResources();
            throw;
        }
    }

    private bool AllocateTraceSignal(MachiDxrSignal signal, TraceGuides guides)
    {
        if (!WritesTraceSignal(guides, signal)) return false;
        return signal switch
        {
            MachiDxrSignal.DiffuseSh or MachiDxrSignal.SpecularSh => DirectionalNrd,
            MachiDxrSignal.Unshadowed or MachiDxrSignal.Penumbra or MachiDxrSignal.ShadowTranslucency => _shadow != 0,
            _ => true
        };
    }

    // A provider change runs after retirement. If NRD setup fails while RR
    // is still in flight, retain the entire RR layout until the next frame.
    private void ReleaseUnusedGuides(TraceGuides guides)
    {
        for (int i = 0; i < TraceOutputs; i++)
        {
            if (_signals[i] is not { } texture || AllocateTraceSignal((MachiDxrSignal)i, guides)) continue;
            texture.Dispose();
            _signals[i] = null!;
            for (int slot = 0; slot < FrameSlots; slot++) BindTraceOutput(slot, i);
        }
        for (int slot = 0; slot < FrameSlots; slot++) BindResolveInputs(slot);
        Array.Clear(_nrdBound);
    }

    private void BindResolveInputs(int slot)
    {
        ReadOnlySpan<MachiDxrSignal> inputs = [
            MachiDxrSignal.Diffuse, MachiDxrSignal.DiffuseSh, MachiDxrSignal.Specular, MachiDxrSignal.SpecularSh,
            MachiDxrSignal.DiffuseFactor, MachiDxrSignal.SpecularFactor, MachiDxrSignal.Deterministic,
            MachiDxrSignal.Reflection, MachiDxrSignal.Transmission, MachiDxrSignal.ViewZ,
            MachiDxrSignal.ReflectionZ, MachiDxrSignal.TransmissionZ, MachiDxrSignal.Normal,
            MachiDxrSignal.Unshadowed, MachiDxrSignal.ShadowTranslucency];
        for (int i = 0; i < inputs.Length; i++)
        {
            var signal = inputs[i];
            var descriptor = Cpu(slot, ResolveStart + i);
            if (_signals[(int)signal] is { } resource)
                _device.CreateShaderResourceView(resource, null, descriptor);
            else
                _device.CreateShaderResourceView(null, new ShaderResourceViewDescription
                {
                    Format = SignalFormat((int)signal), ViewDimension = ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
                }, descriptor);
        }
    }

    private void ReleaseReservoirs()
    {
        _reservoirs?.Dispose();
        _reservoirs = null;
        _reservoirsValid = false;
    }

    private void ReleaseSizeResources()
    {
        _sizeReady = false;
        DisposeRayReconstruction();
        DisposeSuperResolution();
        ReleaseDenoisers();
        ReleaseReservoirs();
        ReleaseSharc();
        _primaryHits?.Dispose();
        _primaryHits = null;
        _hasFogStorage = false;
        _lightSampleCount = 0;
        _resolveInput?.Dispose();
        _resolveInput = null;
        foreach (var signal in _signals) signal?.Dispose();
        Array.Clear(_signals);
        RayReconstructionAvailable = false;
        RayReconstructionActive = false;
        _rayReconstructionChecked = false;
        RayReconstructionResult = 0;
    }

    internal void ResetHistory()
    {
        _historyValid = false;
        _jitterIndex = 0;
    }

    private int CreateNrdContexts(bool reblur)
    {
        int result = reblur
            ? NativeNrd.CreateReblur(_device.NativePointer, (uint)_width, (uint)_height, DirectionalNrd ? 1u : 0u, out _nrd[0])
            : DirectionalNrd
                ? NativeNrd.CreatePbr(_device.NativePointer, (uint)_width, (uint)_height, out _nrd[0])
                : NativeNrd.CreatePbrRadiance(_device.NativePointer, (uint)_width, (uint)_height, out _nrd[0]);
        if (result == 0)
            result = NativeNrd.CreateOpticalPair(_device.NativePointer, (uint)_width, (uint)_height, out _nrd[1], out _nrd[2]);
        return result;
    }

    private void InitializeDenoisers()
    {
        _denoiserAttempted = true;
        try
        {
            // After RR fails, only its dedicated UAV table and the immutable
            // scene SRVs can still be referenced by the first trace.
            for (int i = 0; i < TraceOutputs; i++)
            {
                var signal = (MachiDxrSignal)i;
                if (AllocateTraceSignal(signal, TraceGuides.Nrd)) EnsureTraceOutput(signal);
            }
            for (int slot = 0; slot < FrameSlots; slot++) BindResolveInputs(slot);
            Array.Clear(_nrdBound);
            for (int i = 0; i < _denoised.Length; i++)
            {
                if (!DirectionalNrd && i is 1 or 3) continue;
                _denoised[i] = Texture(HdrFormat);
            }
            if (_preferReblur && !_reblurFailed)
            {
                try { DenoiserResult = CreateNrdContexts(reblur: true); }
                catch (EntryPointNotFoundException exception) { DenoiserResult = exception.HResult; }
                ReblurActive = DenoiserResult == 0;
                if (!ReblurActive)
                {
                    _reblurFailed = true;
                    DestroyDenoisers();
                }
            }
            if (!ReblurActive) DenoiserResult = CreateNrdContexts(reblur: false);
            DenoiserAvailable = DenoiserResult == 0;
        }
        catch (DllNotFoundException exception) { DenoiserResult = exception.HResult; }
        catch (EntryPointNotFoundException exception) { DenoiserResult = exception.HResult; }
        catch (SharpGen.Runtime.SharpGenException exception) { DenoiserResult = exception.HResult; }
        if (!DenoiserAvailable)
        {
            DestroyDenoisers();
            foreach (var texture in _denoised) texture?.Dispose();
            Array.Clear(_denoised);
            ReleaseUnusedGuides(_rayReconstruction != 0 ? TraceGuides.RayReconstruction
                : DirectionalNrd ? TraceGuides.RawWithMotion : TraceGuides.Raw);
        }
    }

    // The replacement trace keeps the failed RR frame's combined celestial lighting.
    // Separate shadow signals are enabled on the next drained frame.
    private void InitializeShadows()
    {
        try
        {
            ShadowResult = NativeNrd.CreateShadow(_device.NativePointer, (uint)_width, (uint)_height, out _shadow);
            if (ShadowResult != 0) return;
            EnsureTraceOutput(MachiDxrSignal.Unshadowed);
            EnsureTraceOutput(MachiDxrSignal.Penumbra);
            EnsureTraceOutput(MachiDxrSignal.ShadowTranslucency);
            _shadowMask = Texture(Format.R8G8B8A8_UNorm);
            Array.Clear(_nrdBound);
        }
        catch (EntryPointNotFoundException exception) { ShadowResult = exception.HResult; }
        catch (SharpGen.Runtime.SharpGenException exception) { ShadowResult = exception.HResult; }
        if (ShadowResult != 0) ReleaseShadows();
    }

    // The caller has drained the previous frame and has not yet bound the trace table.
    private void ReleaseShadows()
    {
        if (_shadow == 0) return;
        NativeNrd.Destroy(_shadow);
        _shadow = 0;
        _shadowMask?.Dispose();
        _shadowMask = null;
        ReadOnlySpan<MachiDxrSignal> inputs = [
            MachiDxrSignal.Unshadowed, MachiDxrSignal.Penumbra, MachiDxrSignal.ShadowTranslucency];
        foreach (var signal in inputs)
        {
            int i = (int)signal;
            _signals[i]?.Dispose();
            _signals[i] = null!;
            for (int slot = 0; slot < FrameSlots; slot++) BindTraceOutput(slot, i);
        }
        for (int slot = 0; slot < FrameSlots; slot++) BindResolveInputs(slot);
        Array.Clear(_nrdBound);
    }

    private ShadowSource SelectShadow(in MachiDxrFrame frame)
    {
        if (_shadow == 0 || ShadowResult != 0) return ShadowSource.None;
        float sun = frame.SunRadiance.LengthSquared(), moon = frame.MoonRadiance.LengthSquared();
        if (sun == 0 && moon == 0) return ShadowSource.None;
        return sun >= moon ? ShadowSource.Sun : ShadowSource.Moon;
    }

    private void ReleaseDenoisers()
    {
        ReleaseShadows();
        _previousShadow = ShadowSource.None;
        ShadowResult = 0;
        DestroyDenoisers();
        foreach (var texture in _denoised) texture?.Dispose();
        Array.Clear(_denoised);
        Array.Clear(_nrdBound);
        ReblurActive = DenoiserAvailable = _denoiserAttempted = false;
        DenoiserResult = 0;
    }

    private T Keep<T>(T item) where T : IDisposable
    {
        _owned.Add(item);
        return item;
    }
    private ID3D12Resource Buffer(ulong size, HeapType heap = HeapType.Upload, ResourceStates state = ResourceStates.GenericRead,
        ResourceFlags flags = ResourceFlags.None) =>
        Keep(CreateBuffer(size, heap, state, flags));

    private ID3D12Resource CreateBuffer(ulong size, HeapType heap, ResourceStates state, ResourceFlags flags) =>
        _device.CreateCommittedResource(new HeapProperties(heap), HeapFlags.None, ResourceDescription.Buffer(size, flags), state);

    private ID3D12Resource Texture(Format format, MachiDxrSignal signal = MachiDxrSignal.Noisy)
    {
        uint width = signal == MachiDxrSignal.FogLight ? FogWidth : signal == MachiDxrSignal.BeamFogLight ? BeamFogWidth : (uint)_width;
        uint height = signal == MachiDxrSignal.FogLight ? FogHeight : signal == MachiDxrSignal.BeamFogLight ? BeamFogHeight : (uint)_height;
        return _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(format, width, height,
                1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess), Read);
    }

    private CpuDescriptorHandle Cpu(int slot, int descriptor) =>
        _descriptors.GetCPUDescriptorHandleForHeapStart() + (slot * DescriptorsPerFrame + descriptor) * _stride;
    private GpuDescriptorHandle Gpu(int slot, int descriptor) =>
        _descriptors.GetGPUDescriptorHandleForHeapStart() + (slot * DescriptorsPerFrame + descriptor) * _stride;

    private void BindTraceOutput(int slot, int index)
    {
        if (_signals[index] is { } resource && (slot != RayReconstructionUavSlot ||
            WritesTraceSignal(TraceGuides.RayReconstruction, (MachiDxrSignal)index)))
            _device.CreateUnorderedAccessView(resource, null, null, Cpu(slot, index));
        else
            _device.CreateUnorderedAccessView(null, null, new UnorderedAccessViewDescription
            {
                ViewDimension = UnorderedAccessViewDimension.Texture2D, Format = SignalFormat(index)
            }, Cpu(slot, index));
    }

    internal ID3D12GraphicsCommandList Record(ID3D12GraphicsCommandList commands, ID3D12Resource output, ID3D12Resource lyrics,
        int frameSlot, in MachiDxrFrame frame, ReadOnlySpan<Matrix4x4> actorTransforms = default,
        MachiReconstructionTiming timing = default, bool generation = false, IMachiTraceSubmission? submission = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)frameSlot >= FrameSlots) throw new ArgumentOutOfRangeException(nameof(frameSlot));
        if (commands is not ID3D12GraphicsCommandList4 list)
        {
            if (_commandPointers[frameSlot] != commands.NativePointer)
            {
                _commandLists[frameSlot]?.Dispose();
                _commandLists[frameSlot] = commands.QueryInterface<ID3D12GraphicsCommandList4>();
                _commandPointers[frameSlot] = commands.NativePointer;
            }
            list = _commandLists[frameSlot]!;
        }
        RecordGeometry(list, frameSlot, actorTransforms, frame);
        float headlights = frame.Artificial <= 0 ? 0f : Math.Max(0f, frame.Headlights ?? frame.Artificial);
        bool collectGuards = _canCacheFog && !_fogStored && frame.Fog > 0 && frame.Camera.RayBasis == _fogInputs.Rays;
        UpdateAnalyticLights(frameSlot, actorTransforms, headlights, frame.Fog > 0, collectGuards);
        HasBeamFog = frame.Fog > 0 && _hasActiveHeadlights;
        GenerationFrame = default;
        bool wasRayReconstruction = RayReconstructionActive;
        bool requestRayReconstruction = !DenoisingDisabled && PrepareRayReconstruction(list, frame.RequestRayReconstruction);
        // Provider changes run only on the drained, single-frame path.
        if (RelaxRetryPending)
        {
            _reblurFailed = true;
            ReleaseDenoisers();
            ResetHistory();
        }
        if (_shadow != 0 && (requestRayReconstruction || !DenoiserAvailable || ShadowResult != 0))
            ReleaseShadows();
        if (requestRayReconstruction && _denoiserAttempted)
        {
            ReleaseDenoisers();
            DisposeSuperResolution();
            ReleaseReservoirs();
            ReleaseUnusedGuides(TraceGuides.RayReconstruction);
        }
        if (!requestRayReconstruction)
        {
            if (_rayReconstruction != 0)
            {
                DisposeRayReconstruction();
                ReleaseUnusedGuides(DirectionalNrd ? TraceGuides.NrdWithSuperResolution : TraceGuides.Nrd);
            }
            if (!DenoisingDisabled && !_denoiserAttempted) InitializeDenoisers();
            if (DenoiserAvailable && _shadow == 0 && ShadowResult == 0) InitializeShadows();
        }
        bool useNrd = !DenoisingDisabled && DenoiserAvailable;
        bool requestSuperResolution = !requestRayReconstruction && PrepareSuperResolution(list, useNrd);
        // A failed dispatch can still present its prepared input via ResolveScale
        // or a second NRD trace. Both use this frame's atmospheric constants.
        AtmospherePrepared = requestRayReconstruction || requestSuperResolution;
        var guides = requestRayReconstruction ? TraceGuides.RayReconstruction
            : !useNrd ? (requestSuperResolution ? TraceGuides.RawWithMotion : TraceGuides.Raw)
            : requestSuperResolution ? TraceGuides.NrdWithSuperResolution : TraceGuides.Nrd;

        bool reset = frame.ResetHistory || !_historyValid || frame.DeltaSeconds is <= 0 or > .25f
            || _previousSamplesPerPixel != frame.SamplesPerPixel || _previousMaxBounces != frame.MaxBounces
            || _previousSpectrumEnabled != frame.SpectrumEnabled
            || requestRayReconstruction != wasRayReconstruction
            || requestSuperResolution && SuperResolutionActive != _superResolutionMode;
        bool resample = useNrd && !requestRayReconstruction && _reservoirs != null && frame.SamplesPerPixel is >= 1 and <= 3
            && (_primaryHits == null || _lightSampleCount != 0);
        bool reuseReservoirs = !reset && _reservoirsValid && MathF.Abs(frame.Artificial - _reservoirLightScale) < .1f;
        if (reset) _jitterIndex = 0;
        var temporal = requestRayReconstruction || requestSuperResolution
            ? TemporalReconstruction.Sample(_renderSize, _jitterIndex, reset) : new TemporalFrame(0, 0, reset);
        var jitter = new Vector2(temporal.JitterX, temporal.JitterY);
        var camera = frame.Camera;
        var previous = reset ? camera : _previous;
        Vector3 sun = frame.SunDirection.LengthSquared() > 1e-6f ? Vector3.Normalize(frame.SunDirection) : Vector3.UnitY;
        Vector3 moon = frame.MoonDirection.LengthSquared() > 1e-6f ? Vector3.Normalize(frame.MoonDirection) : Vector3.UnitY;
        int offset = frameSlot * 2 * ConstantsStride;
        // Temporal SR sees different subpixel samples each frame. Filter surface detail at
        // the target pixel footprint while rays, motion and denoising stay on the input grid.
        Vector2 shadingSize = guides == TraceGuides.NrdWithSuperResolution
            ? new(_renderSize.OutputWidth, _renderSize.OutputHeight) : new(_width, _height);
        var constants = new Constants
        {
            RayBasis = camera.RayBasis, ViewProjection = camera.ViewProjection, PreviousViewProjection = previous.ViewProjection,
            View = camera.View, SkyWetness = new(frame.Sky, frame.Wetness), SunDirectionFrame = new(sun, _frameIndex & 0xffff),
            // Ray origins move opposite to the projection shift passed to the SDKs.
            SunRadianceFar = new(frame.SunRadiance, FoliaMachi.Far), SizeJitter = new(_width, _height, -jitter.X, -jitter.Y),
            Lighting = new(_emitterCount, frame.SnowCover, frame.Artificial, requestRayReconstruction ? 1 : 0),
            SkyBottom = new(frame.SkyBottom ?? frame.Sky * .45f, frame.RainTime),
            AnalyticLightControl = new(_analyticCount, _analyticFraction, frame.NoVacancy ? 1 : 0, (int)guides),
            HemiSkyRain = new(frame.HemiSky ?? frame.Sky, frame.Rain),
            HemiGroundTime = new(frame.HemiGround ?? frame.SkyBottom ?? frame.Sky * .45f, frame.AmbientTime),
            CityGlow = new(frame.CityGlow, FoliaMachi.BoardWhiteRadiance * frame.Artificial),
            Puddles = new(frame.Puddles, frame.PuddleFill), RainShelters = frame.RainShelters,
            SamplesPerPixel = (uint)frame.SamplesPerPixel, MaxBounces = (uint)frame.MaxBounces,
            PixelWidthAtUnitDepth = 2 / (camera.Projection.M11 * shadingSize.X),
            CruiseNeonColorShift = frame.SpectrumEnabled ? frame.CruiseNeonColorShift : Vector4.Zero,
            NeonPeakEnabled = frame.NeonPeakEnabled ? 1u : 0u,
            HeadlightIntensity = headlights,
            ShadingSize = shadingSize,
            KowloonWindowLoudness = frame.SpectrumEnabled ? frame.KowloonWindowLoudness : 0,
            OceanParams = frame.OceanParams,
            CruiseEndSpectrum = frame.SpectrumEnabled ? frame.CruiseEndSpectrum : Vector4.Zero,
            Spectrum = frame.SpectrumEnabled ? frame.Spectrum : default,
            MoonDirection = new(moon, 0),
            MoonRadiance = new(frame.MoonRadiance, frame.SteadyBoardDiffuseLimit),
            DirectionalNrd = DirectionalNrd ? 1u : 0u,
            RestirMode = !resample ? 0u : reuseReservoirs ? 2u : 1u,
            // All single-sample paths can reuse current emitters. Only ReSTIR
            // reconstructs samples from the previous frame in the second table.
            LightSampleCount = resample || frame.SamplesPerPixel == 1
                ? _lightSampleCount : 0,
            PreviousRayJitter = _previousJitter,
            CabinInstance = _cabinInstance, CabinLightCount = _cabinLightCount, CabinPdfScale = _cabinPdfScale,
            FogAmount = frame.Fog, FogFocus = camera.FocusDistance, FogEmitterCount = _fogEmitterCount,
            FogTableCount = Math.Min(FogTableCapacity, (uint)_analyticCount + _fogEmitterCount),
            FogReuse = SelectFogMode(frame, headlights, reset),
            FogCellOffset = _fogCellOffset,
            SurfaceLayers = _surfaces.Layers, PropLayers = _setDressing.Layers,
            CenterPostDepth = AtmospherePrepared && frame.DepthOfFieldStrength > 0 ? 1u : 0u,
            ShelterHeights = frame.ShelterHeights, RainSlope = frame.RainSlope,
            SkyFlash = frame.SkyFlash, SkyWeather = frame.SkyWeather, GroundY = frame.GroundY,
            ReflectionSkyStride = ReflectionSkyUpdateStride(frame),
            UseReblur = ReblurActive ? 1u : 0u,
            SharcCellSize = SharcActive && frame.MaxBounces > 1 ? _sharcCellSize : 0,
            SharcCapacity = SharcEntries,
            SharcPreviousEye = previous.RayBasis.Translation,
            SnowShelters = frame.SnowShelters,
            SkyHalfPixel = AtmospherePrepared
                ? 1 / (camera.Projection.M22 * _renderSize.OutputHeight) : 0,
            ShadowLight = useNrd && !requestRayReconstruction ? SelectShadow(frame) : ShadowSource.None
        };

        if (_lyrics[frameSlot] != lyrics.NativePointer)
        {
            _device.CreateShaderResourceView(lyrics, null, Cpu(frameSlot, TraceOutputs));
            _lyrics[frameSlot] = lyrics.NativePointer;
        }
        if (_outputs[frameSlot] != output.NativePointer)
        {
            _device.CreateUnorderedAccessView(output, null, null, Cpu(frameSlot, ResolveOutput));
            _outputs[frameSlot] = output.NativePointer;
        }
        *(Constants*)(_mapped + offset) = constants;
        // A retrace after reconstruction failure reuses the same sky.
        if (constants.ReflectionSkyStride != 0)
            RecordReflectionSky(list, offset, constants.ReflectionSkyStride);
        RecordTrace(list, frameSlot, offset, guides, constants.ShadowLight, constants.SamplesPerPixel,
            resample, frame.Fog > 0, frame, constants.FogReuse, constants.SharcCellSize, reset);
        if (submission != null) list = submission.SubmitTrace();

        SuperResolutionActive = ReconstructionMode.Off;
        bool denoised = false;
        RayReconstructionActive = requestRayReconstruction && TryRayReconstruction(list, camera, output, temporal, frame.DeltaSeconds, timing);
        if (!RayReconstructionActive)
        {
            if (requestRayReconstruction) list.ResourceBarrierUnorderedAccessView(output);
            if (requestRayReconstruction && !_denoiserAttempted) InitializeDenoisers();
            if (requestRayReconstruction && (DenoiserAvailable || _resolveInput == null))
            {
                // Native-size RR can have no intermediate for ResolveScale.
                // In that case regenerate a centered frame, including fog.
                bool centerRays = _resolveInput == null;
                if (centerRays)
                {
                    jitter = Vector2.Zero;
                    constants.SizeJitter = new(_width, _height, 0, 0);
                    constants.SkyHalfPixel = 0;
                    constants.CenterPostDepth = 0;
                    AtmospherePrepared = false;
                }
                var fallbackGuides = DenoiserAvailable ? TraceGuides.Nrd : TraceGuides.Raw;
                constants.UseReblur = ReblurActive ? 1u : 0u;
                constants.AnalyticLightControl.W = (int)fallbackGuides;
                constants.Lighting.W = 0;
                constants.LightSampleCount = 0;
                constants.FogReuse = FogMode.Full;
                _fogStored = false;
                // The first dispatch still reads its CBV.
                offset += ConstantsStride;
                *(Constants*)(_mapped + offset) = constants;
                RecordTrace(list, frameSlot, offset, fallbackGuides, ShadowSource.None, constants.SamplesPerPixel,
                    resample: false, fog: centerRays && frame.Fog > 0, frame: frame);
            }
            denoised = DenoiserAvailable &&
                Denoise(list, frameSlot, camera, previous, reset || wasRayReconstruction, -jitter, frame.DeltaSeconds,
                    constants.SamplesPerPixel, constants.ShadowLight, constants.ShadowLight == ShadowSource.Moon ? moon : sun);
            if (denoised && !_nrdBound[frameSlot])
            {
                for (int i = 0; i < 4; i++)
                    if (_denoised[i] is { } texture)
                        _device.CreateShaderResourceView(texture, null, Cpu(frameSlot, ResolveStart + i));
                _device.CreateShaderResourceView(_denoised[4], null, Cpu(frameSlot, ResolveStart + 7));
                _device.CreateShaderResourceView(_denoised[5], null, Cpu(frameSlot, ResolveStart + 8));
                if (_shadowMask != null)
                {
                    _device.CreateShaderResourceView(Signal(MachiDxrSignal.Unshadowed), null, Cpu(frameSlot, ResolveStart + 13));
                    _device.CreateShaderResourceView(_shadowMask, null, Cpu(frameSlot, ResolveStart + 14));
                }
                _nrdBound[frameSlot] = true;
            }
            bool resolveDirect = _resolveInput == null;
            if (!resolveDirect) list.ResourceBarrierTransition(_resolveInput!, Read, Write);
            Resolve(list, frameSlot, denoised ? _resolve : _resolveRaw,
                resolveDirect ? ResolveOutput : ResolveProxy, _width, _height, offset);
            if (!resolveDirect)
            {
                list.ResourceBarrierTransition(_resolveInput!, Write, Read);
                if (!requestSuperResolution || !TrySuperResolution(list, output, camera, temporal, frame.DeltaSeconds, guides, timing))
                {
                    if (requestSuperResolution) list.ResourceBarrierUnorderedAccessView(output);
                    Resolve(list, frameSlot, _resolveScale, ResolveOutput, _renderSize.OutputWidth, _renderSize.OutputHeight, offset);
                }
            }
        }
        // RR can re-trace in another mode on failure. Never pair that color with the
        // first trace's optical motion, or use an unwritten Motion UAV on raw frames.
        if (generation && guides != TraceGuides.Raw && requestRayReconstruction == RayReconstructionActive &&
            (!requestSuperResolution || SuperResolutionActive == _superResolutionMode) &&
            (!useNrd || requestRayReconstruction || denoised))
        {
            bool optical = guides is TraceGuides.RayReconstruction or TraceGuides.NrdWithSuperResolution;
            var depth = optical || guides == TraceGuides.RawWithMotion
                ? Signal(MachiDxrSignal.ReconstructionDepth) : SurfaceDepth;
            var motion = Signal(optical ? MachiDxrSignal.ReconstructionMotion : MachiDxrSignal.Motion);
            if (Matrix4x4.Invert(camera.ViewProjection, out var inverse) &&
                Matrix4x4.Invert(camera.Projection, out var inverseProjection) &&
                Matrix4x4.Invert(previous.ViewProjection, out var previousInverse))
            {
                var view = camera.View;
                GenerationFrame = new DlssGenerationFrame
                {
                    Depth = depth.NativePointer, Motion = motion.NativePointer,
                    Projection = camera.Projection, InverseProjection = inverseProjection,
                    ClipToPrevious = inverse * previous.ViewProjection,
                    PreviousToClip = previousInverse * camera.ViewProjection,
                    Position = camera.RayBasis.Translation,
                    Right = new(view.M11, view.M21, view.M31),
                    Up = new(view.M12, view.M22, view.M32),
                    Forward = new(-view.M13, -view.M23, -view.M33),
                    Jitter = jitter, Near = FoliaMachi.Near, Far = FoliaMachi.Far,
                    Fov = camera.VerticalFieldOfView, Aspect = camera.Projection.M22 / camera.Projection.M11,
                    Reset = reset ? 1u : 0u
                };
            }
        }
        _reservoirsValid = resample;
        _reservoirLightScale = frame.Artificial;
        _reflectionSkyTime = constants.ReflectionSkyStride != 0 ? frame.AmbientTime : float.NegativeInfinity;
        _reflectionSkyWeather = frame.SkyWeather;
        _historyValid = true;
        _previousSamplesPerPixel = frame.SamplesPerPixel;
        _previousMaxBounces = frame.MaxBounces;
        _previousSpectrumEnabled = frame.SpectrumEnabled;
        _previous = camera;
        _previousJitter = -jitter;
        _jitterIndex++;
        _frameIndex++;
        return submission == null ? commands : list;
    }

    private uint ReflectionSkyUpdateStride(in MachiDxrFrame frame)
    {
        if (!_hasSkyReflectors && (!_hasWettableGround || (frame.Wetness <= 0 && frame.PuddleFill <= 0))) return 0;
        // Catch time jumps and abrupt changes before interleaving the four phases again.
        if (!_historyValid || frame.ResetHistory || MathF.Abs(frame.AmbientTime - _reflectionSkyTime) > .25f ||
            Vector4.DistanceSquared(frame.SkyWeather, _reflectionSkyWeather) > .0025f)
            return 1;
        return 2;
    }

    private void RecordReflectionSky(ID3D12GraphicsCommandList4 list, int offset, uint stride)
    {
        list.SetDescriptorHeaps(_descriptors);
        list.SetComputeRootSignature(_resolveRoot);
        list.SetComputeRootDescriptorTable(3, Gpu(0, ReflectionSkyUav));
        list.SetComputeRootConstantBufferView(4, _constantBuffer.GPUVirtualAddress + (uint)offset);
        list.SetPipelineState(_buildReflectionSky);
        list.ResourceBarrierTransition(_reflectionSky, Read, Write, 0);
        list.Dispatch(ReflectionSkyWidth / (8 * stride), ReflectionSkyHeight / (8 * stride), 1);
        list.ResourceBarrierTransition(_reflectionSky, Write, Read, 0);
        // Only the ocean integrates unresolved waves over a cone. Other reflectors
        // trace their sampled microfacet direction and read level zero.
        if (!_hasOceanMaterial) return;
        list.SetPipelineState(_filterReflectionSky);
        for (int mip = 1; mip < ReflectionSkyLevels; mip++)
        {
            list.SetComputeRootDescriptorTable(1, Gpu(0, ReflectionSkyMipSrv + mip - 1));
            list.SetComputeRootDescriptorTable(3, Gpu(0, ReflectionSkyUav + mip));
            list.ResourceBarrierTransition(_reflectionSky, Read, Write, (uint)mip);
            list.Dispatch(((ReflectionSkyWidth >> mip) + 7) / 8, ((ReflectionSkyHeight >> mip) + 7) / 8, 1);
            list.ResourceBarrierTransition(_reflectionSky, Write, Read, (uint)mip);
        }
    }

    private void RecordTrace(ID3D12GraphicsCommandList4 list, int frameSlot, int offset,
        TraceGuides guides, ShadowSource shadow, uint samplesPerPixel, bool resample, bool fog, in MachiDxrFrame frame,
        FogMode fogMode = FogMode.Full, uint updateCellSize = 0, bool resetGrid = false)
    {
        var tracePipeline = _tracePipeline!;
        TransitionTraceSignals(list, Read, Write, guides, shadow);
        list.SetDescriptorHeaps(_descriptors);
        list.SetComputeRootSignature(tracePipeline.TraceRoot);
        list.SetComputeRootConstantBufferView(0, _constantBuffer.GPUVirtualAddress + (uint)offset);
        list.SetComputeRootShaderResourceView(1, _tlas.GPUVirtualAddress);
        list.SetComputeRootShaderResourceView(2, _vertices.GPUVirtualAddress);
        list.SetComputeRootShaderResourceView(3, _indices.GPUVirtualAddress);
        int uavSlot = guides == TraceGuides.RayReconstruction ? RayReconstructionUavSlot : frameSlot;
        list.SetComputeRootDescriptorTable(4, Gpu(uavSlot, 0));
        list.SetComputeRootDescriptorTable(5, Gpu(frameSlot, TraceOutputs));
        list.SetComputeRootDescriptorTable(13, Gpu(frameSlot, MaterialStart));
        list.SetComputeRootShaderResourceView(6, _instanceData.GPUVirtualAddress + (ulong)(frameSlot * _instances.Length * sizeof(InstanceData)));
        list.SetComputeRootShaderResourceView(7, _emitters.GPUVirtualAddress);
        list.SetComputeRootShaderResourceView(14, _emitters.GPUVirtualAddress + _beamOffset);
        list.SetComputeRootDescriptorTable(15, Gpu(0, ReflectionSkySrv));
        list.SetComputeRootShaderResourceView(8, _emitterPdf.GPUVirtualAddress);
        list.SetComputeRootShaderResourceView(9, _analyticLights.GPUVirtualAddress + (ulong)(frameSlot * _analyticSlotBytes));
        if (resample) list.ResourceBarrierUnorderedAccessView(_reservoirs!);
        // The lib_6_3 ray generator shares this root argument even when reuse is disabled.
        list.SetComputeRootUnorderedAccessView(11, (_reservoirs ?? _tlasScratch).GPUVirtualAddress);
        if (tracePipeline.UsesInlineTraversal)
        {
            uint x = (uint)(_width + 7) / 8, y = (uint)(_height + 7) / 8;
            list.SetComputeRootUnorderedAccessView(10, _primaryHits!.GPUVirtualAddress);
            list.SetComputeRootUnorderedAccessView(12, _primaryHits.GPUVirtualAddress + _opticalQueueOffset);
            list.ResourceBarrierUnorderedAccessView(_primaryHits);
            if (samplesPerPixel == 1)
            {
                list.SetPipelineState(tracePipeline.GetInlinePass(MachiDxrShaders.ResetOpticalPass));
                list.Dispatch(1, 1, 1);
                list.ResourceBarrierUnorderedAccessView(_primaryHits);
            }
            list.SetPipelineState(tracePipeline.GetInlinePass(0));
            list.Dispatch(x, y, 1);
            list.ResourceBarrierUnorderedAccessView(_primaryHits);
            if (tracePipeline.SupportsSharc)
                RecordSharc(list, tracePipeline, updateCellSize, resetGrid);
            int solidPass = resample ? MachiDxrShaders.ResampledPass : MachiDxrShaders.SolidPass;
            int opticalPass = MachiDxrShaders.OpticalPass, oceanPass = MachiDxrShaders.OceanPass;
            // MACHI_LAND folds the complete ocean vector to zero. Check both
            // the actual mesh materials and the constants submitted this frame.
            bool land = !_hasOceanMaterial && frame.OceanParams == Vector4.Zero;
            // During a weather transition even a tiny nonzero disk stays in the path.
            bool noDisks = frame.SunRadiance == Vector3.Zero && frame.MoonRadiance == Vector3.Zero;
            if (samplesPerPixel == 1 && guides == TraceGuides.RayReconstruction && shadow == ShadowSource.None && !resample)
                (solidPass, opticalPass, oceanPass) = MachiDxrShaders.RayReconstructionPasses(land, _hasAlphaGeometry, noDisks);
            else if (samplesPerPixel == 1 && guides == TraceGuides.NrdWithSuperResolution)
                (solidPass, opticalPass, oceanPass) = MachiDxrShaders.NrdSrPasses(land, _hasAlphaGeometry, noDisks, resample);
            else if (samplesPerPixel == 1 && guides == TraceGuides.RawWithMotion)
                (solidPass, opticalPass, oceanPass) = MachiDxrShaders.RawSrPasses(land, noDisks);
            for (int i = 1; i < MachiDxrShaders.ResampledPass; i++)
            {
                if (i == MachiDxrShaders.OceanPass && !_hasOceanMaterial) continue;
                int pass = i switch
                {
                    MachiDxrShaders.SolidPass => solidPass,
                    MachiDxrShaders.OpticalPass => opticalPass,
                    _ => oceanPass
                };
                list.SetPipelineState(tracePipeline.GetInlinePass(pass));
                // ShadeOptical covers a 4x4 tile with four consecutive lanes per pixel at high spp.
                if (i == MachiDxrShaders.OpticalPass && samplesPerPixel >= 4)
                    list.Dispatch(((uint)_width + 3) / 4, ((uint)_height + 3) / 4, 1);
                else
                    list.Dispatch(x, y, 1);
            }
        }
        else
        {
            list.SetPipelineState1(tracePipeline.Trace!);
            list.DispatchRays(_dispatch);
        }
        if (fog)
        {
            // The low-resolution pass reads current primary depth directly.
            // Both traversal modes share all light, geometry and camera bindings.
            list.ResourceBarrierUnorderedAccessView(SurfaceDepth);
            list.ResourceBarrierTransition(FogLight, Read, Write);
            if (tracePipeline.UsesInlineTraversal)
            {
                int pass = fogMode != FogMode.Full ? MachiDxrShaders.CachedFogPass
                    : _hasPaneRange ? MachiDxrShaders.PaneFogPass : MachiDxrShaders.FogPass;
                list.SetPipelineState(tracePipeline.GetInlinePass(pass));
                list.Dispatch((FogWidth + 7) / 8, (FogHeight + 7) / 8, 1);
            }
            else
            {
                var dispatch = tracePipeline.FogDispatch;
                dispatch.Width = FogWidth;
                dispatch.Height = FogHeight;
                list.DispatchRays(dispatch);
            }
            list.ResourceBarrierTransition(FogLight, Write, Read);
            if (_hasActiveHeadlights)
            {
                list.ResourceBarrierTransition(BeamFogLight, Read, Write);
                if (tracePipeline.UsesInlineTraversal)
                {
                    int beamPass = fogMode != FogMode.Full ? MachiDxrShaders.CachedBeamFogPass
                        : _hasPaneRange ? MachiDxrShaders.PaneBeamFogPass : MachiDxrShaders.BeamFogPass;
                    list.SetPipelineState(tracePipeline.GetInlinePass(beamPass));
                    list.Dispatch((BeamFogWidth + 7) / 8, (BeamFogHeight + 7) / 8, 1);
                }
                else
                {
                    var beam = tracePipeline.BeamFogDispatch;
                    beam.Width = BeamFogWidth;
                    beam.Height = BeamFogHeight;
                    list.DispatchRays(beam);
                }
                list.ResourceBarrierTransition(BeamFogLight, Write, Read);
            }
        }
        TransitionTraceSignals(list, Write, Read, guides, shadow);
    }

    private static bool WritesTraceSignal(TraceGuides guides, MachiDxrSignal signal) => signal switch
    {
        MachiDxrSignal.Noisy or MachiDxrSignal.Depth or MachiDxrSignal.NeonPeak or MachiDxrSignal.FogLight or MachiDxrSignal.BeamFogLight => true,
        MachiDxrSignal.ReconstructionDepth when guides == TraceGuides.RawWithMotion => true,
        MachiDxrSignal.ReconstructionDepth or MachiDxrSignal.ReconstructionMotion =>
            guides is TraceGuides.RayReconstruction or TraceGuides.NrdWithSuperResolution,
        MachiDxrSignal.Albedo or MachiDxrSignal.SpecularAlbedo or MachiDxrSignal.LinearNormal or MachiDxrSignal.SpecularDistance =>
            guides == TraceGuides.RayReconstruction,
        MachiDxrSignal.Motion => guides is TraceGuides.Nrd or TraceGuides.NrdWithSuperResolution or TraceGuides.RawWithMotion,
        MachiDxrSignal.ReflectionMotion => guides is TraceGuides.Nrd or TraceGuides.NrdWithSuperResolution or TraceGuides.RayReconstruction,
        _ => guides is TraceGuides.Nrd or TraceGuides.NrdWithSuperResolution
    };

    private void TransitionTraceSignals(ID3D12GraphicsCommandList4 list, ResourceStates before, ResourceStates after,
        TraceGuides guides, ShadowSource shadow)
    {
        Span<ResourceBarrier> barriers = stackalloc ResourceBarrier[TraceOutputs];
        int count = 0;
        // SIGMA is optional. The fog target has its own conditional barriers.
        int end = shadow == ShadowSource.None ? (int)MachiDxrSignal.Unshadowed : (int)MachiDxrSignal.FogLight;
        for (int i = 0; i < end; i++)
        {
            if (_signals[i] is { } signal && WritesTraceSignal(guides, (MachiDxrSignal)i))
                barriers[count++] = ResourceBarrier.BarrierTransition(signal, before, after);
        }
        list.ResourceBarrier(barriers[..count]);
    }

    private void Resolve(ID3D12GraphicsCommandList4 list, int frameSlot, ID3D12PipelineState pipeline, int output, int width, int height, int offset)
    {
        list.SetDescriptorHeaps(_descriptors);
        list.SetComputeRootSignature(_resolveRoot);
        // The first resolve writes the intermediate as UAV. Bind its SRV only in the scale pass.
        if (pipeline == _resolveScale)
            list.SetComputeRootDescriptorTable(1, Gpu(frameSlot, ResolveScaledSource));
        else if (pipeline == _resolveRaw)
            list.SetComputeRootDescriptorTable(2, Gpu(frameSlot, ResolveRawSource));
        else
            list.SetComputeRootDescriptorTable(0, Gpu(frameSlot, ResolveStart));
        list.SetComputeRootConstantBufferView(4, _constantBuffer.GPUVirtualAddress + (uint)offset);
        list.SetComputeRootDescriptorTable(3, Gpu(frameSlot, output));
        list.SetPipelineState(pipeline);
        list.Dispatch((uint)(width + 7) / 8, (uint)(height + 7) / 8, 1);
    }

    private bool Denoise(ID3D12GraphicsCommandList commands, int slot, in MachiCamera camera, in MachiCamera previous,
        bool reset, Vector2 jitter, float seconds, uint samplesPerPixel, ShadowSource shadow, Vector3 lightDirection)
    {
        // Switching the separated light also changes what the combined RELAX history contains.
        reset |= shadow != _previousShadow;
        _previousShadow = shadow;
        NativeNrd.Frame frame = new()
        {
            WorldToView = camera.View, WorldToViewPrevious = previous.View, ViewToClip = camera.Projection,
            ViewToClipPrevious = previous.Projection,
            Jitter = jitter, PreviousJitter = reset ? jitter : _previousJitter,
            FrameIndex = _frameIndex, FrameSlot = (uint)slot, Reset = reset ? 1u : 0,
            Milliseconds = Math.Clamp(seconds * 1000, .01f, 200), DenoisingRange = FoliaMachi.Far,
            SamplesPerPixel = samplesPerPixel
        };
        frame.NormalRoughness = Signal(MachiDxrSignal.Normal).NativePointer;
        frame.ViewZ = Signal(MachiDxrSignal.ViewZ).NativePointer;
        frame.Motion = Signal(MachiDxrSignal.Motion).NativePointer;
        if (shadow != ShadowSource.None)
        {
            frame.LightDirection = lightDirection;
            frame.Reset = reset || Vector3.Dot(lightDirection, _previousLightDirection) < .999f ? 1u : 0;
            _previousLightDirection = lightDirection;
            frame.Color = Signal(MachiDxrSignal.Penumbra).NativePointer;
            frame.Specular = Signal(MachiDxrSignal.ShadowTranslucency).NativePointer;
            frame.Output = _shadowMask!.NativePointer;
            ShadowResult = NativeNrd.Execute(_shadow, commands.NativePointer, &frame);
            // Noisy retains full lighting. Next frame RELAX takes over the failed shadow pass.
            if (ShadowResult != 0) return false;
            DenoiserDispatchCount += NativeNrd.DispatchCount(_shadow);
            frame.Reset = reset ? 1u : 0;
        }
        frame.Color = Signal(MachiDxrSignal.Diffuse).NativePointer;
        frame.Output = _denoised[0].NativePointer;
        frame.Specular = Signal(MachiDxrSignal.Specular).NativePointer;
        frame.SpecularOutput = _denoised[2].NativePointer;
        if (DirectionalNrd)
        {
            frame.DiffuseSh = Signal(MachiDxrSignal.DiffuseSh).NativePointer;
            frame.DiffuseShOutput = _denoised[1].NativePointer;
            frame.SpecularSh = Signal(MachiDxrSignal.SpecularSh).NativePointer;
            frame.SpecularShOutput = _denoised[3].NativePointer;
        }
        DenoiserResult = NativeNrd.Execute(_nrd[0], commands.NativePointer, &frame);
        if (DenoiserResult != 0)
        {
            DenoiserAvailable = false;
            return false;
        }
        DenoiserDispatchCount += NativeNrd.DispatchCount(_nrd[0]);
        for (int i = 0; i < 2; i++)
        {
            int start = (int)(i == 0 ? MachiDxrSignal.Reflection : MachiDxrSignal.Transmission);
            frame.Color = _signals[start].NativePointer;
            frame.NormalRoughness = _signals[start + 1].NativePointer;
            frame.ViewZ = _signals[start + 2].NativePointer;
            frame.Motion = _signals[start + 3].NativePointer;
            frame.Output = _denoised[4 + i].NativePointer;
            frame.DiffuseSh = frame.DiffuseShOutput = frame.Specular = frame.SpecularOutput = 0;
            frame.SpecularSh = frame.SpecularShOutput = 0;
            DenoiserResult = NativeNrd.Execute(_nrd[1 + i], commands.NativePointer, &frame);
            if (DenoiserResult != 0)
            {
                DenoiserAvailable = false;
                return false;
            }
            DenoiserDispatchCount += NativeNrd.DispatchCount(_nrd[1 + i]);
        }
        return true;
    }

    private void DestroyDenoisers()
    {
        for (int i = 0; i < _nrd.Length; i++)
        {
            if (_nrd[i] == 0) continue;
            NativeNrd.Destroy(_nrd[i]);
            _nrd[i] = 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // The caller drains the queue before disposal or replacing scene resources.
        ReleaseSizeResources();
        if (_mapped != null) _constantBuffer.Unmap(0);
        ReleaseScene();
        _surfaces?.Dispose();
        _setDressing?.Dispose();
        foreach (var commands in _commandLists) commands?.Dispose();
        for (int i = _owned.Count - 1; i >= 0; i--) _owned[i].Dispose();
        _device.Dispose();
    }
}
