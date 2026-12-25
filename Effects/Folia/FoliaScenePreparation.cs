using WinExSpectrumTest.Service;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using WinExSpectrumTest.Effects.Folia.Scripting;
using WinExSpectrumTest.Effects.Rayscape;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Service.FoliaPlugins;
using WinExSpectrumTest.Service.RayscapeScenes;

namespace WinExSpectrumTest.Effects.Folia;

internal readonly record struct FoliaSceneRequest(FoliaSong Song, string Family, int Weight,
    string Mode, string Background, float Width, float Height, float Scale, bool TemperaDecor = true, FoliaThemeSettings? Theme = null,
    string MachiScene = "auto", string? MachiIdleScene = null, string SubtitleFamily = LyricSubtitleLayout.DefaultFontFamily,
    int ImageEffectIndex = 0, bool PrepareBackgroundTransition = false, Vector3[]? WenflashPalette = null,
    FoliaPluginDefinition? Plugin = null, long PluginRevision = 0, long PluginPrepareRevision = 0,
    long PluginActivationId = 0, FoliaPluginParameterSnapshot? PluginParameters = null,
    RayscapeSceneDefinition? CommunityScene = null)
{
    internal bool IsCommunityPlugin => Plugin is not null;

    internal bool Matches(in FoliaSceneRequest other) => ReferenceEquals(Song, other.Song)
        && Family == other.Family && Weight == other.Weight && SubtitleFamily == other.SubtitleFamily
        && Mode == other.Mode && Background == other.Background
        && Width == other.Width && Height == other.Height && Scale == other.Scale
        && MatchesImageEffect(other)
        && MatchesPlugin(other)
        && (Mode != "machi" || MatchesMachiGeometry(other))
        && (Mode != "tempera" || TemperaDecor == other.TemperaDecor)
        && ReferenceEquals(WenflashPalette, other.WenflashPalette)
        && (Theme ?? FoliaThemeSettings.Default) == (other.Theme ?? FoliaThemeSettings.Default);

    internal bool MatchesPlugin(in FoliaSceneRequest other) =>
        Plugin?.Id == other.Plugin?.Id
        && PluginRevision == other.PluginRevision
        && PluginPrepareRevision == other.PluginPrepareRevision
        && PluginActivationId == other.PluginActivationId;

    internal bool MatchesImageEffect(in FoliaSceneRequest other) => Background != "nomand" || ImageEffectIndex == other.ImageEffectIndex;

    internal static bool SameText(FoliaSong a, FoliaSong b) => a.Title == b.Title && a.Artist == b.Artist
        && ReferenceEquals(a.Lines, b.Lines);

    internal bool MatchesPlanViewport(in FoliaSceneRequest other) => Plugin != null || other.Plugin != null
        ? Width == other.Width && Height == other.Height && Scale == other.Scale
        : Mode switch
        {
            "classic" or "cappella" or "claddagh" or "diorama" => true,
            "partita" => Height == other.Height || HasSamePartitaRows(Height, other.Height),
            "metaphor" or FoliaSettings.OverprintMode => Width == other.Width && Height == other.Height,
            _ => Width == other.Width && Height == other.Height && Scale == other.Scale
        };

    private static bool HasSamePartitaRows(float first, float second)
    {
        // Partita's planner only uses the height to decide how many rows it may split.
        // Include the JSON float round-trip interval near the JavaScript threshold.
        float lower = float.BitDecrement(Math.Min(first, second));
        float upper = float.BitIncrement(Math.Max(first, second));
        return Math.Max(1d, Math.Floor(lower * .65 / 100)) == Math.Max(1d, Math.Floor(upper * .65 / 100));
    }

    internal bool MatchesMachiGeometry(in FoliaSceneRequest other) =>
        MachiScene == other.MachiScene && MachiIdleScene == other.MachiIdleScene
        && ReferenceEquals(CommunityScene, other.CommunityScene);

    internal string ResolveMachiScene() => CommunityScene?.Id ?? MachiIdleScene ?? FoliaMachi.ResolveSceneId(MachiScene, Song);
}

