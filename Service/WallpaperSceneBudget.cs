using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// CPU admission and D3D12 placement use the same closed intervals and storage keys.
// Addressing belongs to the logical view, so it does not prevent storage reuse.
internal sealed class WallpaperTargetPool
{
    internal const int Capacity = 128;
    private const int PixelLimit = 20 * 1024 * 1024;
    private const int ByteLimit = 4 * PixelLimit;
    private readonly record struct Lease(int Width, int Height, WallpaperTargetFormat Format, int LastRead);
    private readonly Lease[] _slots = new Lease[Capacity];
    private readonly record struct SharedKey(string Name, int Width, int Height, int Scale);
    private readonly record struct SharedTarget(int Slot, WallpaperTargetSpec Spec, Vector4? Clear);
    private readonly Dictionary<SharedKey, SharedTarget> _shared = [];
    private readonly List<WallpaperInstruction[]> _programs = [];
    private int _count;
    private int _remainingPixels = PixelLimit;
    private int _remainingBytes = ByteLimit;

    internal void Reset()
    {
        _count = 0;
        _remainingPixels = PixelLimit;
        _remainingBytes = ByteLimit;
        _shared.Clear();
        _programs.Clear();
    }

    internal void CopyFrom(WallpaperTargetPool source)
    {
        _count = source._count;
        _remainingPixels = source._remainingPixels;
        _remainingBytes = source._remainingBytes;
        source._slots.AsSpan(0, _count).CopyTo(_slots);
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
            _slots[i] = slot with { LastRead = lastRead };
            return i;
        }
        int pixels = width * height;
        // Charge at least one 64 KiB allocation unit per committed texture. The
        // device's actual tiling and driver-private overhead are implementation specific.
        long bytes = ((long)pixels * spec.BytesPerPixel + 65535) & ~65535L;
        if (_count == Capacity || pixels > _remainingPixels || bytes > _remainingBytes) return -1;
        _remainingPixels -= pixels;
        _remainingBytes -= (int)bytes;
        _slots[_count] = new(width, height, format, lastRead);
        return _count++;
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

    internal bool Register(WallpaperDialect program)
    {
        foreach (var previous in _programs)
            if (previous.AsSpan().SequenceEqual(program.Instructions)) return true;
        if (_programs.Count >= WallpaperDialectHlsl.MaxPrograms) return false;
        _programs.Add(program.Instructions);
        return true;
    }
}

internal sealed partial record WallpaperScene
{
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

    // A standalone, optional image filter runs at the physical viewport,
    // never at an intermediate target's size. The renderer applies its own
    // worst-case projection limit and can draw the original image on overflow.
    internal static bool ProjectedRecurrence(WallpaperLayer layer, WallpaperPass pass) =>
        layer is { Source: WallpaperLayerSource.Image, Particle: null, Text: null, Rig: null, Skin: null } &&
        pass is WallpaperDialect
        {
            Mask: null, OpacityMask: null, TerminalMask: false, NativeFallback: null,
            Graph: { Steps.Length: 1, Feedback.Length: 0, History: null }
        } program && Array.Exists(program.Instructions, static op => op.Op == WallpaperOpcode.Repeat);

    private sealed partial class Loader
    {
        private WallpaperTargetPool _targets = new();
        private WallpaperTargetPool _candidateTargets = new();
        private const int CompositeLimit = 192 * 1024 * 1024;
        private const int WorkLimit = 64 * 1024 * 1024;
        private const int SampleLimit = 64 * 1024 * 1024;
        private int _compositePixels = CompositeLimit;
        private int _passPixels = WorkLimit;
        private int _remainingPasses = WallpaperTargetPool.Capacity;
        private int _raySamples = SampleLimit;
        private readonly WallpaperTargetPool _layerStart = new();
        private (int Composite, int Work, int Draws, int Samples, int Deferred, int Commits) _beforeLayer;
        private int _deferred;
        private int _commitCount;
        private bool _programBudgetHit;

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
            bool Hidden = false) : WallpaperPass(null, 0);
        private readonly HashSet<WallpaperRenderGraph> _deferredMasks = new(ReferenceEqualityComparer.Instance);

        private void DeferHiddenEffect(WallpaperEffectIr effect, List<WallpaperPass> passes)
        {
            if (effect.Graph is not { CanLower: true, History: null, Feedback.Length: 0 } graph)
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
                generic |= !SupportedRouting(graph, step) || !SupportedInputs(step) ||
                    !SupportedOptions(step.Override, step.Shader) || !SupportedOptions(step.Material, step.Shader, step.Override);
            }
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

