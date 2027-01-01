using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Vortice.Direct3D12;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    // Logical IDs are local to a graph. Slots identify stable SRVs on the render worker.
    // Encoding belongs to a resource version. A physical slot can be reused
    // first for independent channels and later for premultiplied image pixels.
    private readonly record struct Input(int Slot, WallpaperTargetSpec Spec, bool Original = false, bool Raw = false,
        Vector2 CaptureExtent = default)
    {
        internal int Width => Spec.Width;
        internal int Height => Spec.Height;
    }

    private sealed class TargetPool(WallpaperSceneGpuEffect owner, ID3D12Device device)
    {
        internal const int Capacity = WallpaperTargetPool.Capacity;
        private readonly WallpaperTargetPool _placement = new(owner._source!.TargetPlan, owner._source.Expanded);
        private readonly List<Target> _entries = [];
        private readonly Dictionary<int, History> _persistent = [];
        private readonly Dictionary<int, (Target Target, int Token)> _exports = [];
        internal int DrawIndex { get; set; }
        internal bool Complete => _placement.Complete;
        internal void BeginLayer(int index) => _placement.BeginLayer(index);

        internal Target Rent(WallpaperTargetSpec spec, int lastRead)
        {
            int slot = _placement.Rent(spec, DrawIndex, lastRead);
            return Resolve(slot, spec);
        }

        internal Target RentCaptureArea(WallpaperTargetSpec spec, out Vector2 extent)
        {
            int slot = _placement.RentCaptureArea(spec.Width, spec.Height, DrawIndex, out extent);
            if ((uint)slot >= (uint)_entries.Count) throw new InvalidDataException("Missing capture storage.");
            // Only this draw's viewport and scissor use the logical rectangle.
            return _entries[slot] with { Spec = spec };
        }

        internal Target? TryRentTemplate(WallpaperTargetSpec spec)
        {
            int slot = _placement.Rent(spec, DrawIndex, DrawIndex + 1);
            if (slot < 0) return null;
            DrawIndex += 2;
            return Resolve(slot, spec);
        }

        internal Target ReserveHistory(int width, int height) =>
            Resolve(_placement.ReserveHistory(width, height), new(width, height));

        internal Target Publish(int id, WallpaperTargetSpec spec, out int token)
        {
            var target = Resolve(_placement.Rent(spec, int.MinValue, int.MaxValue), spec);
            token = _exports.Count + 1;
            if (token > 128 || !_exports.TryAdd(id, (target, token)))
                throw new InvalidDataException("Invalid layer output.");
            return target;
        }

        internal Input ReadLayer(int id, ref int link)
        {
            if (!_exports.TryGetValue(id, out var source) || link != 0 && link != -source.Token)
                throw new InvalidDataException("Invalid layer input.");
            link = -source.Token;
            return new(source.Target.Slot, source.Target.Spec);
        }

        internal Feedback ReserveFeedback(in WallpaperFeedback item, int width, int height)
        {
            if (!item.Initial.TryResolve(width, height, out var spec))
                throw new InvalidDataException("Invalid persistent texture.");
            int slot = _placement.ReserveFeedback(item, spec);
            if (!_persistent.TryGetValue(slot, out var history))
            {
                history = new(Resolve(slot, spec), true, item.Initial.Clear ?? default);
                _persistent.Add(slot, history);
                (owner._histories ??= []).Add(history);
            }
            Target? snapshot = item.InitialSource == null ? null :
                Resolve(_placement.Rent(spec, int.MinValue, int.MaxValue), spec);
            return new(history, snapshot);
        }

        private Target Resolve(int slot, WallpaperTargetSpec spec)
        {
            if (slot < 0) throw new InvalidDataException("Render target budget exceeded.");
            // One resource and descriptor pair per exact-size logical slot.
            if (slot == _entries.Count) _entries.Add(owner.CreateTarget(device, slot, spec));
            return _entries[slot] with { Spec = spec };
        }
    }

    // Intermediate work is bounded in source texels by the loader. A terminal
    // kernel runs in LayerPS, at the physical render resolution instead. Choose
    // its complete graph or a safe alternative only when the projection changes.
    private const long TerminalSampleLimit = 64L * 1024 * 1024;

    private sealed class ProjectedFilter(Pass[] fallback, bool dynamicScale, int samples)
    {
        internal Pass[] Fallback => PrefixUnavailable ? NativePrefix : fallback;
        internal Pass[] NativePrefix = [];
        internal readonly bool DynamicScale = dynamicScale;
        internal readonly int Samples = samples;
        internal bool Optional;
        internal bool RestorePrefix;
        internal bool KeepOriginal;
        internal bool Additional;
        internal bool LateCapture;
        internal int CapturePrefixReads;
        internal ExtraCost? ExpandedReads;
        internal CapturePlan? LocalCapture;
        internal int HeightReads;
        internal bool FixedGaussian;
        internal bool CaptureThisFrame;
        internal long MeasuredReads;
        internal bool ProgramRetry;
        internal bool OverBudget;
        internal long Reserved;
        internal int DepthSteps, InterpolatedSteps, Probes;
        internal bool NativeReplacement;
        internal int? ProjectedReads;
        internal int PrefixSamples;
        internal bool PrefixUnavailable;
        internal long ProjectedArea;
        internal EffectGate? Terminal;
        internal WallpaperTextBlock InitialText;
        internal Vector2 LogicalTextSize;
        internal WallpaperQuadRotation? TextRotation;
        internal bool PreciseTextBlur;
        internal ID3D12PipelineState? PairedGaussian;
        internal Pass[]? PairedFallback;
    }

    // A bypass starts at the first draw, before any scratch slot in this
    // segment could overwrite its input. No internal version escapes the graph.
    private sealed class EffectGate(WallpaperScript visible, int length, Pass bypass)
    {
        internal readonly int Length = length;
        internal readonly Pass Bypass = bypass;
        internal bool Hidden(WallpaperScriptPlayer? scripts) =>
            !(scripts?.HasResult(visible) == true ? scripts[visible] : visible.Initial).Truth;
    }

    internal readonly record struct FilterBudget(long ProjectedPixels, int OmittedGraphs, int OmittedLayers)
    {
        internal int ApproximateGraphs { get; init; }
        internal long BorrowedSamples { get; init; }
        internal long ExtraSamples { get; init; }
        internal long ExtraVariableSamples { get; init; }
        internal long HeightSamples { get; init; }
        internal bool ChargeTextLocally { get; init; }
    }
    internal FilterBudget TerminalFilters { get; private set; }
    private FilterBudget _viewportFilters;
    private long _spareLocalReads;
    private int _kernelReads;
    internal bool ExpandedBudget { get; set; }
    internal WallpaperSceneCapacity ReadCapacity { get; set; } = WallpaperSceneCapacity.Standard;
    private (long Total, long Variable) _upgradeLimit;

    private long _projectionLimit;
    private int _textReads;
    private bool _allTextHasLocalPlan;
    private bool _measureProjection;
    private long _lightReserve;

    // Reserve the full template allowance once. Dynamic clones cannot use
    // other local surfaces, and reordering visits each static draw at most once.
    private void FinishLocalBudget()
    {
        if (Array.Exists(_metrics, static t => t.Scratch > 0))
            _spareLocalReads -= WallpaperScene.TemplatePixelLimit;
        // PlanTextSamples may borrow for a live string. Keep that entire
        // allowance separate even if the current string happens to be small.
        _spareLocalReads -= _textLocalLimit;
        if (_spareLocalReads < 0 || NativeSubstitutions != 0 || UnavailableLayers != 0 || NativePlanSelected)
            _spareLocalReads = 0;
        _textReads = 0;
        _allTextHasLocalPlan = _textLocalLimit > 0;
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            if (layer.Lighting != null) _spareLocalReads = 0;
            if (layer.Text == null || layer.Filter == null) continue;
            _textReads += layer.Filter.Samples;
            _allTextHasLocalPlan &= layer.Filter.PreciseTextBlur;
        }
    }

    private void SelectTerminalFilters(int width, int height)
    {
        ReserveTerminals(width, height);
        // A later layer may depend on a viewport-sized capture. Protect its
        // complete cost against earlier optional improvements, even when a
        // script reorders the layers or reveals it on the next frame.
        TerminalFilters = _viewportFilters = _viewportFilters with
        {
            ExtraSamples = _kernelReads,
            ExtraVariableSamples = _kernelReads
        };
        long total = ReadCapacity.ExtraReads - _kernelReads;
        long variable = ReadCapacity.VariableReads - _kernelReads;
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            if (layer.Filter is not { } filter) continue;
            if (filter.ExpandedReads is { } cost)
            {
                long terminal = (long)width * height * filter.Samples;
                total -= cost.Local + terminal;
                variable -= cost.Variable + (cost.NativeTerminal ? 0 : terminal);
            }
            else if (filter is { OverBudget: true, Fallback.Length: 0 } &&
                (filter.LateCapture || filter.Samples > 8))
            {
                long reads = filter.CapturePrefixReads + filter.ProjectedArea * filter.Samples;
                total -= reads;
                if (!filter.FixedGaussian) variable -= reads;
            }
        }
        _upgradeLimit = (total, variable);
    }

    private void ReserveTerminals(int width, int height)
    {
        _measureProjection = false;
        long used = 0;
        int omitted = 0, skipped = 0, late = 0;
        bool skinNeedsHeadroom = false;
        double sx = (double)width / _width, sy = (double)height / _height;
        double scale = _fit ? Math.Min(sx, sy) : Math.Max(sx, sy);
        // Reserve the existing terminal chain first. A newly compiled,
        // high-cost recurrence may consume only the remaining capacity.
        for (int priority = 0; priority < 4; priority++)
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            if (layer.Text != null || layer.Filter is not { ExpandedReads: null } filter ||
                (filter.ProgramRetry ? 3 : filter.Additional ? 2 : filter.Optional ? 1 : 0) != priority) continue;
            // A pixel square projected onto either local axis spans at most sqrt(2)
            // pixels. Two pixels of padding cover rotation and subpixel rounding.
            // A scripted size can change each frame, so reserve the whole viewport.
            double projectedScale = layer.Fullscreen ? scale : scale * _zoom;
            // An orthographic shake only translates the viewport. It does
            // not enlarge the projected bounds reserved for a static layer.
            bool spatial = layer.Layout?.Pose.CanTilt == true || _sceneCamera.IsPerspective || _cameraRig != null;
            if (layer.Plane.Enabled && !filter.DynamicScale && !spatial)
                projectedScale *= layer.Plane.Factor(_fit ? _height : height / scale);
            double h = Math.Abs(layer.Height) * projectedScale;
            double w = Math.Abs(layer.Width) * projectedScale + Math.Abs(layer.Shear) * h;
            double screen = (double)width * height;
            double pixels = filter.DynamicScale ? screen :
                Math.Min(screen, (Math.Ceiling(w) + 2) * (Math.Ceiling(h) + 2));
            if (spatial)
            {
                pixels = screen;
                if (!_sceneCamera.IsPerspective && _cameraRig == null && layer.Layout is { Pose.Dynamic: false } layout)
                {
                    var pose = layout.Pose.Evaluate(null);
                    var quad = WallpaperProjectedQuad.Create(pose.World, layout.Width, layout.Height, layout.Anchor,
                        layer.Plane.Enabled ? _overrideCamera : _sceneCamera);
                    if (quad.Valid) pixels = quad.PixelBound(width, height);
                }
            }
            if (layer.QuadOffset >= 0 || layer.Canvas != null) pixels = screen;
            filter.Probes = 0;
            filter.ProjectedArea = (filter.DynamicScale || w > 0 && h > 0) && double.IsFinite(w) && double.IsFinite(h) &&
                pixels > 0 && pixels <= TerminalSampleLimit ? (long)pixels : 0;
            pixels *= filter.ProjectedReads == null ? filter.Samples : filter.PrefixSamples;
            filter.OverBudget = filter.LateCapture || filter.KeepOriginal || filter.ProjectedArea == 0 ||
                pixels > TerminalSampleLimit - used;
            filter.Reserved = filter.OverBudget ? 0 : (long)pixels;
            filter.PrefixUnavailable = filter.OverBudget && filter.ProjectedReads != null && filter.PrefixSamples != 0;
            if (!filter.OverBudget)
            {
                used += filter.Reserved;
                skinNeedsHeadroom |= layer.Skin != null;
                if (filter.ProjectedReads != null)
                {
                    filter.OverBudget = true;
                    omitted++;
                }
            }
            else if (filter.LateCapture) late++;
            else if (filter.Fallback.Length == 0) skipped++;
            else omitted++;
        }
        // Preserve every admitted exact filter. Only a terminal passthrough
        // can spend the remaining budget on a lower sample count. Recompute
        // from scratch on every projection change, including a return to 1:1.
        // Folded skins can still claim additional samples at frame time.
        if (skinNeedsHeadroom)
        {
            _projectionLimit = 0;
            TerminalFilters = _viewportFilters = new(used, omitted, skipped + late);
            return;
        }
        if (omitted != 0 && TryReserveHeightLayers()) return;
        int approximate = 0;
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            if (layer.Filter is not { Optional: true, OverBudget: true, DepthSteps: > 0 } filter) continue;
            int probes = WallpaperDialectHlsl.DepthProbes(filter.DepthSteps, filter.Samples,
                filter.ProjectedArea, TerminalSampleLimit - used);
            if (probes == 0) continue;
            filter.Probes = probes;
            filter.Reserved = filter.ProjectedArea * (filter.Samples - filter.DepthSteps + probes);
            filter.OverBudget = false;
            used += filter.Reserved;
            omitted--;
            approximate++;
        }
        // A new material or masked traversal cannot evict even a reduced
        // existing traversal. Spend only spare capacity, for the full draw.
        for (int priority = 0; priority < 2; priority++)
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            if (layer.Filter is not { KeepOriginal: true, ProjectedArea: > 0 } filter ||
                filter.NativeReplacement != (priority == 1)) continue;
            long cost = filter.ProjectedArea * filter.Samples;
            if (cost > TerminalSampleLimit - used) continue;
            filter.OverBudget = false;
            filter.Reserved = cost;
            used += cost;
            omitted--;
        }
        long borrowed = 0;
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            // Keep the old terminal's reservation until every earlier
            // priority has succeeded. A full sequence replaces, never runs
            // alongside, that terminal. Local surfaces keep their full size.
            if (layer.Filter is not { ProjectedReads: int reads, ProjectedArea: > 0,
                PrefixUnavailable: false } filter) continue;
            long cost = reads + filter.ProjectedArea * filter.Samples;
            if (cost > TerminalSampleLimit - used + filter.Reserved) continue;
            used += cost - filter.Reserved;
            filter.Reserved = cost;
            filter.OverBudget = false;
            omitted--;
        }
        if (omitted != 0 && CanTransferLocalSamples())
        {
            // First try to displace every raw image at least once. Then
            // refine each ray in turn. The exact high-priority images above
            // remain untouched regardless of resolution and layer order.
            long remaining = TerminalSampleLimit - used + WallpaperScene.LocalSampleLimit;
            for (int probes = 1; probes <= 4; probes++)
            foreach (ref readonly var layer in _layers.AsSpan())
            {
                var filter = layer.Filter!;
                if (filter.ProjectedArea == 0 || (probes == 1 ? !filter.OverBudget : filter.Probes != 1 - probes))
                    continue;
                // The fast path skips the entire N-step loop and previous
                // hit fetch. Initial height, source and all prelude reads
                // are still charged. Later iterations add one height fetch.
                int reads = probes == 1 ? filter.Samples - filter.InterpolatedSteps - 1 : 1;
                long cost = filter.ProjectedArea * reads;
                if (cost > remaining) continue;
                remaining -= cost;
                filter.Probes = -probes;
                filter.Reserved += cost;
                if (probes != 1) continue;
                filter.OverBudget = false;
                omitted--;
                approximate++;
            }
            borrowed = Math.Max(0, WallpaperScene.LocalSampleLimit - remaining);
            used = TerminalSampleLimit + WallpaperScene.LocalSampleLimit - remaining - borrowed;
        }
        // Text reserves its projected coverage while drawing. Preserve its
        // previous headroom even if no text is visible on this frame.
        long text = (long)width * height * _textReads;
        _projectionLimit = Math.Max(used, TerminalSampleLimit - text);
        bool hasLighting = Array.Exists(_layers, static l => l.Lighting != null);
        if (hasLighting) _projectionLimit = used;
        if ((skipped != 0 || omitted != 0) && borrowed == 0 && _spareLocalReads > 0)
        {
            // Preserve every previous exact/approximate reservation. Restore
            // complete missing layers before upgrading a native substitute.
            for (int priority = 0; priority < 4; priority++)
            foreach (ref readonly var layer in _layers.AsSpan())
            {
                if (layer.Filter is not { OverBudget: true, ProjectedArea: > 0, ProjectedReads: null, LateCapture: false } filter ||
                    (filter.ProgramRetry ? 3 : filter.Fallback.Length == 0 ? 0 : filter.NativeReplacement ? 2 : 1) != priority ||
                    layer.Skin != null) continue;
                long cost = filter.ProjectedArea * filter.Samples;
                if (cost > _projectionLimit - used + _spareLocalReads) continue;
                used += cost;
                filter.Reserved = cost;
                filter.OverBudget = false;
                if (filter.Fallback.Length == 0) skipped--;
                else omitted--;
            }
            borrowed = Math.Max(0, used - _projectionLimit);
            used -= borrowed;
        }
        // Do not take headroom from a later drawable that can still recover
        // at frame time. The local remainder already excludes text and templates.
        if (late > 0 && skipped == 0 && omitted == 0 && borrowed == 0)
        {
            foreach (ref readonly var layer in _layers.AsSpan())
            {
                if (layer.Filter is not { LateCapture: true, ProjectedArea: > 0, CapturePrefixReads: 0 } filter) continue;
                long cost = filter.ProjectedArea * filter.Samples;
                if (cost > _projectionLimit - used + _spareLocalReads) continue;
                used += cost;
                filter.Reserved = cost;
                filter.OverBudget = false;
                late--;
            }
            // Prefer exact new captures before the existing four-probe
            // interpolated height estimate. Its initial height and final
            // source read remain charged at full projected resolution.
            if (late > 0)
            foreach (ref readonly var layer in _layers.AsSpan())
            {
                if (layer.Filter is not { LateCapture: true, OverBudget: true, ProjectedArea: > 0,
                    InterpolatedSteps: > 0 } filter) continue;
                long cost = filter.ProjectedArea * (filter.Samples - filter.InterpolatedSteps + 2);
                if (cost > _projectionLimit - used + _spareLocalReads) continue;
                used += cost;
                filter.Reserved = cost;
                filter.Probes = -4;
                filter.OverBudget = false;
                late--;
            }
            borrowed = Math.Max(0, used - _projectionLimit);
            used -= borrowed;
        }
        TerminalFilters = _viewportFilters = new(used, omitted, skipped + late)
            { ApproximateGraphs = approximate, BorrowedSamples = borrowed };
        // Reprice only complete terminals without a separately reserved prefix.
        // The resolved draw list visits each static layer at most once.
        // Template work is reserved separately and cannot hold a filter.
        if ((late == 0 && (!hasLighting || skipped != 0 || omitted != 0)) || _canvasOrder != null ||
            Array.Exists(_templates, static t => t.Filter != null || t.Lighting != null)) return;
        _lightReserve = 0;
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            if (layer.Filter?.ExpandedReads != null)
            {
                if (late == 0) return;
                continue;
            }
            if (layer.Link != 0 || layer.Canvas != null || layer.IsGroup || layer.Skin != null ||
                layer.Filter != null && (layer.Emitter != null || layer.Video != null) ||
                layer.Filter is { OverBudget: true } pending && (pending.Reserved != 0 ||
                    pending.Terminal != null || pending.ProjectedReads != null || pending.ProjectedArea == 0)) return;
            if (layer.Lighting is not { } light) continue;
            if (light.State != null) _lightReserve += (long)width * height * light.Cost;
            foreach (ref readonly var pass in layer.Passes.AsSpan())
                if (pass.Dialect is { LightingOffset: >= 0 } && pass.Output is { } output)
                    _lightReserve += (long)output.Spec.Width * output.Spec.Height * light.Cost;
        }
        // A scripted icon is initially priced like a full screen. Only take
        // another pass for lighting if that estimate would suppress a light.
        _measureProjection = late > 0 || _lightReserve <= TerminalSampleLimit && _lightReserve > TerminalSampleLimit - used;
    }

    private bool ReserveFrameCaptures(int draws, long used, long text)
    {
        if (_viewportFilters is { OmittedLayers: 0, OmittedGraphs: 0 })
        {
            // No missing capture. Keep the existing order and every filter,
            // including text drawn before a lit image after a script reorder.
            // A precise blur has its own independently admitted local reads.
            long available = TerminalSampleLimit - _lightReserve - used;
            if (available < 0 || used < 0) return false;
            if (text > available && (!_allTextHasLocalPlan || text > _textLocalLimit)) return false;
            TerminalFilters = _viewportFilters with { ProjectedPixels = used, ChargeTextLocally = text > available };
            return true;
        }
        long limit = TerminalSampleLimit - _lightReserve - text;
        int added = 0, restored = 0;
        // Never spend an existing terminal's last chance to recover. If
        // they cannot all run, fall back to ordinary per-draw arbitration.
        if (limit < 0 || used > limit + _spareLocalReads) return false;
        // Keep ordinary captures ahead of a chain that also needs a local
        // convolution. It can run only when the entire chain fits this frame.
        bool hasPrefix = false;
        for (int priority = 0; priority == 0 || priority == 1 && hasPrefix; priority++)
        for (int i = 0; i < draws; i++)
        {
            int index = _order?.Draws[i] ?? i;
            if (index < 0 || _layers[index].Filter is not { OverBudget: true, MeasuredReads: > 0 } filter)
                continue;
            hasPrefix |= filter.CapturePrefixReads != 0;
            if ((filter.CapturePrefixReads != 0) != (priority == 1)) continue;
            long cost = filter.LateCapture ? filter.MeasuredReads : 0;
            filter.CaptureThisFrame = cost <= limit - used + _spareLocalReads;
            if (!filter.CaptureThisFrame) continue;
            used += cost;
            if (filter.Fallback.Length == 0) added++;
            else restored++;
        }
        if (added == 0 && restored == 0) return false;
        long borrowed = Math.Max(0, used - limit);
        TerminalFilters = _viewportFilters with
        {
            ProjectedPixels = used - borrowed,
            BorrowedSamples = borrowed,
            OmittedLayers = _viewportFilters.OmittedLayers - added,
            OmittedGraphs = _viewportFilters.OmittedGraphs - restored
        };
        return true;
    }

    // Each static layer is visited once. Keep every later draw's reservation
    // intact, including when a folded skin needs more than its source rectangle.
    private bool TryAdjustProjection(ProjectedFilter filter, long pixels, ref long frameReads, bool pairedGaussian = false)
    {
        if (filter.LateCapture || filter.ProjectedArea == 0 || filter.Probes != 0 || filter.RestorePrefix || filter.ProjectedReads != null ||
            filter.Terminal?.Hidden(_scripts) == true) return false;
        long cost = pixels * (pairedGaussian ? 5 : filter.Samples);
        var budget = TerminalFilters;
        long used = frameReads + cost - filter.Reserved;
        if (used > _projectionLimit + _spareLocalReads) return false;
        frameReads = used;
        // A dynamic text draw between two images may claim all remaining
        // viewport reads. Never expose temporary savings to another consumer.
        if (filter.OverBudget)
            budget = filter.Fallback.Length == 0
                ? budget with { OmittedLayers = budget.OmittedLayers - 1 }
                : budget with { OmittedGraphs = budget.OmittedGraphs - 1 };
        else if (cost <= filter.Reserved) return true;
        TerminalFilters = budget with
        {
            ProjectedPixels = Math.Max(_viewportFilters.ProjectedPixels, Math.Min(_projectionLimit, used)),
            BorrowedSamples = Math.Max(0, used - _projectionLimit)
        };
        return true;
    }

    // A frame consisting solely of independent, direct image traversals
    // cannot issue a local draw, template, capture, mesh, text or lighting
    // pass. Its reserved local sample pool is provably idle. Check the
    // actual bound draws after all device fallbacks, not source declarations.
    private bool CanTransferLocalSamples()
    {
        if (_order != null || _templates.Length != 0 || _meshes != null ||
            _scratch.Count != 0 || _scripts != null || _cameraRig != null || _cameraTrack != null) return false;
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            if (layer is not { Passes: [{ Output: null, Dialect: not null, Gate: null }], Skin: null,
                Lighting: null, Emitter: null, Text: null, QuadOffset: < 0, ImageDepth: null,
                Filter: { InterpolatedSteps: > 0, Optional: true, KeepOriginal: false, Fallback.Length: 1 } })
                return false;
        }
        return true;
    }

    // Count actual bilinear reads in Gaussian / CombineBlur, not kernel width.
    private static int TerminalSamples(WallpaperPass operation, in Pass draw)
    {
        if (operation is WallpaperDialect program) return program.Samples + (program.TerminalMask ? 1 : 0);
        if (operation is WallpaperLayerMix) return 3;
        if (draw.Effect.X == 16) return 4;
        int taps = draw.Effect.Z switch { 2 => 3, 1 => 4, _ => 7 };
        return draw.Effect.X == 15 ? taps + 1 + (draw.Effect.W == 0 ? 0 : 1) : taps;
    }

    // Only stateless complete chains can be suspended as a unit. Charge the
    // actual kernel bound on every local surface, including native blur taps
    // and the initial capture. Terminal coverage is charged at draw time.
    private readonly record struct ExtraCost(long Local, long Variable, bool NativeTerminal);
    private sealed record ImageOption(Pass[] Draws, ExtraCost Cost, int Samples, int HeightReads);

    private ExtraCost ExpandedReads(WallpaperLayer layer, Pass[] draws)
    {
        long total = 0;
        long variable = 0;
        bool fixedTerminal = false;
        int index = 0;
        if (layer.MaterializeSource)
        {
            if (draws.Length < 2 || draws[0].Output is not { } capture)
                throw new InvalidDataException("Missing optional layer source.");
            total = (long)capture.Spec.Width * capture.Spec.Height;
            index++;
        }
        foreach (var pass in layer.Passes)
        {
            if (pass.Graph is not { History: null, Feedback.Length: 0, CommitCount: 0 } graph)
                throw new InvalidDataException("Persistent optional layer.");
            for (int i = 0; i < graph.Steps.Length; i++, index++)
            {
                var operation = pass is WallpaperSequence sequence ? sequence.Operators[i] : pass;
                int reads = WallpaperSceneCapacity.Reads(operation, graph.Steps[i]);
                if (index >= draws.Length || reads < 0)
                    throw new InvalidDataException("Unpriced optional kernel.");
                ref readonly var draw = ref draws[index];
                bool variableCost = WallpaperSceneCapacity.VariableCost(operation, graph.Steps[i]);
                if (draw.Output is not { } output)
                {
                    fixedTerminal = !variableCost;
                    continue;
                }
                if (WallpaperSceneCapacity.AlreadyLocal(layer, pass, i)) continue;
                long cost = (long)output.Spec.Width * output.Spec.Height * reads;
                total += cost;
                if (variableCost) variable += cost;
            }
        }
        if (index != draws.Length || total > ReadCapacity.ExtraReads ||
            variable > ReadCapacity.VariableReads)
            throw new InvalidDataException("Optional local sample budget exceeded.");
        return new(total, variable, fixedTerminal || draws[^1].Dialect == null);
    }

    // One hard ceiling for all added reads, with a separate lower ceiling
    // for translated shaders, including their projected terminal draws.
    private bool SpendExtra(long reads, long variable)
    {
        var budget = TerminalFilters;
        if (!ExpandedBudget || reads <= 0 || reads > ReadCapacity.ExtraReads - budget.ExtraSamples ||
            variable < 0 || variable > ReadCapacity.VariableReads - budget.ExtraVariableSamples)
            return false;
        TerminalFilters = budget with
        {
            ExtraSamples = budget.ExtraSamples + reads,
            ExtraVariableSamples = budget.ExtraVariableSamples + variable
        };
        return true;
    }

    private bool SpendExtra(long reads) => SpendExtra(reads, reads);

    private bool TryUpgrade(ref (long Total, long Variable) remaining, long reads, long variable)
    {
        if (reads > remaining.Total || variable > remaining.Variable || !SpendExtra(reads, variable))
            return false;
        remaining.Total -= reads;
        remaining.Variable -= variable;
        return true;
    }

    private bool SpendLayer(ExtraCost cost, long terminal, bool last)
    {
        long variable = cost.Variable + (cost.NativeTerminal ? 0 : terminal);
        if (SpendExtra(cost.Local + terminal, variable)) return true;
        // Only a final draw has no remaining consumers. It may charge the
        // terminal shortfall to the ordinary viewport, never the prefix or
        // borrowed local credits. Keep the original projection reservations.
        var budget = TerminalFilters;
        if (!last || !ExpandedBudget || budget.BorrowedSamples != 0) return false;
        long ceiling = Math.Min(_projectionLimit,
            TerminalSampleLimit - AdditionalSkinSamples - _lightingSamples - TextFilterSamples);
        long charge = Math.Max(variable - ReadCapacity.VariableReads + budget.ExtraVariableSamples,
            cost.Local + terminal - ReadCapacity.ExtraReads + budget.ExtraSamples);
        if (charge <= 0 || charge > terminal || charge > ceiling - budget.ProjectedPixels ||
            !SpendExtra(cost.Local + terminal - charge, variable - (cost.NativeTerminal ? 0 : charge))) return false;
        TerminalFilters = TerminalFilters with { ProjectedPixels = budget.ProjectedPixels + charge };
        return true;
    }

    private static int TextTerminalSamples(WallpaperPass operation, in Pass draw)
    {
        if (operation is WallpaperDialect) return TerminalSamples(operation, draw);
        // SampleLayer reads Secondary before the native animation branches,
        // even for a constant weight. Each Advect call reads two image taps.
        int phase = draw.Effect.W == 0 ? 0 : 1;
        int mask = draw.Effect.Z == 0 ? 0 : 1;
        int reads = operation switch
        {
            WallpaperTextShadow => WallpaperTextShadow.Reads,
            WallpaperSample or WallpaperGlitterPrepare => 1,
            WallpaperBlur => TerminalSamples(operation, draw),
            WallpaperGodRays or WallpaperTint or WallpaperIris => 2,
            WallpaperWaves => 2 + phase,
            WallpaperShake => 2 + phase + (draw.Low.Y == 0 ? 0 : 2),
            WallpaperOpacity => 2 + phase + (draw.Motion.Y == 0 ? 0 : 1),
            WallpaperPulse => 2 + (draw.Motion.X > 0 ? 1 : 0),
            WallpaperFlow => 7,
            WallpaperRipple => 4,
            WallpaperFoliage or WallpaperSpin => 3,
            WallpaperBlend => 2 + mask + phase,
            WallpaperGlitterCombine => 2 + mask,
            _ => throw new InvalidDataException("Unsupported terminal text operation.")
        };
        return reads + (draw.TerminalMask ? 1 : 0);
    }

    private ProjectedFilter PrepareFilter(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded,
        WallpaperLayer layer, WallpaperPass pass, Input input, int prefixLength, float aspect, int samples)
    {
        // Never expose a partial composite, history update, alpha mask or cutout.
        // For plain smoothing, display the complete upstream chain at its own UV.
        Pass[] fallback = [];
        bool colorFilter = WallpaperScene.ProjectedColorFilter(layer, pass, layer.Passes.Length == 1);
        int? projectedReads = (pass as WallpaperSequence)?.ProjectedReads;
        int capturePrefix = 0;
        if (layer.ProjectedCapture && projectedReads != null)
        {
            if (pass is not WallpaperSequence { Operators: [WallpaperDialect first, WallpaperDialect],
                    Graph: { Steps: [var local, _] } graph } ||
                !graph.Resources[local.Output].TryResolve(layer.EffectWidth, layer.EffectHeight, out var spec) ||
                projectedReads <= 0 || projectedReads != (long)spec.Width * spec.Height * first.Samples)
                throw new InvalidDataException("Invalid projected capture cost.");
            capturePrefix = projectedReads.Value;
            // This capture has no standalone prefix to restore on overflow.
            projectedReads = null;
        }
        bool projected = projectedReads != null || colorFilter ||
            WallpaperScene.ProjectedRecurrence(layer, pass, layer.Passes.Length == 1);
        bool original = layer is { Passes.Length: 1, Source: WallpaperLayerSource.Image, Skin: null, Rig: null,
                Particle: null, Text: null, Lighting: null, Quad: null } &&
            pass is WallpaperDialect { CanDrawBaseImage: true, Visibility: null, Mask: null,
                TerminalMask: false, OpacityMask: null, Graph: { Feedback.Length: 0, History: null, Steps.Length: 1 } };
        bool replacement = pass is WallpaperDialect { ReplacesNativeKernel: true, NativeFallback: not null };
        if (replacement)
        {
            var native = ((WallpaperDialect)pass).NativeFallback!;
            fallback = new Pass[prefixLength + 1];
            fallback[^1] = BuildPass(device, loaded, input.Slot, native, null, aspect) with
            {
                ReadOriginal = input.Original,
                TargetPipeline = DrawState(device, layer.Skin != null ? Pipeline.EffectSkin : Pipeline.EffectLayer, false, false)
            };
        }
        else if (projected && prefixLength != 0)
            fallback = new Pass[prefixLength];
        else if (original || projected || layer.Source == WallpaperLayerSource.Image && pass.Graph is { History: null, Feedback.Length: 0 } &&
            !pass.TerminalMask && pass.OpacityMask == null && (pass is WallpaperSequence sequence
                ? Array.TrueForAll(sequence.Operators, static op => op is WallpaperBlur { Composite: 0, Mask: null })
                : pass is WallpaperBlur { Composite: 0, Mask: null }))
        {
            fallback = new Pass[prefixLength + 1];
            fallback[^1] = BuildPass(device, loaded, input.Slot, null, null, aspect)
                with { ReadOriginal = input.Original };
        }
        bool dynamicScale = layer.Layout?.Pose.DynamicScale == true ||
            Array.Exists(layer.Scripts, static script => script.Field == WallpaperField.Scale);
        if (layer.Plane.Enabled && (layer.Layout != null ||
            Array.Exists(layer.Scripts, static script => script.Field == WallpaperField.Origin)))
            dynamicScale = true;
        return new(fallback, dynamicScale, Math.Max(1, samples))
        {
            ProjectedReads = projectedReads,
            HeightReads = HeightReadCount(pass),
            PrefixSamples = projectedReads == null ? 0 : (layer.Passes[^2] as WallpaperDialect)?.Samples ?? 0,
            Optional = projected && projectedReads == null,
            RestorePrefix = projected && prefixLength != 0,
            KeepOriginal = original || colorFilter || projected && prefixLength != 0 && projectedReads == null || replacement,
            Additional = layer.AdditionalComposition,
            LateCapture = layer.ProjectedCapture,
            CapturePrefixReads = capturePrefix,
            FixedGaussian = capturePrefix != 0 && WallpaperScene.IsFixedGaussian(pass),
            ProgramRetry = layer.ProgramRetry,
            NativeReplacement = replacement,
            DepthSteps = projected && prefixLength == 0 && !original && pass is WallpaperDialect op
                ? WallpaperDialectHlsl.DepthSteps(op.Instructions) : 0,
            InterpolatedSteps = (projected && projectedReads == null && !original ||
                layer.ProjectedCapture && prefixLength == 1 && layer.Passes.Length == 1) && pass is WallpaperDialect depth
                ? WallpaperDialectHlsl.InterpolatedDepthSteps(depth.Instructions) : 0
        };
    }

    // A projected tail may follow a color-only effect and a native draw.
    // Its single consumer needs ordinary full-size color, never shader data.
    // Keep the planned target and its lifetime, as for a hidden effect.
    private bool CanCopyColorInput(WallpaperLayer layer, int index, WallpaperDialect shader,
        Input input, Target? output, WallpaperTargetSpec full)
    {
        if (_dialectAvailable != false || index == 0 || index != layer.Passes.Length - 3 ||
            layer.Passes[^1] is not WallpaperSequence { ProjectedReads: not null } ||
            layer.Passes[^2] is not WallpaperDialect { NativeFallback: WallpaperShake or WallpaperWaves or
                    WallpaperRipple or WallpaperFlow or WallpaperSpin, Visibility: null,
                Graph.Steps: [{ Inputs: [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }] }] } ||
            !ReferenceEquals(layer.Passes[index], shader) ||
            shader is not { HasDynamicInputs: false, RepeatSource: false, LitInput: false, NativeFallback: null,
                Mask: null, TimeOffset: null, OpacityMask: null, TerminalMask: false,
                Graph.Steps: [{ Inputs: [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }] }] } ||
            input.Original || input.Raw || input.Spec != full || output?.Spec != full ||
            !_source!.CanBypassImageEffect(layer, shader) || !WallpaperScene.PreservesInputAlpha(shader))
            return false;

        // The alpha proof already requires one direct read of the color
        // image. Reject any other sample, crop or displacement of that input.
        int reads = 0;
        foreach (var op in shader.Instructions)
            if (op.Op == WallpaperOpcode.LinearGather || op is { Op: WallpaperOpcode.Sample, Index: 0 } && ++reads > 1)
                return false;
        return true;
    }

    private Pass[] BuildLayerPlan(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded,
        TargetPool pool, WallpaperLayer layer, int image, out ProjectedFilter? filter, out int link)
    {
        filter = null;
        link = 0;
        int firstUnavailable = -1;
        Pass? nativeHorizontal = null;
        Pass? nativeVertical = null;
        bool capture = layer.Source is WallpaperLayerSource.Compose or WallpaperLayerSource.Fullscreen;
        bool group = layer.Source == WallpaperLayerSource.Group;
        bool fill = layer.Source == WallpaperLayerSource.Fill;
        if (fill && (layer.SourceGraph?.Steps is not [{ Shader: "flat" }] ||
            layer.Pixels is not { Width: 1, Height: 1 } || layer.Passes.Length == 0))
            throw new InvalidDataException("Invalid solid effect source.");
        int width = layer.EffectWidth;
        int height = layer.EffectHeight;
        float aspect = (float)width / height;
        var full = new WallpaperTargetSpec(width, height);
        var input = new Input(image, full, true);
        if (layer.InlineCapture)
        {
            if (!capture || layer.ReadBackdrop || layer.ColorBlendMode != 0 || layer.ImageDepth.Enabled ||
                layer.Skin != null || layer.Lighting != null)
                throw new InvalidDataException("Invalid inline capture.");
            RequireSceneColor(device);
            input = new(RefractionSlot, full);
        }
        if (layer.SourceGraph is { } source)
        {
            // A plain sample can be fused into the first draw without rasterizing a
            // second copy. A background source must first materialize the local quad.
            if (!source.CanLower || source.Steps is not [{ Output: 1, Kind: WallpaperOperationKind.Draw,
                Inputs: [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }] }])
                throw new InvalidDataException("Unsupported layer source graph.");
            bool supported = source.Steps[0].Shader switch
            {
                "composelayer" => group || layer.Source is WallpaperLayerSource.Compose or WallpaperLayerSource.Transparent,
                "passthrough" => layer.Source == WallpaperLayerSource.Fullscreen,
                "flat" or "genericimage" or "genericimage2" or "genericimage3" or "genericimage4" => !capture,
                _ => false
            };
            if (!supported) throw new InvalidDataException("Layer source contract mismatch.");
        }
        if (!capture && !group && layer.Passes.Length == 0)
            return [BuildPass(device, loaded, image, null, null, aspect) with { ReadOriginal = true }];
        if (layer.Particle != null || layer.Passes.Length is 0 or > 12 ||
            layer.RasterizeText && (capture || !layer.Pixels.GlyphCoverage || layer.ImageDepth.Write))
            throw new InvalidDataException("Unsupported layer plan.");

        if (layer.Passes is [WallpaperLayerCapture producer])
        {
            if (layer.Source != WallpaperLayerSource.Compose || !layer.ReadBackdrop || _backdropSlot < 0 ||
                layer.SourceId != producer.Id || layer.ImageDepth.Enabled || layer.ColorBlendMode != 0 ||
                layer.Skin != null || layer.Lighting != null || layer.Text != null)
                throw new InvalidDataException("Invalid layer capture.");
            var output = pool.Publish(producer.Id, full, out link);
            pool.DrawIndex++;
            return [BuildPass(device, loaded, _backdropSlot, null, output, aspect) with
            {
                Program = Pipeline.Capture,
                TargetPipeline = TargetPipeline(device, Pipeline.Capture, output.Spec.Format)
            }];
        }
        int count = layer.MaterializeSource ? 1 : 0;
        for (int i = 0; i < layer.Passes.Length; i++)
        {
            var pass = layer.Passes[i];
            count += pass.Graph is { } plan ? plan.Steps.Length + plan.CommitCount : 1;
            if (i + 1 < layer.Passes.Length && WallpaperScene.ForwardedColor(pass, width, height) > 0) count--;
        }
        if (count is <= 0 or > TargetPool.Capacity + 1) throw new InvalidDataException();
        var draws = new Pass[count];
        int offset = 0;
        if (layer.MaterializeSource)
        {
            if (layer.ReadBackdrop)
            {
                if (!capture || _backdropSlot < 0 || layer.ColorBlendMode != 0 || layer.ImageDepth.Enabled ||
                    layer.Skin != null || layer.Lighting != null)
                    throw new InvalidDataException("Invalid direct backdrop plan.");
            }
            else if (capture || group) RequireSceneColor(device);
            // The same local coverage draw used by text can expand the
            // immutable white texel into a full, tinted solid source.
            Vector2 extent = default;
            bool crop = layer.Passes is [WallpaperDialect { CropCapture: true }];
            if (crop && (!layer.ReadBackdrop || !layer.ProjectedCapture || !WallpaperScene.CanCropCapture(layer.Passes[0])))
                throw new InvalidDataException("Invalid cropped backdrop.");
            var output = crop ? pool.RentCaptureArea(full, out extent) : pool.Rent(full, LastReadByNextEffect(0));
            int slot = layer.ReadBackdrop ? _backdropSlot : capture || group ? RefractionSlot : image;
            draws[offset++] = BuildPass(device, loaded, slot, null, output, aspect) with
            {
                Program = capture || group ? Pipeline.Capture : Pipeline.TextCoverage,
                SkipUntinted = layer.ReadBackdrop && layer.Passes is [WallpaperOpacity
                    { Mask: null, Alpha: 1, Visibility: null, Track: null, Script: null, OpacityMask: null,
                        TimeOffset: null, Graph: { Steps.Length: 1, History: null, Feedback.Length: 0 } }]
            };
            input = new(output.Slot, full, CaptureExtent: extent);
            pool.DrawIndex++;
        }

        Span<Input> resources = stackalloc Input[TargetPool.Capacity + 1];
        Span<Input> bindings = stackalloc Input[4];
        Span<bool> images = stackalloc bool[TargetPool.Capacity + 1];
        for (int index = 0; index < layer.Passes.Length; index++)
        {
            var pass = layer.Passes[index];
            int start = offset;
            var graph = pass.Graph;
            if (graph == null)
            {
                // Programmatically constructed, single-operation layers can omit IR.
                if (pass is WallpaperGodRays or WallpaperBlur or WallpaperSequence or WallpaperCopy or
                    WallpaperAccumulation or WallpaperGlitterCombine or WallpaperDialect or WallpaperBlend { Overlay: null })
                    throw new InvalidDataException("Missing effect graph.");
                var output = Destination(index + 1);
                draws[offset++] = BuildPass(device, loaded, input.Slot, pass, output, aspect)
                    with { ReadOriginal = input.Original };
                if (output is { } next) input = new(next.Slot, full);
                pool.DrawIndex++;
                continue;
            }
            var operators = (pass as WallpaperSequence)?.Operators;
            if (!graph.CanLower || graph.Steps.Length == 0 || graph.Resources.Length != graph.Steps.Length + 1 ||
                (operators != null && operators.Length != graph.Steps.Length) ||
                graph.Resources.Length > resources.Length) throw new InvalidDataException("Invalid resource table.");
            resources[0] = input;
            var color = images[..graph.Resources.Length];
            if (operators == null)
            {
                if (graph.Feedback.Length != 0 && pass is not WallpaperDialect)
                    throw new InvalidDataException("Unsupported native feedback.");
                color.Fill(true);
            }
            else if (!graph.TryDataLayout(operators, color))
                throw new InvalidDataException("A shader value requires incompatible storage encodings.");
            var firstDraw = pool.DrawIndex;
            int forward = index + 1 < layer.Passes.Length ? WallpaperScene.ForwardedColor(pass, width, height) : -1;
            History? history = null;
            if (graph.History is { } temporal)
            {
                if ((uint)temporal.ReadStep >= (uint)graph.Steps.Length ||
                    temporal.WrittenResource <= temporal.ReadStep + 1 ||
                    temporal.WrittenResource >= graph.Steps.Length ||
                    !graph.Resources[temporal.WrittenResource].Unique ||
                    graph.Resources[temporal.WrittenResource].Name != temporal.Name ||
                    operators?[temporal.ReadStep] is not WallpaperAccumulation)
                    throw new InvalidDataException("Invalid temporal resource.");
                history = new(pool.ReserveHistory(width, height));
                (_histories ??= []).Add(history);
            }
            var feedback = BindFeedback(pool, graph, width, height);
            for (int i = 0; i < graph.Steps.Length; i++, pool.DrawIndex++)
            {
                var step = graph.Steps[i];
                var operation = operators?[i] ?? pass;
                if (step.Output != i + 1 || step.Inputs.Length is 0 or > 4 ||
                    step.Inputs.Length > 2 && operation is not WallpaperDialect ||
                    step.Kind != (operation is WallpaperCopy ? WallpaperOperationKind.Copy : WallpaperOperationKind.Draw))
                    throw new InvalidDataException("Invalid render operation.");
                var declaration = graph.Resources[step.Output];
                if (!declaration.TryResolve(width, height, out var spec) ||
                    declaration.LastRead < i || declaration.LastRead >= graph.Steps.Length)
                    throw new InvalidDataException("Unsupported intermediate resource.");
                bool final = i == graph.Steps.Length - 1;
                if (final && spec != full)
                    throw new InvalidDataException("The last draw must use the full layer dimensions.");
                if (final && forward > 0)
                {
                    if (resources[forward].Raw || resources[forward].Spec != full ||
                        resources[forward].Original || resources[forward].Slot < 0)
                        throw new InvalidDataException("The forwarded input must be a full color target.");
                    resources[step.Output] = resources[forward];
                    continue;
                }
                bool seeded = graph.History?.WrittenResource == step.Output;
                if (seeded && (history == null || !declaration.Unique ||
                    step.Kind != WallpaperOperationKind.Copy || !declaration.FullColorHistory || final))
                    throw new InvalidDataException("Invalid history write.");
                int last = forward == step.Output ? graph.Steps.Length +
                    (layer.Passes[index + 1].Graph?.Resources[0].LastRead ?? 0) : declaration.LastRead;
                Target? output = seeded ? history!.Target : final ? Destination(index + 1) :
                    pool.Rent(spec, firstDraw + last);
                // Charge every bound local draw, including hidden and bypassed
                // graphs. The last draw has no local output and is billed once
                // by SelectTerminalFilters, at the physical viewport.
                if (layer.OptionalStack)
                {
                    // Billed separately against the optional allowance. It
                    // cannot lend to, or consume, the original scene's credit.
                    if (pass.Patch != null || pass is WallpaperSequence { ProjectedReads: not null })
                        throw new InvalidDataException("Optional layer cannot borrow projected reads.");
                }
                else if (pass.Patch is { } region)
                {
                    if (input.Raw || input.Original || input.Spec != full || output?.Spec != full || !final ||
                        pass.Visibility != null || pass.TerminalMask || graph.Steps.Length != 1 ||
                        index == layer.Passes.Length - 1 || layer.Skin != null ||
                        layer.Lighting != null && (index == 0 || pass is WallpaperDialect { LitInput: true }) ||
                        region.Left < 0 || region.Top < 0 || region.Right > width || region.Bottom > height ||
                        region.Right <= region.Left || region.Bottom <= region.Top ||
                        region.Taps != (pass is WallpaperPulse pulse ? pulse.NoiseAmount > 0 ? 3 : 2 :
                            WallpaperScene.LocalReads(operation, step)) ||
                        pass is not (WallpaperPulse or WallpaperDialect { NativeFallback: WallpaperWaves or WallpaperPulse }))
                        throw new InvalidDataException("Invalid local patch.");
                    _spareLocalReads -= region.Reads;
                }
                else if (output.HasValue)
                    _spareLocalReads -= (long)spec.Width * spec.Height * WallpaperScene.LocalReads(operation, step);
                if (pass is WallpaperSequence { ProjectedReads: not null }) _spareLocalReads = 0;
                ID3D12PipelineState? dialectState = null;
                bool copyInput = false;
                if (operation is WallpaperDialect candidate)
                {
                    dialectState = TryDialectPipeline(device, candidate, output is { } rendered
                        ? StorageFormat(rendered.Spec.Format) : Vortice.DXGI.Format.R16G16B16A16_Float,
                        output == null && (layer.Skin != null || layer.Quad != null),
                        output == null ? layer.ImageDepth : default);
                    if (dialectState == null)
                    {
                        if (candidate.NativeFallback != null && graph.Feedback.Length == 0)
                        {
                            // The loader already admitted and decoded this operation
                            // before optimizing the same step into a dialect variant.
                            operation = candidate.NativeFallback;
                            NativeSubstitutions++;
                        }
                        else if (firstUnavailable < 0)
                        {
                            if (CanCopyColorInput(layer, index, candidate, input, output, full))
                            {
                                copyInput = true;
                                NativeSubstitutions++;
                            }
                            else firstUnavailable = index;
                        }
                    }
                }
                bindings.Clear();
                foreach (var binding in step.Inputs)
                {
                    if ((uint)binding.Slot >= (uint)bindings.Length || bindings[binding.Slot].Width != 0)
                        throw new InvalidDataException("Invalid or duplicate texture slot.");
                    if (binding is { Kind: WallpaperInputKind.Layer, Slot: 1, LayerId: int id } &&
                        (capture || layer.Source == WallpaperLayerSource.Image && !layer.ImageDepth.Enabled &&
                            layer.Skin == null && layer.Lighting == null && layer.Text == null) &&
                        operation is WallpaperDialect or WallpaperLayerMix)
                    {
                        var linked = pool.ReadLayer(id, ref link);
                        if (linked.Slot == output?.Slot) throw new InvalidDataException("Layer output alias.");
                        bindings[binding.Slot] = linked;
                        continue;
                    }
                    if (binding is { Slot: 1, Kind: WallpaperInputKind.History } && operation is WallpaperAccumulation &&
                        history != null && graph.History is { } historyInfo &&
                        historyInfo.ReadStep == i && binding.Symbol == historyInfo.Name)
                        continue;
                    if (binding is { Kind: WallpaperInputKind.History, Symbol: string symbol } &&
                        operation is WallpaperDialect or WallpaperCopy && feedback != null &&
                        feedback.TryGetValue(symbol, out var previous))
                    {
                        var stored = previous.History.Target;
                        if (stored.Slot == output?.Slot) throw new InvalidDataException("Feedback alias.");
                        bindings[binding.Slot] = new(stored.Slot, stored.Spec, Raw: true);
                        continue;
                    }
                    if (binding.Kind != WallpaperInputKind.Resource || (uint)binding.Resource >= (uint)step.Output ||
                        graph.Resources[binding.Resource].LastRead < i ||
                        output?.Slot == resources[binding.Resource].Slot)
                        throw new InvalidDataException("Invalid resource lifetime or feedback.");
                    bindings[binding.Slot] = resources[binding.Resource];
                    if (operation is not WallpaperDialect && resources[binding.Resource].Spec.Format != WallpaperTargetFormat.Rgba8 &&
                        (operation, binding.Slot) is not (WallpaperCopy or WallpaperSample, 0)
                            and not (WallpaperBlur { Precise: false }, 0)
                            and not (WallpaperGlitterCombine, 1))
                        throw new InvalidDataException("Incompatible channel layout.");
                }
                if (step.Inputs[0].Slot != 0) throw new InvalidDataException("No primary input.");
                var primary = bindings[0];
                bool raw = operation is WallpaperCopy ? primary.Raw :
                    operation is (WallpaperDialect or WallpaperAxisFilter) && !color[step.Output];
                var draw = BuildPass(device, loaded, primary.Slot, operation, output,
                    (float)primary.Width / primary.Height)
                    with { ReadOriginal = primary.Original };
                if (operation is WallpaperDialect dialect)
                {
                    // Adjacent dialect passes can exchange unpremultiplied data.
                    // Recover both native axes together so the paired vertical
                    // draw always consumes the native intermediate format.
                    if (!primary.Spec.Repeat && step.Inputs.Length == 1 &&
                        dialect is { UsesNativeAllowance: true, Samples: 7,
                            NativeFallback: WallpaperBlur { Precise: true } blur })
                    {
                        if (output != null && !primary.Raw && i == graph.Steps.Length - 2 &&
                            index == layer.Passes.Length - 1 && !WallpaperScene.IsVertical(step))
                            nativeHorizontal = BuildFilter(draw, primary, blur, step);
                        if (output == null && (!primary.Raw || nativeHorizontal?.Output?.Slot == primary.Slot))
                        {
                            nativeVertical = BuildFilter(draw, primary, blur, step);
                            if (!primary.Raw) nativeHorizontal = null;
                        }
                    }
                    if (copyInput) draw = draw with { Program = Pipeline.Copy };
                    else if (firstUnavailable < 0)
                        draw = BuildDialect(device, loaded, draw, dialect, bindings, raw) with { TargetPipeline = dialectState };
                }
                else if (operation is WallpaperLayerMix)
                {
                    if (step.Inputs is not [_, { Slot: 1, Kind: WallpaperInputKind.Layer }] ||
                        bindings[1].Width <= 0 || primary.Raw || primary.Original)
                        throw new InvalidDataException("Invalid layer mix inputs.");
                    draw = draw with { PhaseMap = draw.Mask, Mask = bindings[1].Slot };
                }
                else if (operation is WallpaperScroll)
                {
                    if (primary.Original && !WallpaperScene.CanFilterOriginal(layer) ||
                        primary.Raw || primary.Spec != full || output?.Spec != full ||
                        step.Inputs.Length != 1)
                        throw new InvalidDataException("Scroll requires a local RGBA color pair.");
                }
                else if (operation is WallpaperAxisFilter axis)
                {
                    if (!(layer.RasterizeText || layer.ExpandedLayer) || primary.Original || primary.Raw != axis.Vertical ||
                        raw != (!axis.Vertical || axis.RawOutput) || axis.RawOutput != (layer.ExpandedLayer && axis.Vertical) ||
                        primary.Spec.Repeat || primary.Spec != output?.Spec ||
                        step.Inputs.Length != 1)
                        throw new InvalidDataException("Invalid local convolution source or destination.");
                    draw = draw with { TextFilter = axis.ForDrawing(), Program = Pipeline.AxisFilter };
                }
                else if (operation is WallpaperTextFilter textFilter)
                {
                    if (!layer.RasterizeText || index != 0 || graph.Steps.Length != 1 ||
                        primary.Original || primary.Raw || primary.Spec != full || step.Inputs.Length != 1)
                        throw new InvalidDataException("Text filters require a local RGBA input.");
                    draw = draw with { TextFilter = textFilter.ForDrawing() };
                    if (textFilter is WallpaperChannelShift && output?.Spec == full)
                    {
                        _shaderNeedsCursor = true;
                        draw = draw with { Program = Pipeline.ChannelShift };
                    }
                    else if (textFilter is WallpaperTextShadow && output == null && !layer.ImageDepth.Enabled)
                        draw = draw with { Program = Pipeline.TextShadow,
                            TargetPipeline = DrawState(device, Pipeline.TextShadow, false, false) };
                    else throw new InvalidDataException("Invalid text filter destination.");
                }
                else if (operation is WallpaperCopy)
                {
                    if (final || output == null || step.Inputs.Length != 1 || step.Inputs[0].Resource == 0 ||
                        primary.Width != spec.Width || primary.Height != spec.Height ||
                        primary.Spec.Format != spec.Format)
                        throw new InvalidDataException("Invalid texture copy.");
                    draw = draw with { Program = Pipeline.Copy, History = seeded ? history : null };
                }
                else if (operation is WallpaperAccumulation accumulation)
                {
                    if (history == null || step.Inputs is not [_, { Kind: WallpaperInputKind.History }])
                        throw new InvalidDataException("No history source.");
                    draw = draw with
                    {
                        Effect = new(19, 0, accumulation.Mask != null ? 1 : 0, 0),
                        Motion = new(accumulation.Rate, 0, 0, 0),
                        PhaseMap = draw.Mask, Mask = history.Target.Slot, History = history
                    };
                }
                else if (operation is WallpaperGlitterCombine)
                {
                    if (step.Inputs is not [_, { Slot: 1, Kind: WallpaperInputKind.Resource, Resource: > 0 }])
                        throw new InvalidDataException("Expected a spark map.");
                    draw = draw with { PhaseMap = draw.Mask, Mask = resources[step.Inputs[1].Resource].Slot };
                }
                else if (operation is WallpaperBlend { Overlay: null })
                {
                    if (step.Inputs is not [_, { Slot: 1, Kind: WallpaperInputKind.Resource, Resource: > 0 }])
                        throw new InvalidDataException("Invalid second graph input.");
                    draw = draw with { Mask = resources[step.Inputs[1].Resource].Slot };
                }
                else if (operation is WallpaperGodRays or WallpaperBlur)
                {
                    // Only the two full-resolution precise blur passes may
                    // use a larger text RT. Bind actual views as usual, but
                    // express both blur radii and offsets in the saved UV grid.
                    if (layer.Text?.RasterSize != null)
                    {
                        if (operation is not WallpaperBlur { Precise: true } || primary.Spec != full)
                            throw new InvalidDataException("Invalid text blur input.");
                        primary = primary with { Spec = new(layer.SourceWidth, layer.SourceHeight) };
                    }
                    if (step.Inputs.Length == 2)
                    {
                        var original = resources[step.Inputs[1].Resource];
                        draw = Combine(draw, primary, original, operation, step.Inputs[1].Slot);
                    }
                    else
                    {
                        if (final && operation is WallpaperGodRays)
                            throw new InvalidDataException("Missing light composition input.");
                        draw = BuildFilter(draw, primary, operation, step);
                    }
                }
                else if (step.Inputs.Length != 1)
                    throw new InvalidDataException("Unsupported material graph.");
                if (operation is WallpaperBlend { InlineCapture: true } blend && layer.InlineCapture)
                {
                    if (output != null || draw.Source != RefractionSlot)
                        throw new InvalidDataException("Invalid projected blend.");
                    draw = draw with { Program = Pipeline.CaptureBlend, Low = new(blend.GradientScale, width, height, 0) };
                    int samples = 5 + (blend.Gradient == null ? 0 : 1) + (blend.Mask == null ? 0 : 1);
                    filter = PrepareFilter(device, loaded, layer, pass, input, 0, aspect, samples);
                }
                else if (output == null && layer.Text is { } text)
                {
                    int samples = TextTerminalSamples(operation, draw);
                    filter = new([BuildPass(device, loaded, image, null, null, aspect) with { ReadOriginal = true }],
                        true, Math.Max(1, samples))
                    {
                        LogicalTextSize = new(layer.SourceWidth, layer.SourceHeight),
                        TextRotation = text.FoldedRotation ?? (operation as WallpaperDialect)?.Rotation,
                        PreciseTextBlur = WallpaperScene.PreciseTextBlur(layer),
                        InitialText = WallpaperTextBlock.Measure(text.Resolve(null), new(text.CellWidth, text.CellHeight))
                    };
                    if (filter.TextRotation != null) _scripts?.RegisterTextTransform(text);
                }
                else if (output == null && layer.OptionalStack)
                {
                    int samples = WallpaperSceneCapacity.Reads(operation, step);
                    if (samples < 0) throw new InvalidDataException("Unpriced optional terminal.");
                    filter = new([], true, Math.Max(1, samples)) { HeightReads = HeightReadCount(operation) };
                }
                // Keep the projection class of a fully paid native terminal.
                else if (output == null && operation is not WallpaperDialect
                    { UsesNativeAllowance: true, NativeFallback: not WallpaperBlur { Precise: true } } &&
                    (draw.Program == Pipeline.Filter || operation is WallpaperDialect or WallpaperLayerMix ||
                    operation is WallpaperBlur { Precise: true }))
                    filter = PrepareFilter(device, loaded, layer, pass, input, offset - i, aspect,
                        TerminalSamples(operation, draw));
                // After the operation has normalized logical inputs onto physical
                // t0/t1, bind each view's address mode independently. A copy moves
                // texels only, so the destination keeps its own sampler policy.
                int addressFlags = 0;
                foreach (var binding in step.Inputs)
                {
                    var bound = bindings[binding.Slot];
                    if (!bound.Spec.Repeat) continue;
                    if (bound.Slot == draw.Source) addressFlags |= 2;
                    if (bound.Slot == draw.Mask) addressFlags |= 4;
                }
                draws[offset++] = draw with { AddressFlags = addressFlags, Patch = pass.Patch };
                if (output is { } target)
                    resources[step.Output] = new(target.Slot, target.Spec, Raw: raw);
            }
            if (pass.Visibility is { } controller)
            {
                if (capture && layer.Passes.Length != 1 || feedback != null || graph.History != null ||
                    pass.TerminalMask && filter?.RestorePrefix != true || forward > 0 ||
                    offset - start != graph.Steps.Length || input.Raw || input.Spec != full)
                    throw new InvalidDataException("Cannot bypass this effect graph.");
                var destination = draws[offset - 1].Output;
                var bypass = BuildPass(device, loaded, input.Slot, null, destination, aspect)
                    with { ReadOriginal = input.Original };
                if (destination is { } local)
                {
                    // Uploaded BGRA or cropped images need the normal source UV
                    // conversion. Consecutive full-size RGBA targets copy exactly.
                    bypass = input.Original
                        ? bypass with { TargetPipeline = TargetPipeline(device, Pipeline.DirectIntermediate, local.Spec.Format) }
                        : bypass with { Program = Pipeline.Copy };
                }
                // A disabled, self-contained capture is an exact no-op. Skip
                // its snapshot too, so it cannot quantize a linear HDR frame.
                if (capture) start = 0;
                var gate = new EffectGate(controller, offset - start, bypass);
                draws[start] = draws[start] with { Gate = gate };
                if (destination == null && filter != null)
                {
                    filter.Terminal = gate;
                    if (!controller.Initial.Truth) filter.Optional = true;
                }
            }
            if (feedback != null) CommitFeedback(graph, feedback, resources, draws, ref offset);
            // A scissored draw copies its patch back into the pinned input.
            // The temporary is never exposed as a complete color version.
            if (pass.Patch == null) input = resources[graph.Steps.Length];
        }
        if (offset != draws.Length) throw new InvalidDataException("Mismatched graph command count.");
        bool restore = firstUnavailable == layer.Passes.Length - 1 &&
            filter is { Fallback.Length: > 0 } &&
            (filter.ProjectedReads != null || filter.RestorePrefix || filter.InterpolatedSteps > 0 ||
                WallpaperScene.ProjectedColorFilter(layer, layer.Passes[^1], standalone: true)) &&
            _source!.CanBypassImageEffect(layer, layer.Passes[^1]);
        if (firstUnavailable >= 0 && !restore)
        {
            // Preserve all pool intervals but never expose a partial mask,
            // intermediate target or history update as a substitute layer.
            if (layer.RasterizeText)
            {
                filter = null;
                TextEffectFallbacks++;
                return [BuildPass(device, loaded, image, null, null, aspect) with { ReadOriginal = true }];
            }
            UnavailableLayers++;
            filter = null;
            return [];
        }
        // Bind only the complete prefix on a device fallback. The rejected
        // group may include data targets with no native pipeline variant.
        BindImagePipelines(device, restore ? draws.AsSpan(0, filter!.Fallback.Length - 1) : draws,
            layer.ImageDepth, layer.Skin != null);
        if (filter is { Samples: 7, Terminal: null } && layer is { Source: WallpaperLayerSource.Fullscreen,
                ImageDepth.Enabled: false, ColorBlendMode: 0, Lighting: null, Skin: null } &&
            draws is [.., { Output: { } previousTarget }, { AddressFlags: 0 } terminal] &&
            (nativeVertical ?? terminal) is { Program: Pipeline.Filter, Effect.X: 17, Effect.W: 0,
                Motion.X: 0, TerminalMask: false, Dialect: null } gaussian &&
            previousTarget.Spec == full && gaussian.Source == previousTarget.Slot && gaussian.Motion.Y == 1f / height)
        {
            if (nativeVertical != null)
            {
                var alternative = (Pass[])draws.Clone();
                if (nativeHorizontal is { } horizontal) alternative[^2] = horizontal;
                alternative[^1] = gaussian;
                BindImagePipelines(device, alternative.AsSpan(nativeHorizontal != null ? ^2 : ^1), layer.ImageDepth, false);
                filter.PairedFallback = alternative;
            }
            filter.PairedGaussian = DrawState(device, Pipeline.PairedGaussian, false, false);
        }
        if (filter != null && filter.Fallback.Length > 1)
            draws.AsSpan(0, filter.Fallback.Length - 1).CopyTo(filter.Fallback);
        if (filter is { RestorePrefix: true })
        {
            // Reuse the exact source, timing, masks and scripts of the prior
            // terminal without quantizing it through a new RGBA8 intermediate.
            var previous = draws[filter.Fallback.Length - 1];
            var state = DrawState(device, Pipeline.EffectLayer, layer.ImageDepth.Test, layer.ImageDepth.Write);
            if (filter is { PrefixSamples: > 0, ProjectedReads: not null } &&
                layer.Passes[^2] is WallpaperDialect { NativeFallback: { } native } previousShader)
            {
                // Even an oversized viewport that cannot afford the original
                // translated terminal can still execute its native kernel.
                filter.NativePrefix = (Pass[])filter.Fallback.Clone();
                filter.NativePrefix[^1] = BuildPass(device, loaded, previous.Source, native, null, aspect) with
                {
                    ReadOriginal = previous.ReadOriginal,
                    TargetPipeline = state
                };
                if (previous.Dialect != null && !restore)
                {
                    var restored = TryDialectPipeline(device, previousShader, Vortice.DXGI.Format.R16G16B16A16_Float,
                        false, default);
                    if (restored == null)
                    {
                        filter.Fallback[^1] = filter.NativePrefix[^1];
                        NativeSubstitutions++;
                        return draws;
                    }
                    state = restored;
                }
            }
            filter.Fallback[^1] = previous with
            {
                Output = null,
                TerminalMask = draws[^1].TerminalMask,
                OpacityMap = draws[^1].TerminalMask ? draws[^1].OpacityMap : previous.OpacityMap,
                TargetPipeline = state,
                Dialect = previous.Dialect is { } binding ? binding with { Destination = 1 } : null
            };
        }
        if (restore)
        {
            // A device fallback cannot rely on a translated prefix or its
            // viewport reservation. Use the admitted native terminal instead.
            draws = filter!.NativePrefix.Length > 0 ? filter.NativePrefix : filter.Fallback;
            filter = null;
            NativeSubstitutions++;
        }
        return draws;

        int LastReadByNextEffect(int next) =>
            pool.DrawIndex + 1 + (layer.Passes[next].Patch != null
                ? WallpaperScene.PatchLastRead(layer.Passes, next)
                : layer.Passes[next].Graph?.Resources[0].LastRead ?? 0);

        Target? Destination(int next) => next == layer.Passes.Length ? null :
            pool.Rent(full, layer.Passes[next - 1].Patch != null ? pool.DrawIndex : LastReadByNextEffect(next));
    }

    private void BindImagePipelines(ID3D12Device device, Span<Pass> draws, WallpaperImageDepth depth, bool skin)
    {
        // DrawState and TargetPipeline own the PSOs. The direct terminal
        // PSO is the default, including visibility bypass and budget fallback.
        foreach (ref var draw in draws)
        {
            if (draw.Program == Pipeline.Copy || draw.Dialect != null) continue;
            if (draw.Output is { } target)
            {
                var pipeline = draw.Program == Pipeline.Intermediate && draw.Effect.X == 0
                    ? Pipeline.DirectIntermediate : draw.Program;
                draw = draw with { TargetPipeline = TargetPipeline(device, pipeline, target.Spec.Format) };
            }
            else if (draw.Effect.X != 0)
            {
                var pipeline = draw.Program == Pipeline.CaptureBlend ? Pipeline.CaptureBlend :
                    skin ? Pipeline.EffectSkin : Pipeline.EffectLayer;
                draw = draw with { TargetPipeline = DrawState(device, pipeline, depth.Test, depth.Write) };
            }
        }
    }

    private sealed class History(Target target, bool initialize = false, Vector4 clear = default)
    {
        internal readonly Target Target = target;
        internal readonly bool Initialize = initialize;
        internal readonly Vector4 Clear = clear;
        internal bool Valid;
        internal bool Pending;
    }

    private List<History>? _histories;
    private bool _advanceHistory;

    private void CompleteHistory(bool success, bool reset = false)
    {
        _imageReflection?.Complete(success, reset);
        if (_histories == null) return;
        foreach (var history in _histories)
        {
            if (history.Pending || reset) history.Valid = success;
            history.Pending = false;
        }
    }

    private void CopyPatch(ID3D12GraphicsCommandList commands, in Pass pass)
    {
        var source = pass.Output!.Value.Texture;
        var destination = _scratch[pass.Source - _images.Length];
        var rect = pass.Patch!;
        commands.ResourceBarrierTransition(source, ResourceStates.PixelShaderResource, ResourceStates.CopySource);
        commands.ResourceBarrierTransition(destination, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
        commands.CopyTextureRegion(new TextureCopyLocation(destination, 0), (uint)rect.Left, (uint)rect.Top, 0,
            new TextureCopyLocation(source, 0),
            new Vortice.Mathematics.Box(rect.Left, rect.Top, 0, rect.Right, rect.Bottom, 1));
        commands.ResourceBarrierTransition(source, ResourceStates.CopySource, ResourceStates.PixelShaderResource);
        commands.ResourceBarrierTransition(destination, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
    }

    private void RecordCopy(ID3D12GraphicsCommandList commands, in Pass pass)
    {
        if (!_advanceHistory && pass.History is { Valid: true } or { Initialize: true }) return;
        var source = _scratch[pass.Source - _images.Length];
        var output = pass.Output!.Value;
        var destination = output.Texture;
        // CopyResource initializes the entire newly active RT, including metadata.
        output.Heap?.Activate(commands, destination);
        commands.ResourceBarrierTransition(source, ResourceStates.PixelShaderResource, ResourceStates.CopySource);
        commands.ResourceBarrierTransition(destination, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
        commands.CopyResource(destination, source);
        commands.ResourceBarrierTransition(source, ResourceStates.CopySource, ResourceStates.PixelShaderResource);
        commands.ResourceBarrierTransition(destination, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
        if (pass.History != null) pass.History.Pending = true;
    }

    private static Pass BuildFilter(Pass draw, Input input, WallpaperPass pass,
        WallpaperRenderStep step)
    {
        // CPU lowering has already checked the shader family, combos and stage order.
        // Resource routing comes from the graph, independently of the kernel.
        if (pass is WallpaperGodRays rays)
        {
            draw = draw with { Program = Pipeline.Rays };
            if (step.Shader == "effects/godrays_downsample2") return draw with
            {
                Effect = new(12, 0, draw.Effect.Z, draw.Effect.W),
                Motion = new((float)rays.Threshold, (float)rays.Scale, (float)rays.Amount, (float)rays.Smoothness)
            };
            if (step.Shader == "effects/godrays_cast") return draw with
            {
                Effect = new(13, 0, rays.Samples, 0),
                Track = rays.IntensityTrack,
                Script = rays.IntensityScript,
                Motion = new(rays.Origin, (float)rays.Length, rays.Directional ? 1 : 0),
                Low = new(rays.Color, (float)(3 * rays.Intensity / rays.Samples))
            };
            if (step.Shader != "effects/godrays_gaussian") throw new InvalidDataException();
            bool vertical = WallpaperScene.IsVertical(step);
            return draw with
            {
                Effect = new(14, 0, vertical ? rays.VerticalKernel : rays.HorizontalKernel, 0),
                Motion = vertical ? new(0, rays.Blur.Y / input.Height, 0, 0) : new(rays.Blur.X / input.Width, 0, 0, 0)
            };
        }
        var blur = (WallpaperBlur)pass;
        draw = draw with { Program = Pipeline.Filter };
        if (step.Shader == "effects/blur_downsample4")
            return draw with { Effect = new(16, 0, 0, 0), Motion = new(1f / input.Width, 1f / input.Height, 0, 0) };
        if (step.Shader is not ("effects/blur_gaussian" or "effects/blur_precise_gaussian"))
            throw new InvalidDataException();
        bool y = WallpaperScene.IsVertical(step);
        return draw with
        {
            Effect = new(17, 0, y ? blur.VerticalKernel : blur.HorizontalKernel, input.Original ? 1 : 0),
            Motion = y ? new(0, blur.Blur.Y / input.Height, 0, 0) : new(blur.Blur.X / input.Width, 0, 0, 0)
        };
    }

    private static Pass Combine(Pass draw, Input filtered, Input original, WallpaperPass pass, int originalSlot)
    {
        if (pass is WallpaperGodRays rays && originalSlot == 1)
            return draw with
            {
                Source = original.Slot, Mask = filtered.Slot, ReadOriginal = original.Original,
                Effect = new(11, 0, 1, 0), Motion = new(rays.Mode, 0, 0, 0)
            };
        if (pass is not WallpaperBlur blur || originalSlot != (blur.Precise ? 1 : 2))
            throw new InvalidDataException("Unsupported composition input.");
        // Normalize precise and reduced variants to t0=filtered, t1=original, t2=mask.
        return draw with
        {
            Mask = original.Slot, PhaseMap = draw.Mask, ReadOriginal = original.Original,
            Effect = new(15, 0, blur.Precise ? blur.VerticalKernel : -1, blur.Mask != null ? 1 : 0),
            Motion = new(0, blur.Blur.Y / filtered.Height, blur.Mode, blur.Composite),
            Low = new(blur.Color, blur.Alpha),
            High = new(blur.Offset.X / filtered.Width, blur.Offset.Y / filtered.Height,
                blur.BlurAlpha ? 1 : 0, blur.Monochrome ? 1 : 0)
        };
    }
}
