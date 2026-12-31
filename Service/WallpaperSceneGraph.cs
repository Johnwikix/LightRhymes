using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private HashSet<(int Layer, int Effect)>? _identityRefractions;

        // Keep declaration findings for hidden and rejected layers. A retry can
        // roll back by list index, so reconcile only after admission is final.
        private void FinalizeRefractionDiagnostics(WallpaperLayer[] admitted)
        {
            if (_identityRefractions is not { Count: > 0 } resolved) return;
            for (int i = _diagnostics.Count - 1; i >= 0; i--)
            {
                var finding = _diagnostics[i];
                if (finding is not { Stage: WallpaperDiagnosticStage.Declaration, OperationIndex: 0,
                    Limitation: WallpaperSceneLimitations.Effect, Reason: UnresolvedExternal } ||
                    !resolved.Contains((finding.LayerIndex, finding.EffectIndex))) continue;
                foreach (var layer in admitted)
                {
                    if (layer.SourceIndex != finding.LayerIndex || layer.SourceId != finding.SourceId) continue;
                    _diagnostics.RemoveAt(i);
                    break;
                }
            }
        }

        private static bool IsBackgroundRefraction(WallpaperRenderGraph graph) =>
            graph is { DeferredOperation: 0, History: null, Feedback.Length: 0, Swaps.Length: 0,
                Resources: [_, { Name: "compose", LayerSized: true }, { Name: "out", LayerSized: true }],
                Steps: [
                    { Shader: "effectcomposebackground", Inputs: [
                        { Slot: 0, Kind: WallpaperInputKind.Resource, Resource: 0 },
                        { Slot: 1, Kind: WallpaperInputKind.External, Symbol: "_rt_FullFrameBuffer" }] },
                    { Shader: "effects/refract", Inputs: [
                        { Slot: 0, Kind: WallpaperInputKind.Resource, Resource: 1 }] }] };

        // mix(background, source, source.a) with source.a == 1 yields the
        // original opaque texel. The second pass adds normal.xy * sign(s)
        // * s² * mask to its UV. At literal zero both local draws are copies.
        private bool IsIdentityRefraction(WallpaperEffectIr effect, WallpaperRenderGraph graph,
            List<WallpaperPass> prefix, WallpaperPixels pixels)
        {
            if (effect.Operations.Length != 2 || effect.Index != prefix.Count ||
                !Empty(Field(effect.Instance, "combos")) || _hasMaterialScripts ||
                effect.SourceId is not int id || _objects.GetValueOrDefault(id) is not
                    { Model: { Issue: WallpaperSceneLimitations.None, AdditiveImage: null } } owner ||
                owner.Index != effect.LayerIndex || !Empty(Field(owner.Instance, "shape")) ||
                !Empty(Field(owner.Model.Model.Data, "puppet"))) return false;
            // Iris only moves UVs. Clamp and wrap both preserve a constant
            // alpha, including at the texture boundary.
            foreach (var pass in prefix)
                if (pass is not WallpaperIris { OpacityMask: null, Visibility: null,
                    Graph.Steps: [var iris] } || InspectShader(iris) != ShaderCompatibility.Installed) return false;

            var compose = graph.Steps[0];
            var refract = graph.Steps[1];
            var inputs = new EffectInputs(refract);
            if (inputs.Constant("strength") is not { ValueKind: JsonValueKind.Number } strength ||
                Number(strength, double.NaN) != 0 || WritesMaterial("strength") ||
                !StaticPass(compose, 2) || !StaticPass(refract, 3) ||
                InspectShader(compose) != ShaderCompatibility.Installed ||
                !SameHeader("common_fragment.h", refract.Scope) || !SameHeader("common_normal.h", refract.Scope))
                return false;
            foreach (string stage in Stages)
            {
                string path = "shaders/effects/refract" + stage;
                if (assets.ReadShader(path, refract.Scope) is not { } actual ||
                    assets.ReadBuiltinShader(path, "effects/refraction/") is not { } reference ||
                    !actual.AsSpan().SequenceEqual(reference)) return false;
            }
            _ = VectorValue(inputs.Constant("scale"), 1);
            // Require finite, static normalized texture inputs even though
            // their contributions vanish. The caller rolls back these reads.
            return inputs.Texture(1) is string normal && NormalizedMap(normal) &&
                (inputs.Texture(2) is not string mask || NormalizedMap(mask)) && OpaqueSource(pixels);

            bool NormalizedMap(string key) => MaterialTexture(key) is
                { Atlas: null, Stream: null, Video: null, Encoded: false };

            bool StaticPass(WallpaperRenderStep step, int slots)
            {
                if (MappedValues(step) || Animated(step.Material) || Animated(step.Override) ||
                    !Empty(Field(step.Override, "shader"))) return false;
                return Valid(step.Material) && Valid(step.Override);

                bool Valid(JsonElement source)
                {
                    if (Empty(source)) return true;
                    if (!SupportedState(source)) return false;
                    foreach (var item in source.EnumerateObject())
                    {
                        if (item.Name is "shader" or "id" or "blending" or "cullmode" or "depthtest" or "depthwrite") continue;
                        if (item.Name == "textures" && item.Value.ValueKind == JsonValueKind.Array &&
                            item.Value.GetArrayLength() <= slots) continue;
                        if (item.Name != "constantshadervalues" || slots != 3 ||
                            item.Value.ValueKind != JsonValueKind.Object) return false;
                        foreach (var value in item.Value.EnumerateObject())
                            if (value.Name is not ("strength" or "scale") ||
                                value.Value.ValueKind == JsonValueKind.Object) return false;
                    }
                    return true;
                }
            }
        }

        private bool OpaqueSource(WallpaperPixels pixels)
        {
            if (pixels.StoredWidth != pixels.Width || pixels.StoredHeight != pixels.Height ||
                pixels.Channels != 4 || pixels.StraightAlpha) return false;
            if (pixels.BlockCompressed) return pixels.OpaqueBlocks;
            ReadOnlySpan<byte> bytes = pixels.Data;
            if (!pixels.Encoded)
            {
                if (bytes.Length != (long)pixels.Width * pixels.Height * 4) return false;
                for (int i = 3; i < bytes.Length; i += 4)
                {
                    if ((i & 65535) == 3) cancellation.ThrowIfCancellationRequested();
                    if (bytes[i] != 255) return false;
                }
                return true;
            }
            // A validated RGB PNG can still carry a transparent color key.
            // tRNS must precede the first IDAT. Bound the metadata walk.
            if (bytes.Length < 33 || bytes[0] != 137 || bytes[25] != 2) return false;
            bytes = bytes[33..];
            for (int i = 0; i < 256 && bytes.Length >= 12; i++)
            {
                int size = BinaryPrimitives.ReadInt32BigEndian(bytes);
                if (size < 0 || size > bytes.Length - 12 || bytes[4..8].SequenceEqual("tRNS"u8)) return false;
                if (bytes[4..8].SequenceEqual("IDAT"u8)) return true;
                bytes = bytes[(size + 12)..];
            }
            return false;
        }
    }

    private const string UnresolvedExternal = "Unresolved external target.";

    // This compiler handles resource dependencies only. The material backend still has
    // to accept every shader, fixed state, input slot and variant before a graph can run.
    private static partial class GraphCompiler
    {
        private static WallpaperRenderResource Incoming =>
            new("previous", 0, 1, "rgba_backbuffer", 0) { LayerSized = true };
        private static WallpaperRenderResource Output(int index) =>
            new("out", 1, 1, "rgba_backbuffer", index) { LayerSized = true };

        internal static WallpaperRenderGraph Source(string shader, JsonElement material = default) =>
            new([new(shader, material, default, default, [new(0, 0)], 1, 0, 0)], [Incoming, Output(0)]);

        internal static WallpaperRenderGraph Compile(WallpaperDeclaration descriptor,
            WallpaperOperationIr[] operations, string scope, int? owner, out int operationIndex, JsonElement combos = default)
        {
            operationIndex = -1;
            string? reason = null;
            int deferred = -1;
            void Defer(int operation, string message)
            {
                if (reason != null) return;
                deferred = operation;
                reason = message;
            }
            var targets = new Dictionary<string, WallpaperRenderResource>(StringComparer.Ordinal);
            var current = new Dictionary<string, int>(StringComparer.Ordinal) { ["previous"] = 0 };
            var names = new List<string>();
            var fbos = Field(descriptor.Data, "fbos");
            if (fbos.ValueKind != JsonValueKind.Undefined)
            {
                if (fbos.ValueKind != JsonValueKind.Array || fbos.GetArrayLength() > 32)
                    throw new InvalidDataException("Invalid render target list.");
                foreach (var fbo in fbos.EnumerateArray())
                {
                    if (fbo.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Invalid render target declaration.");
                    if (!Active(fbo, combos)) continue;
                    string name = Text(fbo, "name");
                    var target = ReadTarget(name, fbo);
                    if (name.Length is 0 or > 128 || name is "previous" or "out" ||
                        !targets.TryAdd(name, target))
                        throw new InvalidDataException("Duplicate or invalid render target.");
                    if (!target.HasSupportedLayout)
                        Defer(-1, "Unsupported target dimensions, addressing or format.");
                    // Negative references are the initial values at graph entry.
                    current.Add(name, ~names.Count);
                    names.Add(name);
                }
            }
            int count = 0;
            foreach (var op in operations)
                if (op.Active && op.Kind != WallpaperOperationKind.Swap) count++;
            if (count == 0) throw new NotSupportedException("No active draw operation.");
            var resources = new WallpaperRenderResource[count + 1];
            resources[0] = Incoming;
            var steps = new WallpaperRenderStep[count];
            var swaps = new List<WallpaperSwap>();
            var reads = new HashSet<string>(StringComparer.Ordinal);
            var versions = new Dictionary<string, int>(StringComparer.Ordinal);
            int i = 0;
            foreach (var operation in operations)
            {
                if (!operation.Active) continue;
                operationIndex = operation.OperationIndex;
                var declaration = operation.Declaration;
                bool transfer = operation.Kind is WallpaperOperationKind.Copy or WallpaperOperationKind.Swap;
                if (operation.Kind == WallpaperOperationKind.Unknown || !transfer && operation.Material == null)
                    throw new NotSupportedException("Unknown command or missing material.");
                foreach (var field in declaration.EnumerateObject())
                    if (transfer ? field.Name is not ("command" or "source" or "target" or "conditions") :
                        field.Name is not ("material" or "target" or "bind" or "compose" or "conditions"))
                        throw new NotSupportedException("Unknown render operation option.");
                string target = Text(declaration, "target");
                if (transfer && operation.Override.ValueKind == JsonValueKind.Object)
                    foreach (var field in operation.Override.EnumerateObject())
                        if (!field.NameEquals("id")) Defer(operationIndex, "Ambiguous override on a transfer command.");
                if (operation.Kind == WallpaperOperationKind.Swap)
                {
                    string source = Text(declaration, "source");
                    if (source == target || !targets.TryGetValue(source, out var left) ||
                        !targets.TryGetValue(target, out var right) || !left.CanCopyTo(right) || left.Address != right.Address)
                        throw new NotSupportedException("Swap requires two compatible named targets.");
                    (current[source], current[target]) = (current[target], current[source]);
                    swaps.Add(new(operationIndex, source, target));
                    continue;
                }
                var pass = default(JsonElement);
                string shader = "";
                if (!transfer)
                {
                    var passes = operation.Material!.Passes;
                    if (passes.Length != 1)
                        throw new NotSupportedException("A material with multiple internal passes needs explicit routing.");
                    pass = passes[0].Data;
                    shader = passes[0].Shader;
                }
                bool final = i == count - 1;
                if (transfer && final) throw new NotSupportedException("Transfer cannot be the default output.");
                if (Field(declaration, "compose").ValueKind is not
                    (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException("Invalid local composition option.");
                bool composite = Enabled(declaration, "compose");
                if (composite)
                {
                    if (target.Length != 0 || final) throw new InvalidDataException("Invalid intermediate composition.");
                    resources[i + 1] = Output(i) with
                    {
                        Name = "compose",
                        Version = resources[current["previous"]].Version + 1
                    };
                }
                else if (final)
                {
                    if (Field(declaration, "target").ValueKind != JsonValueKind.Undefined)
                        throw new NotSupportedException("Missing default output.");
                    resources[i + 1] = Output(i);
                }
                else
                {
                    if (!targets.TryGetValue(target, out var destination))
                        throw new NotSupportedException("Missing or implicit intermediate target.");
                    int version = versions[target] = versions.GetValueOrDefault(target) + 1;
                    resources[i + 1] = destination with { Version = version, LastRead = i };
                }
                var bindings = Inputs(operation, pass, current, targets, names, target, i, resources, owner, combos);
                if (transfer)
                {
                    if (!targets.TryGetValue(Text(declaration, "source"), out var origin) ||
                        !origin.CanCopyTo(resources[i + 1]))
                        Defer(operationIndex, "Copy requires a compatible local source and destination.");
                }
                foreach (var input in bindings)
                {
                    if (input.Kind == WallpaperInputKind.History) reads.Add(input.Symbol!);
                    if (input.Kind == WallpaperInputKind.External) Defer(operationIndex, UnresolvedExternal);
                    if (input.Kind == WallpaperInputKind.Layer) Defer(operationIndex, "Layer input requires a separate producer.");
                }
                steps[i] = new(shader, pass, operation.Override, declaration, bindings, i + 1,
                    operationIndex, operation.MaterialIndex, scope, operation.Kind);
                if (composite) current["previous"] = i + 1;
                else if (!final) current[target] = i + 1;
                i++;
            }

            // Keep the established accumulation contract (first frame seeded by
            // the current image) separate from a declared clear or raw feedback.
            WallpaperHistory? history = null;
            if (swaps.Count == 0 && reads.Count == 1)
            {
                for (i = 0; i < steps.Length; i++)
                {
                    var step = steps[i];
                    if (step.Inputs is not [_, { Kind: WallpaperInputKind.History, Slot: 1, Symbol: string symbol }] ||
                        !step.Shader.EndsWith("/motionblur_accumulation", StringComparison.Ordinal) ||
                        targets[symbol] is not { Unique: true, FullColorHistory: true, Clear: null }) continue;
                    int write = current[symbol];
                    if (write <= i + 1 || steps[write - 1].Kind != WallpaperOperationKind.Copy ||
                        resources[write].Version != 1 || resources[write].LastRead != write - 1) continue;
                    int references = 0;
                    foreach (var other in steps)
                        foreach (var input in other.Inputs)
                            if (input.Kind == WallpaperInputKind.History) references++;
                    if (references != 1) continue;
                    history = new(symbol, i, write);
                    resources[write] = resources[write] with { CurrentImageSeed = true };
                }
            }
            var feedback = new List<WallpaperFeedback>();
            foreach (string name in names)
                if (current[name] < 0 && names[~current[name]] != name)
                    reads.Add(names[~current[name]]);
            foreach (string name in names)
            {
                if (history?.Name == name) continue;
                int version = current[name];
                string? initial = version < 0 && names[~version] != name ? names[~version] : null;
                if (version > 0 || initial != null || reads.Contains(name))
                    feedback.Add(new(targets[name], reads.Contains(name), Math.Max(version, 0), initial));
            }
            return new(steps, resources)
            {
                DeferredReason = reason,
                DeferredOperation = deferred,
                History = history,
                Feedback = [.. feedback],
                Swaps = [.. swaps]
            };
        }

        private static WallpaperRenderResource ReadTarget(string name, JsonElement fbo)
        {
            foreach (var field in fbo.EnumerateObject())
                if (field.Name is not ("name" or "scale" or "format" or "fit" or "width" or "height" or
                    "unique" or "uvs" or "clear" or "conditions"))
                    throw new NotSupportedException("Unknown render target option.");
            var format = Field(fbo, "format");
            int divisor = Dimension("scale", 1);
            int width = Dimension("width"), height = Dimension("height"), fit = Dimension("fit");
            if (Field(fbo, "unique").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Invalid unique target option.");
            var uvs = Field(fbo, "uvs");
            if (format.ValueKind != JsonValueKind.String || format.GetString() is not { Length: > 0 and <= 64 } key ||
                uvs.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String))
                throw new InvalidDataException("Invalid target format or addressing.");
            string? address = uvs.ValueKind == JsonValueKind.String ? uvs.GetString() : null;
            if (address is { Length: 0 or > 64 }) throw new InvalidDataException("Invalid target addressing.");
            return new(name, 0, divisor, key, 0, width, height, fit, Enabled(fbo, "unique"), address)
                { Clear = ReadClear(fbo) };

            int Dimension(string key, int fallback = 0)
            {
                var value = Field(fbo, key);
                if (value.ValueKind == JsonValueKind.Undefined) return fallback;
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number) ||
                    number is < 1 or > 16384) throw new InvalidDataException("Invalid target dimension.");
                return number;
            }
        }

        private static WallpaperRenderBinding[] Inputs(WallpaperOperationIr operation, JsonElement pass,
            Dictionary<string, int> current, Dictionary<string, WallpaperRenderResource> targets,
            List<string> names, string target, int step, WallpaperRenderResource[] resources, int? owner,
            JsonElement combos)
        {
            const int slots = 10;
            var inputs = new List<WallpaperRenderBinding>();
            int bound = 0;
            if (operation.Kind != WallpaperOperationKind.Draw)
            {
                Bind(0, Text(operation.Declaration, "source"));
                return [.. inputs];
            }
            var array = Field(operation.Declaration, "bind");
            if (array.ValueKind != JsonValueKind.Undefined)
            {
                if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 32)
                    throw new InvalidDataException("Invalid target bindings.");
                foreach (var item in array.EnumerateArray())
                {
                    if (!Active(item, combos)) continue;
                    var index = Field(item, "index");
                    if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int slot) ||
                        (uint)slot >= slots || (bound & (1 << slot)) != 0)
                        throw new InvalidDataException("Duplicate or invalid resource slot.");
                    foreach (var field in item.EnumerateObject())
                        if (field.Name is not ("name" or "index" or "conditions"))
                            throw new NotSupportedException("Unknown resource binding option.");
                    Bind(slot, Text(item, "name"));
                }
            }

            bool hasExplicitBindings = bound != 0;
            // Texture references can also explicitly name a render target. A missing
            // t0 is only a candidate input until lowering verifies the shader contract.
            var defaults = Field(pass, "textures");
            var overrides = Field(operation.Override, "textures");
            var mask = MaskInput(Text(pass, "shader"));
            int count = Math.Max(TextureCount(defaults), TextureCount(overrides));
            for (int slot = 0; slot < count; slot++)
            {
                // An explicitly disabled sampler cannot introduce a dependency via
                // a stale material texture. Explicit declaration edges stay intact.
                if (slot == mask.Slot && ComboValue(pass, operation.Override, mask.Combo) is
                    { ValueKind: JsonValueKind.Number } enabled && enabled.TryGetInt32(out int valueFlag) && valueFlag == 0)
                    continue;
                var value = TextureAt(overrides, slot) ?? TextureAt(defaults, slot);
                if (string.IsNullOrEmpty(value)) continue;
                if ((bound & (1 << slot)) != 0)
                {
                    // Legacy editor saves the internal layer input alongside explicit
                    // 'previous'. It is never a file path or a reference to another layer.
                    if (LayerId(value) is int id && id == owner && inputs.Contains(new(slot, current["previous"]))) continue;
                    bool duplicated = false;
                    foreach (var input in inputs)
                    {
                        if (input.Slot != slot) continue;
                        duplicated = current.TryGetValue(value, out int source) && (source >= 0
                            ? input.Kind == WallpaperInputKind.Resource && source == input.Resource
                            : input.Kind == WallpaperInputKind.History && input.Symbol == names[~source]) ||
                            input.Kind is WallpaperInputKind.Layer or WallpaperInputKind.External && input.Symbol == value;
                        // The saved history texture may include an instance suffix.
                        // Keep the scoped edge. Its paired copy is verified separately.
                        if (input.Kind == WallpaperInputKind.History && input.Symbol is { } history &&
                            targets[history].Unique && value.StartsWith(history + "_", StringComparison.Ordinal))
                            duplicated = true;
                        break;
                    }
                    if (duplicated) continue;
                    throw new NotSupportedException("Texture conflicts with explicit binding.");
                }
                if (value.StartsWith("_rt_", StringComparison.Ordinal) || current.ContainsKey(value) ||
                    targets.ContainsKey(value))
                    Bind(slot, value);
                else if (slot == 0)
                    throw new NotSupportedException("External primary texture overrides layer input.");
            }
            if ((bound & 1) == 0)
            {
                if (hasExplicitBindings)
                    throw new NotSupportedException("Explicit target list does not supply a primary input.");
                Bind(0, "previous", implicitInput: true);
            }
            inputs.Sort(static (a, b) => a.Slot.CompareTo(b.Slot));
            return [.. inputs];

            void Bind(int slot, string name, bool implicitInput = false)
            {
                if (name.Length is 0 or > 256 || name == target)
                    throw new NotSupportedException("Invalid source or simultaneous read/write.");
                if (current.TryGetValue(name, out int index))
                {
                    if (index < 0)
                        inputs.Add(new(slot, -1, false, WallpaperInputKind.History, names[~index]));
                    else
                    {
                        resources[index] = resources[index] with { LastRead = step };
                        inputs.Add(new(slot, index, implicitInput));
                    }
                }
                else if (LayerId(name) is int id)
                    inputs.Add(new(slot, -1, false, WallpaperInputKind.Layer, name, id));
                else if (name.StartsWith("_rt_", StringComparison.Ordinal))
                    inputs.Add(new(slot, -1, false, WallpaperInputKind.External, name));
                else throw new InvalidDataException("Unknown target.");
                bound |= 1 << slot;
            }
        }

        private static int? LayerId(string symbol)
        {
            const string prefix = "_rt_imageLayerComposite_";
            if (!symbol.StartsWith(prefix, StringComparison.Ordinal) || symbol.Length <= prefix.Length + 2 ||
                symbol[^2] != '_' || symbol[^1] is not ('a' or 'b')) return null;
            return int.TryParse(symbol.AsSpan(prefix.Length, symbol.Length - prefix.Length - 2),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int id)
                    ? id : null;
        }

        private static int TextureCount(JsonElement textures) => textures.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => 0,
            JsonValueKind.Array when textures.GetArrayLength() <= 10 => textures.GetArrayLength(),
            _ => throw new InvalidDataException("Invalid texture slots.")
        };

        private static string? TextureAt(JsonElement textures, int index)
        {
            if (index >= TextureCount(textures) || textures[index].ValueKind != JsonValueKind.String) return null;
            return textures[index].GetString() is { Length: > 0 } value ? value : null;
        }
    }
}
