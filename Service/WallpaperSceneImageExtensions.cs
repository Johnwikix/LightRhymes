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

        private void RememberImageEffect(WallpaperEffectIr effect)
        {
            if (!allowDialect || effect.Index < 0 || _imageRetries?.Count >= WallpaperTargetPool.Capacity ||
                effect.Graph is not { CanLower: true, History: null, Feedback.Length: 0 } ||
                effect.SourceId is not int id || _objects.GetValueOrDefault(id)?.Model is not
                    { Source: WallpaperLayerSource.Image, Texture: not null }) return;
            (_imageRetries ??= []).Add((effect.LayerIndex, effect.Index));
        }

        private bool CanRetryImages(List<WallpaperLayer> layers, WallpaperObjectIr[] objects)
        {
            if (_imageRetries == null || _dynamicRequested || _hasMeshes || _cameraTrack != null ||
                _videoSize != null || _projectionRetries != null || _storageRetries != null ||
                _textStorageRetries != null || layers.Exists(static layer => layer.ProjectedCapture ||
                    layer.RasterizeText || layer.Lighting != null || layer.Skin != null)) return false;
            foreach (var (owner, index) in _imageRetries)
            {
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
                Particle: null, Text: null, Skin: null, Rig: null, Lighting: null, Quad: null,
                ImageDepth.Enabled: false, ColorBlendMode: 0, Pixels.Video: null, Pixels.Stream: null,
                Pixels.Atlas: null, Pixels.Media: WallpaperMediaSlot.None } ||
                node.Id is not int id || _exportRequests.Contains(id) || GroupAncestor(node) != null ||
                (uint)index >= node.Effects.Length) return false;
            var effect = node.Effects[index];
            if (effect.Graph is not { CanLower: true, History: null, Feedback.Length: 0 } graph ||
                Switchable(effect) || Value(Field(effect.Instance, "visible")).ValueKind == JsonValueKind.False ||
                HasLayerInput(graph) || RequiresOutput(effect)) return false;
            foreach (var step in graph.Steps)
                if (step.Kind != WallpaperOperationKind.Draw || step.LayerTexture != null ||
                    Animated(step.Material) || Animated(step.Override) ||
                    !Empty(Field(step.Material, "usertextures")) || !Empty(Field(step.Override, "usertextures")))
                    return false;

            // Only insert between whole surviving effects in declaration
            // order. A folded opacity or a surface shared outside the stack
            // cannot safely be reinterpreted as an intermediate image.
            int previous = -1;
            foreach (var pass in layer.Passes)
            {
                if (!IndependentFilter(pass) || pass.Graph is not { } existing) return false;
                int ordinal = Array.FindIndex(node.Effects, item => item.Graph?.Resources == existing.Resources);
                if (ordinal <= previous || ordinal == index) return false;
                previous = ordinal;
                if (ordinal < index) insert++;
            }
            return true;
        }

        private static bool IndependentFilter(WallpaperPass pass)
        {
            if (pass is not { Visibility: null, Patch: null, TerminalMask: false, Graph:
                    { History: null, Feedback.Length: 0, CommitCount: 0 } graph } ||
                pass is WallpaperSequence { ProjectedReads: not null } || HasLayerInput(graph)) return false;
            for (int i = 0; i < graph.Steps.Length; i++)
            {
                var op = pass is WallpaperSequence sequence ? sequence.Operators[i] : pass;
                if (op is WallpaperDialect { HasDynamicInputs: true } or WallpaperDialect { LitInput: true } ||
                    graph.Steps[i].LayerTexture != null || WallpaperSceneCapacity.Reads(op, graph.Steps[i]) < 0)
                    return false;
            }
            return true;
        }

        private bool RetryImageEffects(List<WallpaperLayer> layers, WallpaperObjectIr[] objects,
            ref WallpaperTargetSlot[]? slots)
        {
            bool added = false;
            var replay = new List<WallpaperLayer>(layers.Count * 2);
            foreach (var (owner, index) in _imageRetries!)
            {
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
                    if (ReadPass(effect, ref operation, planOnly: true) is not { } filter ||
                        _bindings != checkpoint.Bindings || _remainingFrames != checkpoint.Frames) continue;
                    filter = filter with { Graph = effect.Graph };
                    if (!IndependentFilter(filter)) continue;
                    WallpaperPass[] passes = [.. layer.Passes.AsSpan(0, insert), filter, .. layer.Passes.AsSpan(insert)];
                    layers[at] = layer with { Passes = passes, BasePasses = layer.BasePasses ?? layer.Passes };
                    if (!FitsExpandedReads(layers)) continue;
                    // The same draw clock is replayed on the device. Charge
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
        }
    }
}
