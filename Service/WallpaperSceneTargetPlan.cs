using System;
using System.Collections.Generic;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// Logical targets retain their own size, views and resource states. Each bit
// reserves one layer with a pass graph, including skipped draws and conditional
// branches. Direct sprites and labels never rent a target or consume a bit.
internal readonly record struct WallpaperTargetSlot(WallpaperTargetSpec Spec, int Group, UInt128 Layers);

internal sealed record WallpaperTargetPlan(WallpaperTargetSlot[] Slots, WallpaperLayer[] Layers,
    WallpaperRenderGraph[] Additions)
{
    internal bool Added(WallpaperPass pass)
    {
        foreach (var graph in Additions)
            if (ReferenceEquals(graph, pass.Graph)) return true;
        return false;
    }
}

internal sealed partial class WallpaperTargetPool
{
    private UInt128 _layer;
    private readonly UInt128[]? _users;

    // Only the last-priority CPU replay defers charging storage to Pack.
    // Every ordinary admission keeps the original committed-texture guard.
    internal WallpaperTargetPool(bool packing, bool expanded = false) : this(null, expanded)
    {
        if (packing) _users = new UInt128[Capacity];
    }

    internal bool Complete => plan == null || _count == plan.Slots.Length;

    internal void BeginLayer(int graphIndex, bool shareable = true) =>
        _layer = shareable && (uint)graphIndex < Capacity ? UInt128.One << graphIndex : UInt128.MaxValue;

    private bool CheckLease(int index, WallpaperTargetSpec spec, int write, int lastRead, bool first = false)
    {
        UInt128 usage = write == int.MinValue || lastRead == int.MaxValue ? UInt128.MaxValue : _layer;
        if (_users != null)
            _users[index] = first ? usage : _users[index] | usage;
        if (plan == null) return true;
        if ((uint)index >= (uint)plan.Slots.Length || usage == 0) return false;
        var slot = plan.Slots[index];
        return slot.Spec.Width == spec.Width && slot.Spec.Height == spec.Height &&
            slot.Spec.Format == spec.Format && (slot.Layers & usage) == usage;
    }

    // Largest first means each physical group's first logical target pays
    // its maximum storage. Never co-locate different formats or two targets
    // that participate in the same layer, even if their draw ranges differ.
    internal WallpaperTargetSlot[]? Pack()
    {
        if (_users == null) return null;
        Span<int> order = stackalloc int[Capacity];
        for (int i = 0; i < _count; i++)
        {
            int j = i;
            int pixels = _slots[i].Width * _slots[i].Height;
            while (j > 0 && _slots[order[j - 1]].Width * _slots[order[j - 1]].Height < pixels)
            {
                order[j] = order[j - 1];
                j--;
            }
            order[j] = i;
        }

        var slots = new WallpaperTargetSlot[_count];
        Span<UInt128> occupied = stackalloc UInt128[Capacity];
        Span<WallpaperTargetFormat> formats = stackalloc WallpaperTargetFormat[Capacity];
        int groups = 0;
        int pixelsLeft = expanded ? WallpaperSceneCapacity.TargetPixels : PixelLimit;
        int bytesLeft = expanded ? WallpaperSceneCapacity.TargetBytes : ByteLimit;
        foreach (int i in order[.._count])
        {
            var item = _slots[i];
            var spec = new WallpaperTargetSpec(item.Width, item.Height, item.Format);
            var usage = _users[i];
            if (usage == 0) return null;
            int group = 0;
            while (group < groups && (formats[group] != item.Format || (occupied[group] & usage) != 0)) group++;
            if (group == groups)
            {
                int pixels = item.Width * item.Height;
                pixelsLeft -= pixels;
                bytesLeft -= (pixels * spec.BytesPerPixel + 65535) & ~65535;
                if (pixelsLeft < 0 || bytesLeft < 0) return null;
                formats[group] = item.Format;
                occupied[group] = 0;
                groups++;
            }
            occupied[group] |= usage;
            slots[i] = new(spec, group, usage);
        }
        // Expanded plans require full device preflight even if every
        // resource needs its own heap.
        return expanded || groups < _count ? slots : null;
    }
}

