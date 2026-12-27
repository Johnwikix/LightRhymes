using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    // This compiler handles resource dependencies only. The material backend still has
    // to accept every shader, fixed state, input slot and variant before a graph can run.
    private static class GraphCompiler
    {
        private static WallpaperRenderResource Incoming =>
            new("previous", 0, 1, "rgba_backbuffer", 0) { LayerSized = true };
        private static WallpaperRenderResource Output(int index) =>
            new("out", 1, 1, "rgba_backbuffer", index) { LayerSized = true };

        internal static WallpaperRenderGraph Source(string shader, JsonElement material = default) =>
            new([new(shader, material, default, default, [new(0, 0)], 1, 0, 0)], [Incoming, Output(0)]);

        internal static WallpaperRenderGraph Compile(WallpaperDeclaration descriptor,
            WallpaperOperationIr[] operations, string scope, int? owner, out int operationIndex)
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
            string? persistent = null;
            int historyRead = -1;
            int historyWrite = -1;
            var fbos = Field(descriptor.Data, "fbos");
            if (fbos.ValueKind != JsonValueKind.Undefined)
            {
                if (fbos.ValueKind != JsonValueKind.Array || fbos.GetArrayLength() > 32)
                    throw new InvalidDataException("Invalid render target list.");
                foreach (var fbo in fbos.EnumerateArray())
                {
                    if (fbo.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Invalid render target declaration.");
                    string name = Text(fbo, "name");
                    var target = ReadTarget(name, fbo);
                    if (name.Length is 0 or > 128 || name is "previous" or "out" ||
                        !targets.TryAdd(name, target))
                        throw new InvalidDataException("Duplicate or invalid render target.");
                    if (!target.HasSupportedLayout)
                        Defer(-1, "Unsupported target dimensions, addressing or format.");
                    if (target.Unique)
                    {
                        if (persistent != null || !target.FullColorHistory)
                            Defer(-1, "History requires one full-size, non-repeating RGBA target.");
                        persistent = name;
                    }
                }
            }
            var resources = new WallpaperRenderResource[operations.Length + 1];
            resources[0] = Incoming;
            var steps = new WallpaperRenderStep[operations.Length];
            for (int i = 0; i < operations.Length; i++)
            {
                operationIndex = i;
                var operation = operations[i];
                var declaration = operation.Declaration;
                bool transfer = operation.Kind is WallpaperOperationKind.Copy or WallpaperOperationKind.Swap;
                if (operation.Kind == WallpaperOperationKind.Unknown || !transfer && operation.Material == null)
                    throw new NotSupportedException("Unknown command or missing material.");
                foreach (var field in declaration.EnumerateObject())
                    if (transfer ? field.Name is not ("command" or "source" or "target") :
                        field.Name is not ("material" or "target" or "bind" or "compose"))
                        throw new NotSupportedException("Conditional or unknown render operation.");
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
                bool final = i == operations.Length - 1;
                string target = Text(declaration, "target");
                if (transfer && final) throw new NotSupportedException("Transfer cannot be the default output.");
                if (operation.Kind == WallpaperOperationKind.Swap)
                    Defer(i, "Swap requires two independently tracked writes.");
                if (Field(declaration, "compose").ValueKind is not
                    (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException("Invalid local composition option.");
                bool composite = Enabled(declaration, "compose");
                if (composite)
                {
                    if (target.Length != 0 || final) throw new InvalidDataException("Invalid intermediate composition.");
                    // Compose changes the layer-local input of subsequent operations.
                    // Ordinary writes to named FBOs leave that input untouched.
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
                    int version = current.TryGetValue(target, out int prior) ? resources[prior].Version + 1 : 1;
                    resources[i + 1] = destination with { Version = version, LastRead = i };
                }
                var bindings = Inputs(operation, pass, current, targets, target, i, resources, owner);
                if (transfer)
                {
                    var source = bindings[0];
                    var destination = resources[i + 1];
                    if (source.Resource <= 0 || !resources[source.Resource].CanCopyTo(destination))
                        Defer(i, "Copy requires a compatible local source and destination.");
                    if (operation.Override.ValueKind == JsonValueKind.Object)
                        foreach (var field in operation.Override.EnumerateObject())
                            if (!field.NameEquals("id")) Defer(i, "Ambiguous override on a transfer command.");
                }
                if (resources[i + 1].Unique)
                {
                    if (operation.Kind != WallpaperOperationKind.Copy || historyWrite >= 0 || historyRead < 0)
                        Defer(i, "Persistent targets require one copy after the history read.");
                    historyWrite = i + 1;
                }
                foreach (var input in bindings)
                {
                    if (input.Kind == WallpaperInputKind.History)
                    {
                        if (input.Symbol != persistent)
                            Defer(i, "A non-exclusive target is read before its first write.");
                        else if (historyRead >= 0 || input.Slot != 1 || transfer)
                            Defer(i, "Unsupported history read or slot.");
                        historyRead = i;
                    }
                    if (input.Resource >= 0 && resources[input.Resource].Unique)
                        Defer(i, "Reading a persisted output in the same frame is unsupported.");
                    if (input.Kind == WallpaperInputKind.External) Defer(i, "Unresolved external target.");
                    if (input.Kind == WallpaperInputKind.Layer) Defer(i, "Layer input requires a separate producer.");
                }
                steps[i] = new(shader, pass, operation.Override, declaration, bindings, i + 1,
                    operation.OperationIndex, operation.MaterialIndex, scope, operation.Kind);
                if (composite) current["previous"] = i + 1;
                else if (!final) current[target] = i + 1;
            }
            if (persistent != null && (historyRead < 0 || historyWrite < 0))
                Defer(-1, "Unpaired persistent resource.");
            return new(steps, resources)
            {
                DeferredReason = reason,
                DeferredOperation = deferred,
                History = persistent != null && historyRead >= 0 && historyWrite > 0
                    ? new(persistent, historyRead, historyWrite) : null
            };
        }

        private static WallpaperRenderResource ReadTarget(string name, JsonElement fbo)
        {
            foreach (var field in fbo.EnumerateObject())
                if (field.Name is not ("name" or "scale" or "format" or "fit" or "width" or "height" or "unique" or "uvs"))
                    throw new NotSupportedException("Target requires an unknown condition or option.");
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
            return new(name, 0, divisor, key, 0, width, height, fit, Enabled(fbo, "unique"), address);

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
            string target, int step, WallpaperRenderResource[] resources, int? owner)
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
                if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > slots)
                    throw new InvalidDataException("Invalid target bindings.");
                foreach (var item in array.EnumerateArray())
                {
                    var index = Field(item, "index");
                    if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int slot) ||
                        (uint)slot >= slots || (bound & (1 << slot)) != 0)
                        throw new InvalidDataException("Duplicate or invalid resource slot.");
                    foreach (var field in item.EnumerateObject())
                        if (field.Name is not ("name" or "index"))
                            throw new NotSupportedException("Conditional or unknown resource binding.");
                    Bind(slot, Text(item, "name"));
                }
            }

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
                        duplicated = input.Symbol == value || input.Kind == WallpaperInputKind.Resource &&
                            resources[input.Resource].Name == value;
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
                if (array.ValueKind == JsonValueKind.Array && array.GetArrayLength() != 0)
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
                    resources[index] = resources[index] with { LastRead = step };
                    inputs.Add(new(slot, index, implicitInput));
                }
                else if (targets.ContainsKey(name))
                    inputs.Add(new(slot, -1, false, WallpaperInputKind.History, name));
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
