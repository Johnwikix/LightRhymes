using System;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private static bool HasLayerInput(WallpaperRenderGraph graph)
        {
            foreach (var step in graph.Steps)
                foreach (var input in step.Inputs)
                    if (input.Kind == WallpaperInputKind.Layer) return true;
            return false;
        }

        // This is a local image dependency. It must not render the hidden producer as
        // an extra scene layer or sample a snapshot of the already composited scene.
        private WallpaperEffectIr ResolveLayerInput(WallpaperEffectIr effect)
        {
            if (effect.Graph is not { CanLower: false } graph || !HasLayerInput(graph)) return effect;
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
                    "Layer reference needs a valid independent, static local image.", graph.DeferredOperation);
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