internal sealed partial record WallpaperScene
{
    internal WallpaperTargetPlan? TargetPlan { get; init; }

    // A masked shader template needs its own target after static placement.
    // Direct clones and movable leaves never extend a static target lease.
    private static bool RequiresTemplateTargets(WallpaperDynamicPlan plan) =>
        Array.Exists(plan.Templates, static t => t.Shader != null && t.Opacity != null);

    internal bool SupportsExpandedPlan => DynamicPlan == null || !RequiresTemplateTargets(DynamicPlan);

    internal bool VerifyTargetPlan() => TargetPlan is { } plan &&
        ReferenceEquals(Layers, plan.Layers) && (DynamicPlan == null || Expanded && SupportsExpandedPlan);

    // DecodeShared replaces passes and pixels in-place but retains graph
    // identity. Remove only the added operations from the decoded arrays.
    internal WallpaperScene WithoutTargetAliases()
    {
        if (TargetPlan is not { } plan) return this;
        var layers = (WallpaperLayer[])Layers.Clone();
        for (int i = 0; i < layers.Length; i++)
        {
            var layer = layers[i];
            if (layer.Passes is [WallpaperBlend { InlineCapture: true }])
            {
                layers[i] = layer with { ProjectedCapture = true };
                continue;
            }
            if (!Array.Exists(layer.Passes, plan.Added)) continue;
            layers[i] = layer with { Passes = Array.FindAll(layer.Passes, pass => !plan.Added(pass)) };
        }
        return this with { Layers = layers, TargetPlan = null };
    }

    private sealed partial class Loader
    {
        private bool _retryingExpanded;
        private int _budgetLayer = -1;

        private bool CanRetryExpanded(WallpaperObjectIr node)
        {
            if (node.Model is not { Texture: null, TextureBinding: null, ImageProgram: null,
                    Graph: not null, ImageDepth.Enabled: false, Lighting: false } ||
                node.Effects.Length is 0 or > 12 || node.Mesh != null || _videoSize != null ||
                !Empty(Field(node.Instance, "particle")) || !Empty(Field(node.Instance, "text")) ||
                IsGroup(node) || GroupAncestor(node) != null ||
                node.Id is int id && (_exportRequests.Contains(id) ||
                    _parentIds.Contains(id) && !IndependentFullscreen(node, id) ||
                    !ReferenceEquals(_objects.GetValueOrDefault(id), node))) return false;
            if (_budgetLayer != node.Index) return false;
            foreach (var effect in node.Effects)
            {
                if (!Switchable(effect) && Value(Field(effect.Instance, "visible")).ValueKind == JsonValueKind.False)
                    continue;
                if (effect.Graph is not { CanLower: true, History: null, Feedback.Length: 0 } graph ||
                    HasLayerInput(graph) || Array.Exists(graph.Steps, static step => step.LayerTexture != null))
                    return false;
            }
            return true;
        }

        private bool TryExpandedLayer(List<WallpaperLayer> layers, int index, WallpaperObjectIr node,
            ref WallpaperTargetSlot[]? slots)
        {
            var layer = layers[index];
            if (layer is not { MaterializeSource: true, Source: WallpaperLayerSource.Compose or
                WallpaperLayerSource.Fullscreen or WallpaperLayerSource.Fill, Passes.Length: > 0,
                Particle: null, Skin: null, Rig: null, Quad: null, Text: null, Lighting: null,
                ProjectedCapture: false, ImageDepth.Enabled: false }) return false;

            // Complete stacks only. An omitted hidden effect or a gate that
            // fell back to the saved value cannot be recovered by this plan.
            int count = 0;
            foreach (var effect in node.Effects)
            {
                bool toggle = Switchable(effect);
                if (!toggle && Value(Field(effect.Instance, "visible")).ValueKind == JsonValueKind.False) continue;
                if (count >= layer.Passes.Length || toggle && layer.Passes[count].Visibility == null) return false;
                count++;
            }
            if (count != layer.Passes.Length || !FitsExpandedReads(layers) ||
                !FitsWithCandidate(layers, null, packing: true) ||
                _targets.Pack() is not { } packed) return false;
            slots = packed;
            return true;
        }

