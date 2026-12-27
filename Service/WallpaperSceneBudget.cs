using System;
using System.Collections.Generic;
using System.Numerics;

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

        // Only independent, static filter chains may wait for spare capacity. They
        // have no layer bindings, timeline owner, visibility or sample-count state.
        // Keep their positions so opacity folding never crosses a possible filter.
        private sealed record DeferredPass(WallpaperEffectIr Effect, bool Generic) : WallpaperPass(null, 0);
        private readonly HashSet<WallpaperRenderGraph> _deferredMasks = new(ReferenceEqualityComparer.Instance);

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
                passes.Add(new DeferredPass(effect, generic) { Graph = graph });
            }
            return true;
        }

        private void FinalizeBudget(List<WallpaperLayer> layers)
        {
            if (_deferred == 0) return;
            AdmitDeferred(layers, generic: false);
            AdmitDeferred(layers, generic: true);
            // A rejected optional draw no longer separates the final static
            // mask from a compatible native operator. Restore its original UV
            // and precision without creating another intermediate texture.
            if (_deferredMasks.Count == 0) return;
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (layer.Passes is not [.., var previous, WallpaperOpacity alpha] ||
                    alpha.Graph == null || !_deferredMasks.Contains(alpha.Graph) || !CanAttachMask(previous)) continue;
                var passes = layer.Passes[..^1];
                passes[^1] = previous with { OpacityMask = alpha.Mask, TerminalMask = true };
                layers[i] = layer with { Passes = passes, Opacity = layer.Opacity * alpha.Alpha };
            }
        }

        private void AdmitDeferred(List<WallpaperLayer> layers, bool generic)
        {
            for (int index = 0; index < layers.Count; index++)
            {
                var passes = layers[index].Passes;
                bool omitted = false;
                for (int i = 0; i < passes.Length; i++)
                {
                    if (passes[i] is not DeferredPass candidate || candidate.Generic != generic) continue;
                    cancellation.ThrowIfCancellationRequested();
                    var effect = candidate.Effect;
                    if (!FitsWithCandidate(layers, candidate))
                    {
                        Report(effect, WallpaperSceneLimitations.Budget,
                            "Optional filter would displace an admitted layer or effect.");
                        omitted = true;
                        continue;
                    }
                    int operation = -1;
                    var checkpoint = TextureCheckpoint();
                    try
                    {
                        if (ReadPass(effect, ref operation, nativeOnly: !generic) is { } pass)
                        {
                            passes[i] = pass with { Graph = candidate.Graph };
                            if (generic && !FitsWithCandidate(layers, null))
                            {
                                passes[i] = candidate;
                                Report(effect, WallpaperSceneLimitations.Budget,
                                    "Optional program would exceed the admitted sample budget.");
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
                        if (passes[i] is DeferredPass)
                        {
                            ReleaseTextures(checkpoint);
                            omitted = true;
                        }
                    }
                }
                if (omitted) layers[index] = layers[index] with
                {
                    Passes = Array.FindAll(passes, pass => pass is not DeferredPass pending || pending.Generic != generic)
                };
            }
        }

        // Replay the bounded placement in actual draw order. Inserting a filter
        // may extend an earlier lifetime, or make a previous terminal draw local.
        private bool FitsWithCandidate(List<WallpaperLayer> layers, DeferredPass? candidate)
        {
            _targets.Reset();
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
                foreach (var pass in layer.Passes)
                {
                    if (pass is DeferredPass && !ReferenceEquals(pass, candidate)) continue;
                    if (!TryPlace(pass, index++, w, h, capture)) return false;
                }
            }
            return true;
        }

        private bool ReservePass(WallpaperPass pass, int index, int width, int height, bool capture)
            => TryPlace(pass, index - (_deferred - _beforeLayer.Deferred), width, height, capture);

        private bool TryPlace(WallpaperPass pass, int index, int width, int height, bool capture)
        {
            if (index >= 12) return false;
            var graph = pass.Graph!;
            if (!graph.Resources[^1].TryResolve(width, height, out var result) ||
                result != new WallpaperTargetSpec(width, height)) return false;
            bool snapshot = capture && index == 0;
            int draws = graph.Steps.Length + (snapshot ? 1 : 0);
            int pixels = checked(width * height);
            int composite = index == 0 ? pixels : 0;
            long work = pixels - composite + (snapshot ? pixels : 0), samples = 0;
            // Copies appended after a graph consume command budget but never
            // rent ordinary scratch storage or advance the draw-lifetime clock.
            int commits = _commitCount + graph.CommitCount;
            if (_remainingPasses < draws + commits || _compositePixels < composite) return false;

            // Only materialize the preceding output when a following effect survives
            // lowering. Its write is the preceding draw; reads belong to this graph.
            int first = WallpaperTargetPool.Capacity - _remainingPasses + (snapshot ? 1 : 0);
            _candidateTargets.CopyFrom(_targets);
            if ((index > 0 || snapshot) &&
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
                    if (!_candidateTargets.Register(program) ||
                        (uint)program.Samples > WallpaperDialectHlsl.MaxSamples) return false;
                    samples += (long)program.Samples * size;
                }
                if (i == graph.Steps.Length - 1) break;
                if (graph.History?.WrittenResource != step.Output &&
                    _candidateTargets.Rent(target, first + i, first + resource.LastRead) < 0)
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