/// <summary>Prepared off-thread, then transferred exclusively to the render worker. No GPU resources.</summary>
internal sealed class FoliaModePlan
{
    internal FoliaLumiere Lumiere { get; } = new();
    internal FoliaCadenza Cadenza { get; } = new();
    internal FoliaGlowWords GlowWords { get; } = new();
    internal FoliaPartita Partita { get; } = new();
    internal FoliaSonnet Sonnet { get; } = new();
    internal FoliaDiorama Diorama { get; } = new();
    internal FoliaFume Fume { get; } = new();
    internal FoliaPendolo Pendolo { get; } = new();
    internal FoliaTempera Tempera { get; } = new();
    internal FoliaMonet Monet { get; } = new();
    internal FoliaHanabi? Hanabi { get; }
    internal FoliaMetaphor? Metaphor { get; }
    internal FoliaNebbia? Nebbia { get; }
    internal WenflashLyricStage? Wenflash { get; }
    internal FoliaOverprint? Overprint { get; }
    internal FoliaMachi? Machi { get; }
    internal FoliaMachi.Plan? MachiPlan { get; }

    internal FoliaModePlan(FoliaTextAtlas atlas, in FoliaSceneRequest request, CancellationToken token, FoliaMachi? machi = null)
    {
        switch (request.Mode)
        {
            case "hanabi": Hanabi = new(atlas, request, token); break;
            case "metaphor": Metaphor = new(atlas, request, token); break;
            case "nebbia": Nebbia = new(atlas, request, token); break;
            case FoliaSettings.WenflashMode: Wenflash = new(atlas, request, token); break;
            case FoliaSettings.OverprintMode: Overprint = new(atlas, request, token); break;
            case "monet": Monet.Prepare(atlas, request, token); break;
            case "pendolo": Pendolo.Prepare(atlas, request.Width, request.Height, request.Scale, request.Family, request.Weight, token, request.Song.Palette); break;
            case "machi":
                string sceneId = request.ResolveMachiScene();
                Machi = machi ?? FoliaMachi.Load(sceneId, token);
                MachiPlan = FoliaMachi.Prepare(atlas, request.Song, sceneId, token, request.CommunityScene?.Manifest);
                break;
        }
        if (atlas.Lines.Length != 0)
            switch (request.Mode)
            {
                case "lumiere": Lumiere.Prepare(atlas, request.Width, request.Height, request.Scale, request.Family, request.Weight, token); break;
                case "cadenza": Cadenza.Prepare(atlas, request.Width, request.Height, request.Scale, request.Family, request.Weight, token); break;
                case "partita": Partita.Prepare(atlas, request.Width, request.Height, request.Scale, request.Family, request.Weight, token); break;
                case "tempera": Tempera.Prepare(atlas, request.Width, request.Height, request.Scale, request.Family, request.Weight, token, request.Song.Palette, request.TemperaDecor); break;
                case "fume": Fume.Prepare(atlas, request.Width, request.Height, request.Scale, request.Family, request.Weight, token); break;
                case "diorama": Diorama.Prepare(atlas, token, request.Song.Palette); break;
                case "sonnet": Sonnet.Prepare(atlas, request.Width, request.Height, request.Scale, request.Family, request.Weight, token); break;
            }
        token.ThrowIfCancellationRequested();
        if (atlas.Lines.Length != 0 && request.Mode is ("classic" or "partita" or "cappella"))
            GlowWords.Prepare(atlas, request.Mode, token);
        if (request.Mode == "cappella") _ = FoliaAssets.Emojis;
    }
}