        // The local part is independent of the viewport. Refuse a prefix
        // that can never run, even when its final quad covers just one pixel.
        private bool FitsExpandedReads(List<WallpaperLayer> layers, int reserved = 0)
        {
            long total = capacity!.ExtraReads - reserved;
            long variable = capacity.VariableReads - reserved;
            foreach (var layer in layers)
            {
                if (!layer.OptionalStack) continue;
                int width = layer.EffectWidth;
                int height = layer.EffectHeight;
                if (layer.MaterializeSource) total -= (long)width * height;
                for (int p = 0; p < layer.Passes.Length; p++)
                {
                    var pass = layer.Passes[p];
                    if (pass.Graph is not { History: null, Feedback.Length: 0, CommitCount: 0 } graph ||
                        pass.Patch != null || pass is WallpaperSequence { ProjectedReads: not null }) return false;
                    for (int i = 0; i < graph.Steps.Length; i++)
                    {
                        var step = graph.Steps[i];
                        var op = pass is WallpaperSequence sequence ? sequence.Operators[i] : pass;
                        int reads = WallpaperSceneCapacity.Reads(op, step);
                        if (reads < 0) return false;
                        if (p == layer.Passes.Length - 1 && i == graph.Steps.Length - 1) continue;
                        if (!graph.Resources[step.Output].TryResolve(width, height, out var spec)) return false;
                        if (WallpaperSceneCapacity.AlreadyLocal(layer, pass, i)) continue;
                        long cost = (long)spec.Width * spec.Height * reads;
                        total -= cost;
                        if (WallpaperSceneCapacity.VariableCost(op, step)) variable -= cost;
                    }
                }
                if (total < 0 || variable < 0) return false;
            }
            return true;
        }

        // A null anchor denotes a rejected tail. A deferred effect can be
        // reinserted only while its original successor is still present.
        private List<(WallpaperEffectIr Effect, WallpaperRenderGraph? Before)>? _storageRetries;

        private void RememberStorageRetry(WallpaperEffectIr effect, WallpaperRenderGraph? before)
        {
            if (!_candidateTargets.StorageRejected || _storageRetries?.Count >= WallpaperTargetPool.Capacity ||
                effect.Graph is not { CanLower: true, History: null, Feedback.Length: 0 } graph ||
                Switchable(effect) || HasLayerInput(graph)) return;
            // A deferred multi-pass filter needs a surviving successor so all
            // of its draws stay local. As a terminal it could claim viewport
            // samples ahead of an existing masked layer, even while hidden.
            if (before == null && graph.Steps.Length > 1) return;
            // A deferred pulse can be rejected after a later tail draw.
            // Preserve declaration order even when both lack a successor.
            _storageRetries ??= [];
            int insert = _storageRetries.Count;
            for (int i = 0; i < _storageRetries.Count; i++)
            {
                var other = _storageRetries[i].Effect;
                if (other.LayerIndex != effect.LayerIndex) continue;
                if (other.Index == effect.Index) return;
                if (other.Index < effect.Index) continue;
                insert = i;
                break;
            }
            _storageRetries.Insert(insert, (effect, before));
        }

