using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using WinExSpectrumTest.Audio;
using WinExSpectrumTest.Effects.Folia;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.Service.RayscapeScenes;
using WinExSpectrumTest.Services;

namespace WinExSpectrumTest.Effects.Rayscape;

/// <summary>Standalone DXR path-tracing visualizer effect ("光迹万象 / Rayscape").</summary>
internal sealed unsafe class RayscapeGpuEffect : IGpuVisualizerEffect, IMachiRenderEffect, IDlssGenerationSource, IBottomInsetAwareGpuEffect
{
    public bool SupplyGenerationInputs { get; set; }
    public double PreviousGenerationSeconds { get; set; }
    public bool HasGenerationOverlay { get; private set; }
    private WeatherSample _previousWeather, _currentWeather;
    private bool _weatherConstantsCopied, _inlineWeather;

    [InlineArray(WeatherLightCount + WeatherBeamSlots)]
    private struct WeatherLights
    {
        private Vector4 _first;
    }

    private readonly record struct WeatherSample(Matrix4x4 Camera, Matrix4x4 Basis, Matrix4x4 Hull,
        Vector4 Weather, Vector4 Scene, Vector4 Board, Vector4 Sea, WeatherLights Lights);
    private bool _generationCut;
    public DlssGenerationFrame GenerationFrame
    {
        get
        {
            if (!CanPresentMachi || _machiBackend == null) return default;
            var frame = _machiBackend.GenerationFrame;
            if (_generationCut) frame.Reset = 1;
            return frame;
        }
    }

    public const string EffectId = "rayscape";

    private const int Capacity = 32768;
    private const int LightConstantsOffset = 768;
    private const int LightConstantsBytes = 4608;
    private const int FrameConstantBytes = LightConstantsOffset + 2 * LightConstantsBytes;
    private const int MachiDepthPostIndex = 210, MachiSteamStart = MachiDepthPostIndex + 1;
    private const int MachiSteamCapacity = 2, MachiSteamStride = 11;
    private const int MachiSteamLighting = MachiSteamStart + MachiSteamCapacity * MachiSteamStride;
    private const int MachiBoardLighting = MachiSteamLighting + 9;
    private const int MachiSea = MachiBoardLighting + 1 + FoliaMachi.BoardFaceConstantCount;
    private const int MachiWeatherLighting = MachiSea + 3, WeatherLightCount = 8;
    private const int WeatherBeamSlots = MachiDxrBackend.WeatherBeamCount * MachiDxrBackend.WeatherBeamStride;
    private const double TrackPauseGraceSeconds = .25;
    private static readonly byte[] EmptyCover = [14, 17, 24, 255];

    private readonly FoliaPlaybackState _playback;
    private readonly AppSettings _settings;
    private readonly bool _forceCpuGlyphs;
    private readonly FoliaGlyphStore _glyphStore;
    private readonly FoliaScenePreparation _preparation;

    private ID3D12Device _device = null!;
    private SpectrumAnalyzer _analyzer = null!;
    private FoliaGpuGlyphAtlas _glyphAtlas = null!;
    private int _glyphVersion;

    private ID3D12RootSignature _root = null!;
    private string _rootLayoutKey = null!;
    private ID3D12DescriptorHeap _srv = null!, _rtv = null!;
    private ID3D12Resource _constants = null!, _instances = null!;
    private byte* _constantBase;
    private FoliaInstance* _instanceBase;
    private int _uploadSlot, _uploadSlots;
    private Vector4* _mappedFrame;
    private Vector4* _lightData;
    private FoliaInstance* _mapped;
    private FoliaInstance[] _prepared = null!;
    private readonly Vector4[] _data = new Vector4[41]; // Shared Frame cbuffer. Stage sprites stay at diffuse brightness.

    private ID3D12PipelineState _copy = null!, _sprites = null!;
    private ID3D12PipelineState? _machiPanel, _machiAtmosphere, _machiLens, _machiWeather, _machiBowSpray, _machiSteam, _machiSdrOutput;
    private ID3D12PipelineState? _tidegateLyrics;
    private FoliaBloom? _bloom;

    private readonly ID3D12Resource?[] _textures = new ID3D12Resource?[7];
    private readonly ID3D12Resource?[] _uploads = new ID3D12Resource?[6];
    private readonly bool[] _pending = new bool[6];
    private readonly int[] _imageWidths = new int[6], _imageHeights = new int[6];
    private readonly Format[] _imageFormats = new Format[6];

    private ID3D12DescriptorHeap? _stageRtv;
    private ID3D12Resource? _panelTexture;

    private int _srvStride, _rtvStride, _count, _nativeForegroundCount;
    private GpuRenderSize _size;
    private bool _disposed, _hdrOutput;

    private FoliaSceneUpload? _upload, _activeScene;
    private FoliaSceneRequest _requested, _activeRequest;
    private bool _hasRequest, _hasScene, _lyricsVisible, _classicPreparationFailed;
    private FoliaTextAtlas? _atlas;
    private FoliaSong? _song;
    private object? _modeAtlasSource;

    private double _animation, _backgroundTime, _lastPosition, _secondsSincePlaying = TrackPauseGraceSeconds;
    private FoliaMachi? _machi;
    private FoliaMachi? _installedMachi;
    private FoliaMachi.Plan? _machiPlan;
    private Task<MachiDxrBackend.TracePipeline>? _machiPipelinePreparation;
    private Task<MachiDxrBackend.TracePipeline>? _otherPipelinePreparation;
    private MachiDxrBackend.TracePipeline? _machiTracePipeline;
    private bool _communityLights;
    private MachiDxrBackend? _machiBackend;
    private Action<MachiFrameStatus>? _publishMachiFrameStatus;
    private MachiFrameStatus _machiFrameStatus;
    private string? _machiRequestedScene;
    private RayscapeSceneDefinition? _rejectedScene;
    private RayscapeSceneDefinition? _staleScene;
    private long _machiRequestStarted, _machiPipelineStarted;
    private bool _machiStartupBackendFailed;
    private bool _waitForMachiVendorInitialization;
    private MachiDxrFrame _machiFrame;
    private (FoliaMachi? Asset, float Aspect, int FocalLengthMm, bool Classic) _machiStaticCameraKey;
    private bool _machiClassicCamera;
    private MachiCamera _machiStaticCamera;
    private Matrix4x4[] _actorTransforms = [];
    private int _tidegateLyricActor = -1;
    private FoliaMachi.EnvironmentState _machiEnvironment;
    private MachiObserver _machiObserver;
    private float _machiChorus, _machiVacancyChorus, _machiMotionWeight;
    private float? _machiDoor;
    private double _machiCycleSeconds;
    private MachiNeonMotion _machiNeonMotion;
    private MachiSpectrumMotion _machiSpectrumMotion;
    private FoliaMachi.CruiseBuoys _machiBuoys;
    private int _machiDrips, _machiSteamCount;

    private bool _machiActive, _hardwareRaytracing;
    private uint _adapterVendorId;
    private GpuRenderSize _machiTraceSize;
    private ReconstructionMode _machiSuperResolutionMode;
    private string _machiDlssPreset = "k";
    private MachiDenoisingMode _machiDenoising;
    private bool _machiSharc;
    private (FoliaSong Song, string Scene, RayscapeSceneDefinition? Community, string Denoiser)? _failedMachiSelection;

    internal RayscapeGpuEffect(FoliaPlaybackState playback, AppSettings settings, bool forceCpuGlyphs = false)
    {
        _playback = playback;
        _settings = settings;
        _forceCpuGlyphs = forceCpuGlyphs;
        _glyphStore = new();
        _preparation = new(_glyphStore);
    }

    public bool UsesSceneHighlights => true;
    public void SetHdrOutput(bool hdr, float whiteNits, float peakNits) => _hdrOutput = hdr;
    private bool HasCommunityRuntime(in FoliaSceneRequest request) =>
        ReferenceEquals(_activeRequest.CommunityScene, request.CommunityScene) &&
        (request.CommunityScene == null || _activeScene?.Scene.Community is { Failed: false });
    private bool CanPresentMachi => _machiActive && _installedMachi?.SceneId == _machiRequestedScene &&
        HasCommunityRuntime(_requested) &&
        _failedMachiSelection == null && !WaitingForMachiVendorInitialization;
    public bool CanPresentFrame => CanPresentMachi ||
        _requested.Mode == "classic" && (_classicPreparationFailed || _hasScene && _activeRequest.Mode == "classic");
    public bool HasMachiNeonPeak => _machiActive && _machiFrame.NeonPeakEnabled;
    public bool UsesMachiReconstruction => _hardwareRaytracing && _failedMachiSelection == null;
    public MachiDenoisingMode RequestedMachiDenoising => ResolveMachiDenoising(_settings.FoliaMachiDenoiser);
    public ReconstructionMode MachiSuperResolution => _machiBackend?.SuperResolutionActive ?? ReconstructionMode.Off;
    public bool MachiUnsupportedScale => _machiBackend?.SuperResolutionResult == -30;
    public bool WaitingForMachiVendorInitialization => _waitForMachiVendorInitialization && UsesMachiReconstruction;

    // A failed SIGMA dispatch can leave RELAX available, but the next frame
    // must release shadow resources and rebind both descriptor slots first.
    public bool MachiConfigurationChanged => _machiSharc != _settings.FoliaMachiSharc;
    public bool MachiReblurActive => _machiBackend?.ReblurActive == true;
    public bool MachiSharcActive => _machiBackend?.SharcActive == true && _settings.FoliaMachiMaxBounces > 1;
    public bool CanBufferMachiFrame => MachiDenoisingRequested switch
    {
        MachiDenoisingMode.RayReconstruction => MachiStatus == MachiRenderStatus.RayReconstruction,
        MachiDenoisingMode.Nrd or MachiDenoisingMode.Reblur => _machiBackend is { ShadowResult: 0, DenoiserResult: 0, SuperResolutionResult: 0 }
            && MachiStatus is MachiRenderStatus.Nrd or MachiRenderStatus.NrdSuperResolution,
        MachiDenoisingMode.None => _machiBackend is { DenoisingDisabled: true, SuperResolutionResult: 0 }
            && MachiStatus is MachiRenderStatus.Raw or MachiRenderStatus.RawSuperResolution,
        _ => false
    };

    public MachiRenderStatus MachiStatus
    {
        get
        {
            if (!_hardwareRaytracing || _failedMachiSelection != null) return MachiRenderStatus.Unavailable;
            if (!_machiActive || _machiBackend == null) return MachiRenderStatus.Idle;
            bool superResolution = MachiSuperResolution >= ReconstructionMode.XeSS;
            if (_machiBackend.DenoisingDisabled)
                return superResolution ? MachiRenderStatus.RawSuperResolution : MachiRenderStatus.Raw;
            if (_machiBackend.RayReconstructionActive) return MachiRenderStatus.RayReconstruction;
            if (_machiBackend.RelaxRetryPending) return MachiRenderStatus.Idle;
            if (!_machiBackend.DenoiserAvailable) return MachiRenderStatus.Unavailable;
            if (MachiRayReconstructionRequested && _settings.FoliaMachiDenoiser == "dlss-rr") return MachiRenderStatus.NrdFallback;
            return superResolution ? MachiRenderStatus.NrdSuperResolution : MachiRenderStatus.Nrd;
        }
    }

    public void ConfigureMachi(in GpuRenderSize size, ReconstructionMode mode, string preset, MachiDenoisingMode denoising,
        bool waitForVendorInitialization = false)
    {
        _machiTraceSize = size;
        _machiSuperResolutionMode = mode;
        _machiDlssPreset = preset;
        _machiDenoising = denoising;
        _machiSharc = _settings.FoliaMachiSharc;
        _waitForMachiVendorInitialization = waitForVendorInitialization;
    }

