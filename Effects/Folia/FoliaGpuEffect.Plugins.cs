using System;
using System.Numerics;
using Vortice.Direct3D12;
using WinExSpectrumTest.Audio;
using WinExSpectrumTest.Effects.Folia.Scripting;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Service.FoliaPlugins;

namespace WinExSpectrumTest.Effects.Folia;

internal readonly record struct FoliaPluginDrawRanges(
    int HostBgStart, int HostBgCount,
    int PluginBgStart, int PluginBgCount,
    int PluginBloomStart, int PluginBloomCount,
    int PluginMainStart, int PluginMainCount,
    int PluginHudStart, int PluginHudCount,
    int HostSubtitleStart, int HostSubtitleCount);

internal sealed unsafe partial class FoliaGpuEffect
{
    // 7-partition _prepared[32768] layout for community plugin modes:
    private const int HostBgOffset = 0, HostBgCap = 1024;
    private const int PluginBgOffset = 1024, PluginBgCap = 2048;
    private const int PluginBloomOffset = 3072, PluginBloomCap = 4096;
    private const int PluginMainOffset = 7168, PluginMainCap = 8192;
    private const int PluginMainExitCap = 16384; // [7168..23552) includes FoliaLineHandoff exit reserve
    private const int PluginHudOffset = 23552, PluginHudCap = 4096;
    private const int HostSubtitleOffset = 27648, HostSubtitleCap = 5120;

    private FoliaPluginGpuResources? _pluginGpu;
    private FoliaPluginScene? _activePluginScene;
    private FoliaPluginDrawRanges _pluginRanges;
    private uint _pluginFrameCounter;
    private float _pluginBloomStrength = 0.8f;
    private readonly float[] _pluginBandsBuffer = new float[512];
    private readonly float[] _pluginFeaturesBuffer = new float[18];
    private readonly float[] _pluginShaderBandsEnv = new float[512];
    private readonly float[] _pluginShaderBands = new float[512];
    private readonly float[] _pluginShaderFeaturesEnv = new float[18];
    private readonly float[] _pluginShaderFeatures = new float[18];
    private float _pluginShaderEnergyEnv, _pluginShaderEnergy;
    private float _pluginShaderBassEnv, _pluginShaderBass;
    private readonly FoliaFloat4[] _pluginParamBuffer = new FoliaFloat4[FoliaScriptConstants.MaxParameters];
    private FoliaScriptFrameInput _pluginFrameInput;
    private FoliaScriptFrameBuffers _pluginFrameBuffers;
    private FoliaScriptFrameOutput _pluginFrameOutput;

    private bool IsActiveCommunityPlugin => _activePluginScene is { IsDisposed: false };

    private void ReplaceActivePluginScene(FoliaPluginScene? next)
    {
        var previous = _activePluginScene;
        if (ReferenceEquals(previous, next)) return;
        if (previous?.Plugin.Id != next?.Plugin.Id)
            ResetPluginShaderAudio();
        _activePluginScene = next;
        if (previous is not null)
        {
            previous.TryEndProbeCleanly();
            previous.Dispose();
        }
    }

    private void DisposeActivePluginScene()
    {
        var previous = _activePluginScene;
        _activePluginScene = null;
        _pluginGpu?.SetActivePackage(null);
        if (previous is not null)
        {
            previous.TryEndProbeCleanly();
            previous.Dispose();
        }
        ResetPluginShaderAudio();
        _pluginRanges = default;
    }

    private void ResetPluginShaderAudio()
    {
        Array.Clear(_pluginShaderBandsEnv);
        Array.Clear(_pluginShaderBands);
        Array.Clear(_pluginShaderFeaturesEnv);
        Array.Clear(_pluginShaderFeatures);
        _pluginShaderEnergyEnv = 0f;
        _pluginShaderEnergy = 0f;
        _pluginShaderBassEnv = 0f;
        _pluginShaderBass = 0f;
    }