internal sealed class FoliaPreparedScene(FoliaSceneRequest request, FoliaTextAtlas? atlas,
    FoliaModePlan? plan, Vector3[] colors, Exception? error = null, FoliaSong? renderedSong = null,
    FoliaPluginScene? pluginScene = null, FoliaPluginGpuPackage? pluginGpuPackage = null,
    RayscapeSceneRuntime? community = null) : IDisposable
{
    internal FoliaSceneRequest Request { get; } = request;
    internal FoliaTextAtlas? Atlas { get; } = atlas;
    internal FoliaModePlan? Plan { get; } = plan;
    internal Vector3[] Colors { get; } = colors;
    internal Exception? Error { get; } = error;
    internal FoliaSong Song { get; } = renderedSong ?? request.Song;
    private FoliaPluginScene? _pluginScene = pluginScene;
    private FoliaPluginGpuPackage? _pluginGpuPackage = pluginGpuPackage;
    private FoliaTextAtlas? _owner = atlas?.Retain();
    private RayscapeSceneRuntime? _community = community?.Retain();
    internal RayscapeSceneRuntime? Community => _community;
    internal RayscapeSceneRuntime? TakeCommunity() => Interlocked.Exchange(ref _community, null);

    internal FoliaPluginScene? PluginScene => Volatile.Read(ref _pluginScene);
    internal FoliaPluginScene? TakePluginScene() => Interlocked.Exchange(ref _pluginScene, null);
    internal FoliaPluginGpuPackage? TakePluginGpuPackage() => Interlocked.Exchange(ref _pluginGpuPackage, null);

    public void Dispose()
    {
        TakeCommunity()?.Dispose();
        var pluginScene = Interlocked.Exchange(ref _pluginScene, null);
        pluginScene?.Dispose();
        var pluginGpuPackage = Interlocked.Exchange(ref _pluginGpuPackage, null);
        pluginGpuPackage?.Dispose();
        Interlocked.Exchange(ref _owner, null)?.ReleaseLease();
    }
}

/// <summary>One cancellable preparation worker with a single latest request. Active render state is never mutated here.</summary>
internal sealed class FoliaScenePreparation : IDisposable
{
    private readonly FoliaCpuCacheLease _cacheLease = new();
    internal FoliaGlyphStore Store { get; }
    private readonly bool _ownsStore;
    private readonly Guid _probeWindowId;
    private readonly Func<FoliaSceneRequest, CancellationToken, FoliaPluginGpuPackage?>? _preparePipelines;
    internal FoliaScenePreparation(FoliaGlyphStore? store = null, Func<FoliaSceneRequest, CancellationToken, FoliaPluginGpuPackage?>? preparePipelines = null, Guid probeWindowId = default)
    {
        Store = store ?? new();
        _ownsStore = store == null;
        _preparePipelines = preparePipelines;
        _probeWindowId = probeWindowId == Guid.Empty ? Guid.NewGuid() : probeWindowId;
    }
    private readonly object _gate = new();
    private FoliaSceneRequest? _pending;
    private FoliaSceneRequest? _working;
    private FoliaPreparedScene? _ready;
    private readonly Queue<IDisposable> _retired = new();
    private CancellationTokenSource? _cancellation;
    private Task? _cancelCallbacks;
    private Task? _work;
    private bool _running, _stopped;
    private FoliaTextAtlas? _atlas;
    private FoliaSceneRequest _atlasRequest, _planRequest;
    private FoliaModePlan? _plan;
    private FoliaMachi? _machiGeometry;
    private RayscapeSceneRuntime? _community;
    private (byte[]? Pixels, int Width, int Height) _cover;
    private Vector3[] _colors = [];
    private readonly FoliaThemeResolver _themes = new();

    internal bool HasReady => Volatile.Read(ref _ready) != null;
    internal FoliaPreparedScene? TakeReady() => Interlocked.Exchange(ref _ready, null);
    internal FoliaMachi? MachiGeometry => Volatile.Read(ref _machiGeometry);

