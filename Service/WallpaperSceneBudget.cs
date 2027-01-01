using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// CPU admission and D3D12 placement use the same closed intervals and storage keys.
// Addressing belongs to the logical view, so it does not prevent storage reuse.
internal sealed partial class WallpaperTargetPool(WallpaperTargetPlan? plan = null, bool expanded = false)
{
    internal const int Capacity = 128;
    internal const int PixelLimit = 20 * 1024 * 1024;
    internal const int ByteLimit = 4 * PixelLimit;
    private readonly record struct Lease(int Width, int Height, WallpaperTargetFormat Format, int LastRead);
    private readonly Lease[] _slots = new Lease[Capacity];
    private readonly record struct SharedKey(string Name, int Width, int Height, int Scale);
    private readonly record struct SharedTarget(int Slot, WallpaperTargetSpec Spec, Vector4? Clear);
    private readonly Dictionary<SharedKey, SharedTarget> _shared = [];
    private readonly List<WallpaperInstruction[]> _programs = [];
    private int _count;
    private int _remainingPixels = expanded ? WallpaperSceneCapacity.TargetPixels : PixelLimit;
    private int _remainingBytes = expanded ? WallpaperSceneCapacity.TargetBytes : ByteLimit;
    internal bool StorageRejected { get; set; }

    internal void Reset()
    {
        _count = 0;
        _remainingPixels = expanded ? WallpaperSceneCapacity.TargetPixels : PixelLimit;
        _remainingBytes = expanded ? WallpaperSceneCapacity.TargetBytes : ByteLimit;
        _shared.Clear();
        _programs.Clear();
        StorageRejected = false;
    }

    internal void CopyFrom(WallpaperTargetPool source)
    {
        _count = source._count;
        _remainingPixels = source._remainingPixels;
        _remainingBytes = source._remainingBytes;
        source._slots.AsSpan(0, _count).CopyTo(_slots);
        _layer = source._layer;
        if (source._users != null) source._users.AsSpan(0, _count).CopyTo(_users);
        StorageRejected = false;
        _shared.Clear();
        foreach (var item in source._shared) _shared.Add(item.Key, item.Value);
        _programs.Clear();
        _programs.AddRange(source._programs);
    }

    internal int Rent(WallpaperTargetSpec spec, int write, int lastRead)
    {
        var (width, height, format, _) = spec;
        if (width is <= 0 or > 16384 || height is <= 0 or > 16384 || lastRead < write ||
            spec.BytesPerPixel <= 0) return -1;
        for (int i = 0; i < _count; i++)
        {
            var slot = _slots[i];
            // Closed intervals: a pass cannot overwrite a texture it still reads.
            if (slot.LastRead >= write || slot.Width != width || slot.Height != height || slot.Format != format)
                continue;
            if (!CheckLease(i, spec, write, lastRead)) return -1;
            _slots[i] = slot with { LastRead = lastRead };
            return i;
        }
        int pixels = width * height;
        // Charge at least one 64 KiB allocation unit per committed texture. The
        // device's actual tiling and driver-private overhead are implementation specific.
        long bytes = ((long)pixels * spec.BytesPerPixel + 65535) & ~65535L;
        // A stack with a single large intermediate may spend its existing
        // lease on one slot. The packed group and physical heap totals still
        // have to fit the same allocation, including native alignment.
        if (_count == Capacity || pixels > (expanded ? WallpaperSceneCapacity.TargetPixels : PixelLimit) ||
            bytes > (expanded ? WallpaperSceneCapacity.TargetBytes : ByteLimit)) return -1;
        if (_users == null && plan == null)
        {
            if (pixels > _remainingPixels || bytes > _remainingBytes)
            {
                StorageRejected = true;
                return -1;
            }
            _remainingPixels -= pixels;
            _remainingBytes -= (int)bytes;
        }
        else if (!CheckLease(_count, spec, write, lastRead, first: true)) return -1;
        _slots[_count] = new(width, height, format, lastRead);
        return _count++;
    }

    // A complete capture and its single clamped consumer occupy consecutive
    // draws. Keep the physical extent for future renters and alias validation.
    internal int RentCaptureArea(int width, int height, int write, out Vector2 extent)
    {
        extent = default;
        if (width <= 0 || height <= 0 || (uint)write >= Capacity - 1) return -1;
        for (int i = 0; i < _count; i++)
        {
            var slot = _slots[i];
            if (slot.LastRead >= write || slot.Width < width || slot.Height < height ||
                slot.Format != WallpaperTargetFormat.Rgba8) continue;
            if (!CheckLease(i, new(slot.Width, slot.Height), write, write + 1)) return -1;
            _slots[i] = slot with { LastRead = write + 1 };
            extent = new((float)width / slot.Width, (float)height / slot.Height);
            return i;
        }
        return -1;
    }

    // A history texture is live across the whole frame, including earlier layers.
    internal int ReserveHistory(int width, int height) =>
        Rent(new(width, height), int.MinValue, int.MaxValue);

    internal int ReserveFeedback(WallpaperFeedback item, WallpaperTargetSpec spec)
    {
        var initial = item.Initial;
        var key = new SharedKey(initial.Name, spec.Width, spec.Height, initial.Scale);
        if (!initial.Unique && _shared.TryGetValue(key, out var previous))
            return previous.Spec == spec && previous.Clear == initial.Clear ? previous.Slot : -1;
        int slot = Rent(spec, int.MinValue, int.MaxValue);
        if (!initial.Unique && slot >= 0) _shared.Add(key, new(slot, spec, initial.Clear));
        return slot;
    }