        private void AdmitDeferred(List<WallpaperLayer> layers, bool generic, bool hidden = false)
        {
            // A layer with a long stack of optional variations must not
            // monopolize the program table. Give each layer a turn, preserving
            // declaration order within its own graph and actual draw order.
            var pending = new List<(int Round, int Index, int Pass)>();
            for (int index = 0; index < layers.Count; index++)
            {
                var passes = layers[index].Passes;
                int round = 0;
                for (int i = 0; i < passes.Length; i++)
                    if (passes[i] is DeferredPass candidate && candidate.Generic == generic && candidate.Hidden == hidden)
                        pending.Add((round++, index, i));
            }
            if (pending.Count == 0) return;
            if (generic) pending.Sort();
            int firstRound = pending.Count;
            for (int turn = 0; turn < pending.Count; turn++)
            {
                var item = pending[turn];
                var (_, index, i) = item;
                var passes = layers[index].Passes;
                var candidate = (DeferredPass)passes[i];
                cancellation.ThrowIfCancellationRequested();
                var effect = candidate.Effect;
                if (!FitsWithCandidate(layers, candidate))
                {
                    Report(effect, WallpaperSceneLimitations.Budget,
                        "Optional filter would displace an admitted layer or effect.");
                    continue;
                }
                int operation = -1;
                var checkpoint = TextureCheckpoint();
                var previousOwner = _scriptOwner;
                try
                {
                    _scriptOwner = candidate.Owner;
                    if (ReadPass(effect, ref operation, nativeOnly: !generic, planOnly: generic) is { } pass)
                    {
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
                        passes[i] = pass with { Graph = effect.Graph, Visibility = visibility };
                        if (generic && !FitsWithCandidate(layers, null))
                        {
                            passes[i] = candidate;
                            Report(effect, WallpaperSceneLimitations.Budget, _programBudgetHit
                                ? "Optional program exceeds the distinct shader limit."
                                : "Optional program exceeds the graph resource or sample budget.");
                        }
                        else if (generic)
                        {
                            WallpaperPass[] operators = pass is WallpaperSequence sequence ? sequence.Operators : [pass];
                            if (!CompileOperators(effect, operators, ref operation)) passes[i] = candidate;
                            else if (operators.Length == 1)
                                passes[i] = operators[0] with { Graph = effect.Graph, Visibility = visibility };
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
                    if (passes[i] is DeferredPass) ReleaseTextures(checkpoint);
                }
            }
            for (int index = 0; index < layers.Count; index++)
            {
                var passes = layers[index].Passes;
                if (!Array.Exists(passes, static pass => pass is DeferredPass)) continue;
                layers[index] = layers[index] with
                {
                    Passes = Array.FindAll(passes, pass => pass is not DeferredPass pending ||
                        pending.Generic != generic || pending.Hidden != hidden)
                };
            }
        }

        // Replay the bounded placement in actual draw order. Inserting a filter
        // may extend an earlier lifetime, or make a previous terminal draw local.
        private bool FitsWithCandidate(List<WallpaperLayer> layers, DeferredPass? candidate)
        {
            _targets.Reset();
            _programBudgetHit = false;
            _compositePixels = CompositeLimit;
            _passPixels = WorkLimit;
            _raySamples = SampleLimit;
            _remainingPasses = WallpaperTargetPool.Capacity;
            _commitCount = 0;
            foreach (var layer in layers)
            {
                bool capture = layer.Source != WallpaperLayerSource.Image;
                int w = capture ? layer.SourceWidth : layer.Pixels.Atlas?.Width ?? layer.Pixels.Width;
                int h = capture ? layer.SourceHeight : layer.Pixels.Atlas?.Height ?? layer.Pixels.Height;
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
                    bool projected = next == passes.Length && index == 0 && ProjectedRecurrence(layer, pass);
                    if (!TryPlace(pass, index++, w, h, capture, forwarded, forward, lastRead, projected)) return false;
                    forwarded = forward > 0;
                }
            }
            return true;
        }

        private bool ReservePass(WallpaperPass pass, int index, int width, int height, bool capture)
            => TryPlace(pass, index - (_deferred - _beforeLayer.Deferred), width, height, capture);

        private bool TryPlace(WallpaperPass pass, int index, int width, int height, bool capture,
            bool forwarded = false, int forward = -1, int nextRead = -1, bool projected = false)
        {
            if (index >= 12) return false;
            var graph = pass.Graph!;
            if (!graph.Resources[^1].TryResolve(width, height, out var result) ||
                result != new WallpaperTargetSpec(width, height)) return false;
            bool snapshot = capture && index == 0;
            int draws = graph.Steps.Length + (snapshot ? 1 : 0);
            int pixels = checked(width * height);
            int composite = index == 0 ? pixels : 0;
            long work = forwarded ? 0 : pixels - composite + (snapshot ? pixels : 0), samples = 0;
            // Copies appended after a graph consume command budget but never
            // rent ordinary scratch storage or advance the draw-lifetime clock.
            int commits = _commitCount + graph.CommitCount;
            if (_remainingPasses < draws + commits || _compositePixels < composite) return false;

            // Only materialize the preceding output when a following effect survives
            // lowering. Its write is the preceding draw; reads belong to this graph.
            int first = WallpaperTargetPool.Capacity - _remainingPasses + (snapshot ? 1 : 0);
            _candidateTargets.CopyFrom(_targets);
            if (!forwarded && (index > 0 || snapshot) &&
                _candidateTargets.Rent(new(width, height), first - 1, first + graph.Resources[0].LastRead) < 0)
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
                if (operation is WallpaperDialect program)
                {
                    if (!_candidateTargets.Register(program))
                    {
                        _programBudgetHit = true;
                        return false;
                    }
                    if ((uint)program.Samples > WallpaperDialectHlsl.MaxSampleCost) return false;
                    if (!projected) samples += (long)program.Samples * size;
                }
                if (i == graph.Steps.Length - 1) break;
                int last = forward == step.Output ? graph.Steps.Length + nextRead : resource.LastRead;
                if (graph.History?.WrittenResource != step.Output &&
                    _candidateTargets.Rent(target, first + i, first + last) < 0)
                    return false;
                work += size;
                if (operation is WallpaperGodRays rays && step.Shader == "effects/godrays_cast")
                    samples += (long)rays.Samples * size;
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