    internal void Request(in FoliaSceneRequest request)
    {
        lock (_gate)
        {
            if (_stopped) return;
            _pending = request;
            if (request.Mode != "machi" || request.CommunityScene != null || _machiGeometry != null &&
                _machiGeometry.SceneId != request.ResolveMachiScene())
                Volatile.Write(ref _machiGeometry, null);
            // Late album art must not cancel/restart expensive glyph preparation for the same text.
            if (_working is not { } working || !FoliaSceneRequest.SameText(working.Song, request.Song)
                || working.Family != request.Family || working.Weight != request.Weight || working.SubtitleFamily != request.SubtitleFamily || working.Mode != request.Mode
                || !working.MatchesPlugin(request)
                || !request.MatchesPlanViewport(working)
                || !request.MatchesImageEffect(working)
                || request.Mode == "machi" && !working.MatchesMachiGeometry(request)
                || working.Background != request.Background || working.Theme != request.Theme
                || request.Mode == "tempera" && working.TemperaDecor != request.TemperaDecor)
                CancelWorker();
            if (Interlocked.Exchange(ref _ready, null) is { } replaced)
                _retired.Enqueue(replaced);
            StartWorker();
        }
    }

    internal void Retire(IDisposable? resource)
    {
        if (resource == null) return;
        lock (_gate)
        {
            if (!_stopped)
            {
                _retired.Enqueue(resource);
                StartWorker();
                return;
            }
        }
        resource.Dispose();
    }

    // A token may have callbacks registered by Parallel.For. Mark cancellation now
    // and run its callbacks off the render thread.
    private void CancelWorker()
    {
        if (_cancellation is { IsCancellationRequested: false } cancellation)
            _cancelCallbacks = cancellation.CancelAsync();
    }

    // Called only under _gate. Final atlas leases can decommit pixels or wait for the
    // glyph store, so both pixel buffers and obsolete scenes retire on the CPU worker.
    private void StartWorker()
    {
        if (_running) return;
        _running = true;
        _work = Task.Run(RunWorker);
    }