    internal bool Register(WallpaperDialect program, int programLimit)
    {
        foreach (var previous in _programs)
            if (previous.AsSpan().SequenceEqual(program.Instructions)) return true;
        if (_programs.Count >= programLimit) return false;
        _programs.Add(program.Instructions);
        return true;
    }
}

internal sealed partial record WallpaperScene
{
    internal const int LocalSampleLimit = 64 * 1024 * 1024;
    internal const int TemplatePixelLimit = 16 * 1024 * 1024;

    // The fixed-cost native draws are covered by the work limit. Keep the
    // variable-cost sample accounting identical during admission and binding.
    internal static int LocalReads(WallpaperPass operation, WallpaperRenderStep step) => operation switch
    {
        WallpaperDialect { UsesNativeAllowance: true, NativeFallback: { } native } => LocalReads(native, step),
        WallpaperDialect shader => shader.Samples + (shader.TerminalMask ? 1 : 0),
        WallpaperScroll => 1,
        WallpaperLayerMix => 3,
        WallpaperGodRays rays when step.Shader == "effects/godrays_cast" => rays.Samples,
        WallpaperAxisFilter => WallpaperAxisFilter.Reads,
        _ => 0
    };
    // A terminal identity sample between two effects only copies its input.
    // Reuse that exact full-resolution color version, including its complete
    // read lifetime. The logical operation remains in the IR and draw clock.
    internal static int ForwardedColor(WallpaperPass pass, int width, int height)
    {
        if (pass is not WallpaperSequence { Visibility: null, Graph: { Feedback.Length: 0 } graph,
                Operators: [.., WallpaperSample { Mask: null, OpacityMask: null, TerminalMask: false }],
                Mask: null, OpacityMask: null, TerminalMask: false } ||
            graph.Steps.Length == 0 || graph.Steps[^1].Inputs is not
                [{ Kind: WallpaperInputKind.Resource, Slot: 0, Resource: var source }] ||
            source <= 0 || source >= graph.Steps.Length || graph.History?.WrittenResource == source ||
            !graph.Resources[source].TryResolve(width, height, out var spec) ||
            spec != new WallpaperTargetSpec(width, height)) return -1;
        return source;
    }

    // The terminal draw runs at the physical viewport. Only an independently
    // bypassable recurrence can rely on the renderer's projection budget.
    internal static bool ProjectedRecurrence(WallpaperLayer layer, WallpaperPass pass, bool standalone)
    {
        if (layer is not { Source: WallpaperLayerSource.Image, Particle: null, Text: null, Rig: null, Skin: null } ||
            pass is not WallpaperDialect
            {
                Mask: null, NativeFallback: null, TimeOffset: null,
                Graph: { Steps.Length: 1, Feedback.Length: 0, History: null }
            } program || !Array.Exists(program.Instructions, static op => op.Op == WallpaperOpcode.Repeat))
            return false;
        if (standalone) return !program.TerminalMask && program.OpacityMask == null;
        if (layer.Passes.Length < 2 || !ReferenceEquals(layer.Passes[^1], pass) ||
            !program.TerminalMask || program.OpacityMask is not
                { Channels: 1, Encoded: false, Atlas: null, Stream: null, Video: null } mask ||
            mask.Width != mask.StoredWidth || mask.Height != mask.StoredHeight ||
            program.TextureMask != 3 || program.Samples >= WallpaperDialectHlsl.MaxSampleCost ||
            layer is not { ColorBlendMode: 0, Quad: null, Lighting: null }) return false;
        // Rebuild the previous native terminal as a direct draw on overflow.
        // A gate, blend, history or another projected kernel needs its own plan.
        foreach (var item in layer.Passes.AsSpan(0, layer.Passes.Length - 1))
            if (item is not { OpacityMask: null, TerminalMask: false, Graph: { Feedback.Length: 0, History: null } })
                return false;
        return layer.Passes[^2] is WallpaperShake or WallpaperWaves or WallpaperRipple or WallpaperFlow or WallpaperSpin &&
            layer.Passes[^2] is { Visibility: null, Graph.Steps.Length: 1 };
    }

