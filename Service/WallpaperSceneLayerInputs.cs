using System;
using System.Collections.Generic;
using System.Text.Json;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

// A local backdrop written at the producer's paint position. No terminal
// scene draw: an invisible layer exports pixels, never an extra overlay.
internal sealed record WallpaperLayerCapture(int Id) : WallpaperPass(null, 0);

// Only the exact three-sample, alpha-preserving expression qualifies. A
// different UV, a live uniform or a straight-data mask stays programmable.
internal sealed record WallpaperLayerMix(WallpaperPixels? Mask, float Amount) : WallpaperPass(Mask, 0)
{
    private static readonly WallpaperInstruction[] Pattern =
    [
        new(Op.UV), new(Op.Sample, 0), new(Op.Sample, 0, Index: 1), new(Op.Sample, 0, Index: 2),
        new(Op.Swizzle, 3, Index: 0x100), new(Op.Swizzle, 1, Index: 0x324),
        new(Op.Swizzle, 2, Index: 0x324), new(Op.Swizzle, 1, Index: 0x103),
        new(Op.Multiply, 4, 7), new(Op.Constant), new(Op.Swizzle, 9, Index: 0x100),
        new(Op.Multiply, 8, 10), new(Op.Mix, 5, 6, 11),
        new(Op.Swizzle, 12, Index: 0x100), new(Op.Swizzle, 12, Index: 0x101),
        new(Op.Swizzle, 12, Index: 0x102), new(Op.Construct, 13, 14, 15, 7)
    ];

    internal static WallpaperLayerMix? Match(WallpaperPass pass)
    {
        if (pass is not WallpaperDialect
            {
                HasDynamicInputs: false, NativeFallback: null, Visibility: null, LitInput: false,
                TerminalMask: false, OpacityMask: null, TimeOffset: null, Mask: null,
                Samples: 3, TextureMask: 7, RepeatSource: false,
                Textures: [null, null, { Atlas: null, Stream: null, Video: null, StraightAlpha: false,
                    Media: WallpaperMediaSlot.None } mask, null],
                Graph: { History: null, Feedback.Length: 0, Steps:
                    [{ Inputs: [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource },
                        { Slot: 1, Kind: WallpaperInputKind.Layer }] }] }
            } shader || shader.Instructions.Length != Pattern.Length) return null;
        var code = shader.Instructions.AsSpan();
        if (!code[..9].SequenceEqual(Pattern.AsSpan(0, 9)) ||
            code[9] with { Index = 0 } != Pattern[9] || !code[10..].SequenceEqual(Pattern.AsSpan(10)) ||
            (uint)code[9].Index >= shader.Constants.Length) return null;
        float amount = shader.Constants[code[9].Index].X;
        return amount is >= 0 and <= 1 ? new(mask, amount) { Graph = shader.Graph } : null;
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly HashSet<int> _exportRequests = [];
        private readonly HashSet<int> _capturedLayers = [];

        private void RegisterExports(WallpaperObjectIr node)
        {
            foreach (var effect in node.Effects)
                if (effect.Graph is { } graph)
                    foreach (var step in graph.Steps)
                        foreach (var edge in step.Inputs)
                            if (edge is { Kind: WallpaperInputKind.Layer, LayerId: int id } && id != node.Id)
                                _exportRequests.Add(id);
        }

        private WallpaperObjectIr? LinkedBackdrop(WallpaperObjectIr node)
        {
            // Only a leaf with a known earlier paint position may be read.
            // Both surfaces must be independent of parent/group ordering.
            if (!allowDialect || node.Effects.Length == 0 || !CanReadBackdrop(node) ||
                Field(node.Instance, "dependencies") is not { ValueKind: JsonValueKind.Array } dependencies ||
                dependencies.GetArrayLength() != 1 || dependencies[0].ValueKind != JsonValueKind.Number ||
                !dependencies[0].TryGetInt32(out int id) ||
                !_exportRequests.Contains(id) || _objects.GetValueOrDefault(id) is not { } source ||
                source.Index >= node.Index || source.Effects.Length != 0 ||
                source.Model?.Source != WallpaperLayerSource.Compose ||
                Field(source.Instance, "visible").ValueKind != JsonValueKind.False ||
                !CanReadBackdrop(source) || !UnfilteredComposition(source) ||
                Enabled(source.Model.Model.Data, "projectlayer")) return null;
            foreach (var effect in node.Effects)
                if (effect.Graph is { } graph && IsBackdropInput(graph, out int producer) && producer == id &&
                    (Value(Field(effect.Instance, "visible")).ValueKind != JsonValueKind.False || Switchable(effect)))
                    return source;
            return null;
        }

        private static bool IsBackdropInput(WallpaperRenderGraph graph, out int id)
        {
            id = -1;
            if (graph is not { DeferredOperation: 0, Feedback.Length: 0, History: null,
                Steps: [{ Kind: WallpaperOperationKind.Draw, Inputs:
                    [{ Slot: 0, Kind: WallpaperInputKind.Resource, Resource: 0 },
                     { Slot: 1, Kind: WallpaperInputKind.Layer, LayerId: int source, Symbol: string name }] }] } ||
                !name.EndsWith("_a", StringComparison.Ordinal)) return false;
            id = source;
            return true;
        }