    // Smooth shader audio uniforms at render cadence because HLSL pixel shaders are stateless.
    private void UpdatePluginShaderAudio(double delta, float energy, float bass)
    {
        float dt = Math.Clamp((float)delta, 0.001f, 0.05f);
        float envAttack = 1f - MathF.Exp(-dt / 0.035f);
        float envRelease = 1f - MathF.Exp(-dt / 0.20f);
        float visFollow = 1f - MathF.Exp(-dt / 0.045f);

        SmoothAudioSample(energy, ref _pluginShaderEnergyEnv, ref _pluginShaderEnergy, envAttack, envRelease, visFollow);
        SmoothAudioSample(bass, ref _pluginShaderBassEnv, ref _pluginShaderBass, envAttack, envRelease, visFollow);
        for (int i = 0; i < _pluginShaderFeatures.Length; i++)
            SmoothAudioSample(_pluginFeaturesBuffer[i], ref _pluginShaderFeaturesEnv[i], ref _pluginShaderFeatures[i], envAttack, envRelease, visFollow);
        for (int i = 0; i < _pluginShaderBands.Length; i++)
            SmoothAudioSample(_pluginBandsBuffer[i], ref _pluginShaderBandsEnv[i], ref _pluginShaderBands[i], envAttack, envRelease, visFollow);
    }

    private static void SmoothAudioSample(float target, ref float env, ref float disp, float attack, float release, float follow)
    {
        float diff = target - env;
        env += diff * (diff > 0f ? attack : release);
        if (env < 1e-4f) env = 0f;
        disp += (env - disp) * follow;
        if (disp < 1e-4f) disp = 0f;
    }