        private static bool CanShareTargets(WallpaperLayer layer)
        {
            if (layer.Source != WallpaperLayerSource.Image && layer.Passes is not [WallpaperBlend { InlineCapture: true }])
                return false;
            if (layer is not { Particle: null,
                Lighting: null, Skin: null, Rig: null, Quad: null, Pixels.Video: null }) return false;
            foreach (var pass in layer.Passes)
            {
                if (pass is not { Visibility: null, Graph: { History: null, Feedback.Length: 0 } graph } ||
                    HasLayerInput(graph) || ProjectedRecurrence(layer, pass, layer.Passes.Length == 1) ||
                    ProjectedColorFilter(layer, pass, layer.Passes.Length == 1)) return false;
                foreach (var step in graph.Steps)
                    if (step.LayerTexture != null) return false;
            }
            return true;
        }

        private static bool LocalInputs(WallpaperPass pass)
        {
            if (pass is WallpaperSequence sequence)
                return Array.TrueForAll(sequence.Operators, LocalInputs);
            if (pass is not WallpaperDialect program) return true;
            return program.HasProgram && LocalShaderInputs(program);
        }

        private static bool LocalShaderInputs(WallpaperDialect program)
        {
            if (program.HasDynamicInputs || program.LitInput) return false;
            foreach (var op in program.Instructions)
                if (op.Op is WallpaperOpcode.ProjectLayer or WallpaperOpcode.ProjectedXY or
                    WallpaperOpcode.Screen or WallpaperOpcode.Ddx or WallpaperOpcode.Ddy or
                    WallpaperOpcode.Pointer or WallpaperOpcode.PreviousPointer or WallpaperOpcode.Parallax or
                    WallpaperOpcode.Repeat or WallpaperOpcode.LinearGather) return false;
            return true;
        }

        // Run after all layers, programs, scripting and templates have had
        // first claim. Add only native work or an existing unbound text shader.
        // Replay keeps the original sample, work, graph and draw limits in force.
        private WallpaperTargetSlot[]? RetryStorage(List<WallpaperLayer> layers, out WallpaperRenderGraph[] additions)
        {
            additions = [];
            if (_storageRetries == null && _textStorageRetries == null &&
                !layers.Exists(static l => l.Passes is [WallpaperBlend { InlineCapture: true }])) return null;
            if (_dynamicPlan != null || _videoSize != null || !FitsWithCandidate(layers, null))
            {
                if (_textStorageRetries != null)
                    foreach (var retry in _textStorageRetries)
                        Report(retry.Effect, WallpaperSceneLimitations.Budget, "Text surface requires unavailable target sharing.");
                return null;
            }

            // Packing defers aggregate byte and pixel charges to Pack().
            // Never let these pools escape into ordinary admission, even
            // when every storage retry fails and there is no alias plan.
            var committed = (_targets, _candidateTargets);
            try
            {
                _targets = new(packing: true);
                _candidateTargets = new(packing: true);
                return TryPackStorage(layers, out additions);
            }
            finally
            {
                (_targets, _candidateTargets) = committed;
            }
        }

