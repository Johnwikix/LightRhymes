using System;
using System.Collections.Generic;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        // A diagnostic list can fill up before a later effect is considered.
        // Retain bounded declaration indices independently of that list.
        private SortedSet<(int Layer, int Effect)>? _imageRetries;
        private HashSet<(int Layer, int Effect)>? _mipRetries;

        private void RememberImageEffect(WallpaperEffectIr effect)
        {
            if (!allowDialect || effect.Index < 0 || _imageRetries?.Count >= WallpaperTargetPool.Capacity ||
                effect.Graph is not { History: null, Feedback.Length: 0 } graph ||
                !graph.CanLower && LocalProducer(effect) == null ||
                effect.SourceId is not int id || _objects.GetValueOrDefault(id)?.Model is not
                    { Source: WallpaperLayerSource.Image, Texture: not null }) return;
            (_imageRetries ??= []).Add((effect.LayerIndex, effect.Index));
        }

        private bool CanRetryImages(List<WallpaperLayer> layers, WallpaperObjectIr[] objects)
        {
            if (_imageRetries == null || _dynamicRequested && _mipRetries == null || _hasMeshes || _cameraTrack != null ||
                _videoSize != null || _projectionRetries != null ||
                _textStorageRetries != null || layers.Exists(static layer => layer.RasterizeText)) return false;
            foreach (var (owner, index) in _imageRetries)
            {
                if (_dynamicRequested && _mipRetries?.Contains((owner, index)) != true) continue;
                var layer = layers.Find(l => l.SourceIndex == owner);
                if (layer != null && TryInsertAt(layer, objects[owner], index, out _)) return true;
            }
            return false;
        }

        private bool TryInsertAt(WallpaperLayer layer, WallpaperObjectIr node, int index, out int insert)
        {
            try { return FindInsertionPoint(layer, node, index, out insert); }
            catch (Exception error) when (IsDeclarationError(error))
            {
                // An invalid optional declaration must not reject a valid base image.
                insert = 0;
                return false;
            }
        }

        private bool FindInsertionPoint(WallpaperLayer layer, WallpaperObjectIr node, int index, out int insert)
        {
            insert = 0;
            if (layer is not { Source: WallpaperLayerSource.Image, Passes.Length: < 12,
                Particle: null, Text: null, Quad: null, ProjectedCapture: false,
                ImageDepth.Enabled: false, Pixels.Video: null, Pixels.Stream: null,
                Pixels.Atlas: null, Pixels.Media: WallpaperMediaSlot.None } ||
                layer.Rig != null && layer.Skin == null ||
                node.Id is not int id || _exportRequests.Contains(id) || GroupAncestor(node) != null ||
                (uint)index >= node.Effects.Length) return false;
            var effect = node.Effects[index];
            if (effect.Graph is not { History: null, Feedback.Length: 0 } graph ||
                Switchable(effect) || Value(Field(effect.Instance, "visible")).ValueKind == JsonValueKind.False ||
                (!graph.CanLower || HasLayerInput(graph)) && LocalProducer(effect) == null || RequiresOutput(effect)) return false;
            foreach (var step in graph.Steps)
                if (step.Kind != WallpaperOperationKind.Draw || step.LayerTexture != null ||
                    Animated(step.Material) || Animated(step.Override) ||
                    !Empty(Field(step.Material, "usertextures")) || !Empty(Field(step.Override, "usertextures")))
                    return false;

            // Only insert between whole surviving effects in declaration
            // order. Keep an entire group of folded masks on the same side.
            int previous = -1;
            foreach (var pass in layer.Passes)
            {
                // Lighting is charged at the first local target on the GPU.
                // It must remain the same local operation in both stacks.
                bool lit = layer.Lighting != null && ReferenceEquals(pass, layer.Passes[0]);
                if (lit && (layer.Passes.Length < 2 || pass is not WallpaperDialect { LitInput: true }) ||
                    !IndependentFilter(pass, lit, retained: true) || pass.Graph is not { } existing) return false;
                var declared = (pass as WallpaperSequence)?.Consumer ?? existing;
                int ordinal = Array.FindIndex(node.Effects, item => item.Graph?.Resources == declared.Resources);
                int last = pass is WallpaperOpacity opacity ? Math.Max(ordinal, opacity.LastOpacityIndex) : ordinal;
                if (ordinal <= previous || ordinal <= index && index <= last) return false;
                previous = last;
                if (ordinal < index) insert++;
            }
            // Preserve the terminal draw that owns the scene-color read.
            // A dynamic clone must also retain its existing source contract.
            if (layer.ColorBlendMode != 0 && insert == layer.Passes.Length) return false;
            if (_dynamicRequested && (insert == 0 || insert == layer.Passes.Length)) return false;
            return layer.Lighting == null || insert > 0;
        }

        private static bool IndependentFilter(WallpaperPass pass, bool litSource = false, bool retained = false)
        {
            if (pass is not { Visibility: null, Patch: null, TerminalMask: false, Graph:
                    { History: null, Feedback.Length: 0, CommitCount: 0 } graph } ||
                pass is WallpaperSequence { ProjectedReads: not null } || HasLayerInput(graph)) return false;
            for (int i = 0; i < graph.Steps.Length; i++)
            {
                var op = pass is WallpaperSequence sequence ? sequence.Operators[i] : pass;
                // Existing draws are retained by reference in both stacks and
                // linked once. An inserted draw cannot add any controller.
                if (!retained && op is WallpaperDialect { HasDynamicInputs: true } ||
                    !litSource && op is WallpaperDialect { LitInput: true } ||
                    graph.Steps[i].LayerTexture != null || WallpaperSceneCapacity.Reads(op, graph.Steps[i]) < 0)
                    return false;
            }
            return true;
        }

        private bool RetryImageEffects(List<WallpaperLayer> layers, WallpaperObjectIr[] objects,
            ref WallpaperTargetSlot[]? slots, bool mipOnly)
        {
            bool added = false;
            var replay = new List<WallpaperLayer>(layers.Count * 2);
            var candidates = new List<(int Layer, int Effect)>(_imageRetries!);
            int ordinary = candidates.Count;
            for (int turn = 0; turn < candidates.Count; turn++)
            {
                var (owner, index) = candidates[turn];
                if ((mipOnly || _dynamicRequested) && _mipRetries?.Contains((owner, index)) != true) continue;
                cancellation.ThrowIfCancellationRequested();
                int at = layers.FindIndex(l => l.SourceIndex == owner);
                var node = objects[owner];
                if (at < 0 || !TryInsertAt(layers[at], node, index, out int insert)) continue;
                var layer = layers[at];
                var saved = _scriptOwner;
                var checkpoint = TextureCheckpoint();
                int programs = _dialectPrograms.Count;
                int reservations = _imagePrograms?.Count ?? 0;
                int diagnostics = _diagnostics.Count;
                int omitted = _omittedDiagnostics;
                var limitations = _limitations;
                bool retained = false;
                try
                {
                    _scriptOwner = node.Instance;
                    var effect = ResolvePrograms(node.Effects[index]);
                    int operation = -1;
                    var planned = effect.Graph is { CanLower: false }
                        ? PlanLinkedImage(effect) : ReadPass(effect, ref operation, planOnly: true);
                    if (planned is not { } filter ||
                        _bindings != checkpoint.Bindings || _remainingFrames != checkpoint.Frames) continue;
                    if (filter is WallpaperSequence { Consumer: not null }) effect = effect with { Graph = filter.Graph };
                    else filter = filter with { Graph = effect.Graph };
                    if (!IndependentFilter(filter)) continue;
                    // Give independent stacks first claim on the device's
                    // optional reads. A wide gather on a large surface can
                    // otherwise evict several fully drawable effects. The
                    // second turn revalidates the insertion and its inputs.
                    if (turn < ordinary && ordinary > 1 &&
                        (layer.ColorBlendMode != 0 || Array.Exists(layer.Passes, HasController) ||
                         filter is WallpaperSequence rays && Array.Exists(rays.Operators, static op =>
                             op is WallpaperDialect { Samples: > WallpaperDialectHlsl.MaxSampleCost })))
                    {
                        candidates.Add((owner, index));
                        continue;
                    }
                    WallpaperPass[] passes = [.. layer.Passes.AsSpan(0, insert), filter, .. layer.Passes.AsSpan(insert)];
                    layers[at] = layer with { Passes = passes, BasePasses = layer.BasePasses ?? layer.Passes };
                    if (!FitsExpandedReads(layers)) continue;
                    // The same draw clock is replayed on the device. Reserve
                    // both command lists and allow aliasing between them.
                    replay.Clear();
                    foreach (var item in layers)
                    {
                        if (item.BasePasses is { Length: > 0 } original)
                            replay.Add(item with { Passes = original, BasePasses = null });
                        replay.Add(item);
                    }
                    if (!FitsWithCandidate(replay, null, packing: true) || _targets.Pack() is not { } packed)
                        continue;
                    WallpaperPass[] ops = filter is WallpaperSequence sequence ? sequence.Operators : [filter];
                    if (!CompileOperators(effect, ops, ref operation)) continue;
                    if (filter is not WallpaperSequence) passes[insert] = ops[0] with { Graph = effect.Graph };
                    slots = packed;
                    retained = true;
                    added = true;
                    _diagnostics.RemoveAll(d => d.LayerIndex == owner && d.EffectIndex == index &&
                        d.Stage == WallpaperDiagnosticStage.Lowering && d.Limitation == WallpaperSceneLimitations.Budget);
                }
                catch (Exception error) when (IsDeclarationError(error))
                {
                    // The original draw remains valid if optional inputs fail.
                }
                finally
                {
                    _scriptOwner = saved;
                    if (!retained)
                    {
                        layers[at] = layer;
                        ReleaseTextures(checkpoint);
                        int extra = _dialectPrograms.Count - programs;
                        if (extra > 0) _dialectPrograms.RemoveRange(programs, extra);
                        if (_imagePrograms is { } entries && entries.Count > reservations)
                            entries.RemoveRange(reservations, entries.Count - reservations);
                        _diagnostics.RemoveRange(diagnostics, _diagnostics.Count - diagnostics);
                        _omittedDiagnostics = omitted;
                        _limitations = limitations;
                    }
                }
            }
            return added;

            static bool HasController(WallpaperPass pass) =>
                pass is WallpaperDialect { HasDynamicInputs: true } ||
                pass is WallpaperSequence sequence && Array.Exists(sequence.Operators,
                    static op => op is WallpaperDialect { HasDynamicInputs: true });
        }
    }
}