    private void ExecuteCommunityPluginFrame(
        in SpectrumAnalyzer.AudioFrame audio,
        bool audioEnabled,
        double delta,
        double position,
        int lineIndex,
        float layoutWidth,
        float layoutHeight,
        float fontScale,
        float dpi,
        float bottomInsetDip,
        float energy,
        float bass,
        bool playing,
        bool seek,
        bool motionReset,
        int? subtitleFontSize)
    {
        var pluginScene = _activePluginScene;
        var session = pluginScene?.Session;
        if (pluginScene is null || session is null || pluginScene.IsDisposed)
        {
            _pluginRanges = default;
            _count = 0;
            return;
        }

        // Copy audio bands and clamped features (0..17 only) into pre-allocated buffers — zero allocation.
        if (audioEnabled)
        {
            var srcBands = audio.CurrentBands;
            int nb = Math.Min(srcBands.Length, _pluginBandsBuffer.Length);
            if (nb > 0) srcBands[..nb].CopyTo(_pluginBandsBuffer);
            if (nb < _pluginBandsBuffer.Length) Array.Clear(_pluginBandsBuffer, nb, _pluginBandsBuffer.Length - nb);

            var srcFeat = audio.CurrentFeatures;
            int nf = Math.Min(srcFeat.Length, _pluginFeaturesBuffer.Length);
            if (nf > 0) srcFeat[..nf].CopyTo(_pluginFeaturesBuffer);
            if (nf < _pluginFeaturesBuffer.Length) Array.Clear(_pluginFeaturesBuffer, nf, _pluginFeaturesBuffer.Length - nf);
        }
        else
        {
            Array.Clear(_pluginBandsBuffer);
            Array.Clear(_pluginFeaturesBuffer);
        }

        // Copy current lock-free parameter snapshot into pre-allocated ABI buffer.
        var paramSnap = _settings.ActiveFoliaPluginParameters;
        if (paramSnap.PluginId != pluginScene.Plugin.Id)
            paramSnap = pluginScene.PrepareParameters;
        var slots = paramSnap.Slots;
        int paramCount = Math.Min(slots.Length, _pluginParamBuffer.Length);
        for (int i = 0; i < paramCount; i++)
        {
            var v = slots[i];
            _pluginParamBuffer[i] = new FoliaFloat4(v.X, v.Y, v.Z, v.W);
        }

        uint flags = 0;
        if (playing) flags |= FoliaScriptConstants.FramePlaying;
        if (_lyricsVisible) flags |= FoliaScriptConstants.FrameLyricsVisible;
        if (_activeRequest.Song.LyricsPending && _activeRequest.Song.Lines.Length == 0) flags |= FoliaScriptConstants.FrameLyricsPending;
        if (audioEnabled) flags |= FoliaScriptConstants.FrameAudioEnabled;
        if (seek) flags |= FoliaScriptConstants.FrameSeek;
        if (motionReset) flags |= FoliaScriptConstants.FrameLayoutReset;
        if (_hdrOutput) flags |= FoliaScriptConstants.FrameHdrEnabled;
        if (_temporal) flags |= FoliaScriptConstants.FrameTemporalEnabled;
        if (_song!.IsLightTheme) flags |= FoliaScriptConstants.FrameLightTheme;
        if (_song.CoverWidth > 0 && _song.CoverHeight > 0) flags |= FoliaScriptConstants.FrameHasCover;

        int activeLine = _lyricsVisible ? _atlas!.Timeline.FindActive(lineIndex, _stagePosition) : -1;

        int rc;
        bool shouldQuarantine;
        int mainCount = 0, bgCount = 0, bloomCount = 0, hudCount = 0;

        fixed (FoliaInstance* pPrepared = _prepared)
        fixed (float* pBands = _pluginBandsBuffer)
        fixed (float* pFeatures = _pluginFeaturesBuffer)
        fixed (FoliaFloat4* pParams = _pluginParamBuffer)
        {
            _pluginFrameInput = new FoliaScriptFrameInput
            {
                AbiVersion = FoliaScriptConstants.AbiVersion,
                StructSize = (uint)sizeof(FoliaScriptFrameInput),
                Flags = flags,
                FrameIndex = _pluginFrameCounter++,
                Position = position,
                StagePosition = _stagePosition,
                AnimationTime = _animation,
                AmbientTime = _lineAmbient,
                HandoffTime = _backgroundTime,
                DeltaTime = delta,
                AnchorLine = lineIndex,
                ActiveLine = activeLine,
                RenderWidth = (uint)Math.Max(0, _size.Width),
                RenderHeight = (uint)Math.Max(0, _size.Height),
                WidthDip = layoutWidth,
                HeightDip = layoutHeight,
                PixelsPerDip = dpi,
                BottomInsetDip = bottomInsetDip,
                FontScale = fontScale,
                Energy = energy,
                Bass = bass,
                HdrPeakToWhite = _hdrPeakToWhite,
                Bands = pBands,
                BandCount = (uint)_pluginBandsBuffer.Length,
                Features = pFeatures,
                FeatureCount = (uint)_pluginFeaturesBuffer.Length,
                Parameters = pParams,
                ParameterCount = (uint)paramCount
            };

            _pluginFrameBuffers = new FoliaScriptFrameBuffers
            {
                Background = new FoliaScriptSlice { Items = pPrepared + PluginBgOffset, Capacity = PluginBgCap },
                Bloom = new FoliaScriptSlice { Items = pPrepared + PluginBloomOffset, Capacity = PluginBloomCap },
                Main = new FoliaScriptSlice { Items = pPrepared + PluginMainOffset, Capacity = PluginMainCap },
                Hud = new FoliaScriptSlice { Items = pPrepared + PluginHudOffset, Capacity = PluginHudCap }
            };

            rc = session.ExecuteFrame(ref _pluginFrameInput, ref _pluginFrameBuffers, out _pluginFrameOutput, out shouldQuarantine);
        }

        if (rc != FoliaScriptConstants.Ok)
        {
            var err = session.LastError;
            string diag = err is null
                ? $"Plugin frame failed ({rc})."
                : err.Line > 0 ? $"{err.File}({err.Line},{err.Column}): {err.Message}" : $"{err.File}: {err.Message}";
            FoliaModePluginService.Shared.Probes.ReportFailure(
                pluginScene.ProbeActivationKey, pluginScene.Plugin.Id, pluginScene.Plugin.ContentHash,
                diag, "frame", shouldQuarantine);
            _settings.ReportFoliaPluginRuntimeFault(pluginScene.ActivationId, diag, shouldQuarantine);
            DisposeActivePluginScene();
            _count = 0;
            return;
        }

        bgCount = Math.Min((int)_pluginFrameOutput.BackgroundCount, PluginBgCap);
        bloomCount = Math.Min((int)_pluginFrameOutput.BloomCount, PluginBloomCap);
        mainCount = Math.Min((int)_pluginFrameOutput.MainCount, PluginMainCap);
        hudCount = Math.Min((int)_pluginFrameOutput.HudCount, PluginHudCap);
        _pluginBloomStrength = float.IsFinite(_pluginFrameOutput.BloomStrength)
            ? Math.Clamp(_pluginFrameOutput.BloomStrength, 0f, 3f)
            : pluginScene.Plugin.DefaultBloomStrength;

        // Optional AnimatePresence-style line handoff over [PluginMainOffset .. PluginMainOffset + PluginMainExitCap).
        if (pluginScene.Handoff is { } handoff)
        {
            var mainSpan = _prepared.AsSpan(PluginMainOffset, PluginMainExitCap);
            if (motionReset) handoff.ResetLayout();
            var painter = new FoliaPainter(mainSpan, layoutWidth, layoutHeight, bottomInsetDip)
            {
                Count = mainCount
            };
            var timing = activeLine >= 0 && activeLine < _atlas!.Lines.Length
                ? _atlas.Lines[activeLine].Source.Timing
                : default;
            handoff.Compose(ref painter, mainSpan, _lyricsVisible ? lineIndex : -1, _stagePosition, _animation, timing);
            mainCount = Math.Min(painter.Count, PluginMainExitCap);
        }

        // Optional host bottom subtitle in dedicated partition [HostSubtitleOffset..Capacity).
        int subtitleCount = 0;
        if (pluginScene.Plugin.Capabilities.UsesBottomSubtitle && subtitleFontSize is int subPx && _lyricsVisible)
        {
            var subSpan = _prepared.AsSpan(HostSubtitleOffset, HostSubtitleCap);
            var subPainter = new FoliaPainter(subSpan, layoutWidth, layoutHeight, bottomInsetDip);
            FoliaLyricLayout.Subtitle(ref subPainter, _atlas!, activeLine, _song!.Palette[1], _song.Palette[2], subPx);
            subtitleCount = subPainter.Count;
        }

        // Compact all non-empty partitions sequentially into write-combined _mapped (zero allocation).
        int hostBgCount = Math.Min(_backgroundCount, HostBgCap);
        int cursor = 0;
        var mappedSpan = new Span<FoliaInstance>(_mapped, Capacity);

        int hBgS = cursor;
        if (hostBgCount > 0) { _prepared.AsSpan(HostBgOffset, hostBgCount).CopyTo(mappedSpan.Slice(cursor, hostBgCount)); cursor += hostBgCount; }
        int pBgS = cursor;
        if (bgCount > 0) { _prepared.AsSpan(PluginBgOffset, bgCount).CopyTo(mappedSpan.Slice(cursor, bgCount)); cursor += bgCount; }
        int pBlS = cursor;
        if (bloomCount > 0) { _prepared.AsSpan(PluginBloomOffset, bloomCount).CopyTo(mappedSpan.Slice(cursor, bloomCount)); cursor += bloomCount; }
        int pMnS = cursor;
        if (mainCount > 0) { _prepared.AsSpan(PluginMainOffset, mainCount).CopyTo(mappedSpan.Slice(cursor, mainCount)); cursor += mainCount; }
        int pHdS = cursor;
        if (hudCount > 0) { _prepared.AsSpan(PluginHudOffset, hudCount).CopyTo(mappedSpan.Slice(cursor, hudCount)); cursor += hudCount; }
        int hSbS = cursor;
        if (subtitleCount > 0) { _prepared.AsSpan(HostSubtitleOffset, subtitleCount).CopyTo(mappedSpan.Slice(cursor, subtitleCount)); cursor += subtitleCount; }

        _pluginRanges = new FoliaPluginDrawRanges(hBgS, hostBgCount, pBgS, bgCount, pBlS, bloomCount, pMnS, mainCount, pHdS, hudCount, hSbS, subtitleCount);
        _backgroundCount = hostBgCount;
        _count = bgCount + bloomCount + mainCount + hudCount + subtitleCount;
    }