    // A final RGB filter never produces a local texture. Charge its taps
    // against projected pixels only if the renderer can restore the exact
    // preceding draw and the filter provably preserves the input coverage.
    // Layer blending is performed once after either terminal is selected.
    internal static bool ProjectedColorFilter(WallpaperLayer layer, WallpaperPass pass, bool standalone)
    {
        if (layer is not { Source: WallpaperLayerSource.Image, Particle: null, Text: null, Rig: null,
                Skin: null, Lighting: null, Quad: null } ||
            pass is not WallpaperDialect { Samples: >= 4, NativeFallback: null, Visibility: null, Mask: null,
                OpacityMask: null, TerminalMask: false, TimeOffset: null, LitInput: false, RepeatSource: false,
                Graph: { Steps: [{ Inputs: [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }] }],
                    History: null, Feedback.Length: 0 } } shader ||
            !ReferenceEquals(layer.Passes[^1], pass)) return false;
        if (!PreservesInputAlpha(shader)) return false;
        if (standalone) return layer.Passes.Length == 1;
        if (layer.Passes.Length < 2 || layer.Passes[^2] is not WallpaperTint
            { Visibility: null, Graph.Steps.Length: 1 }) return false;
        foreach (var item in layer.Passes.AsSpan(0, layer.Passes.Length - 1))
            if (item is not { OpacityMask: null, TerminalMask: false, Visibility: null,
                Graph: { Feedback.Length: 0, History: null } }) return false;
        return true;
    }

    internal static bool PreservesInputAlpha(WallpaperDialect shader)
    {
        var code = shader.Instructions;
        if (code.Length < 4 || code[^1] is not { Op: WallpaperOpcode.Construct, B: >= 0 } output)
            return false;
        int alpha = output.D >= 0 ? output.D : output.C >= 0 ? output.C : output.B;
        return code[alpha] is { Op: WallpaperOpcode.Swizzle, Index: 0x103 } channel &&
            code[channel.A] is { Op: WallpaperOpcode.Sample, Index: 0 } sample &&
            code[sample.A].Op == WallpaperOpcode.UV;
    }

    private sealed partial class Loader
    {
        private WallpaperTargetPool _targets = new();
        private WallpaperTargetPool _candidateTargets = new();
        private const int CompositeLimit = 192 * 1024 * 1024;
        private const int WorkLimit = 64 * 1024 * 1024;
        private const int SampleLimit = LocalSampleLimit;
        private int _compositePixels = CompositeLimit;
        private int _passPixels = WorkLimit;
        private int _remainingPasses = WallpaperTargetPool.Capacity;
        private int _raySamples = SampleLimit;
        private WallpaperTargetPool _layerStart = new();
        private (int Composite, int Work, int Draws, int Samples, int Deferred, int Commits) _beforeLayer;
        private int _deferred;
        private int _commitCount;
        private bool _programBudgetHit;
        private bool _separateTerminalCost;
        private List<WallpaperObjectIr>? _backdropCaptures;
        private bool _replayingCaptures;
        private bool _heldScroll;
        private int ProgramLimit => (_retryingExpanded ? capacity!.Programs : WallpaperDialectHlsl.MaxPrograms) -
            (_replayingCaptures || _backdropCaptures == null ? 0 : (_heldScroll ? 1 : 0) + _sharedAdditivePrograms);

        private void BeginLayerBudget()
        {
            _layerStart.CopyFrom(_targets);
            _beforeLayer = (_compositePixels, _passPixels, _remainingPasses, _raySamples, _deferred, _commitCount);
        }

        private void RollbackLayerBudget()
        {
            _targets.CopyFrom(_layerStart);
            (_compositePixels, _passPixels, _remainingPasses, _raySamples, _deferred, _commitCount) = _beforeLayer;
        }

        // Carry the layer identity with a deferred graph. Binding the last layer
        // visited instead would link scripts and tracks to a different object.
        // Keep their positions so opacity folding never crosses a possible filter.
        private sealed record DeferredPass(WallpaperEffectIr Effect, bool Generic, JsonElement Owner,
            bool Hidden = false) : WallpaperPass(null, 0)
        {
            // A custom program with only a static substitute for its requested
            // texture must not evict a fully bound, script-controlled effect.
            internal bool Fallback { get; } = Generic && Effect.Graph is { } graph &&
                Array.Exists(graph.Steps, static step =>
                    !Empty(Field(step.Override, "usertextures")) || !Empty(Field(step.Material, "usertextures")));
        }
        private readonly HashSet<WallpaperRenderGraph> _deferredMasks = new(ReferenceEqualityComparer.Instance);

        private void DeferHiddenEffect(WallpaperEffectIr effect, List<WallpaperPass> passes)
        {
            if (effect.Graph is not { History: null, Feedback.Length: 0 } graph ||
                !graph.CanLower && !HasLayerInput(graph))
                Report(effect, WallpaperSceneLimitations.Script, "Hidden effect needs an unavailable input.");
            else if (_deferred == WallpaperTargetPool.Capacity)
                Report(effect, WallpaperSceneLimitations.Budget, "No optional graph capacity for hidden effect.");
            else
            {
                _deferred++;
                passes.Add(new DeferredPass(effect, true, _scriptOwner, Hidden: true) { Graph = graph });
            }
        }

        private bool DeferOptionalPass(WallpaperEffectIr effect, List<WallpaperPass> passes)
        {
            if (effect.Graph is not { CanLower: true, History: null, Feedback.Length: 0 } graph || RequiresOutput(effect))
                return false;
            bool filter = graph.Steps.Length > 1;
            bool generic = false;
            foreach (var step in graph.Steps)
            {
                if (step.Kind == WallpaperOperationKind.Copy) continue;
                if (step.Shader is not ("effects/blur_downsample4" or "effects/blur_gaussian" or
                    "effects/blur_precise_gaussian" or "effects/blur_combine")) filter = false;
                generic |= !Empty(Field(step.Material, "usershadervalues")) ||
                    !SupportedRouting(graph, step) || !SupportedInputs(step) ||
                    !SupportedOptions(step.Override, step.Shader) || !SupportedOptions(step.Material, step.Shader, step.Override);
            }
            // A newly supported falling pulse can otherwise occupy the only
            // terminal draw and evict an existing displacement or mask. Try it
            // in its original position after reserving the rest of the stack.
            if (!generic && graph.Steps is [{ Shader: "effects/pulse" } pulse] &&
                !Animated(pulse.Material) && !Animated(pulse.Override) &&
                TryBounds(new(pulse), descending: true, out var bounds) && bounds.X > bounds.Y &&
                InspectShader(pulse) != ShaderCompatibility.Incompatible)
                filter = true;
            // A disabled translator cannot fill generic slots. A placeholder here
            // would also prevent a later terminal opacity mask from folding.
            if (generic ? !allowDialect : !filter) return false;
            if (_deferred == WallpaperTargetPool.Capacity)
                Report(effect, WallpaperSceneLimitations.Budget, "Optional graph limit reached.");
            else
            {
                _deferred++;
                passes.Add(new DeferredPass(effect, generic, _scriptOwner) { Graph = graph });
            }
            return true;
        }

        private void FinalizeBudget(List<WallpaperLayer> layers)
        {
            if (_deferred == 0) return;
            AdmitDeferred(layers, generic: false);
            AdmitDeferred(layers, generic: true);
            AdmitDeferred(layers, generic: true, hidden: true);
            // A pending layer can still supply its own fully bound effects.
            // FinalizeBudget runs again after those layers have been admitted.
            if (_pendingLayers is not { Count: > 0 })
            {
                AdmitDeferred(layers, generic: true, fallback: true);
                AdmitDeferred(layers, generic: true, hidden: true, fallback: true);
            }
            // A rejected optional draw no longer separates the final static
            // mask from a compatible native operator. Restore its original UV
            // and precision without creating another intermediate texture.
            if (_deferredMasks.Count == 0) return;
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (layer.Passes is not [.., var previous, WallpaperOpacity { Visibility: null } alpha] ||
                    alpha.Graph == null || !_deferredMasks.Contains(alpha.Graph) || !CanAttachMask(previous)) continue;
                var passes = layer.Passes[..^1];
                passes[^1] = previous with { OpacityMask = alpha.Mask, TerminalMask = true };
                layers[i] = layer with { Passes = passes, Opacity = layer.Opacity * alpha.Alpha };
            }
        }

        private void AdmitDeferred(List<WallpaperLayer> layers, bool generic, bool hidden = false, bool fallback = false)
        {
            // A layer with a long stack of optional variations must not
            // monopolize the program table. Give each layer a turn, preserving
            // declaration order within its own graph and actual draw order.
            List<(int Round, int Index, int Pass)>? pending = null;
            for (int index = 0; index < layers.Count; index++)
            {
                var passes = layers[index].Passes;
                int round = 0;
                for (int i = 0; i < passes.Length; i++)
                {
                    if (passes[i] is not DeferredPass candidate || candidate.Generic != generic ||
                        candidate.Hidden != hidden) continue;
                    // Retain the original round even if an earlier fallback
                    // waits for a later allocation phase.
                    if (candidate.Fallback == fallback) (pending ??= []).Add((round, index, i));
                    round++;
                }
            }
            if (pending == null) return;
            if (generic) pending.Sort();
            int firstRound = pending.Count;
            List<(int Round, int Index, int Pass)>? gathers = null;
            for (int turn = 0; turn < pending.Count + (gathers?.Count ?? 0); turn++)
            {
                // Long directional kernels consume several programs and can
                // exhaust the sample budget. Upgrade existing image effects
                // before letting these optional graphs spend spare capacity.
                if (turn == pending.Count) UpgradeDialect(layers);
                bool last = turn >= pending.Count;
                var item = last ? gathers![turn - pending.Count] : pending[turn];
                var (_, index, i) = item;
                var passes = layers[index].Passes;
                var candidate = (DeferredPass)passes[i];
                cancellation.ThrowIfCancellationRequested();
                var effect = candidate.Effect;
                if (!FitsWithCandidate(layers, candidate))
                {
                    if (!generic && !hidden && (i + 1 == passes.Length || passes[i + 1] is not DeferredPass))
                        RememberStorageRetry(effect, i + 1 == passes.Length ? null : passes[i + 1].Graph);
                    Report(effect, WallpaperSceneLimitations.Budget,
                        "Optional filter would displace an admitted layer or effect.");
                    continue;
                }
                int operation = -1;
                var checkpoint = TextureCheckpoint();
                var previousOwner = _scriptOwner;
                bool previousTerminalCost = _separateTerminalCost;
                try
                {
                    _scriptOwner = candidate.Owner;
                    // Resolve hidden layer references only after reserving spare
                    // capacity. A rejected trial must release the linked texture.
                    effect = ResolveLayerInput(effect);
                    if (effect.Graph is not { CanLower: true }) continue;
                    if (ReadPass(effect, ref operation, nativeOnly: !generic, planOnly: generic) is { } pass)
                    {
                        if (generic && _imagePrograms != null && _captureRequests > 0 &&
                            pass is WallpaperDialect { HasDynamicInputs: false } single &&
                            Array.Exists(single.Textures, static p => p is { MipSource: { } source } &&
                                source == (p.Width, p.Height)))
                        {
                            // A newly usable single-level map must not take
                            // slots from a complete backdrop or its producer.
                            Report(effect, WallpaperSceneLimitations.Budget,
                                "Additional mip filter requires spare image capacity.", operation);
                            (_mipRetries ??= []).Add((effect.LayerIndex, effect.Index));
                            continue;
                        }
                        if (generic && !last && pass is WallpaperSequence filters &&
                            Array.Exists(filters.Operators, static op => op is WallpaperDialect d &&
                                Array.Exists(d.Instructions, static instruction => instruction.Op == WallpaperOpcode.LinearGather)))
                        {
                            (gathers ??= []).Add(item);
                            continue;
                        }
                        // Charge a rejected trial for parsing work, not for a
                        // compiler slot. Give multi-tap programs one later turn
                        // so that they cannot evict many cheap image transforms.
                        if (generic && turn < firstRound && pending.Count > 1 && pass is WallpaperDialect { Samples: >= 4 })
                        {
                            pending.Add(item);
                            continue;
                        }
                        var visibility = Switchable(effect) ? BindEffectVisibility(effect, !hidden) : null;
                        if (hidden && visibility == null) continue;
                        // Keep a validated local tint out of the programmable
                        // table. A real successor guarantees an RGBA8 output.
                        if (generic && visibility == null && i == 0 && passes.Length > 1 && passes[^1] is not DeferredPass &&
                            CanFilterOriginal(layers[index]) && pass is WallpaperDialect shader &&
                            effect.Graph is { History: null, Feedback.Length: 0, Steps:
                                [{ Inputs: [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }] }] })
                        {
                            if (passes[^1].Graph is { } tail && !_deferredMasks.Contains(tail) &&
                                MatchStaticTint(shader) is { } tint) pass = tint;
                            // Read the crop after wrapping UV. Reserve only a new
                            // slot saved here for outstanding captures.
                            else if (_backdropCaptures != null && !_heldScroll && _dialectPrograms.Count < ProgramLimit &&
                                WallpaperScroll.Match(shader with { Graph = effect.Graph }) is { } scroll &&
                                !_dialectPrograms.Exists(code => code.AsSpan().SequenceEqual(shader.Instructions)))
                                pass = scroll;
                        }
                        passes[i] = pass with { Graph = effect.Graph, Visibility = visibility };
                        if (generic && !FitsWithCandidate(layers, null) &&
                            !(fallback && TryReuseProgram(layers, passes, i)))
                        {
                            if (!_programBudgetHit && i == passes.Length - 2 &&
                                passes[i] is WallpaperDialect program &&
                                TryMaskedRecurrence(layers, index, effect, program)) continue;
                            passes[i] = candidate;
                            if (last && !_programBudgetHit && i == passes.Length - 1 &&
                                visibility == null && !hidden && !fallback && !Switchable(effect) &&
                                pass is WallpaperSequence sequenceTrial &&
                                Array.TrueForAll(sequenceTrial.Operators, static op => op is WallpaperDialect
                                    { HasDynamicInputs: false, NativeFallback: null, Samples: <= WallpaperDialectHlsl.MaxSampleCost }))
                            {
                                (_projectionRetries ??= []).Add(effect);
                                continue;
                            }
                            Report(effect, WallpaperSceneLimitations.Budget, _programBudgetHit
                                ? "Optional program exceeds the distinct shader limit."
                                : "Optional program exceeds the graph resource or sample budget.");
                        }
                        else if (generic)
                        {
                            WallpaperPass[] operators = pass is WallpaperSequence sequence ? sequence.Operators : [pass];
                            if (!CompileOperators(effect, operators, ref operation)) passes[i] = candidate;
                            else if (operators.Length == 1)
                            {
                                passes[i] = operators[0] with { Graph = effect.Graph, Visibility = visibility };
                                if (pass is WallpaperScroll) _heldScroll = true;
                            }
                        }
                    }
                    else Report(effect, WallpaperSceneLimitations.Effect,
                        "Unsupported filter inputs or variant.", operation);
                }
                catch (Exception e) when (IsDeclarationError(e))
                {
                    passes[i] = candidate;
                    Report(effect, FailureKind(e), "Invalid filter parameters or texture.", operation);
                }
                finally
                {
                    _scriptOwner = previousOwner;
                    if (passes[i] is DeferredPass)
                    {
                        _separateTerminalCost = previousTerminalCost;
                        ReleaseTextures(checkpoint);
                    }
                }
            }
            for (int index = 0; index < layers.Count; index++)
            {
                var passes = layers[index].Passes;
                if (!Array.Exists(passes, static pass => pass is DeferredPass)) continue;
                layers[index] = layers[index] with
                {
                    Passes = Array.FindAll(passes, pass => pass is not DeferredPass pending ||
                        pending.Generic != generic || pending.Hidden != hidden || pending.Fallback != fallback)
                };
            }
        }

        private List<WallpaperEffectIr>? _projectionRetries;

        // Retry a self-contained tail only after every ordinary draw, mask,
        // binding and storage alias has had its turn. No layer may depend on
        // a partial result. The original last operation remains a valid draw.
        private void RetryProjectedSequences(List<WallpaperLayer> layers, bool unaliased)
        {
            if (_projectionRetries == null) return;
            // Static layers are submitted at most once by SceneOrder. Plain
            // templates need neither an intermediate target nor a shader slot.
            bool available = unaliased && _videoSize == null &&
                (_dynamicPlan == null || !Array.Exists(_dynamicPlan.Templates, static t => t.Shader != null)) &&
                !layers.Exists(static l => l.Skin != null || l.Lighting != null || l.RasterizeText);
            foreach (var effect in _projectionRetries)
            {
                cancellation.ThrowIfCancellationRequested();
                int index = layers.FindIndex(layer => layer.SourceIndex == effect.LayerIndex);
                if (!available || index < 0 || !TryProjectedSequence(layers, index, effect))
                    Report(effect, WallpaperSceneLimitations.Budget,
                        "Optional program exceeds the graph resource or sample budget.");
            }
        }

        private bool TryProjectedSequence(List<WallpaperLayer> layers, int index, WallpaperEffectIr effect)
        {
            var layer = layers[index];
            if (layer is not { Source: WallpaperLayerSource.Image, Rig: null, Quad: null, Text: null,
                ColorBlendMode: 0, ImageDepth.Enabled: false, AdditionalComposition: false, Passes: [.., var prior] } ||
                effect.Graph is not { History: null, Feedback.Length: 0 } graph || HasLayerInput(graph) ||
                prior is not { Visibility: null, TerminalMask: false, OpacityMask: null, Graph.Steps.Length: 1 } ||
                NativeReads(prior) < 0 && prior is not WallpaperFoliage &&
                    (prior is not WallpaperDialect { NativeFallback: { } native, HasDynamicInputs: false, LitInput: false }
                    || NativeReads(native) < 0))
                return false;
            foreach (var pass in layer.Passes)
                if (pass.Graph is not { History: null, Feedback.Length: 0 }) return false;
            var checkpoint = TextureCheckpoint();
            var owner = _scriptOwner;
            bool retained = false;
            try
            {
                _scriptOwner = _namedLayers.At(effect.LayerIndex);
                int operation = -1;
                if (ReadPass(effect, ref operation, planOnly: true) is not WallpaperSequence sequence ||
                    _bindings != checkpoint.Bindings || _remainingFrames != checkpoint.Frames ||
                    !Array.TrueForAll(sequence.Operators, static op => op is WallpaperDialect
                        { HasDynamicInputs: false, NativeFallback: null })) return false;
                var passes = new WallpaperPass[layer.Passes.Length + 1];
                layer.Passes.CopyTo(passes, 0);
                passes[^1] = sequence with { Graph = graph, ProjectedReads = 0 };
                layers[index] = layer with { Passes = passes };
                if (!FitsWithCandidate(layers, null))
                {
                    // The viewport can lend capacity only if it can cover
                    // every intermediate read, even at the smallest size.
                    long reads = 0;
                    for (int i = 0; i < graph.Steps.Length - 1; i++)
                    {
                        var resource = graph.Resources[graph.Steps[i].Output];
                        if (!resource.TryResolve(layer.EffectWidth, layer.EffectHeight, out var spec)) return false;
                        reads += (long)spec.Width * spec.Height * ((WallpaperDialect)sequence.Operators[i]).Samples;
                    }
                    if (reads >= SampleLimit) return false;
                    passes[^1] = sequence with { Graph = graph, ProjectedReads = (int)reads };
                    if (!FitsWithCandidate(layers, null)) return false;
                }
                retained = CompileOperators(effect, sequence.Operators, ref operation);
                return retained;
            }
            catch (Exception ex) when (IsDeclarationError(ex))
            {
                return false;
            }
            finally
            {
                _scriptOwner = owner;
                if (!retained)
                {
                    layers[index] = layer;
                    ReleaseTextures(checkpoint);
                }
            }
        }

        // Last-priority substitutes may reuse a previously compiled program
        // before an unchanged terminal. The renderer already bills standalone
        // single reads against the viewport. Don't also bill their source
        // dimensions when retrying this intermediate draw. If any such
        // terminal later becomes local, replay charges it in full again.
        private bool TryReuseProgram(List<WallpaperLayer> layers, WallpaperPass[] passes, int index)
        {
            if (_programBudgetHit || _separateTerminalCost || index == passes.Length - 1 ||
                passes[^1] is not WallpaperDialect { HasProgram: true } ||
                passes[index] is not WallpaperDialect program) return false;
            foreach (var code in _dialectPrograms)
            {
                if (!code.AsSpan().SequenceEqual(program.Instructions)) continue;
                _separateTerminalCost = true;
                if (FitsWithCandidate(layers, null)) return true;
                _separateTerminalCost = false;
                break;
            }
            return false;
        }

        // A static R8 mask after a depth traversal reads the unchanged output
        // UV. Keep it outside the authored program, like a native terminal
        // mask, and retain the original masked native draw as a bypass.
        private bool TryMaskedRecurrence(List<WallpaperLayer> layers, int index, WallpaperEffectIr effect,
            WallpaperDialect program)
        {
            var layer = layers[index];
            if (layer.Passes.Length < 3 || Array.Exists(layer.Passes, static p => p is DeferredPass) ||
                layer.Passes[^1] is not WallpaperOpacity
                { Visibility: null, Script: null, Track: null, Mask: not null, TimeOffset: null,
                  OpacityMask: null, Graph: { Feedback.Length: 0, History: null } graph } alpha ||
                !_deferredMasks.Contains(graph) || program.OpacityMask != null || program.TerminalMask ||
                Number(Field(_scriptOwner, "colorBlendMode")) != 0 ||
                layer.SourceId is int id && _objects.GetValueOrDefault(id)?.Model?.Lighting == true)
                return false;
            var passes = layer.Passes[..^1];
            var terminal = program with { OpacityMask = alpha.Mask, TerminalMask = true };
            passes[^1] = terminal;
            var trial = layer with { Passes = passes, Opacity = layer.Opacity * alpha.Alpha };
            if (!ProjectedRecurrence(trial, terminal, standalone: false)) return false;
            layers[index] = trial;
            bool accepted = false;
            try
            {
                if (!FitsWithCandidate(layers, null) ||
                    CompileDialect(effect, terminal, effect.Graph!.Steps[0].OperationIndex) is not { } compiled)
                    return false;
                passes[^1] = compiled;
                accepted = true;
                return true;
            }
            finally
            {
                if (!accepted) layers[index] = layer;
            }
        }

        // Replay the bounded placement in actual draw order. Inserting a filter
        // may extend an earlier lifetime, or make a previous terminal draw local.
        private bool FitsWithCandidate(List<WallpaperLayer> layers, DeferredPass? candidate, bool packing = false)
        {
            _targets.Reset();
            _candidateTargets.StorageRejected = false;
            _programBudgetHit = false;
            _compositePixels = CompositeLimit;
            _passPixels = _retryingExpanded ? WallpaperSceneCapacity.Work : WorkLimit;
            _raySamples = _retryingExpanded ? capacity!.LocalReads : SampleLimit;
            _remainingPasses = WallpaperTargetPool.Capacity;
            _commitCount = 0;
            int graphIndex = 0;
            (int Composite, int Work, int Reads) before = default;
            for (int layerIndex = 0; layerIndex < layers.Count; layerIndex++)
            {
                var layer = layers[layerIndex];
                // The device builds both stacks but submits exactly one.
                // Reserve both sets of descriptors and closed lifetimes,
                // charging the larger execution cost in each category.
                bool alternative = packing && _retryingExpanded && layerIndex > 0 &&
                    layer.BasePasses is { Length: > 0 } original &&
                    ReferenceEquals(original, layers[layerIndex - 1].Passes);
                var remaining = (_compositePixels, _passPixels, _raySamples);
                if (alternative) (_compositePixels, _passPixels, _raySamples) = before;
                before = remaining;
                if (packing && layer.Passes.Length != 0)
                    _targets.BeginLayer(graphIndex++, CanShareTargets(layer));
                bool capture = layer.MaterializeSource;
                int w = layer.EffectWidth;
                int h = layer.EffectHeight;
                int index = 0;
                bool forwarded = false;
                var passes = layer.Passes;
                for (int i = 0; i < passes.Length; i++)
                {
                    var pass = passes[i];
                    if (pass is DeferredPass && !ReferenceEquals(pass, candidate)) continue;
                    int next = i + 1;
                    while (next < passes.Length && passes[next] is DeferredPass && !ReferenceEquals(passes[next], candidate))
                        next++;
                    int forward = next == passes.Length ? -1 : ForwardedColor(pass, w, h);
                    int lastRead = forward < 0 ? -1 : passes[next].Graph!.Resources[0].LastRead;
                    bool projected = next == passes.Length && (ProjectedRecurrence(layer, pass, index == 0) ||
                        ProjectedColorFilter(layer, pass, index == 0));
                    if (_separateTerminalCost && !capture && passes.Length == 1 &&
                        layer is { Rig: null, Skin: null, Particle: null, Text: null } &&
                        pass is WallpaperDialect { HasProgram: true, Samples: 1, NativeFallback: null,
                            TerminalMask: false, Graph: { Steps.Length: 1, History: null, Feedback.Length: 0 } })
                        projected = true;
                    if (!projected && pass is WallpaperDialect { TerminalMask: true } masked &&
                        (next != passes.Length || !masked.HasNativeTerminalMask)) return false;
                    // On the late replay the layer's actual terminal is known.
                    // A compiled, alpha-preserving color pass no longer uses a
                    // local target. The GPU planner still charges its complete
                    // projected cost and can reject the layer as one unit.
                    // Expanded stacks also reserve their terminal separately
                    // at the measured viewport or deformed triangle coverage.
                    bool terminal = next == passes.Length &&
                        (layer.OptionalStack || layer.RasterizeText || layer.FusedFill || layer.ProjectedCapture ||
                         pass is WallpaperDialect { ReplacesNativeKernel: true, NativeFallback: WallpaperPulse } ||
                         pass is WallpaperSequence { ProjectedReads: not null } ||
                         _pendingLayers == null && !capture && index > 0 &&
                         pass is WallpaperDialect { NativeFallback: null, HasProgram: true, Visibility: null,
                             TerminalMask: false, Graph: { History: null, Feedback.Length: 0, Steps.Length: 1 } } color &&
                         PreservesInputAlpha(color));
                    var patch = i > 0 ? passes[i - 1].Patch : null;
                    int? lease = patch != null ? -1 : pass.Patch != null ? PatchLastRead(passes, i) : null;
                    if (!TryPlace(pass, index++, w, h, capture, forwarded, forward, lastRead, projected, terminal,
                        lease, patch)) return false;
                    forwarded = forward > 0;
                }
                if (alternative)
                {
                    _compositePixels = Math.Min(_compositePixels, remaining._compositePixels);
                    _passPixels = Math.Min(_passPixels, remaining._passPixels);
                    _raySamples = Math.Min(_raySamples, remaining._raySamples);
                }
            }
            return true;
        }

        private bool ReservePass(WallpaperPass pass, int index, int width, int height, bool capture)
        {
            _programBudgetHit = false;
            return TryPlace(pass, index - (_deferred - _beforeLayer.Deferred), width, height, capture);
        }

        private bool TryPlace(WallpaperPass pass, int index, int width, int height, bool capture,
            bool forwarded = false, int forward = -1, int nextRead = -1, bool projected = false,
            bool terminal = false, int? lease = null, WallpaperPatch? patch = null)
        {
            _candidateTargets.StorageRejected = false;
            if (index >= 12) return false;
            var graph = pass.Graph!;
            if (!graph.Resources[^1].TryResolve(width, height, out var result) ||
                result != new WallpaperTargetSpec(width, height)) return false;
            bool snapshot = capture && index == 0;
            if (pass is WallpaperLayerCapture)
            {
                // One direct capture, no terminal draw. Pin the slot through
                // the last possible consumer even when paint order changes.
                int area = checked(width * height);
                if (!snapshot || _remainingPasses <= _commitCount || area > _compositePixels ||
                    area > _passPixels || _targets.Rent(result, int.MinValue, int.MaxValue) < 0) return false;
                _remainingPasses--;
                _compositePixels -= area;
                _passPixels -= area;
                return true;
            }
            int draws = graph.Steps.Length + (snapshot ? 1 : 0);
            int pixels = checked(width * height);
            int composite = index == 0 ? pixels : 0;
            long work = forwarded ? 0 : pixels - composite + (snapshot ? pixels : 0), samples = 0;
            // Copies appended after a graph consume command budget but never
            // rent ordinary scratch storage or advance the draw-lifetime clock.
            int commits = _commitCount + graph.CommitCount;
            // A patch replaces the preceding full local write with a clipped
            // draw and one boxed copy. The shared input is pinned until the
            // first non-patched consumer has finished reading it.
            if (patch != null)
            {
                if (forwarded || index == 0) return false;
                work = 2L * patch.Area;
                commits++;
            }
            if (_remainingPasses < draws + commits || _compositePixels < composite) return false;

            // Only materialize the preceding output when a following effect survives
            // lowering. Its write is the preceding draw; reads belong to this graph.
            int first = WallpaperTargetPool.Capacity - _remainingPasses + (snapshot ? 1 : 0);
            _candidateTargets.CopyFrom(_targets);
            if (pass is WallpaperDialect { CropCapture: true })
            {
                if (!snapshot || !terminal || !CanCropCapture(pass) ||
                    _candidateTargets.RentCaptureArea(width, height, first - 1, out _) < 0) return false;
            }
            else if (!forwarded && (index > 0 || snapshot) &&
                _candidateTargets.Rent(new(width, height), first - 1, first + (lease ?? graph.Resources[0].LastRead)) < 0)
                return false;
            if (graph.History != null && _candidateTargets.ReserveHistory(width, height) < 0) return false;
            foreach (var item in graph.Feedback)
            {
                if (!item.Initial.TryResolve(width, height, out var spec) ||
                    _candidateTargets.ReserveFeedback(item, spec) < 0) return false;
                // An exchange between two old values needs a snapshot before
                // any write-back. Retain it independently from all draw leases.
                if (item.InitialSource != null && _candidateTargets.Rent(spec, int.MinValue, int.MaxValue) < 0)
                    return false;
                int transfers = item.InitialSource != null ? 2 : item.WrittenResource > 0 ? 1 : 0;
                work += (long)spec.Width * spec.Height * transfers;
            }

            for (int i = 0; i < graph.Steps.Length; i++)
            {
                var step = graph.Steps[i];
                var resource = graph.Resources[step.Output];
                if (!resource.TryResolve(width, height, out var target)) return false;
                int size = checked(target.Width * target.Height);
                var operation = pass is WallpaperSequence sequence ? sequence.Operators[i] : pass;
                // The fixed four-read variant has no loops or external inputs.
                // Bill all reads against native work in addition to its target.
                if (operation is WallpaperChannelShift) work += (long)WallpaperChannelShift.Reads * size;
                int reads = LocalReads(operation, step);
                if (operation is WallpaperDialect program)
                {
                    if (!RegisterImageProgram(program))
                    {
                        _programBudgetHit = true;
                        return false;
                    }
                    // Independent rays may exceed the per-pixel limit only on
                    // a reduced local intermediate. Account for the minimum
                    // FBO extent, then charge every tap against the scene.
                    if (reads < 0) return false;
                    if (reads > WallpaperDialectHlsl.MaxIterations &&
                        Array.Exists(program.Instructions, static op => op.Op == WallpaperOpcode.LinearGather))
                    {
                        if (i == graph.Steps.Length - 1 || resource.Scale < 2 || program.TextureMask != 1 ||
                            pass.Patch != null || patch != null || reads != program.Samples ||
                            (long)size * reads > (long)pixels * WallpaperDialectHlsl.MaxIterations ||
                            reads != WallpaperDialectHlsl.SampleCost(program.Instructions, reducedGather: true)) return false;
                    }
                    else if (reads > WallpaperDialectHlsl.MaxSampleCost) return false;
                }
                if (pass.Patch is { } region) samples += region.Reads;
                else if (i != graph.Steps.Length - 1 || operation is WallpaperAxisFilter ||
                    operation is WallpaperScroll or WallpaperLayerMix || operation is WallpaperDialect && !projected && !terminal)
                    samples += (long)reads * size;
                if (i == graph.Steps.Length - 1) break;
                int last = forward == step.Output ? graph.Steps.Length + nextRead : resource.LastRead;
                if (graph.History?.WrittenResource != step.Output &&
                    _candidateTargets.Rent(target, first + i, first + last) < 0)
                    return false;
                work += size;
            }
            if (pass is WallpaperSequence { ProjectedReads: int transferred })
            {
                if (!terminal || transferred != 0 && samples != transferred) return false;
                samples -= transferred;
            }
            if (_passPixels < work || _raySamples < samples) return false;
            (_targets, _candidateTargets) = (_candidateTargets, _targets);
            _remainingPasses -= draws;
            _commitCount = commits;
            _passPixels -= (int)work;
            _compositePixels -= composite;
            _raySamples -= (int)samples;
            return true;
        }
    }
}
