using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    internal int DialectGeneration { get; init; }

    private sealed partial class Loader
    {
        // The work limit includes rejected candidates. It is never rolled back with textures.
        private int _dialectAttempts = 128;
        private bool _compilerUnavailable;
        private int _dialectBytes = 2 * 1024 * 1024;
        private readonly List<WallpaperInstruction[]> _dialectPrograms = [];
        private readonly Dictionary<WallpaperRenderGraph, WallpaperEffectIr> _upgrades = new(ReferenceEqualityComparer.Instance);

        // Retain a complete native plan first. A translated source never consumes
        // another admitted effect's draw or sample budget. An animated property
        // stays on the native path until the dialect supports that binding.
        private void UpgradeDialect(List<WallpaperLayer> layers)
        {
            if (!allowDialect || _upgrades.Count == 0) return;
            foreach (var layer in layers)
            {
                var passes = layer.Passes;
                for (int i = 0; i < passes.Length; i++)
                {
                    var pass = passes[i];
                    if (pass is WallpaperDialect || pass.OpacityMask != null || pass.TerminalMask ||
                        pass.Graph is not { } graph || !_upgrades.TryGetValue(graph, out var effect)) continue;
                    for (int j = 0; j < graph.Steps.Length; j++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var step = graph.Steps[j];
                        var sequence = pass as WallpaperSequence;
                        if (step.Kind != WallpaperOperationKind.Draw || step.DeclaredShader != null ||
                            sequence?.Operators[j] is WallpaperDialect ||
                            !Empty(Field(step.Material, "usertextures")) || !Empty(Field(step.Override, "usertextures")) ||
                            Animated(step.Material) || Animated(step.Override)) continue;
                        var checkpoint = TextureCheckpoint();
                        bool retained = false;
                        try
                        {
                            if (InspectShader(step) != ShaderCompatibility.Variant ||
                                TryDialect(effect, step) is not { } shader) continue;
                            passes[i] = Replace(shader);
                            if (passes[i] is WallpaperSequence trial && !ValidLayout(effect, trial.Operators, step.OperationIndex))
                                continue;
                            if (!FitsWithCandidate(layers, null))
                            {
                                Report(effect, WallpaperSceneLimitations.Material, _programBudgetHit
                                    ? "Keeping the native approximation at the distinct shader limit."
                                    : "Keeping the native approximation to meet the graph resource or sample budget.",
                                    step.OperationIndex);
                                continue;
                            }
                            if (CompileDialect(effect, shader, step.OperationIndex) is not { } compiled) continue;
                            var native = sequence?.Operators[j] ?? pass;
                            passes[i] = pass = Replace(compiled with { NativeFallback = native });
                            retained = true;
                        }
                        catch (Exception e) when (IsDeclarationError(e))
                        {
                            Report(effect, FailureKind(e), "Shader variant unavailable.", step.OperationIndex);
                        }
                        finally
                        {
                            if (!retained)
                            {
                                passes[i] = pass;
                                ReleaseTextures(checkpoint);
                            }
                        }

                        WallpaperPass Replace(WallpaperDialect replacement)
                        {
                            if (sequence == null) return replacement with { Graph = graph, Visibility = pass.Visibility };
                            var operators = (WallpaperPass[])sequence.Operators.Clone();
                            operators[j] = replacement;
                            return sequence with { Operators = operators };
                        }
                    }
                }
            }

        }

        private bool Animated(JsonElement source)
        {
            var values = Field(source, "constantshadervalues");
            if (values.ValueKind != JsonValueKind.Object) return false;
            foreach (var item in values.EnumerateObject())
                if (WritesMaterial(item.Name) || !Empty(Field(item.Value, "animation")) ||
                    !Empty(Field(item.Value, "script"))) return true;
            return false;
        }
        private WallpaperDialect? TryDialect(WallpaperEffectIr effect, WallpaperRenderStep step,
            bool imageMaterial = false, bool imageQuad = false)
        {
            if (!allowDialect)
            {
                Report(effect, WallpaperSceneLimitations.Material,
                    "Shader translation unavailable on this device.", step.OperationIndex);
                return null;
            }
            int mask = 0;
            foreach (var input in step.Inputs)
            {
                if ((uint)input.Slot >= 4 ||
                    input.Kind is not (WallpaperInputKind.Resource or WallpaperInputKind.History)) return null;
                mask |= 1 << input.Slot;
            }
            if ((mask & 1) == 0) return null;
            var values = new EffectInputs(step);
            // The material namespace has ten logical slots. The reader maps
            // live static inputs to spare physical slots after pruning.
            var textures = new string?[10];
            for (int i = 0; i < textures.Length; i++) textures[i] = values.Texture(i);
            cancellation.ThrowIfCancellationRequested();
            if (_dialectAttempts-- <= 0 || _dialectBytes <= 0)
            {
                Report(effect, WallpaperSceneLimitations.Budget, "Dialect analysis budget exceeded.", step.OperationIndex);
                return null;
            }
            string path = "shaders/" + step.Shader;
            if (assets.ReadShader(path + ".vert", step.Scope) is not { } vertex ||
                assets.ReadShader(path + ".frag", step.Scope) is not { } fragment) return null;
            if ((_dialectBytes -= vertex.Length + fragment.Length) < 0) return null;
            var checkpoint = TextureCheckpoint();
            bool accepted = false;
            try
            {
                var mapped = ProjectMaterialValues(step);
                var switches = imageMaterial ? ImageSwitches(step.Shader, textures[1] == null && mask == 1) : null;
                var reader = new WallpaperDialectReader(textures, mask,
                    name => SameHeader(name, step.Scope) &&
                        (name != "common_fragment.h" || SameHeader("common_normal.h", step.Scope)) &&
                        (name != "common_composite.h" ||
                        SameHeader("common.h", step.Scope) && SameHeader("common_blending.h", step.Scope)),
                    Constant, Field(step.Material, "combos"), Field(step.Override, "combos"), switches)
                {
                    ImageQuad = imageQuad,
                    SelectMip = StaticMip,
                    IsScriptTarget = _materialWrites.Count == 0 ? null :
                        key => WritesMaterial(key, values.Find(key).Name)
                };
                // Auxiliary material channels (e.g. packed normals) are
                // straight data even where alpha is zero. Reuse the bounded,
                // uncropped material texture path also used for meshes.
                var shader = reader.Parse(vertex, fragment, imageQuad || mapped != null
                    ? key => MeshTexture(key) : StaticMap, step.LayerTexture);
                shader = BindParameters(effect, step, reader, shader);
                if (mapped != null && properties.Plan is { } plan)
                    foreach (var parameter in reader.Parameters)
                        if (mapped.TryGetValue(MeshLabel(parameter.Key), out var entry) &&
                            parameter.Value.Equals(entry.Value))
                            plan.StaticKeys.Add(entry.Name);
                _usesParallaxUniform |= Array.Exists(shader.Instructions,
                    static op => op.Op == WallpaperOpcode.Parallax);
                if (reader.MissingPointerState)
                    Report(effect, WallpaperSceneLimitations.Material,
                        "Pointer buttons unavailable. Treating buttons as released.", step.OperationIndex);
                accepted = true;
                return shader;

                JsonElement Constant(string key)
                {
                    if (mapped == null || !mapped.TryGetValue(MeshLabel(key), out var entry))
                        return values.Constant(key);
                    var (source, name) = values.Find(key);
                    var prior = Field(source, name);
                    // Instance overrides, including bound scripts and tracks,
                    // take precedence over the material's project mapping.
                    if (source.ValueKind != JsonValueKind.Undefined &&
                        source.Equals(Field(step.Override, "constantshadervalues"))) return prior;
                    if (!Empty(Field(prior, "script")) || !Empty(Field(prior, "animation")) || WritesMaterial(key, name))
                        throw new InvalidDataException("Dialect ambiguous material controller.");
                    if (entry.Value.ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
                        throw new InvalidDataException("Dialect missing user parameter.");
                    return entry.Value;
                }
            }
            catch (Exception ex) when (IsDeclarationError(ex) || ex is ArgumentException)
            {
                string reason = ex switch
                {
                    InvalidDataException when ex.Message.StartsWith("Dialect ", StringComparison.Ordinal) => ex.Message,
                    JsonException => "Dialect malformed metadata.",
                    ArgumentException => "Dialect invalid input encoding or declaration.",
                    _ => "Dialect texture or asset unavailable."
                };
                Report(effect, WallpaperSceneLimitations.Material, reason, step.OperationIndex);
                return null;
            }
            finally
            {
                if (!accepted) ReleaseTextures(checkpoint);
            }
        }

        private WallpaperPixels StaticMip(string path, int mip)
        {
            try
            {
                return Texture(WallpaperScenePackage.Normalize(path), false, mip) ?? throw new InvalidDataException();
            }
            catch (Exception ex) when (IsDeclarationError(ex))
            {
                throw new InvalidDataException("Dialect TEX mip absent, invalid or outside the texture budget.", ex);
            }
        }

        private bool _usesParallaxUniform;

        private WallpaperDialect? CompileDialect(WallpaperEffectIr effect, WallpaperDialect shader, int operation)
        {
            if (_compilerUnavailable) return null;
            bool known = false;
            foreach (var code in _dialectPrograms)
                if (code.AsSpan().SequenceEqual(shader.Instructions)) { known = true; break; }
            if (!known)
            {
                if (_dialectPrograms.Count + _litPrograms.Count >= WallpaperDialectHlsl.MaxPrograms)
                {
                    Report(effect, WallpaperSceneLimitations.Budget, "Dialect program budget exceeded.", operation);
                    return null;
                }
                _dialectPrograms.Add(shader.Instructions);
            }
            try
            {
                var program = WallpaperDialectCompiler.Compile(shader.Instructions, shader.Constants.Length,
                    shader.TextureMask, shader.Samples, cancellation);
                return shader with { Program = program };
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                if (ex is NotSupportedException) _compilerUnavailable = true;
                Report(effect, WallpaperSceneLimitations.Material, ex is InvalidDataException
                    ? "Invalid dialect instructions." : "Isolated shader compilation unavailable or failed.", operation);
                return null;
            }
        }
    }
}
