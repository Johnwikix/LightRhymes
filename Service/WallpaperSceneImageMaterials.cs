using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private static bool MappedValues(WallpaperRenderStep step) =>
            !Empty(Field(step.Material, "usershadervalues")) || !Empty(Field(step.Override, "usershadervalues"));

        private Dictionary<string, (string Name, JsonElement Value)>? ProjectMaterialValues(WallpaperRenderStep step)
        {
            var users = Field(step.Material, "usershadervalues");
            if (Empty(users)) return null;
            if (users.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            var map = new Dictionary<string, (string, JsonElement)>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in users.EnumerateObject())
            {
                if (map.Count >= 128 || pair.Name.Length is 0 or > 128 ||
                    pair.Value.ValueKind != JsonValueKind.String || pair.Value.GetString() is not { Length: > 0 and <= 128 } key)
                    throw new InvalidDataException("Dialect invalid user parameter.");
                var value = Field(Field(_defaults, pair.Name), "value");
                // An inactive combo may name project properties that were
                // removed on export. Require a real value at the live read.
                if (!map.TryAdd(MeshLabel(key), (pair.Name, value)))
                    throw new InvalidDataException("Dialect missing or ambiguous user parameter.");
            }
            return map;
        }

        private HashSet<string> ImageSwitches(string shader, bool single)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (single) names.Add("MULTI");
            foreach (var model in _models.Values)
            {
                if (model.ImageProgram?.Steps is not [var step] || !shader.Equals(step.Shader, StringComparison.OrdinalIgnoreCase))
                    continue;
                var combos = Field(step.Material, "combos");
                if (combos.ValueKind != JsonValueKind.Object) continue;
                int count = 0;
                foreach (var p in combos.EnumerateObject())
                {
                    if (++count > 64 || names.Count > 64) break;
                    if (p.Name.Length <= 96 && (single || !p.Name.Equals("MULTI", StringComparison.OrdinalIgnoreCase)) &&
                        p.Value.ValueKind == JsonValueKind.Number &&
                        p.Value.TryGetInt32(out int n) && n is 0 or 1)
                        names.Add(p.Name.ToUpperInvariant());
                }
            }
            return names;
        }

        private static WallpaperEffectIr ImageEffect(WallpaperObjectIr node) =>
            new(node.Index, -1, default, node.Model!.Model, [], node.Model.ImageProgram, WallpaperSceneLimitations.Material)
            { SourceId = node.Id };

        // Only an opaque RGB photograph multiplied by illumination can be
        // shown on its own. In particular, never expose a mask, channel map,
        // cutout, atlas, unfiltered background or captured scene on overflow.
        private static bool OpaqueAlbedo(WallpaperInstruction[] code)
        {
            if (code[^1] is not { Op: Op.Construct, D: >= 0 } output ||
                code[output.D] is not { Op: Op.Literal, Value: 1 } ||
                code[output.A] is not { Op: Op.Swizzle, Index: 0x100, A: var rgb } ||
                code[output.B] is not { Op: Op.Swizzle, Index: 0x101 } green || green.A != rgb ||
                code[output.C] is not { Op: Op.Swizzle, Index: 0x102 } blue || blue.A != rgb)
                return false;
            static bool Source(WallpaperInstruction[] ops, int id) =>
                ops[id] is { Op: Op.Swizzle, Index: 0x324, A: var original } &&
                ops[original] is { Op: Op.Sample, Index: 0 };
            if (!Source(code, rgb) && !(code[rgb] is { Op: Op.Multiply } light &&
                (Source(code, light.A) || Source(code, light.B)))) return false;
            int reads = 0;
            foreach (var op in code)
                if (op.Op == Op.LinearGather || op is { Op: Op.Sample, Index: 0 } && ++reads > 1) return false;
            return true;
        }

        private WallpaperPass[]? ReadFullscreenMaterial(WallpaperObjectIr node, int width, int height, bool hasBackdrop)
        {
            var effect = ImageEffect(node);
            var step = effect.Graph!.Steps[0];
            if (Animated(step.Material) ||
                TryDialect(effect, step, imageMaterial: true, imageQuad: true) is not { } shader ||
                !hasBackdrop && Array.Exists(shader.Instructions, static op =>
                    op.Op == WallpaperOpcode.LinearGather || op is { Op: WallpaperOpcode.Sample, Index: 0 }))
                return null;
            shader = shader with { Graph = effect.Graph };
            if (!ReservePass(shader, 0, width, height, capture: true))
            {
                Report(node, WallpaperSceneLimitations.Budget, "Fullscreen material exceeds the graph budget.");
                return null;
            }
            return CompileDialect(effect, shader, 0) is { } pass ? [pass] : null;
        }

        // Static images and their templates must bind the same logical image.
        // The caller owns the texture checkpoint and any later admission checks.
        private WallpaperDialect? BaseMaterial(WallpaperEffectIr effect, WallpaperRenderStep step,
            string texture, ref WallpaperPixels pixels, bool terminal)
        {
            if (pixels.Atlas != null || pixels.Stream != null || pixels.Video != null || Animated(step.Material) ||
                TryDialect(effect, step, imageMaterial: true, imageQuad: true) is not { } shader)
                return null;
            // An intermediate quad has local clip coordinates. Only
            // the final image draw carries the authored projection.
            if (!terminal && Array.Exists(shader.Instructions, static op => op.Op == Op.ProjectedXY)) return null;
            bool repeat = (pixels.TextureFlags & 2) == 0;
            // Repeat includes the transparent margin trimmed for clamped
            // draws. The full logical view must also fit the texture budget.
            if (repeat && (pixels.Width != pixels.StoredWidth || pixels.Height != pixels.StoredHeight))
            {
                if (MaterialTexture(texture) is not { Atlas: null, Stream: null, Video: null } full ||
                    full.Width != pixels.Width || full.Height != pixels.Height ||
                    full.StoredWidth != full.Width || full.StoredHeight != full.Height) return null;
                pixels = full;
            }
            return shader with { RepeatSource = repeat };
        }

        // A base material runs before effects. Only insert it after the original
        // layers fit, replaying the complete schedule in paint order each time.
        private void UpgradeImageMaterials(WallpaperObjectIr[] nodes, List<WallpaperLayer> layers)
        {
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (layer.Source != WallpaperLayerSource.Image || (uint)layer.SourceIndex >= nodes.Length) continue;
                var node = nodes[layer.SourceIndex];
                if (node.Model is not { ImageProgram: { } graph } model) continue;
                cancellation.ThrowIfCancellationRequested();
                var checkpoint = TextureCheckpoint();
                var owner = _scriptOwner;
                bool accepted = false;
                try
                {
                    _scriptOwner = node.Instance;
                    var step = graph.Steps[0];
                    if (layer.Rig != null || model.Texture == null ||
                        layer.Passes.Length == 0 && Number(Field(node.Instance, "colorBlendMode")) != 0) continue;
                    var effect = ImageEffect(node);
                    var pixels = layer.Pixels;
                    if (BaseMaterial(effect, step, model.Texture, ref pixels, layer.Passes.Length == 0)
                        is not { } shader) continue;
                    shader = shader with
                    {
                        CanDrawBaseImage = layer.Passes.Length == 0 && node.Effects.Length == 0 &&
                            model.TextureBinding == null && ReferenceEquals(pixels, layer.Pixels) &&
                            pixels is { Channels: 4, MipSource: null, GlyphCoverage: false } &&
                            pixels.Width == pixels.StoredWidth && pixels.Height == pixels.StoredHeight &&
                            OpaqueAlbedo(shader.Instructions) && step.Scope.Length == 0 &&
                            !assets.Contains("shaders/" + step.Shader + ".vert") &&
                            !assets.Contains("shaders/" + step.Shader + ".frag")
                    };
                    var passes = new WallpaperPass[layer.Passes.Length + 1];
                    passes[0] = shader with { Graph = graph };
                    layer.Passes.CopyTo(passes, 1);
                    layers[i] = layer with { Passes = passes, Pixels = pixels };
                    if (!FitsWithCandidate(layers, null))
                    {
                        Report(node, WallpaperSceneLimitations.Budget, "Image material exceeds the graph budget.");
                        continue;
                    }
                    if (CompileDialect(effect, shader, 0) is not { } compiled) continue;
                    passes[0] = compiled with { Graph = graph };
                    accepted = true;
                }
                catch (Exception ex) when (IsDeclarationError(ex)) { }
                finally
                {
                    _scriptOwner = owner;
                    if (!accepted)
                    {
                        layers[i] = layer;
                        ReleaseTextures(checkpoint);
                        Report(node, model.Issue, model.Reason!);
                    }
                }
            }
        }
    }
}