    private void RecordCommunityPluginStage(ID3D12GraphicsCommandList commands)
    {
        var r = _pluginRanges;
        var pluginScene = _activePluginScene;
        if (pluginScene is null)
        {
            RecordSharedBackground(commands);
            return;
        }

        if (!pluginScene.GpuProbePromoted)
        {
            pluginScene.GpuProbePromoted = true;
            _ = Service.FoliaPlugins.FoliaModePluginService.Shared.Probes.PromoteToGpuAsync(
                pluginScene.ProbeActivationKey, _hdrOutput);
        }

        var caps = pluginScene.Plugin.Capabilities;
        var bgMode = pluginScene.Plugin.BackgroundMode;
        if (caps.UsesSharedBackground && bgMode != FoliaPluginBackgroundMode.Replace)
        {
            RecordSharedBackground(commands);
        }
        else
        {
            commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
            commands.ClearRenderTargetView(Rtv(0), new Vortice.Mathematics.Color4(0, 0, 0, 1));
            commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        }

        if (pluginScene.Plugin.BackgroundShader != null
            && _pluginGpu is { HasBackgroundShader: true } pgBg
            && string.Equals(pgBg.ActiveContentHash, pluginScene.Plugin.ContentHash, StringComparison.Ordinal))
        {
            pgBg.Resize(_size.Width, _size.Height);
            pgBg.RecordBackgroundPass(commands, _textures[3]!, Rtv(0), _textures[1]!, _lyricPaperMask,
                overlay: bgMode == FoliaPluginBackgroundMode.Overlay);
            SetFoliaState(commands);
            Bind(commands, 0);
        }

        if (r.PluginBgCount > 0)
        {
            commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
            commands.OMSetRenderTargets(Rtv(0));
            Bind(commands, 0);
            DrawSprites(commands, r.PluginBgStart, r.PluginBgCount);
            commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        }

        if (caps.UsesBloom && _bloom is not null && r.PluginBloomCount > 0 && _pluginBloomStrength > 0f)
        {
            CopyScratch(commands, 3, 4, ResourceStates.PixelShaderResource);
            var bloomTarget = _bloom.Begin(commands);
            SetFoliaState(commands);
            commands.OMSetRenderTargets(bloomTarget);
            Bind(commands, 0);
            DrawSprites(commands, r.PluginBloomStart, r.PluginBloomCount);
            // Pass backgroundWeight = 1f so FoliaBloom preserves the plugin backdrop instead of dimming it to 0.25x.
            _bloom.Apply(commands, _textures[3]!, Rtv(0), text: false, _pluginBloomStrength,
                preserveHighlights: _hdrOutput, backgroundWeight: 1f);
            SetFoliaState(commands);
            Bind(commands, 0);
        }
        else if (r.PluginBloomCount > 0)
        {
            commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
            commands.OMSetRenderTargets(Rtv(0));
            Bind(commands, 0);
            DrawSprites(commands, r.PluginBloomStart, r.PluginBloomCount);
            commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        }

        if (r.PluginMainCount > 0 || r.PluginHudCount > 0 || r.HostSubtitleCount > 0)
        {
            commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
            commands.OMSetRenderTargets(Rtv(0));
            Bind(commands, 0);
            DrawSprites(commands, r.PluginMainStart, r.PluginMainCount);
            DrawSprites(commands, r.PluginHudStart, r.PluginHudCount);
            DrawSprites(commands, r.HostSubtitleStart, r.HostSubtitleCount);
            commands.ResourceBarrierTransition(_textures[3]!, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        }

        if (pluginScene.Plugin.PostShader != null
            && _pluginGpu is { HasPostShader: true } pgPost
            && string.Equals(pgPost.ActiveContentHash, pluginScene.Plugin.ContentHash, StringComparison.Ordinal))
        {
            pgPost.Resize(_size.Width, _size.Height);
            pgPost.RecordPostPass(commands, _textures[3]!, Rtv(0), _textures[1]!, _lyricPaperMask);
            SetFoliaState(commands);
            Bind(commands, 0);
        }
    }

    public void OnGpuFrameCompleted()
    {
        if (_activePluginScene is { IsDisposed: false, GpuProbePromoted: true } scene)
            FoliaModePluginService.Shared.Probes.RecordCompletedGpuFrame(scene.ProbeActivationKey);
    }

    public void OnGpuFrameFailed(Exception error)
    {
        if (_activePluginScene is { IsDisposed: false } scene)
        {
            FoliaModePluginService.Shared.Probes.ReportFailure(
                scene.ProbeActivationKey, scene.Plugin.Id, scene.Plugin.ContentHash,
                $"GPU failure: {error.Message}", "gpu", quarantine: true);
            _settings.ReportFoliaPluginRuntimeFault(scene.ActivationId, $"GPU failure: {error.Message}", quarantined: true);
            DisposeActivePluginScene();
        }
    }
}