    private void RunWorker()
    {
        while (true)
        {
            FoliaSceneRequest request = default;
            CancellationTokenSource? cancellation = null;
            IDisposable? retired;
            lock (_gate)
            {
                if (!_retired.TryDequeue(out retired))
                {
                    if (_stopped || _pending is not { } next)
                    {
                        _running = false;
                        return;
                    }
                    request = next;
                    _working = request;
                    _pending = null;
                    cancellation = _cancellation = new CancellationTokenSource();
                }
            }
            if (retired != null)
            {
                try { retired.Dispose(); }
                catch (Exception error) { AppLog.Caught(error); }
                continue;
            }
            var token = cancellation!.Token;
            var requested = request;
            FoliaPluginGpuPackage? pluginGpuPackage = null;
            try
            {
                // Requests already coalesce into _pending, and obsolete work is cancellable.
                // An isolated mode/background change must not pay a debounce interval.
                token.ThrowIfCancellationRequested();
                pluginGpuPackage = _preparePipelines?.Invoke(request, token);
                string? sceneId = request.Mode == "machi" ? request.ResolveMachiScene() : null;
                // Drop a superseded worker preview before decoding a third mesh.
                // The render worker owns an independent reference to its active plan.
                if (_plan?.Machi != null && (_plan.Machi.SceneId != sceneId ||
                    !ReferenceEquals(request.CommunityScene, _planRequest.CommunityScene)))
                    _plan = null;
                if (_community != null && (_community.Failed || !ReferenceEquals(_community.Definition, request.CommunityScene)))
                {
                    _community.Dispose();
                    _community = null;
                }
                FoliaMachi? machi = null;
                if (request.CommunityScene is { } definition)
                {
                    // Only publish an external scene together with its validated script and probe.
                    _community ??= RayscapeSceneRuntime.Prepare(definition, token);
                    machi = _community.Geometry;
                }
                else if (sceneId != null)
                {
                    machi = FoliaMachi.Load(sceneId, token);
                    // DXR can build its scene resources while this worker prepares the glyphs.
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        Volatile.Write(ref _machiGeometry, machi);
                    }
                }
                var theme = request.Theme ?? FoliaThemeSettings.Default;
                request = request with { Song = _themes.Resolve(request.Song, theme, token) };
                // Shared stages have no track text to rasterize before lyrics arrive,
                // except for Monet's own cover layout. Reuse the empty atlas across
                // those notifications instead of queuing title glyphs that never draw.
                var atlasRequest = request.Plugin == null && request.Song.Lines.Length == 0 && request.Mode is not
                    ("monet" or "machi" or "hanabi" or "metaphor" or "nebbia")
                    ? request with { Song = FoliaSong.Empty } : request;
                if (_atlas == null || _atlasRequest.Family != atlasRequest.Family || _atlasRequest.Weight != atlasRequest.Weight
                    || _atlasRequest.SubtitleFamily != atlasRequest.SubtitleFamily
                    || request.Mode == "machi" && !_atlas.HasMachiCard
                    || (request.Mode is "hanabi" or "metaphor") && _atlas.NativeDecor != request.Mode
                    || !FoliaSceneRequest.SameText(_atlasRequest.Song, atlasRequest.Song)
                    || !ReferenceEquals(_atlasRequest.Song.KeywordRanges, atlasRequest.Song.KeywordRanges))
                    ReplaceAtlas(CreateAtlas(atlasRequest, token), atlasRequest);
                FoliaPluginScene? pluginScene = null;
                if (request.Plugin is { } plugin)
                    pluginScene = PreparePluginScene(plugin, request, token);
                _atlasRequest = atlasRequest;
                if (_atlas.IsShared) Store.PrepareCpuTiles(_atlas.SharedGlyphs, token);
                if (request.Plugin != null)
                {
                    if (_plan == null || _planRequest.Plugin == null)
                        _plan = new FoliaModePlan(_atlas, request with { Mode = FoliaSettings.DefaultLyricMode }, token, machi);
                }
                else if (_plan == null || _planRequest.Mode != request.Mode || !request.MatchesPlanViewport(_planRequest)
                    || (request.Mode is "hanabi" or "metaphor" or "machi") && _planRequest.Song.Duration != request.Song.Duration
                    || (request.Mode is "tempera" or "pendolo" or "hanabi" or "metaphor" || request.Mode == "diorama" && request.Song.KeywordRanges.Length > 0)
                        && !ReferenceEquals(_planRequest.Song.Palette, request.Song.Palette)
                    || request.Mode == "machi" && (!_planRequest.MatchesMachiGeometry(request)
                        || !ReferenceEquals(_planRequest.Song.CoverRgba, request.Song.CoverRgba)
                        || !ReferenceEquals(_planRequest.Song.CoverColors, request.Song.CoverColors)
                        || _planRequest.Song.CoverWidth != request.Song.CoverWidth || _planRequest.Song.CoverHeight != request.Song.CoverHeight
                        || _planRequest.Song.IsLightTheme != request.Song.IsLightTheme || !ReferenceEquals(_planRequest.Song.Palette, request.Song.Palette))
                    || request.Mode == "tempera" && _planRequest.TemperaDecor != request.TemperaDecor
                    || request.Mode == FoliaSettings.WenflashMode
                        && (!FoliaSong.SameTrack(_planRequest.Song, request.Song)
                            || (request.WenflashPalette != null
                                ? !ReferenceEquals(_plan.Wenflash?.Palette, request.WenflashPalette)
                                : _planRequest.WenflashPalette != null || !FoliaSong.SameSourceCoverImage(_planRequest.Song, request.Song)))
                    || request.Mode == "monet" && (_planRequest.Song.CoverWidth > 0) != (request.Song.CoverWidth > 0))
                {
                    var plan = new FoliaModePlan(_atlas, request, token, machi);
                    token.ThrowIfCancellationRequested();
                    _plan = plan;
                }
                // These keys describe the retained atlas/plan, but need not retain a
                // superseded full-resolution cover after metadata-only scene updates.
                _planRequest = request;
                var cover = (request.Song.CoverRgba, request.Song.CoverWidth, request.Song.CoverHeight);
                if (request.Background == "latent" && _cover != cover)
                {
                    var colors = FoliaLatent.Extract(request.Song, token);
                    token.ThrowIfCancellationRequested();
                    _colors = colors;
                    _cover = cover;
                }
                if (request.Background != "latent")
                {
                    _cover = default;
                    _colors = [];
                }
                var result = new FoliaPreparedScene(requested, _atlas, _plan, _colors, renderedSong: request.Song,
                    pluginScene: pluginScene, pluginGpuPackage: pluginGpuPackage, community: _community);
                pluginGpuPackage = null;
                lock (_gate)
                    if (!_stopped && !token.IsCancellationRequested)
                        Interlocked.Exchange(ref _ready, result)?.Dispose();
                    else result.Dispose();
            }
            catch (Exception caughtException) when (token.IsCancellationRequested)
            {
                pluginGpuPackage?.Dispose();
                AppLog.Caught(caughtException);
            }
            catch (Exception error)
            {
                pluginGpuPackage?.Dispose();
                AppLog.Caught(error);
                // A loaded runtime means that a later host step (theme, glyphs or layout)
                // failed. Preserve that distinction without failing the live script.
                var loaded = ReferenceEquals(_community?.Definition, request.CommunityScene) ? _community : null;
                lock (_gate)
                    if (!_stopped && !token.IsCancellationRequested)
                        Interlocked.Exchange(ref _ready, new(requested, null, null, [], error, community: loaded))?.Dispose();
            }
            finally
            {
                Task? callbacks;
                lock (_gate)
                {
                    callbacks = _cancelCallbacks;
                    _cancelCallbacks = null;
                    _cancellation = null;
                    _working = null;
                }
                try { callbacks?.GetAwaiter().GetResult(); }
                catch (Exception error) { AppLog.Caught(error); }
                finally { cancellation.Dispose(); }
            }
        }
    }

    private FoliaTextAtlas CreateAtlas(in FoliaSceneRequest request, CancellationToken token, IReadOnlySet<string>? italics = null)
    {
        FoliaTextAtlas atlas;
        string nativeDecor = request.Mode is "hanabi" or "metaphor" ? request.Mode : "";
        try { atlas = new(request.Song, request.Family, request.Weight, token, italics != null, Store, italics,
            includeMachi: request.Mode == "machi", nativeDecor: nativeDecor,
            subtitleFamily: request.SubtitleFamily, subtitleWeight: LyricSubtitleLayout.DefaultFontWeight); }
        catch (Exception error) when (IsCapacityFailure(error))
        {
            AppLog.Caught(error);
            // A large live pair cannot evict the visible scene. Keep the private CPU
            // capacity fallback, with the same selected italic glyphs as the shared atlas.
            atlas = new(request.Song, request.Family, request.Weight, token, italics != null, italicCharacters: italics,
                includeMachi: request.Mode == "machi", nativeDecor: nativeDecor,
                subtitleFamily: request.SubtitleFamily, subtitleWeight: LyricSubtitleLayout.DefaultFontWeight);
        }
        if (token.IsCancellationRequested)
        {
            atlas.Dispose();
            token.ThrowIfCancellationRequested();
        }
        return atlas;
    }

    [MemberNotNull(nameof(_atlas))]
    private void ReplaceAtlas(FoliaTextAtlas atlas, in FoliaSceneRequest request)
    {
        var previous = _atlas;
        _atlas = atlas;
        _atlasRequest = request;
        _plan = null;
        previous?.Dispose();
    }

    private FoliaPluginScene PreparePluginScene(FoliaPluginDefinition plugin, in FoliaSceneRequest request, CancellationToken token)
    {
        var probeKey = $"{_probeWindowId:N}:{request.PluginActivationId}:{plugin.Revision}:{request.PluginPrepareRevision}";
        var probes = FoliaModePluginService.Shared.Probes;
        probes.BeginPrepareAsync(probeKey, _probeWindowId, plugin.Id, plugin.ContentHash).GetAwaiter().GetResult();

        var paramSnapshot = request.PluginParameters ?? FoliaPluginParameterSnapshot.Empty;
        var session = FoliaScriptSession.Create(plugin.BuildCapabilityFlags(), plugin.DefaultBloomStrength, out var createError);
        if (session is null)
        {
            probes.ReportFailure(probeKey, plugin.Id, plugin.ContentHash, createError?.Message ?? "CreateFailed", "prepare", quarantine: false);
            throw new InvalidOperationException(createError?.Message ?? "Failed to create FoliaScript session.");
        }

        try
        {
            token.ThrowIfCancellationRequested();
            int compileRc = session.Compile(plugin.ScriptBytes, plugin.EntryRelativePath, token);
            if (compileRc != FoliaScriptConstants.Ok)
                throw CreatePluginException(probes, probeKey, plugin, session.LastError, compileRc, "compile");

            Span<Vector4> palette = stackalloc Vector4[10];
            for (int i = 0; i < palette.Length; i++)
                palette[i] = new(request.Song.Palette[i % request.Song.Palette.Length], 1f);

            using (var initialArena = FoliaScriptSongArena.Build(
                request.Song, _atlas!, request.Width, request.Height, request.Scale, 0f, palette, paramSnapshot.Slots))
            {
                int prepareRc = session.Prepare(initialArena, token);
                if (prepareRc != FoliaScriptConstants.Ok)
                    throw CreatePluginException(probes, probeKey, plugin, session.LastError, prepareRc, "prepare");
            }

            if (plugin.Capabilities.NeedsItalicGlyphs && request.Song.Lines.Length > 0)
            {
                var required = session.GetItalicCharacters();
                token.ThrowIfCancellationRequested();
                if (required.Count > 0 && !_atlas!.HasItalicGlyphs(required))
                {
                    ReplaceAtlas(CreateAtlas(request, token, required), request);
                    using var finalArena = FoliaScriptSongArena.Build(
                        request.Song, _atlas!, request.Width, request.Height, request.Scale, 0f, palette, paramSnapshot.Slots);
                    int bindRc = session.BindFinalAtlas(finalArena);
                    if (bindRc != FoliaScriptConstants.Ok)
                        throw CreatePluginException(probes, probeKey, plugin, session.LastError, bindRc, "bind");
                }
            }

            var handoff = plugin.Capabilities.UsesLineHandoff ? new FoliaLineHandoff() : null;
            return new FoliaPluginScene(session, plugin, paramSnapshot, handoff, request.PluginActivationId, probeKey);
        }
        catch (OperationCanceledException)
        {
            probes.EndActivationCleanly(probeKey);
            session.Dispose();
            throw;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private static InvalidOperationException CreatePluginException(
        FoliaPluginProbeCoordinator probes,
        string probeKey,
        FoliaPluginDefinition plugin,
        FoliaScriptErrorInfo? error,
        int rc,
        string phase)
    {
        bool quarantine = rc is FoliaScriptConstants.ErrOom or FoliaScriptConstants.ErrTimeout or FoliaScriptConstants.ErrStackOverflow;
        string detail = error is null
            ? $"Plugin {phase} failed ({rc})."
            : error.Line > 0 ? $"{error.File}({error.Line},{error.Column}): {error.Message}" : $"{error.File}: {error.Message}";
        probes.ReportFailure(probeKey, plugin.Id, plugin.ContentHash, detail, phase, quarantine);
        return new InvalidOperationException(detail);
    }

    public void Dispose()
    {
        Task? work;
        lock (_gate)
        {
            _stopped = true;
            _pending = null;
            CancelWorker();
            work = _work;
        }
        // The owning render worker calls this after its frame barrier. CPU preparation never
        // dispatches to UI or waits for rendering, so joining here has no circular dependency.
        work?.GetAwaiter().GetResult();
        _machiGeometry = null;
        _community?.Dispose();
        _community = null;
        Interlocked.Exchange(ref _ready, null)?.Dispose();
        _atlas?.Dispose();
        _atlas = null;
        _plan = null;
        _cover = default;
        _themes.Clear();
        _colors = [];
        _atlasRequest = _planRequest = default;
        _work = null;
        if (_ownsStore) Store.Dispose();
        _cacheLease.Dispose();
    }

    private static bool IsCapacityFailure(Exception error)
    {
        if (error is FoliaAtlasCapacityException) return true;
        if (error is not AggregateException aggregate) return false;
        foreach (var inner in aggregate.InnerExceptions) if (!IsCapacityFailure(inner)) return false;
        return aggregate.InnerExceptions.Count > 0;
    }
}