        // A named export adds one local write: its final A target is still
        // needed after the layer is drawn. A normal stack draws its last
        // result directly to the canvas. Walk backwards from that boundary
        // to validate the editor's saved ping-pong alias for this input.
        private bool IsCurrentLayerInput(WallpaperEffectIr effect, WallpaperRenderGraph graph)
        {
            if (effect.SourceId is not int id || _objects.GetValueOrDefault(id) is not { } owner ||
                owner.Index != effect.LayerIndex || (uint)effect.Index >= owner.Effects.Length ||
                graph is not { DeferredOperation: 0, Feedback.Length: 0, History: null,
                    Steps: [{ Kind: WallpaperOperationKind.Draw, Inputs:
                        [{ Slot: 0, Kind: WallpaperInputKind.Layer, LayerId: int source, Symbol: string symbol }] }] } ||
                id != source) return false;
            int writes = _exportRequests.Contains(id) ? 1 : 0;
            for (int i = effect.Index + 1; i < owner.Effects.Length; i++)
            {
                var next = owner.Effects[i];
                if (Switchable(next)) return false;
                if (Value(Field(next.Instance, "visible")).ValueKind == JsonValueKind.False) continue;
                if (next.Graph is not { History: null, Feedback.Length: 0,
                    Steps: [{ Kind: WallpaperOperationKind.Draw }] }) return false;
                writes++;
            }
            return symbol[^1] == ((writes & 1) == 0 ? 'a' : 'b');
        }

        private static bool HasLayerInput(WallpaperRenderGraph graph)
        {
            foreach (var step in graph.Steps)
                foreach (var input in step.Inputs)
                    if (input.Kind == WallpaperInputKind.Layer) return true;
            return false;
        }

        // Retain each symbolic edge in the declaration IR. Lower the execution
        // copy only after its exact source and lifetime have been validated.
        private WallpaperEffectIr ResolveLayerInput(WallpaperEffectIr effect)
        {
            if (effect.Graph is not { CanLower: false } graph || !HasLayerInput(graph)) return effect;
            if (IsBackdropInput(graph, out int producer) && _capturedLayers.Contains(producer) &&
                effect.SourceId is int owner && _objects.GetValueOrDefault(owner) is { } node &&
                effect.LayerIndex == node.Index && LinkedBackdrop(node)?.Id == producer)
                return effect with
                {
                    Graph = graph with { DeferredReason = null, DeferredOperation = -1 },
                    Issue = WallpaperSceneLimitations.None
                };
            if (IsCurrentLayerInput(effect, graph))
                return effect with
                {
                    Graph = graph with
                    {
                        Steps = [graph.Steps[0] with { Inputs = [new(0, 0)] }],
                        DeferredReason = null,
                        DeferredOperation = -1
                    },
                    Issue = WallpaperSceneLimitations.None
                };
            WallpaperPixels? pixels;
            try
            {
                pixels = ReadLayerInput(effect.SourceId, graph);
            }
            catch (Exception error) when (IsDeclarationError(error))
            {
                Report(effect, assets.BudgetExceeded ? WallpaperSceneLimitations.Budget :
                    WallpaperSceneLimitations.MissingAsset, "Invalid linked layer image or geometry.", graph.DeferredOperation);
                return effect;
            }
            if (pixels == null)
            {
                Report(effect, WallpaperSceneLimitations.Effect,
                    "Layer input has no verified current image or independent producer.", graph.DeferredOperation);
                return effect;
            }

            // Retain the symbolic edge in the declaration IR. Only the lowerable
            // copy replaces its second input with the native operator's texture.
            var step = graph.Steps[0];
            var lowered = graph with
            {
                Steps = [step with { Inputs = [step.Inputs[0]], LayerTexture = pixels }],
                DeferredReason = null,
                DeferredOperation = -1
            };
            Report(effect, WallpaperSceneLimitations.Material,
                "Using the linked layer's static local image without its own render target.", step.OperationIndex);
            return effect with { Graph = lowered, Issue = WallpaperSceneLimitations.None };
        }

        private WallpaperPixels? ReadLayerInput(int? owner, WallpaperRenderGraph graph)
        {
            if (graph.DeferredOperation != 0 || graph.History != null ||
                graph.Steps is not [{ Shader: "effects/blend" or "effects/blendgradient", Inputs:
                [{ Slot: 0, Kind: WallpaperInputKind.Resource, Resource: 0 },
                 { Slot: 1, Kind: WallpaperInputKind.Layer, LayerId: int id, Symbol: string name }] }] ||
                !name.EndsWith("_a", StringComparison.Ordinal) || id == owner ||
                !_objects.TryGetValue(id, out var source) || source == null ||
                source.Model is not { Source: WallpaperLayerSource.Image, Issue: WallpaperSceneLimitations.None,
                    Texture: string path, Graph: not null } model ||
                source.Effects.Length != 0 || source.ParentId != null)
                return null;

            // Only leaf nodes qualify, so circular and recursively linked graphs
            // cannot be traversed. Bind the logical untrimmed TEX region, not its
            // padded extent, cropped primary image or world-space quad.
            var item = source.Instance;
            if (Field(item, "visible").ValueKind != JsonValueKind.False || Enabled(item, "perspective") ||
                Enabled(item, "copybackground") || Number(Field(item, "colorBlendMode")) != 0 ||
                Number(Field(item, "alpha"), 1) != 1 || Number(Field(item, "brightness"), 1) != 1 ||
                Vector(item, "color", 1) != (1d, 1d, 1d) || Vector(item, "scale", 1) != (1d, 1d, 1d) ||
                Vector(item, "angles") != (0d, 0d, 0d)) return null;
            foreach (var field in item.EnumerateObject())
                if (!Empty(Field(field.Value, "script")) || !Empty(Field(field.Value, "animation"))) return null;
            var size = Vector(item, "size");
            var pixels = model.Material == null ? Texture(path, image: false) : MaterialTexture(path);
            return pixels is { Atlas: null, Stream: null, Channels: 4, BlockCompressed: false } &&
                size.X == pixels.Width && size.Y == pixels.Height && size.X >= 4 && size.Y >= 4 ? pixels : null;
        }
    }
}
