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
    private readonly record struct Input(int Slot, WallpaperTargetSpec Spec, bool Original = false, bool Raw = false)
    {
        internal int Width => Spec.Width;
        internal int Height => Spec.Height;
    }

    private sealed class TargetPool(WallpaperSceneGpuEffect owner, ID3D12Device device)
    {
        internal const int Capacity = WallpaperTargetPool.Capacity;
        private readonly WallpaperTargetPool _placement = new(owner._source!.TargetPlan);
        private readonly List<Target> _entries = [];
        private readonly Dictionary<int, History> _persistent = [];
        internal int DrawIndex { get; set; }
        internal bool Complete => _placement.Complete;
        internal void BeginLayer(int index) => _placement.BeginLayer(index);

        internal Target Rent(WallpaperTargetSpec spec, int lastRead)
        {
            int slot = _placement.Rent(spec, DrawIndex, lastRead);
            return Resolve(slot, spec);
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
        internal readonly Pass[] Fallback = fallback;
        internal readonly bool DynamicScale = dynamicScale;
        internal readonly int Samples = samples;
        internal bool Optional;
        internal bool RestorePrefix;
        internal bool KeepOriginal;
        internal bool Additional;
        internal bool OverBudget;
        internal long Reserved;
        internal int DepthSteps, Probes;
        internal long ProjectedArea;
        internal EffectGate? Terminal;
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
    }
    internal FilterBudget TerminalFilters { get; private set; }

    private void SelectTerminalFilters(int width, int height)
    {
        long used = 0;
        int omitted = 0, skipped = 0;
        bool skinNeedsHeadroom = false;
        double sx = (double)width / _width, sy = (double)height / _height;
        double scale = _fit ? Math.Min(sx, sy) : Math.Max(sx, sy);
        // Reserve the existing terminal chain first. A newly compiled,
        // high-cost recurrence may consume only the remaining capacity.
        for (int priority = 0; priority < 3; priority++)
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            if (layer.Filter is not { } filter ||
                (filter.Additional ? 2 : filter.Optional ? 1 : 0) != priority) continue;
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
            if (layer.QuadOffset >= 0) pixels = screen;
            filter.Probes = 0;
            filter.ProjectedArea = (filter.DynamicScale || w > 0 && h > 0) && double.IsFinite(w) && double.IsFinite(h) &&
                pixels > 0 && pixels <= TerminalSampleLimit ? (long)pixels : 0;
            pixels *= filter.Samples;
            filter.OverBudget = filter.KeepOriginal || filter.ProjectedArea == 0 || pixels > TerminalSampleLimit - used;
            filter.Reserved = filter.OverBudget ? 0 : (long)pixels;
            if (!filter.OverBudget)
            {
                used += filter.Reserved;
                skinNeedsHeadroom |= layer.Skin != null;
            }
            else if (filter.Fallback.Length == 0) skipped++;
            else omitted++;
        }
        // Preserve every admitted exact filter. Only a terminal passthrough
        // can spend the remaining budget on a lower sample count. Recompute
        // from scratch on every projection change, including a return to 1:1.
        // Folded skins can still claim additional samples at frame time.
        if (skinNeedsHeadroom)
        {
            TerminalFilters = new(used, omitted, skipped);
            return;
        }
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
        foreach (ref readonly var layer in _layers.AsSpan())
        {
            if (layer.Filter is not { KeepOriginal: true, ProjectedArea: > 0 } filter) continue;
            long cost = filter.ProjectedArea * filter.Samples;
            if (cost > TerminalSampleLimit - used) continue;
            filter.OverBudget = false;
            filter.Reserved = cost;
            used += cost;
            omitted--;
        }
        TerminalFilters = new(used, omitted, skipped) { ApproximateGraphs = approximate };
    }

    // Count actual bilinear reads in Gaussian / CombineBlur, not kernel width.
    private static int TerminalSamples(WallpaperPass operation, in Pass draw)
    {
        if (operation is WallpaperDialect program) return program.Samples + (program.TerminalMask ? 1 : 0);
        if (draw.Effect.X == 16) return 4;
        int taps = draw.Effect.Z switch { 2 => 3, 1 => 4, _ => 7 };
        return draw.Effect.X == 15 ? taps + 1 + (draw.Effect.W == 0 ? 0 : 1) : taps;
    }

    private ProjectedFilter PrepareFilter(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded,
        WallpaperLayer layer, WallpaperPass pass, Input input, int prefixLength, float aspect, int samples)
    {
        // Never expose a partial composite, history update, alpha mask or cutout.
        // For plain smoothing, display the complete upstream chain at its own UV.
        Pass[] fallback = [];
        bool projected = WallpaperScene.ProjectedRecurrence(layer, pass, layer.Passes.Length == 1);
        bool original = layer is { Passes.Length: 1, Source: WallpaperLayerSource.Image, Skin: null, Rig: null,
                Particle: null, Text: null, Lighting: null, Quad: null, ColorBlendMode: 0 } &&
            pass is WallpaperDialect { CanDrawBaseImage: true, Visibility: null, Mask: null,
                TerminalMask: false, OpacityMask: null, Graph: { Feedback.Length: 0, History: null, Steps.Length: 1 } };
        if (projected && prefixLength != 0)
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
            Optional = projected,
            RestorePrefix = projected && prefixLength != 0,
            KeepOriginal = original || projected && prefixLength != 0,
            Additional = layer.AdditionalComposition,
            DepthSteps = projected && prefixLength == 0 && !original && pass is WallpaperDialect op
                ? WallpaperDialectHlsl.DepthSteps(op.Instructions) : 0
        };
    }

    private Pass[] BuildLayerPlan(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded,
        TargetPool pool, WallpaperLayer layer, int image, out ProjectedFilter? filter)
    {
        filter = null;
        bool unavailable = false;
        bool capture = layer.Source != WallpaperLayerSource.Image;
        int width = capture ? layer.SourceWidth : layer.Pixels.Atlas?.Width ?? layer.Pixels.Width;
        int height = capture ? layer.SourceHeight : layer.Pixels.Atlas?.Height ?? layer.Pixels.Height;
        float aspect = (float)width / height;
        var full = new WallpaperTargetSpec(width, height);
        var input = new Input(image, full, true);
        if (layer.SourceGraph is { } source)
        {
            // A plain sample can be fused into the first draw without rasterizing a
            // second copy. A background source must first materialize the local quad.
            if (!source.CanLower || source.Steps is not [{ Output: 1, Kind: WallpaperOperationKind.Draw,
                Inputs: [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }] }])
                throw new InvalidDataException("Unsupported layer source graph.");
            bool supported = source.Steps[0].Shader switch
            {
                "composelayer" => layer.Source == WallpaperLayerSource.Compose,
                "passthrough" => layer.Source == WallpaperLayerSource.Fullscreen,
                "flat" or "genericimage" or "genericimage2" or "genericimage3" or "genericimage4" => !capture,
                _ => false
            };
            if (!supported) throw new InvalidDataException("Layer source contract mismatch.");
        }
        if (!capture && layer.Passes.Length == 0)
            return [BuildPass(device, loaded, image, null, null, aspect) with { ReadOriginal = true }];
        if (layer.Particle != null || layer.Text != null || layer.Passes.Length is 0 or > 12)
            throw new InvalidDataException("Unsupported layer plan.");

        int count = capture ? 1 : 0;
        for (int i = 0; i < layer.Passes.Length; i++)
        {
            var pass = layer.Passes[i];
            count += pass.Graph is { } plan ? plan.Steps.Length + plan.CommitCount : 1;
            if (i + 1 < layer.Passes.Length && WallpaperScene.ForwardedColor(pass, width, height) > 0) count--;
        }
        if (count is <= 0 or > TargetPool.Capacity + 1) throw new InvalidDataException();
        var draws = new Pass[count];
        int offset = 0;
        if (capture)
        {
            RequireSceneColor(device);
            var output = pool.Rent(full, LastReadByNextEffect(0));
            draws[offset++] = BuildPass(device, loaded, RefractionSlot, null, output, aspect) with
            {
                Program = Pipeline.Capture
            };
            input = new(output.Slot, full);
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
                ID3D12PipelineState? dialectState = null;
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
                        else unavailable = true;
                    }
                }
                bindings.Clear();
                foreach (var binding in step.Inputs)
                {
                    if ((uint)binding.Slot >= (uint)bindings.Length || bindings[binding.Slot].Width != 0)
                        throw new InvalidDataException("Invalid or duplicate texture slot.");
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
                    operation is WallpaperDialect && !color[step.Output];
                var draw = BuildPass(device, loaded, primary.Slot, operation, output,
                    (float)primary.Width / primary.Height)
                    with { ReadOriginal = primary.Original };
                if (operation is WallpaperDialect dialect)
                {
                    if (!unavailable)
                        draw = BuildDialect(device, loaded, draw, dialect, bindings, raw) with { TargetPipeline = dialectState };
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
                if (output == null && (draw.Program == Pipeline.Filter || operation is WallpaperDialect ||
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
                draws[offset++] = draw with { AddressFlags = addressFlags };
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
            input = resources[graph.Steps.Length];
        }
        if (offset != draws.Length) throw new InvalidDataException("Mismatched graph command count.");
        if (unavailable)
        {
            // Preserve all pool intervals but never expose a partial mask,
            // intermediate target or history update as a substitute layer.
            UnavailableLayers++;
            filter = null;
            return [];
        }
        BindImagePipelines(device, draws, layer.ImageDepth, layer.Skin != null);
        if (filter != null && filter.Fallback.Length > 1)
            draws.AsSpan(0, filter.Fallback.Length - 1).CopyTo(filter.Fallback);
        if (filter is { RestorePrefix: true })
        {
            // Reuse the exact source, timing, masks and scripts of the prior
            // terminal without quantizing it through a new RGBA8 intermediate.
            var previous = draws[filter.Fallback.Length - 1];
            filter.Fallback[^1] = previous with
            {
                Output = null,
                TerminalMask = true,
                OpacityMap = draws[^1].OpacityMap,
                TargetPipeline = DrawState(device, Pipeline.EffectLayer, layer.ImageDepth.Test, layer.ImageDepth.Write)
            };
        }
        return draws;

        int LastReadByNextEffect(int next) =>
            pool.DrawIndex + 1 + (layer.Passes[next].Graph?.Resources[0].LastRead ?? 0);

        Target? Destination(int next) => next == layer.Passes.Length ? null :
            pool.Rent(full, LastReadByNextEffect(next));
    }

    private void BindImagePipelines(ID3D12Device device, Pass[] draws, WallpaperImageDepth depth, bool skin)
    {
        // DrawState and TargetPipeline own the PSOs. The direct terminal
        // PSO is the default, including visibility bypass and budget fallback.
        foreach (ref var draw in draws.AsSpan())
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
                var pipeline = skin ? Pipeline.EffectSkin : Pipeline.EffectLayer;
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