    public void ResetMachiHistory() => _machiBackend?.ResetHistory();
    public void MachiFramePresented()
    {
        // Community activation uses the serial fence until the first ten GPU
        // submissions complete. Buffered submissions may still be in flight here.
        if (_activeRequest.CommunityScene != null && CanPresentMachi)
            _activeScene?.Scene.Community?.RecordCompletedFrame();
        if (_machiFrameStatus != MachiFrameStatus.Loading || !CanPresentMachi) return;
        SetMachiFrameStatus(MachiFrameStatus.Ready);
        AppLog.Info(FormattableString.Invariant($"Rayscape {_machiRequestedScene}: first DXR frame completed {Stopwatch.GetElapsedTime(_machiRequestStarted).TotalMilliseconds:F0} ms after render request."));
    }

    private void SetMachiFrameStatus(MachiFrameStatus status)
    {
        if (_machiFrameStatus == status) return;
        _machiFrameStatus = status;
        _publishMachiFrameStatus?.Invoke(status);
    }
    public void SetBottomInsetPixels(int bottomInsetPixels) => _size = _size with { BottomInsetPixels = Math.Max(0, bottomInsetPixels) };

    public void Initialize(in GpuEffectServices services)
    {
        _device = services.Device;
        _adapterVendorId = services.AdapterVendorId;
        _publishMachiFrameStatus = services.PublishMachiFrameStatus;
        _hardwareRaytracing = services.HardwareRaytracing;
        _analyzer = services.Analyzer;
        if (services.InitialSize.OutputWidth > 0 && services.InitialSize.OutputHeight > 0)
            RequestScene(DesiredScene(_playback.Song, services.InitialSize));
        else if (_hardwareRaytracing)
            BeginMachiPipelinePreparation(_settings.EffectiveRayscapeSelection.Definition != null);
        if (!_hardwareRaytracing)
            SetMachiFrameStatus(MachiFrameStatus.Unsupported);
        _glyphAtlas = new(_device, _glyphStore, _forceCpuGlyphs);
        _srvStride = (int)_device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        _rtvStride = (int)_device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
        _srv = _device.CreateDescriptorHeap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 36, DescriptorHeapFlags.ShaderVisible));
        _rtv = _device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView, 2));
        _uploadSlots = services.CanBufferMachi ? MachiDxrBackend.FrameSlots : 1;
        _constants = _device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer((ulong)(FrameConstantBytes * _uploadSlots)), ResourceStates.GenericRead);
        _constantBase = _constants.Map<byte>(0);
        _instances = _device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer((ulong)(Capacity * sizeof(FoliaInstance) * _uploadSlots)), ResourceStates.GenericRead);
        _instanceBase = _instances.Map<FoliaInstance>(0);
        SelectUploadSlot(0);
        _prepared = new FoliaInstance[Capacity];
        _root = CreateStageRootSignature(_device, out _rootLayoutKey);

        _copy = Pipeline("Stage", "Fullscreen", "CopyPS");
        _sprites = Pipeline("Stage", "SpriteVS", "SpritePS", sprites: true);

        SetImage(2, 128, 128, FoliaAssets.Noise(), Format.B8G8R8A8_UNorm);
        _atlas = FoliaTextAtlas.Placeholder;
        _song = FoliaSong.Empty;
        SetImage(0, 1, 1, _atlas.Pixels, Format.R16G16B16A16_Float);
        SetImage(1, 1, 1, EmptyCover, Format.R8G8B8A8_UNorm);
        SetImage(5, 1, 1, _atlas.ShadowPixels, Format.R8_UNorm);
        _modeAtlasSource = _atlas;
    }

    public void Resize(in GpuRenderSize size)
    {
        if (_machiBackend != null && !WaitingForMachiVendorInitialization)
        {
            try
            {
                _machiBackend.Resize(MachiTraceSize(size), _machiSuperResolutionMode, _machiDlssPreset,
                    MachiRayReconstructionRequested, MachiDenoisingRequested == MachiDenoisingMode.None,
                    preferReblur: PreferReblur, sharc: _machiSharc);
            }
            catch (Exception error)
            {
                App.WriteCrashLog("Machi DXR resize", error.Message, error);
                if (_machiBackend.TraceReady) RecordMachiFailure(_activeRequest);
                else _machiStartupBackendFailed = true;
                ReleaseMachiTargets();
            }
        }
        else if (_machiBackend == null) ReleaseMachiTargets();

        bool resizeLayers = _textures[3] == null || _size.Width != size.Width || _size.Height != size.Height;
        _size = size;
        if (resizeLayers)
        {
            GpuGraphics.DisposeResource(_textures[3]);
            _textures[3] = Texture(Format.R16G16B16A16_Float, ResourceStates.PixelShaderResource,
                _hardwareRaytracing ? ResourceFlags.AllowRenderTarget | ResourceFlags.AllowUnorderedAccess : ResourceFlags.AllowRenderTarget);
            _device.CreateRenderTargetView(_textures[3]!, null, Rtv(0));
            if (_textures[4] != null)
            {
                GpuGraphics.DisposeResource(_textures[4]);
                _textures[4] = null;
                CreateStageLayer();
            }
            _bloom?.Resize(size.Width, size.Height, _textures[4]!);
        }
        // Trace depth and neon descriptors also change when only the internal resolution changes.
        if (_atlas != null)
            Descriptors();
    }

    private void SelectUploadSlot(int slot)
    {
        _uploadSlot = slot;
        byte* constants = _constantBase + slot * FrameConstantBytes;
        _mappedFrame = (Vector4*)constants;
        _lightData = (Vector4*)(constants + LightConstantsOffset);
        _mapped = _instanceBase + slot * Capacity;
    }

    public bool TryPrepareBufferedFrame(double elapsed, int slot)
    {
        // Never install uploads or mutate shared descriptors while the previous
        // frame is live. A background result arriving after this check stays queued.
        if ((uint)slot >= _uploadSlots || _machiFrameStatus != MachiFrameStatus.Ready || !CanPresentMachi || _upload != null ||
            _otherPipelinePreparation is { IsCompleted: true } ||
            _preparation.HasReady || !_hasRequest || _activeScene == null || _activeScene.Scene.Community is { Probing: true } ||
            _textures[4] == null || (_bloom != null) != _settings.FoliaMachiBloom ||
            !_requested.Matches(_activeRequest) ||
            !_activeRequest.Matches(DesiredScene(_playback.Song, _size))) return false;

        // Only a fully retired serial frame can leave staging resources behind.
        RetireUploads();
        _machiBackend?.RetireGeometryUploads(slot);
        SelectUploadSlot(slot);
        PrepareAnimation(elapsed, _activeRequest, _song, buffered: true);
        return true;
    }

    private void RetireUploads()
    {
        _glyphAtlas.FinishFrame();
        for (int i = 0; i < _uploads.Length; i++)
            if (_uploads[i] != null && !_pending[i])
            {
                GpuGraphics.DisposeResource(_uploads[i]);
                _uploads[i] = null;
            }
    }

    public void PrepareFrame(double elapsedSeconds, int detail)
    {
        SelectUploadSlot(0);
        RetireUploads();
        var previousSong = _song;
        var request = DesiredScene(_playback.Song, _size);
        UpdatePreparedScene(request);

        if (_otherPipelinePreparation is { IsCompleted: true } idle)
        {
            RetireMachiPreparation(idle);
            _otherPipelinePreparation = null;
        }
        // A quick switch back can match the retained plan before the replacement
        // trace pipeline has finished. Only startup staging accepts a null pipeline.
        bool machiReady = request.Mode == "machi" && _machiTracePipeline != null
            && _machi != null && _machiPlan?.SceneId == _machiRequestedScene
            && HasCommunityRuntime(request)
            && _failedMachiSelection == null;
        PrepareMachiTargets(machiReady);
        _machiBackend?.RetireGeometryUploads();
        PrepareAnimation(elapsedSeconds, request, previousSong, buffered: false);
    }

    private void PrepareAnimation(double elapsedSeconds, in FoliaSceneRequest request, FoliaSong? previousSong, bool buffered)
    {
        var song = _song!;
        var clock = _playback.Clock;
        double position = clock.Now;
        _secondsSincePlaying = clock.Playing ? 0 : Math.Min(TrackPauseGraceSeconds, _secondsSincePlaying + Math.Max(0, elapsedSeconds));
        bool awaitingTrack = !_lyricsVisible || request.Song.LyricsPending && request.Song.Lines.Length == 0;
        bool ambientPlaying = clock.Playing || awaitingTrack && _secondsSincePlaying < TrackPauseGraceSeconds;
        bool songChanged = !ReferenceEquals(_song, previousSong);
        bool seek = Math.Abs(position - _lastPosition) > .5;
        bool motionReset = songChanged || seek || elapsedSeconds > .25;
        // Low output limits with multi-frame generation can intentionally leave
        // more than 100 ms between real frames. Preserve the stall guard on cuts.
        double maxDelta = !motionReset && PreviousGenerationSeconds > .1
            ? Math.Min(.25, PreviousGenerationSeconds + .005) : .1;
        double delta = Math.Clamp(elapsedSeconds, 0, maxDelta);
        _generationCut = motionReset;
        _lastPosition = position;

        using var audio = _analyzer.ReadFrame();
        ReadOnlySpan<float> features = audio.Features;
        float energy = Math.Clamp(features[FeatureIndex.Energy], 0, 1);
        _backgroundTime += delta;
        if (ambientPlaying)
            _animation += delta;
        if (_machiActive || request.Mode == "machi")
        {
            float motionDelta = (float)delta * .25f;
            _machiMotionWeight = Math.Clamp(_machiMotionWeight + (_settings.FoliaMachiMotion ? motionDelta : -motionDelta), 0, 1);
        }
        if (!CanPresentFrame) return;

        if (!buffered) PrepareLayers();

        _data[0] = new(_size.Width, _size.Height, _size.OutputWidth, _size.OutputHeight);
        _data[1] = new((float)_animation, (float)position, energy, (float)elapsedSeconds);
        _data[2] = new(0f, 0f, 0f, 1f);
        _data[3] = default;
        _data[14] = new(_atlas!.Width, _atlas.Height, song.CoverWidth, song.CoverHeight);
        _data[15] = new(0f, FoliaDistanceField.Range, _size.PixelsPerDip, 0f);
        _data[38] = _machiActive ? new(4f, 0f, 0f, 0f) : default;
        _data[39] = default;

        float dpi = float.IsFinite(_size.PixelsPerDip) && _size.PixelsPerDip > 0 ? _size.PixelsPerDip : 1f;
        float layoutWidth = _hasScene ? _activeRequest.Width : _size.OutputWidth / dpi;
        float layoutHeight = _hasScene ? _activeRequest.Height : _size.OutputHeight / dpi;
        float bottomInsetDip = _size.BottomInsetPixels / dpi;
        var instances = _prepared.AsSpan();
        bool showBottomSubtitle = _settings.BottomSubtitleEnabled;
        int anchor = _lyricsVisible && (_machiActive || showBottomSubtitle) ? FoliaLyricLayout.FindLine(_atlas.Lines, position) : -1;

        if (_machiActive)
        {
            int active = _atlas.Timeline.FindActive(anchor, position);
            int board = _machiPlan!.LyricTarget(active);
            UpdateMachiFrame(song, position, anchor, board, resetLyrics: motionReset, features, audio.CurrentBands, (float)delta);
            // A new snapshot can clear translations while its glyphs are still being prepared.
            bool showTranslation = ReferenceEquals(_activeRequest.Song.Lines, request.Song.Lines);
            // Resizing can leave a new plan in flight. Keep the current text
            // until its replacement arrives, but never reuse stale lyrics.
            bool showContent = _lyricsVisible && (_machiPlan.SceneId != FoliaMachi.CyberpunkSceneId
                || FoliaSceneRequest.SameText(_activeRequest.Song, request.Song)
                    && (!request.Song.LyricsPending || board >= 0));
            _nativeForegroundCount = _machiPlan.WritePanel(instances, board, position, _animation, _activeRequest.Scale,
                showContent, showTranslation);
            if (_activeRequest.CommunityScene != null && song.CoverRgba.Length > 0 && ShowsSong(request.Song)
                && _nativeForegroundCount < instances.Length)
            {
                // Reserve the otherwise unused fifth band for the author's cover mesh.
                instances[_nativeForegroundCount++] = new FoliaInstance
                {
                    Rect = new(0, 480, FoliaMachi.PanelWidth, 80),
                    GlyphData = new(0, 0, 0, 5)
                };
            }
            if (showBottomSubtitle && anchor >= 0)
            {
                var subtitles = new FoliaPainter(instances[_nativeForegroundCount..], layoutWidth, layoutHeight, bottomInsetDip);
                // The traced stage is already linear HDR. Use linear white for the final overlay.
                var subtitleWhite = new Vector3(.807f, .828f, .933f);
                FoliaLyricLayout.Subtitle(ref subtitles, _atlas, active, subtitleWhite, subtitleWhite, _settings.SubtitleFontSize);
                _count = _nativeForegroundCount + subtitles.Count;
            }
            else
                _count = _nativeForegroundCount;
        }
        else
        {
            _nativeForegroundCount = 0;
            if (_hasScene && anchor >= 0)
            {
                var subtitles = new FoliaPainter(instances, layoutWidth, layoutHeight, bottomInsetDip);
                var subtitleSdr = new Vector3(.91f, .92f, .97f);
                FoliaLyricLayout.Subtitle(ref subtitles, _atlas, _atlas.Timeline.FindActive(anchor, position), subtitleSdr, subtitleSdr, _settings.SubtitleFontSize);
                _count = subtitles.Count;
            }
            else
                _count = 0;
        }

        _data.AsSpan().CopyTo(new Span<Vector4>(_mappedFrame, _data.Length));
        if (_count > 0)
            instances[.._count].CopyTo(new Span<FoliaInstance>(_mapped, Capacity));
    }

    private void PrepareLayers()
    {
        bool needsBloom = _machiActive && _settings.FoliaMachiBloom;
        if (!needsBloom && _bloom != null)
        {
            _bloom.Dispose();
            _bloom = null;
        }
        if (_machiActive && _textures[4] == null)
        {
            CreateStageLayer();
            Descriptors();
        }
        else if (!_machiActive && _textures[4] != null)
        {
            GpuGraphics.DisposeResource(_textures[4]);
            _textures[4] = null;
            Descriptors();
        }
        if (needsBloom && _bloom == null)
        {
            _bloom = new FoliaBloom(_device);
            _bloom.Resize(_size.Width, _size.Height, _textures[4]!);
        }
    }

    public void RecordScene(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target) => RecordScene(commands, target, default);

    public void RecordScene(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target, MachiReconstructionTiming timing,
        IMachiTraceSubmission? submission = null)
    {
        if (submission == null)
        {
            _glyphAtlas.RecordGrowth(commands);
            if (_upload is { } upload && upload.Scene.Request.Matches(_requested))
                upload.Record(commands);
            UploadImages(commands);
        }
        if (!CanPresentFrame) return;

        SetStageState(commands, bindLighting: submission == null);
        if (_machiActive)
        {
            commands = RecordMachi(commands, timing, submission);
            SetStageState(commands);
            RecordFullStage(commands, target, _hdrOutput ? _copy : _machiSdrOutput!, 3);
            if (!HasGenerationOverlay && _count > _nativeForegroundCount)
                DrawRange(commands, target, _nativeForegroundCount, _count - _nativeForegroundCount);
            return;
        }

        commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
        commands.ClearRenderTargetView(Rtv(0), new Color4(0.055f, 0.067f, 0.094f, 1f));
        if (_count > 0)
            DrawRange(commands, Rtv(0), 0, _count);
        commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        RecordFullStage(commands, target, _copy, 3);
    }

    private FoliaSceneRequest DesiredScene(FoliaSong song, in GpuRenderSize size)
    {
        float dpi = size.PixelsPerDip;
        var selection = _settings.EffectiveRayscapeSelection;
        var community = selection.Definition;
        string machiScene = selection.EffectiveId;
        if (_staleScene != null)
        {
            // UI dispatch can coalesce the disappearance and return of an unchanged
            // definition. A superseded activation must not reject it permanently.
            if (!ReferenceEquals(community, _staleScene) ||
                RayscapeSceneService.Shared.Current.TryGet(_staleScene.Id, out var current) && ReferenceEquals(current, _staleScene))
                _staleScene = null;
        }
        if (!ReferenceEquals(community, _rejectedScene)) _rejectedScene = null;
        if (_rejectedScene != null || _staleScene != null)
        {
            community = null;
            machiScene = "konbini";
        }
        if (_failedMachiSelection is { } failed && (!ReferenceEquals(song, failed.Song)
            || machiScene != failed.Scene || !ReferenceEquals(community, failed.Community)
            || _settings.FoliaMachiDenoiser != failed.Denoiser))
            _failedMachiSelection = null;
        string mode = _hardwareRaytracing && _failedMachiSelection == null ? "machi" : "classic";
        string? idleScene = null;
        if (mode == "machi" && machiScene == "auto" && song.Title.Length == 0 && _machiPlan != null &&
            _activeRequest.CommunityScene == null)
            idleScene = _activeRequest.Song.Title.Length != 0 ? _machiPlan.SceneId : _activeRequest.MachiIdleScene;
        // Without a DXR scene only the bottom subtitle is drawn.
        string subtitleFamily = _settings.SubtitleFontFamily;
        string family = mode == "machi" ? _settings.RayscapeBoardFontFamily : subtitleFamily;
        int weight = mode == "machi" ? _settings.RayscapeBoardFontWeight : LyricSubtitleLayout.DefaultFontWeight;
        return new(song, family, weight,
            mode, "common", size.OutputWidth / dpi,
            size.OutputHeight / dpi, _settings.FoliaFontScale, true, null, machiScene, idleScene,
            subtitleFamily, CommunityScene: mode == "machi" ? community : null);
    }

    private bool ShowsSong(FoliaSong current) => _hasScene && current.Title.Length != 0
        && FoliaSong.SameTrack(_activeRequest.Song, current);

    private void RequestScene(in FoliaSceneRequest request)
    {
        bool retry = request.Mode == "machi" && _machiFrameStatus == MachiFrameStatus.Failed;
        if (_hasRequest && _requested.Matches(request) && !retry) return;
        _classicPreparationFailed = false;
        string? scene = request.Mode == "machi" ? request.ResolveMachiScene() : null;
        bool versionChanged = !ReferenceEquals(request.CommunityScene, _requested.CommunityScene);
        // Keep the old atlas and cover for reuse, but retire its script lease before
        // the worker opens a new startup probe. A switch back needs a live runtime.
        if (versionChanged) _preparation.Retire(_activeScene?.Scene.TakeCommunity());
        if (_machiRequestedScene != scene || versionChanged || retry)
        {
            if (_machiBackend is { TraceReady: false }) ReleaseMachiTargets();
            _machiRequestedScene = scene;
            _machiRequestStarted = !_hasRequest && _machiPipelineStarted != 0 ? _machiPipelineStarted : Stopwatch.GetTimestamp();
            _machiStartupBackendFailed = false;
            if (scene != null) SetMachiFrameStatus(MachiFrameStatus.Loading);
        }
        if (request.Mode == "machi") BeginMachiPipelinePreparation(request.CommunityScene != null);
        _requested = request;
        _hasRequest = true;
        // A partially uploaded cover also retains the entire prepared scene.
        // Drop obsolete geometry before decoding another scene into memory.
        if (_upload != null && (versionChanged || !_upload.CanRetainFor(request) ||
            _upload.Scene.Plan?.Machi is { } pending && pending.SceneId != scene))
        {
            _upload.Dispose();
            _upload = null;
        }
        _preparation.Request(request);
    }

    private void UpdatePreparedScene(in FoliaSceneRequest request)
    {
        RequestScene(request);
        var ready = _preparation.TakeReady();
        if (ready != null)
        {
            bool isCurrent = ready.Request.Matches(request);
            if (!isCurrent || ready.Error != null)
            {
                if (isCurrent && ready.Error != null)
                {
                    if (ready.Error is not OperationCanceledException)
                        App.WriteCrashLog("Rayscape scene preparation", ready.Error.Message, ready.Error);
                    _upload?.Dispose();
                    _upload = null;
                    if (request.CommunityScene is { } failedScene && ready.Community == null)
                    {
                        if (ready.Error is OperationCanceledException)
                        {
                            _staleScene = failedScene;
                            _hasRequest = false;
                        }
                        else _rejectedScene = failedScene;
                    }
                    else if (request.Mode == "machi")
                        RecordMachiFailure(request);
                    else
                        _classicPreparationFailed = true;
                }
                _preparation.Retire(ready);
            }
            else if (_upload != null && _upload.Scene.Request.Matches(ready.Request)) _preparation.Retire(ready);
            else
            {
                try
                {
                    var next = new FoliaSceneUpload(ready, _atlas!, _song!, _modeAtlasSource, _glyphAtlas, _preparation);
                    if (_upload is { } previous)
                    {
                        next.ReuseImagesFrom(previous);
                        previous.Dispose();
                    }
                    _upload = next;
                }
                catch (Exception caughtException) { AppLog.Caught(caughtException); _preparation.Retire(ready); throw; }
            }
        }

        var candidate = _upload != null && _upload.Scene.Request.Matches(request) ? _upload : null;
        if (candidate is { Complete: false })
            try { candidate.Advance(_device, EmptyCover); }
            catch (Exception error) when (_glyphStore.GpuEnabled || error is FoliaCpuGlyphsRequiredException)
            {
                if (error is not FoliaCpuGlyphsRequiredException) App.WriteCrashLog("Rayscape glyph upload; using CPU fallback", error.Message, error);
                _glyphStore.SetGpuEnabled(false);
                candidate.Dispose();
                candidate = _upload = null;
                _hasRequest = false;
            }

        if (_glyphVersion != _glyphAtlas.Version)
        {
            _glyphVersion = _glyphAtlas.Version;
            Descriptors();
        }

        bool pipelineReady = request.Mode != "machi" || FinishMachiPipelinePreparation(request);
        if (pipelineReady && candidate is { Complete: true })
        {
            var upload = candidate;
            var scene = upload.Scene;
            var atlas = scene.Atlas!;
            var plan = scene.Plan!;
            bool textChanged = !ReferenceEquals(_atlas, atlas);
            InstallImage(upload.Glyphs);
            InstallImage(upload.Cover);
            InstallImage(upload.ModeAtlas);
            if (atlas.IsShared)
            {
                ReleaseImage(0);
                if (upload.ModeAtlasSource is not FoliaAssets.EmojiAtlas)
                    ReleaseImage(5);
            }
            if (textChanged) _preparation.Retire(atlas.DetachDistancePixels());
            _modeAtlasSource = upload.ModeAtlasSource;
            _atlas = atlas;
            _song = scene.Song;
            // A newly compiled script may jump to a different pose without
            // requiring a geometry replacement. Discard the old motion history.
            if (scene.Community != null && !ReferenceEquals(scene.Community, _activeScene?.Scene.Community)
                && ReferenceEquals(plan.Machi, _installedMachi))
                _machiBackend?.ResetHistory();
            _machi = plan.Machi;
            _machiPlan = plan.MachiPlan;
            _activeRequest = request;
            _hasScene = true;
            Descriptors();
            _activeScene?.Dispose();
            _activeScene = upload;
            _upload = null;
        }
        else if (pipelineReady && request.Mode == "machi" && request.CommunityScene == null &&
            _machiPlan?.SceneId != _machiRequestedScene &&
            _preparation.MachiGeometry is { } asset && asset.SceneId == _machiRequestedScene)
        {
            // Geometry and the trace pipeline can be ready well before a song's
            // glyphs. Trace the set now and install its text through the normal upload.
            _machi = asset;
            _machiPlan = FoliaMachi.Prepare(FoliaTextAtlas.Placeholder, FoliaSong.Empty, asset.SceneId);
            _activeRequest = request;
            _hasScene = true;
        }
        _lyricsVisible = _activeScene != null && ReferenceEquals(_activeScene.Scene.Plan?.MachiPlan, _machiPlan) && ShowsSong(request.Song);
    }

    private void BeginMachiPipelinePreparation(bool community)
    {
        // Only the serial scene-install path may change the light representation.
        // A backend holds references to the pipeline and its shader tables.
        if (_communityLights != community)
        {
            if (_machiBackend != null) ReleaseMachiTargets();
            GpuGraphics.DisposeResource(_machiTracePipeline);
            _machiTracePipeline = null;
            // The driver build cannot be cancelled. Keep at most one build per
            // shader family, reusing it if the user switches back before it ends.
            (_machiPipelinePreparation, _otherPipelinePreparation) = (_otherPipelinePreparation, _machiPipelinePreparation);
            _communityLights = community;
        }
        if (_machiTracePipeline != null || _machiPipelinePreparation != null) return;
        _machiPipelineStarted = Stopwatch.GetTimestamp();
        var device = _device.QueryInterfaceOrNull<ID3D12Device5>();
        if (device == null)
        {
            _machiPipelinePreparation = Task.FromException<MachiDxrBackend.TracePipeline>(
                new InvalidOperationException("The D3D12 device does not support Machi ray tracing."));
            return;
        }
        _ = MachiAccelerationWarmup.Begin(_device);
        long cacheGeneration = GpuPipelineCache.Generation;
        string sceneId = _machiRequestedScene ?? _settings.EffectiveRayscapeSelection.Definition?.Id
            ?? FoliaMachi.ResolveSceneId(_settings.EffectiveRayscapeSelection.EffectiveId, _playback.Song);
        int[] priorityPasses = MachiDxrBackend.PriorityInlinePasses(
            sceneId,
            RequestedMachiDenoising,
            _settings.FoliaMachiSamplesPerPixel,
            _settings.EffectiveFoliaMachiGpuQuality.IsTemporal,
            _adapterVendorId == 0x10DE);
        // Build the trace pipeline concurrently with startup and scene decoding.
        // A separate device reference keeps the work independent of effect teardown.
        _machiPipelinePreparation = Task.Run(() =>
        {
            using (device) return new MachiDxrBackend.TracePipeline(device, cacheGeneration, priorityPasses, community);
        });
    }

    private bool FinishMachiPipelinePreparation(in FoliaSceneRequest request)
    {
        if (_machiTracePipeline != null) return true;
        if (_machiPipelinePreparation is not { IsCompleted: true } pending) return false;
        _machiPipelinePreparation = null;
        try
        {
            _machiTracePipeline = pending.GetAwaiter().GetResult();
            return true;
        }
        catch (Exception error)
        {
            App.WriteCrashLog("Machi DXR pipeline preparation", error.Message, error);
            SetMachiFailure(request, _settings.FoliaMachiDenoiser);
            return false;
        }
    }

    private MachiCamera MachiCameraFor(FoliaMachi asset)
    {
        // Trace dimensions can be rounded for the upscaler. Frame the presented viewport.
        var key = (Asset: asset, Aspect: (float)_size.OutputWidth / _size.OutputHeight,
            FocalLengthMm: _settings.FoliaMachiFocalLengthMm, Classic: _machiClassicCamera);
        if (_machiMotionWeight != 0)
        {
            _machiStaticCameraKey = default;
            return asset.CreateCamera(key.Aspect, _backgroundTime, _machiMotionWeight, key.FocalLengthMm, key.Classic);
        }

        if (key != _machiStaticCameraKey)
        {
            _machiStaticCamera = asset.CreateCamera(key.Aspect, focalLengthMm: key.FocalLengthMm, classic: key.Classic);
            _machiStaticCameraKey = key;
        }
        return _machiStaticCamera;
    }

    private static void RetireMachiPreparation(Task<MachiDxrBackend.TracePipeline>? pending)
    {
        if (pending != null)
            _ = pending.ContinueWith(static task =>
            {
                if (task.IsCompletedSuccessfully) GpuGraphics.DisposeResource(task.Result);
                else if (task.Exception is { } error) AppLog.Caught(error);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void RecordMachiFailure(in FoliaSceneRequest request)
    {
        string requested = _settings.FoliaMachiDenoiser;
        if (ResolveMachiDenoising(requested) == MachiDenoisingRequested)
            SetMachiFailure(request, requested);
    }

    private void SetMachiFailure(in FoliaSceneRequest request, string denoiser)
    {
        _failedMachiSelection = (request.Song, request.MachiScene, request.CommunityScene, denoiser);
        SetMachiFrameStatus(MachiFrameStatus.Failed);
    }

    internal static MachiDenoisingMode ResolveMachiDenoising(string requested) => requested switch
    {
        "none" => MachiDenoisingMode.None,
        "reblur" => MachiDenoisingMode.Reblur,
        "auto" or "dlss-rr" => MachiDenoisingMode.RayReconstruction,
        _ => MachiDenoisingMode.Nrd
    };

    private GpuRenderSize MachiTraceSize(in GpuRenderSize stage) =>
        _machiTraceSize.OutputWidth == stage.Width && _machiTraceSize.OutputHeight == stage.Height
            ? _machiTraceSize : stage with { OutputWidth = stage.Width, OutputHeight = stage.Height };

    private MachiDenoisingMode MachiDenoisingRequested => _machiTraceSize.OutputWidth != 0 ? _machiDenoising : RequestedMachiDenoising;
    private bool PreferReblur => MachiDenoisingRequested is MachiDenoisingMode.Reblur or MachiDenoisingMode.RayReconstruction;
    private bool MachiRayReconstructionRequested => MachiDenoisingRequested == MachiDenoisingMode.RayReconstruction;

    private void PrepareMachiTargets(bool active)
    {
        // Scene decoding, uploads, and graphics PSOs can progress while background SDK users release their contexts.
        if (WaitingForMachiVendorInitialization)
        {
            if (_machiRequestedScene != null && _failedMachiSelection == null)
            {
                try
                {
                    _machiPanel ??= Pipeline("Stage", "MachiPanelVS", "MachiPanelPS", sprites: true);
                    _machiAtmosphere ??= Pipeline("Machi", "Fullscreen", "AtmospherePS");
                    _machiLens ??= Pipeline("Machi", "Fullscreen", "LensPS");
                    _machiSdrOutput ??= Pipeline("Machi", "Fullscreen", "MachiSdrOutputPS");
                    _machiSteam ??= StagePipeline("Machi", "SteamVS", "SteamPS",
                        new BlendDescription(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha),
                        Format.R16G16B16A16_Float);
                    if (_machiTracePipeline != null)
                        _machiWeather ??= CreateWeatherPipeline();
                }
                catch (Exception ex)
                {
                    AppLog.Caught(ex, "Machi DXR startup graphics preparation");
                }
                if (_machiBackend == null && !_machiStartupBackendFailed &&
                    _preparation.MachiGeometry is { } earlyAsset &&
                    earlyAsset.SceneId == _machiRequestedScene)
                {
                    try { CreateMachiBackend(earlyAsset, _machiTracePipeline, deferVendorInitialization: true); }
                    catch (Exception ex)
                    {
                        App.WriteCrashLog("Machi DXR startup preparation", ex.Message, ex);
                        _machiStartupBackendFailed = true;
                        ReleaseMachiTargets();
                    }
                }
            }
            return;
        }
        if (!active)
        {
            if (_machiRequestedScene == null || _failedMachiSelection != null)
            {
                _machiEnvironment = default;
                if (_machiBackend != null)
                {
                    ReleaseMachiTargets();
                    Descriptors();
                }
            }
            else if (_machiBackend == null && _machiTracePipeline == null && !_machiStartupBackendFailed &&
                _preparation.MachiGeometry is { } startupAsset &&
                startupAsset.SceneId == _machiRequestedScene)
            {
                // Build scene resources and the denoiser while the trace pipeline compiles.
                try { CreateMachiBackend(startupAsset, null); }
                catch (Exception ex)
                {
                    App.WriteCrashLog("Machi DXR startup preparation", ex.Message, ex);
                    // Retry through the usual installation path once the pipeline is ready.
                    _machiStartupBackendFailed = true;
                    ReleaseMachiTargets();
                }
            }
            return;
        }
        if (_machiActive && ReferenceEquals(_machi, _installedMachi)) return;

        try
        {
            _machiPanel ??= Pipeline("Stage", "MachiPanelVS", "MachiPanelPS", sprites: true);
            _machiAtmosphere ??= Pipeline("Machi", "Fullscreen", "AtmospherePS");
            _machiLens ??= Pipeline("Machi", "Fullscreen", "LensPS");
            _machiSdrOutput ??= Pipeline("Machi", "Fullscreen", "MachiSdrOutputPS");
            _machiSteam ??= StagePipeline("Machi", "SteamVS", "SteamPS",
                new BlendDescription(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha),
                Format.R16G16B16A16_Float);
            _machiWeather ??= CreateWeatherPipeline();
            if (_machi!.SceneId == "cruise")
                _machiBowSpray ??= StagePipeline("Machi", "BowSprayVS", "WeatherPS", BlendDescription.AlphaBlend,
                    Format.R16G16B16A16_Float);

            var asset = _machi!;
            if (_machiBackend == null)
                CreateMachiBackend(asset, _machiTracePipeline);
            else if (!ReferenceEquals(_installedMachi, asset))
                _machiBackend.ReplaceScene(asset.Mesh, asset.Indices, asset.SignPixels, asset.SignWidth,
                    asset.SignHeight, asset.StaticIndexCount, asset.Actors, asset.Lights, asset.DynamicLights, asset.Layout);
            var backend = _machiBackend!;
            if (!backend.TraceReady) backend.InstallTracePipeline(_machiTracePipeline!);
            if (!backend.DenoisingDisabled && !backend.DenoiserAvailable && !backend.RayReconstructionAvailable)
            {
                App.WriteCrashLog("Machi DXR initialization", $"Machi NRD initialization failed: {backend.DenoiserResult}.", null);
                RecordMachiFailure(_activeRequest);
                ReleaseMachiTargets();
                Descriptors();
                return;
            }

            _actorTransforms = new Matrix4x4[asset.Actors.Length];
            _tidegateLyricActor = -1;
            if (asset.SceneId == FoliaMachi.CyberpunkSceneId)
            {
                _tidegateLyricActor = Array.FindIndex(asset.Actors, static actor => actor.Kind == 6);
                if (_tidegateLyricActor < 0)
                    throw new InvalidOperationException("Missing Tidegate lyric strips.");
                // RGB is premultiplied. Take max alpha above the atmosphere's
                // neutral 1.0 so lens and weather can locate the ink even over NeonPeak (< 1).
                _tidegateLyrics ??= StagePipeline("Machi", "TidegateLyricsVS", "TidegateLyricsPS",
                    TidegateLyricsBlend(), Format.R16G16B16A16_Float);
            }
            _machiDoor = null;
            _machiSpectrumMotion.Reset(_analyzer.PublicationCount);
            _machiBuoys = default;
            _machiNeonMotion = default;
            // The roof, steam and drip layout changes only when a scene is installed.
            for (int slot = 0; slot < _uploadSlots; slot++)
            {
                SelectUploadSlot(slot);
                SetMachiWeatherLayout(asset);
            }
            SelectUploadSlot(0);
            _installedMachi = asset;
            _machiEnvironment.SetPuddleScene(asset.SceneId);
            _machiActive = true;
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("Machi DXR initialization", ex.Message, ex);
            // Driver and device failures here also affect the built-in renderer.
            // They do not establish that the package or its script is invalid.
            RecordMachiFailure(_activeRequest);
            ReleaseMachiTargets();
        }
        Descriptors();
    }

    private void CreateMachiBackend(FoliaMachi asset, MachiDxrBackend.TracePipeline? tracePipeline,
        bool deferVendorInitialization = false)
    {
        _stageRtv = _device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView, 1));
        _panelTexture = StageTarget(Format.R16G16B16A16_Float, FoliaMachi.PanelRasterWidth, FoliaMachi.PanelRasterHeight, 0);
        var traceSize = MachiTraceSize(_size);
        _machiBackend = new(_device, traceSize.Width, traceSize.Height, asset.Mesh, asset.Indices,
            asset.SignPixels, asset.SignWidth, asset.SignHeight, asset.StaticIndexCount, asset.Actors,
            preferRayReconstruction: MachiRayReconstructionRequested, lights: asset.Lights,
            outputWidth: traceSize.OutputWidth, outputHeight: traceSize.OutputHeight,
            superResolutionMode: _machiSuperResolutionMode, preset: _machiDlssPreset,
            disableDenoising: MachiDenoisingRequested == MachiDenoisingMode.None, tracePipeline: tracePipeline,
            dynamicLights: asset.DynamicLights, layout: asset.Layout,
            deferVendorInitialization: deferVendorInitialization, preferReblur: PreferReblur, sharc: _machiSharc);
        _installedMachi = asset;
    }

    private void ReleaseMachiTargets()
    {
        GpuGraphics.DisposeResource(_panelTexture);
        GpuGraphics.DisposeResource(_machiBackend);
        _machiBackend = null;
        _installedMachi = null;
        _machiStaticCameraKey = default;
        _machiNeonMotion = default;
        _machiSpectrumMotion = default;
        _machiBuoys = default;
        _actorTransforms = [];
        _tidegateLyricActor = -1;
        GpuGraphics.DisposeResource(_stageRtv);
        _panelTexture = null;
        _stageRtv = null;
        _machiActive = false;
    }

    private void SetMachiWeatherLayout(FoliaMachi asset)
    {
        var layout = asset.Weather;
        int roofs = Math.Min(layout.Roofs.Length, 4);
        _machiDrips = Math.Min(layout.Drips.Length, 96);
        _lightData[12] = new(layout.GroundY, MathF.Sin(layout.WindYaw) * layout.WindSlant,
            MathF.Cos(layout.WindYaw) * layout.WindSlant, roofs);
        _machiSteamCount = asset.Steam.Length;
        if (_machiSteamCount > MachiSteamCapacity)
            throw new InvalidOperationException("Machi steam layout exceeds its shader capacity.");
        for (int i = 0; i < _machiSteamCount; ++i)
        {
            var emitter = asset.Steam[i];
            int slot = MachiSteamStart + i * MachiSteamStride;
            _lightData[slot] = new(emitter.Position, emitter.Height);
            _lightData[slot + 1] = new(emitter.BaseRadius, emitter.TipRadius, emitter.Extinction, emitter.WeatherResponse);
            _lightData[slot + 2] = new(emitter.Drift, emitter.Turbulence, emitter.SunVisibility);
            _lightData[slot + 3] = new(emitter.Base.Radiance, 0);
            _lightData[slot + 4] = new(emitter.Lower.Radiance, 0);
            _lightData[slot + 5] = new(emitter.Upper.Radiance, 0);
            _lightData[slot + 6] = new(emitter.Tip.Radiance, 0);
            _lightData[slot + 7] = new(emitter.Base.MeanDirection, 0);
            _lightData[slot + 8] = new(emitter.Lower.MeanDirection, 0);
            _lightData[slot + 9] = new(emitter.Upper.MeanDirection, 0);
            _lightData[slot + 10] = new(emitter.Tip.MeanDirection, 0);
        }
        _lightData[13] = default;
        new Span<Vector4>(_lightData + 14, 4).Clear();
        for (int i = 0; i < roofs; ++i)
        {
            var r = layout.Roofs[i];
            _lightData[14 + i] = new(r.X0, r.Z0, r.X1, r.Z1);
            ((float*)(_lightData + 13))[i] = r.Y;
        }
        for (int i = 0; i < _machiDrips; ++i)
        {
            var d = layout.Drips[i];
            _lightData[18 + 2 * i] = new(d.X, d.Z, d.From, d.To);
            _lightData[19 + 2 * i] = new(d.Period, d.Phase, 0, 0);
        }
    }

    private (DateTimeOffset Now, MachiObserver Observer, TimeSpan StandardOffset) GetEnvironmentInputs(string timeOfDay)
    {
        if (!FoliaMachi.UsesAstronomicalTime(timeOfDay)) return default;
        TimeSpan standardOffset = TimeZoneInfo.Local.BaseUtcOffset;
        var position = _settings.UsePreciseLocation ? MachiLocationService.Shared.Current : null;
        var observer = position ?? MachiObserver.FromStandardOffset(standardOffset);
        return (DateTimeOffset.Now, observer, standardOffset);
    }

    private void UpdateMachiFrame(FoliaSong song, double position, int anchor, int board, bool resetLyrics,
        ReadOnlySpan<float> features, ReadOnlySpan<float> bands, float delta)
    {
        bool firstEnvironmentFrame = _machiEnvironment.TimeOfDay == null;
        string timeOfDay = _settings.FoliaMachiTimeOfDay;
        bool cycling = timeOfDay == "cycle";
        bool timeChanged = _machiEnvironment.TimeOfDay != timeOfDay;
        if (cycling)
            _machiCycleSeconds = timeChanged ? 0 : (_machiCycleSeconds + delta) % MachiAstronomy.CycleDurationSeconds;
        var (now, observer, standardOffset) = GetEnvironmentInputs(timeOfDay);
        bool observerChanged = _machiObserver != observer;
        _machiObserver = observer;
        var environment = FoliaMachi.UpdateEnvironment(ref _machiEnvironment, timeOfDay,
            _settings.FoliaMachiWeather, _activeRequest.Song, now, observer, delta, firstEnvironmentFrame,
            _machiPlan!.SceneId, _machiCycleSeconds, standardOffset);

        var asset = _machi!;
        bool classic = _settings.FoliaMachiCamera == "classic";
        bool cameraCut = classic != _machiClassicCamera;
        _machiClassicCamera = classic;
        var camera = MachiCameraFor(asset);
        bool projectionChanged = camera.Projection != _machiFrame.Camera.Projection;
        bool isCruise = _machiPlan!.SceneId == "cruise";
        var sea = isCruise ? FoliaMachi.CruiseSea.At(_backgroundTime, environment.Haze, environment.Rain, environment.SnowCover) : default;
        var swell = isCruise ? sea.HullTransform() : Matrix4x4.Identity;
        if (_activeRequest.CommunityScene != null)
        {
            var community = _activeScene!.Scene.Community!;
            community.Animate(_actorTransforms, _settings.EffectiveRayscapeSelection, _backgroundTime, position, delta,
                _playback.Clock.Playing, bands, features);
            if (community.Failed) _rejectedScene = community.Definition;
        }
        else asset.WriteActorTransforms(_actorTransforms, _machiPlan, position, _backgroundTime, delta, ref _machiDoor, swell, board);
        if (isCruise)
            _machiBuoys.WriteTransforms(_actorTransforms.AsSpan()[^FoliaMachi.CruiseBuoys.Count..], camera, sea, _backgroundTime);
        *(Matrix4x4*)_lightData = camera.ViewProjection;
        *(Matrix4x4*)(_lightData + 4) = camera.RayBasis;
        _lightData[8] = new(environment.SkyBottom, environment.Mist);
        _lightData[9] = new(environment.Rain, environment.Snow, environment.Haze, environment.Daylight);
        // Keep the weather state separate from clean-air scattering. At night
        // the latter stays visible only around lit fixtures, even in clear air.
        float fog = _machiEnvironment.Fog;
        fog *= Math.Clamp((fog - .01f) / .03f, 0, 1);
        float aerosol = (isCruise ? .026f : .063f) * (1 - environment.Daylight);
        float volume = fog * (1 - environment.Daylight * (isCruise ? .78f : .64f)) + aerosol * (1 - fog);
        _lightData[MachiSteamLighting + 7] = new(environment.MoonDirection, fog);

        float flash = 0;
        if (environment.Rain >= .5f && anchor >= 0 && song.Lines[anchor].IsChorus && (anchor == 0 || !song.Lines[anchor - 1].IsChorus))
        {
            float since = (float)(position - song.Lines[anchor].Start);
            if (since is >= 0 and <= 1.2f)
            {
                float first = (since - .04f) / .05f, second = (since - .24f) / .06f;
                flash = environment.Rain * MathF.Min(1, MathF.Exp(-first * first) + .7f * MathF.Exp(-second * second) + .25f * MathF.Exp(-since * 3.5f));
            }
        }
        float weatherTime = (float)(_backgroundTime % 3600);
        _lightData[MachiSteamLighting] = new((environment.HemiSky + environment.HemiGround) * .5f
            + environment.CityGlow + new Vector3(.014f, .02f, .028f), isCruise ? FoliaMachi.CruiseSea.ShipSpeed : 0);
        _lightData[MachiSteamLighting + 1] = new(environment.SunDirection, volume);
        _lightData[MachiSteamLighting + 2] = new(environment.SunRadiance, isCruise ? 1f : 0f);
        _lightData[MachiSteamLighting + 8] = new(environment.MoonRadiance, 0);
        _lightData[11] = new(environment.SkyTop, camera.FocusDistance);
        float spectrumStrength = _settings.FoliaMachiNeonStrength;
        long audioPublication = _analyzer.PublicationCount;
        bool isTidegate = asset.SceneId == FoliaMachi.CyberpunkSceneId;
        bool groupPeaks = isCruise || isTidegate;
        var peaks = _machiSpectrumMotion.Update(features, _data[1].W, spectrumStrength,
            audioPublication, groupPeaks, isTidegate || asset.SceneId == "kowloon", out var spectrum, out float meterLevel);
        // After installation, ignore the previous scene's last publication
        // until the new spectrum starts responding to fresh samples.
        bool resetColor = firstEnvironmentFrame || isTidegate && spectrum[MachiSpectrumLevels.Activity] == 0;
        var neonColorShift = groupPeaks
            ? _machiNeonMotion.Update(features, _data[1].W, spectrumStrength, resetColor, audioPublication)
            : Vector4.Zero;
        bool neonPeakEnabled = _hdrOutput;
        bool outputChanged = neonPeakEnabled != _machiFrame.NeonPeakEnabled;
        bool steadyBoardText = _lyricsVisible && _machiPlan.HasSteadyBoardText(board);
        int boardFaces = steadyBoardText ? asset.WriteBoardFaces(new Span<Vector4>(_lightData + MachiBoardLighting + 1,
            FoliaMachi.BoardFaceConstantCount), _actorTransforms) : 0;
        float boardDiffuseLimit = steadyBoardText ? float.Lerp(.40f, .82f, environment.Daylight) : 0;
        _lightData[MachiBoardLighting] = new(FoliaMachi.BoardWhiteRadiance * environment.Artificial,
            boardDiffuseLimit, boardFaces, asset.SceneId == FoliaMachi.CyberpunkSceneId ? 1 : 0);
        // Tidegate has no planar boards. Its first plane slot carries the
        // current strip pose and light gain for the output-resolution pass.
        if (_tidegateLyricActor >= 0)
            _lightData[MachiBoardLighting + 1] = new(_actorTransforms[_tidegateLyricActor].Translation, environment.Artificial);
        _data[38].Y = boardFaces > 0 ? 1 : 0;
        if (isCruise)
        {
            *(Matrix4x4*)(_lightData + MachiSteamLighting + 3) = swell;
            _lightData[MachiSea] = new((float)_backgroundTime, FoliaMachi.CruiseSea.ShipSpeed, sea.Strength, FoliaMachi.CruiseSea.Gravity);
            _lightData[MachiSea + 1] = sea.Primary;
            _lightData[MachiSea + 2] = sea.Secondary;
        }
        else
            _lightData[MachiSea] = new(asset.CommunityManifest == null ? 0 : asset.Weather.Half, 0, 0, 0);
        for (int i = 0; i < _machiSteamCount; ++i)
        {
            int slot = MachiSteamStart + i * MachiSteamStride;
            _lightData[slot + 3].W = environment.Artificial;
            if (isCruise)
                _lightData[slot] = new(Vector3.Transform(asset.Steam[i].Position, swell), asset.Steam[i].Height);
        }
        _lightData[10] = new(1 / camera.Projection.M22, weatherTime, flash, neonPeakEnabled ? 1 : 0);

        // Cruise still submits the bow spray on clear frames. Preserve a valid
        // interpolation endpoint when precipitation starts or stops at sea.
        if (environment.Rain + environment.Snow > .001f || (isCruise && SupplyGenerationInputs))
        {
            // Same values and disabled-state contract as MachiDxrBackend.Record.
            bool enabled = spectrumStrength > 0;
            _lightData[MachiWeatherLighting] = new(enabled ? meterLevel : 0, environment.Headlights, environment.Artificial, 0);
            _lightData[MachiWeatherLighting + 1] = enabled ? neonColorShift : default;
            _lightData[MachiWeatherLighting + 2] = enabled ? peaks : default;
            *(MachiSpectrumLevels*)(_lightData + MachiWeatherLighting + 3) = enabled ? spectrum : default;
        }

        _machiFrame = new(camera, environment.SkyTop, environment.SunDirection, environment.SunRadiance,
            environment.Wetness, (float)_data[1].W, timeChanged || observerChanged || cameraCut || projectionChanged || outputChanged,
            MachiRayReconstructionRequested)
        {
            MoonDirection = environment.MoonDirection, MoonRadiance = environment.MoonRadiance,
            SamplesPerPixel = _settings.FoliaMachiSamplesPerPixel, MaxBounces = _settings.FoliaMachiMaxBounces,
            HemiSky = environment.HemiSky, HemiGround = environment.HemiGround, CityGlow = environment.CityGlow,
            NoVacancy = _machiPlan.UpdateVacancy(board, delta, resetLyrics || firstEnvironmentFrame, ref _machiChorus, ref _machiVacancyChorus),
            AmbientTime = weatherTime, Rain = environment.Rain, Puddles = _machiEnvironment.PuddlePattern,
            PuddleFill = environment.PuddleFill, RainTime = weatherTime,
            RainShelters = *(Matrix4x4*)(_lightData + 14),
            ShelterHeights = _lightData[13], RainSlope = new(_lightData[12].Y, _lightData[12].Z),
            // The light-volume pass samples the near set (see AtmospherePS).
            Fog = volume,
            SkyWeather = new(environment.Rain, environment.Snow, fog, environment.Daylight),
            SkyFlash = flash, GroundY = asset.Weather.GroundY,
            SnowShelters = isTidegate ? MachiSnowShelters.Viaduct :
                asset.SceneId == "kowloon" ? MachiSnowShelters.Market : MachiSnowShelters.None,
            SkyBottom = environment.SkyBottom, Artificial = environment.Artificial,
            SnowCover = environment.SnowCover, Mist = environment.Mist, Haze = environment.Haze,
            SpectrumEnabled = spectrumStrength > 0, NeonPeakEnabled = neonPeakEnabled, CruiseNeonColorShift = neonColorShift,
            SteadyBoardDiffuseLimit = boardDiffuseLimit,
            DepthOfFieldStrength = _settings.FoliaMachiDepthOfField ? _settings.FoliaMachiDepthOfFieldStrength * .01f : 0,
            Headlights = environment.Headlights,
            OceanParams = isCruise ? new Vector4(environment.Haze, sea.Strength, FoliaMachi.CruiseSea.ShipSpeed, (float)_backgroundTime) : Vector4.Zero,
            Sea = sea, CruiseEndSpectrum = peaks, Spectrum = spectrum,
            KowloonWindowLoudness = meterLevel
        };
    }

    private void WriteWeatherHeadlights()
    {
        if (_lightData[9].X + _lightData[9].Y <= .001f) return;
        var beams = new Span<Vector4>(_lightData + MachiWeatherLighting + WeatherLightCount, WeatherBeamSlots);
        _lightData[MachiWeatherLighting].W = _machiBackend!.WriteWeatherHeadlights(beams);
    }

    private ID3D12GraphicsCommandList RecordMachi(ID3D12GraphicsCommandList commands, MachiReconstructionTiming timing,
        IMachiTraceSubmission? submission)
    {
        var panel = NativeRtv(0);
        commands.ResourceBarrierTransition(_panelTexture!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
        commands.ClearRenderTargetView(panel, new Color4(0, 0, 0, 0));
        commands.RSSetViewport(0, 0, FoliaMachi.PanelRasterWidth, FoliaMachi.PanelRasterHeight, 0, 1);
        commands.RSSetScissorRect(FoliaMachi.PanelRasterWidth, FoliaMachi.PanelRasterHeight);
        RecordNativeInstances(commands, panel, _machiPanel!);
        commands.ResourceBarrierTransition(_panelTexture!, ResourceStates.RenderTarget, ResourceStates.NonPixelShaderResource);
        commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.PixelShaderResource, ResourceStates.UnorderedAccess);
        commands = _machiBackend!.Record(commands, _textures[3]!, _panelTexture!, _uploadSlot,
            in _machiFrame, _actorTransforms, timing, SupplyGenerationInputs, submission);
        commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.UnorderedAccess, ResourceStates.PixelShaderResource);
        commands.ResourceBarrierTransition(_panelTexture!, ResourceStates.NonPixelShaderResource, ResourceStates.PixelShaderResource);
        // A failed REBLUR dispatch retires this frame before retrying RELAX on the next one.
        if (!_machiBackend.DenoisingDisabled && !_machiBackend.DenoiserAvailable &&
            !_machiBackend.RayReconstructionActive && !_machiBackend.RelaxRetryPending)
            RecordMachiFailure(_activeRequest);

        WriteWeatherHeadlights();
        var depth = _machiBackend.SurfaceDepth;
        var neonPeak = _machiBackend.NeonPeak;
        var fogLight = _machiBackend.FogLight;
        var beamFogLight = _machiBackend.BeamFogLight;
        _lightData[MachiSteamLighting + 8].W = (_machiBackend.AtmospherePrepared ? 1 : 0) | (_machiBackend.HasBeamFog ? 2 : 0);
        _lightData[MachiDepthPostIndex] = new(_machiBackend.LightingUvOffset,
            _settings.FoliaMachiChromaticAberration ? 1 : 0, _machiFrame.DepthOfFieldStrength);
        SetStageState(commands);
        commands.ResourceBarrierTransition(depth, ResourceStates.NonPixelShaderResource, ResourceStates.PixelShaderResource);
        commands.ResourceBarrierTransition(neonPeak, ResourceStates.NonPixelShaderResource, ResourceStates.PixelShaderResource);
        // t1/t2 stay bound even when BeamFogScatter/FogScatter are skipped on a clear frame.
        commands.ResourceBarrierTransition(fogLight, ResourceStates.NonPixelShaderResource, ResourceStates.PixelShaderResource);
        commands.ResourceBarrierTransition(beamFogLight, ResourceStates.NonPixelShaderResource, ResourceStates.PixelShaderResource);
        var atmosphere = Rtv(1);
        var bloom = _bloom;
        if (bloom != null)
            atmosphere = bloom.Begin(commands);
        else
            commands.ResourceBarrierTransition(_textures[4]!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
        RecordFullStage(commands, atmosphere, _machiAtmosphere!, 2);
        if (_tidegateLyricActor >= 0 && _machiBackend.AtmospherePrepared && _nativeForegroundCount > 0)
        {
            // Reuse table 2 and the atmosphere target before steam occludes the text.
            commands.SetPipelineState(_tidegateLyrics!);
            commands.DrawInstanced(32 * 6, 2, 0, 0);
        }
        if (_machiSteamCount > 0)
        {
            commands.SetPipelineState(_machiSteam!);
            commands.DrawInstanced(6, (uint)_machiSteamCount, 0, 0);
        }
        commands.ResourceBarrierTransition(fogLight, ResourceStates.PixelShaderResource, ResourceStates.NonPixelShaderResource);
        commands.ResourceBarrierTransition(beamFogLight, ResourceStates.PixelShaderResource, ResourceStates.NonPixelShaderResource);
        if (bloom != null)
        {
            float night = 1 - _lightData[9].W;
            // Keep neighbouring light boxes legible. Scattering in damp
            // air is already integrated at the actual lamps before bloom.
            float glare = _machi!.SceneId switch
            {
                "konbini" or "station" => .174f,
                "kowloon" => .163f,
                FoliaMachi.CyberpunkSceneId => .192f,
                _ => .18f
            };
            bloom.Apply(commands, _textures[4]!, Rtv(1), false, float.Lerp(.082f, glare, night),
                linearHdr: true, streaks: .009f * night * night);
        }
        else
            commands.ResourceBarrierTransition(_textures[4]!, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        SetStageState(commands);
        commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
        RecordFullStage(commands, Rtv(0), _machiLens!, 1);
        // Only a frame with valid FG inputs can defer the layer. On a cut
        // NGX still receives the clean background, and the real output draws it once.
        bool defer = SupplyGenerationInputs && GenerationFrame.Motion != 0 &&
            (_lightData[9].X + _lightData[9].Y > .001f || _lightData[MachiSea].Y > 0);
        if (defer != HasGenerationOverlay) _generationCut = true;
        HasGenerationOverlay = defer;
        if (defer)
        {
            _previousWeather = _currentWeather;
            _currentWeather = new(_machiFrame.Camera.ViewProjection, _machiFrame.Camera.RayBasis,
                *(Matrix4x4*)(_lightData + MachiSteamLighting + 3), _lightData[9], _lightData[10],
                _lightData[MachiBoardLighting + 1], _lightData[MachiSea],
                *(WeatherLights*)(_lightData + MachiWeatherLighting));
            // Weather time wraps hourly. Never interpolate backwards through the entire cycle.
            if (_currentWeather.Scene.Y < _previousWeather.Scene.Y) _generationCut = true;
            _weatherConstantsCopied = false;
        }
        else
            RecordMachiWeather(commands, _lightData[9]);
        commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        commands.ResourceBarrierTransition(depth, ResourceStates.PixelShaderResource, ResourceStates.NonPixelShaderResource);
        commands.ResourceBarrierTransition(neonPeak, ResourceStates.PixelShaderResource, ResourceStates.NonPixelShaderResource);
        return commands;
    }

    public void RecordGenerationOverlay(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target, float fraction)
    {
        var depth = _machiBackend!.SurfaceDepth;
        commands.ResourceBarrierTransition(depth, ResourceStates.NonPixelShaderResource, ResourceStates.PixelShaderResource);
        SetStageState(commands);
        Bind(commands, 1);
        commands.OMSetRenderTargets(target);
        Vector4 weather = _currentWeather.Weather;
        if (fraction < 1)
        {
            // This subframe's veto fence also retires the previous overlay on
            // the direct queue. Only the scratch region of this slot is reused.
            Vector4* data = _lightData + LightConstantsBytes / sizeof(Vector4);
            if (!_weatherConstantsCopied)
            {
                Buffer.MemoryCopy(_lightData, data, LightConstantsBytes, LightConstantsBytes);
                _weatherConstantsCopied = true;
            }
            ref readonly var a = ref _previousWeather;
            ref readonly var b = ref _currentWeather;
            *(Matrix4x4*)data = Matrix4x4.Lerp(a.Camera, b.Camera, fraction);
            *(Matrix4x4*)(data + 4) = Matrix4x4.Lerp(a.Basis, b.Basis, fraction);
            weather = Vector4.Lerp(a.Weather, b.Weather, fraction);
            data[9] = weather;
            data[10] = Vector4.Lerp(a.Scene, b.Scene, fraction);
            *(Matrix4x4*)(data + MachiSteamLighting + 3) = Matrix4x4.Lerp(a.Hull, b.Hull, fraction);
            data[MachiBoardLighting + 1] = Vector4.Lerp(a.Board, b.Board, fraction);
            var previous = a.Lights;
            var current = b.Lights;
            for (int i = 0; i < WeatherLightCount; i++)
                data[MachiWeatherLighting + i] = Vector4.Lerp(previous[i], current[i], fraction);
            // Beam count and profile are discrete. Keep the current snapshot
            // across entry/exit or a seek to another lane, including a turn-off.
            data[MachiWeatherLighting].W = current[0].W;
            if (current[0].W > 0 && current[0].W == previous[0].W)
            {
                for (int beam = 0; beam < current[0].W; beam++)
                {
                    int slot = WeatherLightCount + beam * MachiDxrBackend.WeatherBeamStride;
                    if (Vector4.DistanceSquared(previous[slot], current[slot]) <= 4)
                        data[MachiWeatherLighting + slot] = Vector4.Lerp(previous[slot], current[slot], fraction);
                }
            }
            if (b.Sea.Y > 0)
            {
                // Phase wraps at 2π. Derive the two bands from interpolated
                // time and strength rather than blending through a wrap.
                Vector4 water = Vector4.Lerp(a.Sea, b.Sea, fraction);
                var sea = FoliaMachi.CruiseSea.SwellsAt(water.X, water.Z);
                data[MachiSea] = water;
                data[MachiSea + 1] = sea.Primary;
                data[MachiSea + 2] = sea.Secondary;
            }
            commands.SetGraphicsRootConstantBufferView(2, _constants.GPUVirtualAddress +
                (uint)(_uploadSlot * FrameConstantBytes + LightConstantsOffset + LightConstantsBytes));
        }
        RecordMachiWeather(commands, weather);
        commands.ResourceBarrierTransition(depth, ResourceStates.PixelShaderResource, ResourceStates.NonPixelShaderResource);
        DrawRange(commands, target, _nativeForegroundCount, _count - _nativeForegroundCount);
    }

    private void RecordMachiWeather(ID3D12GraphicsCommandList commands, Vector4 weather)
    {
        const int RainParticles = 3072, SnowParticles = 6144; // Matches Machi.hlsl.
        float rain = weather.X, snow = weather.Y;
        bool spray = _lightData[MachiSea].Y > 0;
        if (!spray && rain + snow <= .001f) return;

        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        if (spray)
        {
            // Draw both shoulders of the wake behind the precipitation layer.
            commands.SetPipelineState(_machiBowSpray!);
            commands.DrawInstanced(4, 32768, 0, 0);
            if (rain + snow <= .001f) return;
        }
        commands.SetPipelineState(_machiWeather!);
        // t5 is otherwise the sprite instance buffer, restored by Bind before the next stage.
        commands.SetGraphicsRootShaderResourceView(4, _machiBackend!.WeatherGrid);
        if (_inlineWeather)
            commands.SetGraphicsRootShaderResourceView(5, _machiBackend.WeatherGeometry);
        int count = (rain > 0 ? RainParticles + _machiDrips : 0) + (snow > 0 ? SnowParticles : 0);
        uint firstSkipped = rain <= 0 ? 0u : snow <= 0 ? RainParticles : uint.MaxValue;
        SetInstanceOffset(commands, firstSkipped);
        commands.DrawInstanced(4, (uint)count, 0, 0);
    }

    private void RecordNativeInstances(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target, ID3D12PipelineState pipeline)
    {
        Bind(commands, 0);
        commands.OMSetRenderTargets(target);
        commands.SetPipelineState(pipeline);
        SetInstanceOffset(commands, 0);
        commands.DrawInstanced(6, (uint)_nativeForegroundCount, 0, 0);
    }

    private void RecordFullStage(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target, ID3D12PipelineState pipeline, int table = 0)
    {
        Bind(commands, table);
        commands.OMSetRenderTargets(target);
        commands.SetPipelineState(pipeline);
        commands.DrawInstanced(3, 1, 0, 0);
    }

    private void SetStageState(ID3D12GraphicsCommandList commands, bool bindLighting = true)
    {
        commands.SetDescriptorHeaps(_srv);
        commands.SetGraphicsRootSignature(_root);
        ulong address = _constants.GPUVirtualAddress + (uint)(_uploadSlot * FrameConstantBytes);
        commands.SetGraphicsRootConstantBufferView(0, address);
        // The panel never uses lighting. Its values are finalized after RR.
        if (bindLighting) commands.SetGraphicsRootConstantBufferView(2, address + LightConstantsOffset);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.RSSetViewport(0, 0, _size.Width, _size.Height, 0, 1);
        commands.RSSetScissorRect(_size.Width, _size.Height);
    }

    private void Bind(ID3D12GraphicsCommandList commands, int table)
    {
        commands.SetGraphicsRootDescriptorTable(1, _srv.GetGPUDescriptorHandleForHeapStart() + table * 9 * _srvStride);
        commands.SetGraphicsRootShaderResourceView(4, _instances.GPUVirtualAddress + (uint)(_uploadSlot * Capacity * sizeof(FoliaInstance)));
    }

    private static void SetInstanceOffset(ID3D12GraphicsCommandList commands, uint offset)
        => commands.SetGraphicsRoot32BitConstants(3, 1, &offset, 0);

    private void DrawRange(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target, int first, int count)
    {
        if (count <= 0) return;
        SetStageState(commands);
        Bind(commands, 0);
        commands.OMSetRenderTargets(target);
        commands.SetPipelineState(_sprites);
        SetInstanceOffset(commands, (uint)first);
        commands.DrawInstanced(6, (uint)count, 0, 0);
    }

    private static StaticSamplerDescription Sampler(uint index, TextureAddressMode address) =>
        new(index, Filter.MinMagMipLinear, address, address, address, 0, 0, ComparisonFunction.Never, StaticBorderColor.TransparentBlack, 0, float.MaxValue, ShaderVisibility.All, 0);

    internal static ID3D12RootSignature CreateStageRootSignature(ID3D12Device device, out string layoutKey) =>
        GpuPipelineCache.CreateRootSignature(device, new RootSignatureDescription1(RootSignatureFlags.None,
            [new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(0, 0), ShaderVisibility.All),
             new RootParameter1(new RootDescriptorTable1([
                 new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 5, 0, 0, 0, DescriptorRangeFlags.None),
                 new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 1, 6, 0, 6, DescriptorRangeFlags.None),
                 new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 1, 8, 0, 7, DescriptorRangeFlags.None),
                 new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 1, 9, 0, 5, DescriptorRangeFlags.None),
                 new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 1, 10, 0, 8, DescriptorRangeFlags.None)]), ShaderVisibility.Pixel),
             new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(1, 0), ShaderVisibility.All),
             new RootParameter1(new RootConstants(2, 0, 1), ShaderVisibility.Vertex),
             new RootParameter1(RootParameterType.ShaderResourceView, new RootDescriptor1(5, 0), ShaderVisibility.All),
             new RootParameter1(RootParameterType.ShaderResourceView, new RootDescriptor1(11, 0), ShaderVisibility.Vertex)],
            [Sampler(0, TextureAddressMode.Clamp), Sampler(1, TextureAddressMode.Wrap)]), out layoutKey);

    private static BlendDescription TidegateLyricsBlend()
    {
        var blend = new BlendDescription(Blend.One, Blend.InverseSource1Alpha, Blend.One, Blend.One);
        blend.RenderTarget[0].BlendOperationAlpha = BlendOperation.Max;
        return blend;
    }

    internal static void WarmupGraphicsPipelines(ID3D12Device device, ID3D12RootSignature root, string rootLayoutKey,
        in MachiStartupHint hint, bool inlineWeather, long cacheGeneration)
    {
        if (GpuPipelineCache.Generation != cacheGeneration) return;
        using (CreatePipeline(device, root, rootLayoutKey, "Stage", "Fullscreen", "CopyPS", sprites: false, background: true, cacheGeneration)) { }
        using (CreatePipeline(device, root, rootLayoutKey, "Stage", "SpriteVS", "SpritePS", sprites: true, background: true, cacheGeneration)) { }
        using (CreatePipeline(device, root, rootLayoutKey, "Stage", "MachiPanelVS", "MachiPanelPS", sprites: true, background: true, cacheGeneration)) { }
        if (GpuPipelineCache.Generation != cacheGeneration) return;
        using (CreatePipeline(device, root, rootLayoutKey, "Machi", "Fullscreen", "AtmospherePS", sprites: false, background: true, cacheGeneration)) { }
        using (CreatePipeline(device, root, rootLayoutKey, "Machi", "Fullscreen", "LensPS", sprites: false, background: true, cacheGeneration)) { }
        using (CreatePipeline(device, root, rootLayoutKey, "Machi", "Fullscreen", "MachiSdrOutputPS", sprites: false, background: true, cacheGeneration)) { }
        if (GpuPipelineCache.Generation != cacheGeneration) return;
        using (CreateStagePipeline(device, root, rootLayoutKey, "Machi", "SteamVS", "SteamPS",
            new BlendDescription(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha),
            Format.R16G16B16A16_Float, Format.Unknown, depth: true, inlineWeather: false, background: true, cacheGeneration)) { }
        bool warmedWeather = false;
        if (inlineWeather)
        {
            if (GpuPipelineCache.Generation != cacheGeneration) return;
            try
            {
                using (CreateStagePipeline(device, root, rootLayoutKey, "Machi", "WeatherVS", "WeatherPS",
                    BlendDescription.AlphaBlend, Format.R16G16B16A16_Float, Format.Unknown, depth: true,
                    inlineWeather: true, background: true, cacheGeneration)) { }
                warmedWeather = true;
            }
            catch (SharpGen.Runtime.SharpGenException error) when (error.HResult is
                unchecked((int)0x80070057) or unchecked((int)0x80004001) or unchecked((int)0x887A0004))
            {
                AppLog.Caught(error, "Using roof planes for weather shadows");
            }
        }
        if (GpuPipelineCache.Generation != cacheGeneration) return;
        if (!warmedWeather)
        {
            using (CreateStagePipeline(device, root, rootLayoutKey, "Machi", "WeatherVS", "WeatherPS",
                BlendDescription.AlphaBlend, Format.R16G16B16A16_Float, Format.Unknown, depth: true,
                inlineWeather: false, background: true, cacheGeneration)) { }
        }
        if (GpuPipelineCache.Generation != cacheGeneration) return;
        if (hint.SceneId == "cruise")
        {
            using (CreateStagePipeline(device, root, rootLayoutKey, "Machi", "BowSprayVS", "WeatherPS",
                BlendDescription.AlphaBlend, Format.R16G16B16A16_Float, Format.Unknown, depth: true,
                inlineWeather: false, background: true, cacheGeneration)) { }
        }
        else if (hint.SceneId == FoliaMachi.CyberpunkSceneId)
        {
            using (CreateStagePipeline(device, root, rootLayoutKey, "Machi", "TidegateLyricsVS", "TidegateLyricsPS",
                TidegateLyricsBlend(), Format.R16G16B16A16_Float, Format.Unknown, depth: true,
                inlineWeather: false, background: true, cacheGeneration)) { }
        }
    }

    private ID3D12PipelineState Pipeline(string file, string vs, string ps, bool sprites = false) =>
        CreatePipeline(_device, _root, _rootLayoutKey, file, vs, ps, sprites, background: false, cacheGeneration: 0);

    private static ID3D12PipelineState CreatePipeline(ID3D12Device device, ID3D12RootSignature root, string rootLayoutKey,
        string file, string vs, string ps, bool sprites, bool background, long cacheGeneration)
    {
        string shader = FoliaShaderLibrary.Background(file);
        int pipelineVersion = ps switch
        {
            "AtmospherePS" => 32,
            "LensPS" => 27,
            "MachiPanelPS" => 16,
            "CopyPS" or "SpritePS" => 12,
            _ => file == "Machi" ? 19 : 10
        };
        var description = new GraphicsPipelineStateDescription
        {
            RootSignature = root,
            VertexShader = ShaderCompiler.Compile(shader, vs, "vs_5_0"),
            PixelShader = ShaderCompiler.Compile(shader, ps, "ps_5_0"),
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [Format.R16G16B16A16_Float],
            DepthStencilFormat = Format.Unknown,
            SampleDescription = new(1, 0),
            SampleMask = uint.MaxValue,
            BlendState = sprites ? BlendDescription.AlphaBlend : BlendDescription.Opaque,
            RasterizerState = new() { CullMode = CullMode.None, FillMode = FillMode.Solid },
            DepthStencilState = new() { DepthEnable = false, DepthWriteMask = DepthWriteMask.All, DepthFunc = ComparisonFunction.Always, StencilEnable = false }
        };
        string layout = $"Folia/{rootLayoutKey}/v{pipelineVersion}/{file}/{vs}/{ps}/{sprites}/False/False";
        return background
            ? GpuPipelineCache.CreateBackgroundGraphics(device, description, layout, cacheGeneration)
            : GpuPipelineCache.Create(device, description, layout);
    }

    private ID3D12PipelineState CreateWeatherPipeline()
    {
        _inlineWeather = false;
        if (_machiTracePipeline!.UsesInlineTraversal)
        {
            try
            {
                var pipeline = StagePipeline("Machi", "WeatherVS", "WeatherPS", BlendDescription.AlphaBlend,
                    Format.R16G16B16A16_Float, inlineWeather: true);
                _inlineWeather = true;
                return pipeline;
            }
            catch (SharpGen.Runtime.SharpGenException error) when (error.HResult is
                unchecked((int)0x80070057) or unchecked((int)0x80004001) or unchecked((int)0x887A0004))
            {
                // A driver can support inline traversal in compute but reject the vertex path.
                AppLog.Caught(error, "Using roof planes for weather shadows");
            }
        }
        return StagePipeline("Machi", "WeatherVS", "WeatherPS", BlendDescription.AlphaBlend,
            Format.R16G16B16A16_Float);
    }

    private ID3D12PipelineState StagePipeline(string file, string vs, string ps, in BlendDescription blend, Format color, Format geometry = Format.Unknown, bool depth = true, bool inlineWeather = false) =>
        CreateStagePipeline(_device, _root, _rootLayoutKey, file, vs, ps, blend, color, geometry, depth, inlineWeather, background: false, cacheGeneration: 0);

    private static ID3D12PipelineState CreateStagePipeline(ID3D12Device device, ID3D12RootSignature root, string rootLayoutKey,
        string file, string vs, string ps, in BlendDescription blend, Format color, Format geometry, bool depth, bool inlineWeather,
        bool background, long cacheGeneration)
    {
        string source = inlineWeather ? FoliaShaderLibrary.InlineWeather : FoliaShaderLibrary.Background(file);
        // Keep both stages on DXIL. The DXR 1.0 path uses SM 6.3 without
        // RayQuery. FXC can produce non-finite radiance in this lighting loop.
        bool weather = vs == "WeatherVS";
        bool multipleTargets = geometry != Format.Unknown;
        bool mesh = multipleTargets && depth;
        int pipelineVersion = (file, vs) switch
        {
            ("Machi", "WeatherVS") => inlineWeather ? 31 : 32,
            ("Machi", "BowSprayVS") => 2,
            ("Machi", "TidegateLyricsVS") => 7,
            ("Machi", _) => 18,
            _ => 10
        };
        var description = new GraphicsPipelineStateDescription
        {
            RootSignature = root,
            VertexShader = ShaderCompiler.Compile(source, vs, inlineWeather ? "vs_6_5" : weather ? "vs_6_3" : "vs_5_0"),
            PixelShader = ShaderCompiler.Compile(source, ps, inlineWeather ? "ps_6_5" : weather ? "ps_6_3" : "ps_5_0"),
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = multipleTargets ? [color, geometry] : [color],
            DepthStencilFormat = mesh ? Format.D32_Float : Format.Unknown,
            BlendState = blend,
            SampleDescription = new(1, 0),
            SampleMask = uint.MaxValue,
            RasterizerState = new() { CullMode = CullMode.None, FillMode = FillMode.Solid },
            DepthStencilState = new() { DepthEnable = mesh, DepthWriteMask = DepthWriteMask.All, DepthFunc = ComparisonFunction.LessEqual, StencilEnable = false }
        };
        string layout = $"Folia/{rootLayoutKey}/v{pipelineVersion}/{file}/{vs}/{ps}/{color}/{geometry}/{mesh}";
        return background
            ? GpuPipelineCache.CreateBackgroundGraphics(device, description, layout, cacheGeneration)
            : GpuPipelineCache.Create(device, description, layout);
    }

    private ID3D12Resource Texture(Format format, ResourceStates state, ResourceFlags flags) =>
        _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(format, (uint)_size.Width, (uint)_size.Height, 1, 1, 1, 0, flags), state);

    private CpuDescriptorHandle Rtv(int slot) => _rtv.GetCPUDescriptorHandleForHeapStart() + slot * _rtvStride;
    private CpuDescriptorHandle NativeRtv(int slot) => _stageRtv!.GetCPUDescriptorHandleForHeapStart() + slot * _rtvStride;

    private void CreateStageLayer()
    {
        _textures[4] = Texture(Format.R16G16B16A16_Float, ResourceStates.PixelShaderResource, ResourceFlags.AllowRenderTarget);
        _device.CreateRenderTargetView(_textures[4]!, null, Rtv(1));
    }

    private ID3D12Resource StageTarget(Format format, int width, int height, int index)
    {
        var resource = _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(format, (uint)width, (uint)height, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget), ResourceStates.PixelShaderResource);
        _device.CreateRenderTargetView(resource, null, NativeRtv(index));
        return resource;
    }

    private static int ImagePixelSize(Format format) => format == Format.R16G16B16A16_Float ? 8 : format == Format.R8_UNorm ? 1 : 4;

    private void ReleaseImage(int slot)
    {
        GpuGraphics.DisposeResource(_textures[slot]);
        GpuGraphics.DisposeResource(_uploads[slot]);
        _textures[slot] = _uploads[slot] = null;
        _pending[slot] = false;
    }

    private void InstallImage(FoliaImageUpload? image)
    {
        if (image == null) return;
        int slot = image.Slot;
        ReleaseImage(slot);
        _textures[slot] = image.Texture;
        image.Texture = null;
        GpuGraphics.DisposeResource(image.Upload);
        image.Upload = null;
    }

    private void SetImage(int slot, int width, int height, ReadOnlySpan<byte> pixels, Format format)
    {
        _textures[slot]?.Dispose();
        _uploads[slot]?.Dispose();
        int bytesPerPixel = ImagePixelSize(format);
        uint pitch = (uint)((width * bytesPerPixel + 255) & ~255);
        _uploads[slot] = _device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer(pitch * (ulong)height), ResourceStates.GenericRead);
        byte* mapped = _uploads[slot]!.Map<byte>(0);
        for (int y = 0; y < height; y++)
            pixels.Slice(y * width * bytesPerPixel, width * bytesPerPixel).CopyTo(new Span<byte>(mapped + y * pitch, width * bytesPerPixel));
        _uploads[slot]!.Unmap(0);
        _textures[slot] = _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(format, (uint)width, (uint)height, 1, 1), ResourceStates.CopyDest);
        _imageWidths[slot] = width;
        _imageHeights[slot] = height;
        _imageFormats[slot] = format;
        _pending[slot] = true;
    }

    private void UploadImages(ID3D12GraphicsCommandList commands)
    {
        for (int i = 0; i < 6; i++)
        {
            if (!_pending[i]) continue;
            commands.CopyTextureRegion(new TextureCopyLocation(_textures[i]!, 0), 0, 0, 0,
                new TextureCopyLocation(_uploads[i]!, new PlacedSubresourceFootPrint
                {
                    Footprint = new SubresourceFootPrint(_imageFormats[i], (uint)_imageWidths[i], (uint)_imageHeights[i], 1,
                        (uint)((_imageWidths[i] * ImagePixelSize(_imageFormats[i]) + 255) & ~255))
                }), null);
            commands.ResourceBarrierTransition(_textures[i]!, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
            _pending[i] = false;
        }
    }

    private void Descriptors()
    {
        for (int table = 0; table < 4; table++)
        {
            for (int slot = 0; slot < 5; slot++)
            {
                var texture = slot switch
                {
                    0 when _atlas!.IsShared => _glyphAtlas.Distance,
                    1 when _machiActive && table == 2 => _machiBackend?.BeamFogLight ?? _textures[1],
                    2 when _machiActive && table == 2 => _machiBackend?.FogLight ?? _textures[2],
                    3 when table is not (2 or 3) => _textures[1],
                    4 => (table is 1 or 3 ? _textures[4] : null) ?? _textures[1],
                    _ => _textures[slot]
                };
                _device.CreateShaderResourceView(texture!, slot == 0 ? FoliaGpuGlyphAtlas.Srv(texture!) : null,
                    _srv.GetCPUDescriptorHandleForHeapStart() + (table * 9 + slot) * _srvStride);
            }
            var shadow = _atlas!.IsShared ? _glyphAtlas.Shadow! : _textures[5]!;
            _device.CreateShaderResourceView(shadow, FoliaGpuGlyphAtlas.Srv(shadow),
                _srv.GetCPUDescriptorHandleForHeapStart() + (table * 9 + 5) * _srvStride);
            var modeAtlas = _machiActive && table is 1 or 2 ? _panelTexture : _textures[5];
            _device.CreateShaderResourceView(modeAtlas ?? _textures[1]!, null,
                _srv.GetCPUDescriptorHandleForHeapStart() + (table * 9 + 6) * _srvStride);
            var previous = (_machiActive && table is 1 or 2 ? _machiBackend?.NeonPeak : null) ?? _textures[1]!;
            _device.CreateShaderResourceView(previous, null,
                _srv.GetCPUDescriptorHandleForHeapStart() + (table * 9 + 7) * _srvStride);
            var extra = _machiActive && table is 1 or 2 ? _machiBackend?.SurfaceDepth : null;
            _device.CreateShaderResourceView(extra ?? _textures[1]!, null,
                _srv.GetCPUDescriptorHandleForHeapStart() + (table * 9 + 8) * _srvStride);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _preparation.Dispose(); }
        catch (Exception error) { App.WriteCrashLog("Rayscape preparation shutdown", error.Message, error); }
        _upload?.Dispose();
        _activeScene?.Dispose();
        _upload = _activeScene = null;
        _glyphAtlas?.Dispose();
        _glyphStore.Dispose();
        _hasScene = _hasRequest = _lyricsVisible = _classicPreparationFailed = false;
        _atlas = null;
        _song = null;
        _modeAtlasSource = null;
        _requested = _activeRequest = default;
        _prepared = [];

        ReleaseMachiTargets();
        GpuGraphics.DisposeResource(_machiTracePipeline);
        _machiTracePipeline = null;
        RetireMachiPreparation(_machiPipelinePreparation);
        RetireMachiPreparation(_otherPipelinePreparation);
        _machiPipelinePreparation = _otherPipelinePreparation = null;
        _rejectedScene = _staleScene = null;
        _failedMachiSelection = null;
        GpuGraphics.DisposeResource(_machiPanel);
        GpuGraphics.DisposeResource(_machiWeather);
        GpuGraphics.DisposeResource(_machiBowSpray);
        GpuGraphics.DisposeResource(_machiSteam);
        GpuGraphics.DisposeResource(_tidegateLyrics);
        GpuGraphics.DisposeResource(_machiAtmosphere);
        GpuGraphics.DisposeResource(_machiLens);
        GpuGraphics.DisposeResource(_machiSdrOutput);
        _machi = null;
        _machiPlan = null;

        _bloom?.Dispose();
        foreach (var t in _textures) GpuGraphics.DisposeResource(t);
        foreach (var u in _uploads) GpuGraphics.DisposeResource(u);
        GpuGraphics.DisposeResource(_copy);
        GpuGraphics.DisposeResource(_sprites);
        GpuGraphics.DisposeResource(_root);
        GpuGraphics.DisposeResource(_srv);
        GpuGraphics.DisposeResource(_rtv);
        GpuGraphics.DisposeResource(_instances);
        GpuGraphics.DisposeResource(_constants);
    }
}
