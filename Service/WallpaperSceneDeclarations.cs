using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly List<WallpaperDiagnostic> _diagnostics = [];
        private int _omittedDiagnostics;
        private readonly Dictionary<string, WallpaperModelIr> _models = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, bool> _imageOverrides = new(StringComparer.Ordinal);
        private readonly Dictionary<WallpaperDeclaration, WallpaperMaterialIr> _materials =
            new(ReferenceEqualityComparer.Instance);
        private int _remainingOperations = 8192;
        private int _remainingEffects = 4096;
        private bool _hasMaterialScripts;

        private void Record(int layerIndex, int? sourceId, int effectIndex, string path,
            WallpaperSceneLimitations limitation, string reason, int operationIndex = -1,
            WallpaperDiagnosticStage stage = WallpaperDiagnosticStage.Declaration)
        {
            // An image replay can later admit the exact same effect and
            // retract this diagnostic. Keep object and independent limits
            // sticky, but derive the effect budget from the committed plan.
            bool deferredBudget = stage == WallpaperDiagnosticStage.Lowering &&
                effectIndex >= 0 && limitation == WallpaperSceneLimitations.Budget;
            if (stage != WallpaperDiagnosticStage.Declaration && !deferredBudget) _limitations |= limitation;
            // Leave room for actual lowering failures when many hidden declarations
            // are unavailable. Never record parameter values, script bodies or JSON.
            const int limit = WallpaperSceneUnsupportedException.DiagnosticLimit;
            if (_diagnostics.Count >= (stage == WallpaperDiagnosticStage.Declaration ? limit / 2 : limit))
            {
                if (deferredBudget) _limitations |= limitation;
                _omittedDiagnostics++;
                return;
            }
            if (path.Length > 260 || path.AsSpan().ContainsAny('\r', '\n', '\t')) path = "";
            _diagnostics.Add(new(layerIndex, effectIndex, path, limitation, reason,
                operationIndex, sourceId, stage));
        }

        private void Report(WallpaperEffectIr effect, WallpaperSceneLimitations limitation, string reason,
            int operationIndex = -1)
        {
            if (limitation == WallpaperSceneLimitations.Budget && !_retryingExpanded)
            {
                _budgetLayer = effect.LayerIndex;
                RememberImageEffect(effect);
            }
            Record(effect.LayerIndex, effect.SourceId, effect.Index, effect.Descriptor?.Path ?? "",
                limitation, reason, operationIndex, WallpaperDiagnosticStage.Lowering);
        }

        private void Report(WallpaperObjectIr item, WallpaperSceneLimitations limitation, string reason,
            bool skipped = false)
        {
            Record(item.Index, item.Id, -1, item.Mesh?.Path ?? item.Model?.Model.Path ?? "", limitation, reason,
                stage: skipped ? WallpaperDiagnosticStage.LayerSkipped : WallpaperDiagnosticStage.Lowering);
        }

        // Index first, before deciding visibility or touching any pixels. One clone per
        // owning document keeps every subelement valid without copying each object.
        private WallpaperSceneIr ReadDeclarations(string entry, JsonElement original, JsonElement root,
            JsonElement properties)
        {
            _sceneFogDeclared = HasFogDeclaration(root) || HasFogDeclaration(Field(root, "general")) ||
                HasFogDeclaration(Field(root, "camera"));
            var objects = Field(root, "objects");
            var layers = new WallpaperObjectIr[objects.GetArrayLength()];
            int index = 0;
            foreach (var item in objects.EnumerateArray())
            {
                cancellation.ThrowIfCancellationRequested();
                int? id = WallpaperScriptLayers.Id(item);
                var parent = Field(item, "parent");
                int? parentId = parent.ValueKind == JsonValueKind.Number && parent.TryGetInt32(out int key)
                    ? key : null;
                string image = Text(item, "image");
                WallpaperModelIr? model = null;
                if (image.Length != 0)
                {
                    try
                    {
                        string path = WallpaperScenePackage.Normalize(image);
                        if (!_models.TryGetValue(path, out model)) _models[path] = model = ResolveModel(path);
                    }
                    catch (Exception e) when (IsDeclarationError(e))
                    {
                        model = new(new(image, WallpaperAssetOrigin.Project, default), null, null, null,
                            Issue: FailureKind(e), Reason: "Invalid or unavailable image declaration.");
                    }
                }
                var effects = ReadEffects(index, id, Field(item, "effects"));
                string mesh = Text(item, "model");
                string sprite = Text(item, "sprite");
                var skin = Value(Field(item, "skin"));
                layers[index] = new(index, id, parentId, item, model, effects)
                {
                    TransformOnly = id != null && IsTransformNode(item),
                    Mesh = mesh.Length != 0 ? new(mesh, skin.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                        ? 0 : skin.ValueKind == JsonValueKind.Number && skin.TryGetInt32(out int slot) ? slot : -1)
                        : sprite.Length != 0 && image.Length == 0 ? new(sprite, 0, Sprite: true) : null
                };
                index++;
            }
            GraphCompiler.LinkSharedTargets(layers);
            return new(entry, assets.ContainerVersion, properties, original, layers);
        }

        // A null object is a named coordinate system. "solid" controls pointer
        // interaction and does not by itself request a solid-colour image.
        private static bool IsTransformNode(JsonElement item)
        {
            bool transform = false;
            foreach (var field in item.EnumerateObject())
            {
                switch (field.Name)
                {
                    case "origin" or "angles" or "scale" or "parent" or "attachment":
                        transform = true;
                        break;
                    case "path" when field.Value.ValueKind == JsonValueKind.Object:
                        // Particle path layers provide geometry, never a draw.
                        transform = true;
                        break;
                    case "pathquality" when Field(item, "path").ValueKind == JsonValueKind.Object:
                        break;
                    case "id" or "name" or "visible" or "parallaxDepth" or "solid" or "locktransforms":
                        break;
                    case "disablepropagation" when Value(field.Value).ValueKind == JsonValueKind.False:
                        break;
                    default:
                        return false;
                }
            }
            return transform;
        }

        private static bool IsDeclarationError(Exception error) =>
            error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
                or NotSupportedException or ArgumentException;

        private WallpaperSceneLimitations FailureKind(Exception error) =>
            assets.BudgetExceeded ? WallpaperSceneLimitations.Budget :
            error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException
                ? WallpaperSceneLimitations.MissingAsset : WallpaperSceneLimitations.Material;

        private WallpaperEffectIr[] ReadEffects(int layerIndex, int? id, JsonElement effects)
        {
            if (effects.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return [];
            if (effects.ValueKind != JsonValueKind.Array || effects.GetArrayLength() > _remainingEffects)
            {
                var issue = effects.ValueKind == JsonValueKind.Array
                    ? WallpaperSceneLimitations.Budget : WallpaperSceneLimitations.Effect;
                Record(layerIndex, id, -1, "", issue, "Invalid or oversized effect list.");
                return [new(layerIndex, -1, default, null, [], null, issue) { SourceId = id }];
            }
            var result = new WallpaperEffectIr[effects.GetArrayLength()];
            _remainingEffects -= result.Length;
            int index = 0;
            foreach (var instance in effects.EnumerateArray())
            {
                cancellation.ThrowIfCancellationRequested();
                result[index] = ResolveEffect(layerIndex, id, index, instance) with { SourceId = id };
                index++;
            }
            return result;
        }

        private WallpaperEffectIr ResolveEffect(int layerIndex, int? id, int index, JsonElement instance)
        {
            string file = Text(instance, "file");
            WallpaperDeclaration? descriptor = null;
            WallpaperOperationIr[] operations = [];
            List<WallpaperOperationIr>? declarations = null;
            int operationIndex = -1;
            try
            {
                descriptor = assets.ResolveDeclaration(file) ?? throw new FileNotFoundException();
                var version = Field(descriptor.Data, "version");
                if (version.ValueKind != JsonValueKind.Undefined && Number(version) is not (1 or 2))
                    throw new NotSupportedException("Unknown effect declaration version.");
                var passes = Field(descriptor.Data, "passes");
                var overrides = Field(instance, "passes");
                if (passes.ValueKind != JsonValueKind.Array || passes.GetArrayLength() == 0 ||
                    overrides.ValueKind is not (JsonValueKind.Array or JsonValueKind.Undefined))
                    throw new NotSupportedException("Invalid effect pass list.");
                int count = passes.GetArrayLength();
                if (count > 64 || count > _remainingOperations)
                {
                    Record(layerIndex, id, index, file, WallpaperSceneLimitations.Budget,
                        "Render operation budget exceeded.");
                    return new(layerIndex, index, instance, descriptor, [], null, WallpaperSceneLimitations.Budget);
                }
                _remainingOperations -= count;
                int overrideCount = overrides.ValueKind == JsonValueKind.Array ? overrides.GetArrayLength() : 0;
                string scope = descriptor.Path[..(descriptor.Path.LastIndexOf('/') + 1)];
                var combos = Field(instance, "combos");
                declarations = new List<WallpaperOperationIr>(count);
                int materialIndex = 0;
                foreach (var op in passes.EnumerateArray())
                {
                    cancellation.ThrowIfCancellationRequested();
                    operationIndex = declarations.Count;
                    var kind = Text(op, "command") switch
                    {
                        "copy" => WallpaperOperationKind.Copy,
                        "swap" => WallpaperOperationKind.Swap,
                        "" when Field(op, "command").ValueKind == JsonValueKind.Undefined &&
                            Text(op, "material").Length > 0 => WallpaperOperationKind.Draw,
                        _ => WallpaperOperationKind.Unknown
                    };
                    bool draw = kind == WallpaperOperationKind.Draw;
                    bool active = GraphCompiler.Active(op, combos);
                    var material = draw && active ? ReadMaterial(Text(op, "material"), scope) : null;
                    // In the inspected loader the instance array is indexed by operation.
                    // Keep the material ordinal independent. A transfer never consumes it.
                    var value = operationIndex < overrideCount ? overrides[operationIndex] : default;
                    declarations.Add(new(kind, operationIndex, draw ? materialIndex++ : -1, op, material, value)
                        { Active = active });
                    if (active && value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object or JsonValueKind.Null))
                        throw new NotSupportedException("Invalid material override.");
                }
                operations = [.. declarations];
                if (overrideCount > count)
                {
                    operationIndex = count;
                    throw new NotSupportedException("Excess pass overrides.");
                }
                foreach (var op in operations)
                {
                    if (!op.Active || op.Kind != WallpaperOperationKind.Draw || op.Material != null) continue;
                    operationIndex = op.OperationIndex;
                    file = Text(op.Declaration, "material");
                    throw new FileNotFoundException();
                }
                var graph = GraphCompiler.Compile(descriptor, operations, scope, id, out operationIndex, combos);
                if (!graph.CanLower && !HasLayerInput(graph))
                    Record(layerIndex, id, index, file, WallpaperSceneLimitations.Effect,
                        graph.DeferredReason!, graph.DeferredOperation);
                return new(layerIndex, index, instance, descriptor, operations, graph,
                    graph.CanLower ? WallpaperSceneLimitations.None : WallpaperSceneLimitations.Effect);
            }
            catch (Exception e) when (IsDeclarationError(e))
            {
                // Preserve the resolved prefix for diagnostics and alpha safety even
                // when reading a later material or validating an override failed.
                if (operations.Length == 0 && declarations != null) operations = [.. declarations];
                var issue = e is NotSupportedException ? WallpaperSceneLimitations.Effect : FailureKind(e);
                string reason = e is NotSupportedException ? e.Message :
                    e is FileNotFoundException ? "Missing descriptor or material." : "Invalid effect declaration.";
                Record(layerIndex, id, index, file, issue, reason, operationIndex);
                return new(layerIndex, index, instance, descriptor, operations, null, issue);
            }
        }

        private WallpaperMaterialIr? ReadMaterial(string name, string scope = "")
        {
            var descriptor = assets.ResolveDeclaration(name, scope);
            if (descriptor == null) return null;
            if (_materials.TryGetValue(descriptor, out var cached)) return cached;
            var passes = Field(descriptor.Data, "passes");
            if (passes.ValueKind != JsonValueKind.Array || passes.GetArrayLength() is 0 or > 64)
                throw new NotSupportedException("Invalid or oversized material pass list.");
            // Keep the original declaration in IR. Bind the same project defaults as
            // the scene instance before applying sparse per-operation overrides.
            using var resolved = properties.Resolve(passes, cancellation);
            if (resolved != null) passes = resolved.RootElement.Clone();
            var stages = new WallpaperMaterialPassIr[passes.GetArrayLength()];
            int index = 0;
            foreach (var stage in passes.EnumerateArray())
            {
                string shader = Text(stage, "shader");
                if (stage.ValueKind != JsonValueKind.Object || shader.Length is 0 or > 256)
                    throw new NotSupportedException("Invalid material stage.");
                stages[index] = new(index, shader, stage);
                index++;
            }
            if (!_hasMaterialScripts) _hasMaterialScripts = CountScripts(passes) > 0;
            return _materials[descriptor] = new(descriptor, stages);
        }

        private WallpaperModelIr ResolveModel(string path)
        {
            if (IsTexture(path))
                return new(new(path, WallpaperAssetOrigin.Project, default), null, GraphCompiler.Source("genericimage"), path);

            var model = assets.ResolveDeclaration(path);
            if (model == null)
            {
                // Offline fallback for the one intrinsic model whose complete input is
                // a color. Never mask a broken authored material with a fabricated one.
                if (path.Equals("models/util/solidlayer.json", StringComparison.OrdinalIgnoreCase) &&
                    !assets.Contains("materials/util/solidlayer.json"))
                    return new(new(path, WallpaperAssetOrigin.Intrinsic, default), null,
                        GraphCompiler.Source("flat"), null);
                throw new FileNotFoundException();
            }
            // The built-in project layer is an auto-sized composition using
            // the scene framebuffer. A nested source needs its own scope.
            if (Enabled(model.Data, "projectlayer") && (!Enabled(model.Data, "passthrough") ||
                !Enabled(model.Data, "autosize") || Enabled(model.Data, "fullscreen") ||
                model.Origin != WallpaperAssetOrigin.Installation))
                return new(model, null, null, null, Issue: WallpaperSceneLimitations.UnsupportedObject,
                    Reason: "Unrecognized project composition source.");
            string name = Text(model.Data, "material");
            var material = ReadMaterial(name) ?? throw new FileNotFoundException();
            if (material.Passes.Length != 1)
                return new(model, material, null, null, Issue: WallpaperSceneLimitations.Material,
                    Reason: "Image material needs explicit routing for all passes.");
            var pass = material.Passes[0].Data;
            string shader = material.Passes[0].Shader;
            var textures = Field(pass, "textures");
            string? primary = textures.ValueKind == JsonValueKind.Array && textures.GetArrayLength() > 0 &&
                textures[0].ValueKind == JsonValueKind.String ? textures[0].GetString() : null;
            string test = Text(pass, "depthtest"), write = Text(pass, "depthwrite");
            var depth = new WallpaperImageDepth(test == "enabled", write == "enabled");
            bool standard = Text(pass, "blending") is "translucent" or "normal" or "" &&
                Text(pass, "cullmode") is "" or "nocull" &&
                test is "" or "disabled" or "enabled" && write is "" or "disabled" or "enabled";
            if (Enabled(model.Data, "passthrough"))
            {
                bool full = Enabled(model.Data, "fullscreen");
                if (!standard || depth.Enabled || shader != (full ? "passthrough" : "composelayer") ||
                    primary != "_rt_FullFrameBuffer" || textures.GetArrayLength() != 1)
                    return new(model, material, null, null, Issue: WallpaperSceneLimitations.Material,
                        Reason: "Unknown background composition contract.");
                return new(model, material, GraphCompiler.Source(shader, pass), null,
                    full ? WallpaperLayerSource.Fullscreen : WallpaperLayerSource.Compose);
            }
            if (shader == "flat" && standard && primary == null && Enabled(model.Data, "solidlayer"))
                return new(model, material, GraphCompiler.Source(shader, pass), null) { ImageDepth = depth };
            if (standard && primary == "util/white" && Enabled(model.Data, "solidlayer") &&
                material.Origin == WallpaperAssetOrigin.Installation && WhiteOverride() == null)
                return new(model, material, GraphCompiler.Source("flat"), null) { ImageDepth = depth };
            if (standard && !depth.Enabled && primary == "_rt_FullFrameBuffer" &&
                Enabled(model.Data, "fullscreen") && State(pass, "blending", "normal") &&
                Empty(Field(pass, "usertextures")))
                return new(model, material, GraphCompiler.Source("passthrough"), null, WallpaperLayerSource.Fullscreen)
                    { ImageProgram = GraphCompiler.Source(shader, pass) };
            if (string.IsNullOrEmpty(primary) || primary.StartsWith("_rt_", StringComparison.Ordinal))
                return new(model, material, null, null, Issue: WallpaperSceneLimitations.Material,
                    Reason: "Missing image input or unresolved scene target.");
            string source = WallpaperScenePackage.Normalize(primary);
            bool independent = standard && !depth.Enabled && Empty(Field(pass, "usertextures"));
            var combos = Field(pass, "combos");
            // Only stock image draws carry winding through to the projected
            // terminal. Keep capture, solid and custom shader contracts separate.
            bool generic = shader is "genericimage" or "genericimage2" or "genericimage3" or "genericimage4";
            bool cullBack = generic && Field(pass, "cullmode") is { ValueKind: JsonValueKind.String } cull &&
                cull.ValueEquals("normal");
            if (cullBack && StaticImageState(pass) && Text(pass, "blending") is "translucent" or "normal" or "" &&
                test is "" or "disabled" or "enabled" && write is "" or "disabled" or "enabled")
                standard = InstalledImageDefaults(shader);
            if (shader == "genericimage" && Text(pass, "blending") == "additive" && StaticImageState(pass) &&
                Text(pass, "cullmode") is "" or "nocull" or "normal" &&
                test is "" or "disabled" && write is "" or "disabled" &&
                AdditiveImage(pass) is { } additive && InstalledImageDefaults(shader))
                return new(model, material, GraphCompiler.Source(shader, pass), source)
                    { AdditiveImage = additive, CullBack = cullBack };
            if (standard && !(_sceneFogDeclared && shader == "genericimage4") &&
                shader is "genericimage2" or "genericimage3" or "genericimage4" &&
                LitImageContract(shader, pass, textures, combos))
                return new(model, material, GraphCompiler.Source(shader, pass), source)
                    { Lighting = true, ImageDepth = depth, CullBack = cullBack };
            WallpaperTextureBinding? binding = null;
            var dynamicTextures = Field(pass, "usertextures");
            if (!Empty(dynamicTextures))
            {
                if (dynamicTextures.ValueKind != JsonValueKind.Array || dynamicTextures.GetArrayLength() != 1)
                    standard = false;
                else if (!Empty(dynamicTextures[0]))
                {
                    try { binding = TextureBinding(dynamicTextures[0], source); }
                    catch (NotSupportedException) { standard = false; }
                }
            }
            if (generic && !_imageOverrides.ContainsKey(shader))
                _imageOverrides[shader] = assets.Contains("shaders/" + shader + ".vert") ||
                    assets.Contains("shaders/" + shader + ".frag");
            if (!standard || !generic || _imageOverrides[shader] || !Empty(Field(pass, "usershadervalues")) ||
                !UnlitImageContract(shader, pass, _sceneFogDeclared, out bool needsStock) ||
                needsStock && !InstalledImageDefaults(shader))
                return new(model, material, GraphCompiler.Source("genericimage"), source,
                    Issue: WallpaperSceneLimitations.Material,
                    Reason: "Unsupported image variant or shader override. Showing only its base texture.")
                    {
                        TextureBinding = binding,
                        ImageProgram = independent && !generic ? GraphCompiler.Source(shader, pass) : null
                    };
            return new(model, material, GraphCompiler.Source(shader, pass), source)
                { TextureBinding = binding, ImageDepth = depth, CullBack = cullBack };
        }
    }
}