        private WallpaperTargetSlot[]? TryPackStorage(List<WallpaperLayer> layers, out WallpaperRenderGraph[] additions)
        {
            List<WallpaperRenderGraph> added = [];
            WallpaperTargetSlot[]? slots = null;
            foreach (var (effect, before) in _storageRetries ?? [])
            {
                cancellation.ThrowIfCancellationRequested();
                int index = layers.FindIndex(layer => layer.SourceIndex == effect.LayerIndex);
                if (index < 0) continue;
                var layer = layers[index];
                var passes = layer.Passes;
                if (layer.Source != WallpaperLayerSource.Image || layer.Text != null ||
                    passes.Length is 0 or >= 12 || !CanShareTargets(layer) ||
                    layer.ImageDepth.Enabled || layer.ColorBlendMode != 0 || layer.AdditionalComposition ||
                    passes[^1].TerminalMask || !Array.TrueForAll(passes, LocalInputs)) continue;
                int insert = before == null ? passes.Length : Array.FindIndex(passes, p => ReferenceEquals(p.Graph, before));
                if (insert < 0) continue;
                // An appended draw changes the terminal's target format.
                // A translated terminal needs a ready native substitute in
                // case the device cannot create its intermediate pipeline.
                if (insert == passes.Length)
                {
                    var terminal = passes[^1] is WallpaperSequence sequence ? sequence.Operators[^1] : passes[^1];
                    if (terminal is WallpaperDialect { NativeFallback: null }) continue;
                }
                var checkpoint = TextureCheckpoint();
                var previousOwner = _scriptOwner;
                bool retained = false;
                try
                {
                    _scriptOwner = _namedLayers.At(effect.LayerIndex);
                    if (Array.Exists(effect.Graph!.Steps, step => step.LayerTexture != null ||
                        UserTexture(step) != null || Animated(step.Material) || Animated(step.Override))) continue;
                    int operation = -1;
                    if (ReadPass(effect, ref operation, nativeOnly: true) is not { } pass ||
                        _bindings != checkpoint.Bindings || _remainingFrames != checkpoint.Frames) continue;
                    // Mark this insertion independently of any reused IR.
                    var graph = effect.Graph with { };
                    layers[index] = layer with
                    {
                        Passes = [.. passes.AsSpan(0, insert), pass with { Graph = graph }, .. passes.AsSpan(insert)]
                    };
                    if (!FitsWithCandidate(layers, null, packing: true) || _targets.Pack() is not { } packed) continue;
                    slots = packed;
                    added.Add(graph);
                    if (_upgrades.ContainsKey(effect.Graph)) _upgrades[graph] = effect;
                    retained = true;
                }
                catch (Exception error) when (IsDeclarationError(error))
                {
                    // Optional inputs can disappear between the first read
                    // and this retry. Keep the original rejection diagnostic.
                }
                finally
                {
                    _scriptOwner = previousOwner;
                    if (!retained)
                    {
                        layers[index] = layer;
                        ReleaseTextures(checkpoint);
                    }
                }
            }
            // A text surface is cleared on every draw and fully consumed
            // before advancing to the next layer. No alias survives the layer.
            foreach (var (effect, pass, width, height) in _textStorageRetries ?? [])
            {
                cancellation.ThrowIfCancellationRequested();
                int index = layers.FindIndex(layer => layer.SourceIndex == effect.LayerIndex && layer.Text != null);
                if (index < 0) continue;
                var original = layers[index];
                if (original.Passes.Length != 0 || original.ImageDepth.Enabled || original.ColorBlendMode != 0)
                    continue;
                layers[index] = original with { Passes = [pass], SourceWidth = width, SourceHeight = height };
                if (CanShareTargets(layers[index]) && FitsWithCandidate(layers, null, packing: true) &&
                    _targets.Pack() is { } packed)
                {
                    slots = packed;
                    added.Add(pass.Graph!);
                }
                else
                {
                    layers[index] = original;
                    Report(effect, WallpaperSceneLimitations.Budget, "Text effect exceeds shared target or work limit.");
                }
            }
            // Prefer the original RGBA8 capture when another layer's physical
            // storage can hold it. Preserve the inline variant for drivers
            // without resource aliasing, and never displace a pending retry.
            if (slots != null || _projectionRetries == null && !layers.Exists(static l => l.Text != null))
            {
                for (int i = 0; i < layers.Count; i++)
                {
                    var layer = layers[i];
                    if (layer is not { ProjectedCapture: true, Passes: [WallpaperBlend { InlineCapture: true }] } ||
                        !CanShareTargets(layer)) continue;
                    cancellation.ThrowIfCancellationRequested();
                    layers[i] = layer with { ProjectedCapture = false };
                    if (FitsWithCandidate(layers, null, packing: true) && _targets.Pack() is { } packed)
                        slots = packed;
                    else
                        layers[i] = layer;
                }
            }
            additions = [.. added];
            if (added.Count != 0) UpgradeDialect(layers, UpgradePhase.Storage);
            return slots;
        }
    }
}
