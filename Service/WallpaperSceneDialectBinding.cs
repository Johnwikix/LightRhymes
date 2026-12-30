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
        private const string UnverifiedVariant = "The installed and authored shader contracts could not be proven identical.";
        private readonly Dictionary<WallpaperRenderStep, (WallpaperEffectIr Effect, string Reason)> _variants =
            new(ReferenceEqualityComparer.Instance);
        private Dictionary<WallpaperPass, WallpaperDialect>? _nativeReplacements;

        // Admission can replay a graph several times. Keep a single provisional
        // warning per operation until we know which compiled programs survived
        // the final plan. Never clear another cause of the Material flag.
        private void RememberVariant(WallpaperEffectIr effect, WallpaperRenderStep step, string reason = UnverifiedVariant)
        {
            if (_variants.TryGetValue(step, out var previous))
            {
                if (reason != UnverifiedVariant) _variants[step] = (previous.Effect, reason);
            }
            else if (_variants.Count < WallpaperSceneUnsupportedException.DiagnosticLimit)
                _variants.Add(step, (effect, reason));
            else Report(effect, WallpaperSceneLimitations.Material, reason, step.OperationIndex);
        }

        private void ReportRemainingVariants(WallpaperLayer[] layers, WallpaperMesh[] meshes)
        {
            if (_variants.Count == 0) return;
            bool canvas = _cameraTrack == null && SharesDepth(layers, meshes, _dynamicPlan);
            foreach (var layer in layers)
            {
                foreach (var pass in layer.Passes)
                {
                    if (pass.Graph is not { } graph) continue;
                    for (int i = 0; i < graph.Steps.Length; i++)
                    {
                        var step = graph.Steps[i];
                        if (!_variants.TryGetValue(step, out var pending) ||
                            !ReferenceEquals(graph, pending.Effect.Graph)) continue;
                        var operation = pass is WallpaperSequence sequence ? sequence.Operators[i] : pass;
                        if (operation is not WallpaperDialect { Program: not null, NativeFallback: not null } program)
                            continue;
                        if (canvas && layer.ImageDepth.Enabled && ReferenceEquals(pass, layer.Passes[^1]) &&
                            i == graph.Steps.Length - 1 && program.CanvasProgram == null) continue;
                        _variants.Remove(step);
                    }
                }
            }
            foreach (var (step, pending) in _variants)
                Report(pending.Effect, WallpaperSceneLimitations.Material, pending.Reason, step.OperationIndex);
        }

        // Retain a complete native plan first. A translated source never consumes
        // another admitted effect's draw or sample budget. An animated property
        // stays on the native path until the dialect supports that binding.
        private void UpgradeDialect(List<WallpaperLayer> layers, bool lateUpgrades = false, bool maskUpgrades = false,
            bool reserveShared = false)
        {
            if (!allowDialect || _upgrades.Count == 0) return;
            foreach (var layer in layers)
            {
                var passes = layer.Passes;
                for (int i = 0; i < passes.Length; i++)
                {
                    var pass = passes[i];
                    // A local shake mask is part of the authored program (slot
                    // three). A folded opacity pass is a separate terminal read.
                    if (pass is WallpaperDialect or DeferredPass or WallpaperOpacity { FusedFill: true } ||
                        (pass.OpacityMask != null) != maskUpgrades ||
                        pass.OpacityMask != null && !pass.TerminalMask && pass is not WallpaperShake ||
                        pass.TerminalMask && (pass.OpacityMask == null || i != passes.Length - 1 || pass is WallpaperSequence) ||
                        pass.Graph is not { } graph || !_upgrades.TryGetValue(graph, out var effect)) continue;
                    for (int j = 0; j < graph.Steps.Length; j++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var step = graph.Steps[j];
                        var sequence = pass as WallpaperSequence;
                        if (!maskUpgrades && (step.Shader is "effects/godrays_cast" or "effects/blur_combine") != lateUpgrades ||
                            step.Kind != WallpaperOperationKind.Draw || step.DeclaredShader != null ||
                            sequence?.Operators[j] is WallpaperDialect ||
                            !Empty(Field(step.Material, "usertextures")) || !Empty(Field(step.Override, "usertextures")) ||
                            Animated(step.Material) || Animated(step.Override)) continue;
                        var checkpoint = TextureCheckpoint();
                        bool retained = false;
                        try
                        {
                            var native = sequence?.Operators[j] ?? pass;
                            if (InspectShader(step) != ShaderCompatibility.Variant ||
                                TryDialect(effect, step, native: native) is not { } shader) continue;
                            // Give complete compositions first claim on slots freed
                            // by merging. Replay remaining native upgrades afterward.
                            if (reserveShared && _savedPrograms != 0 &&
                                _dialectPrograms.Count + _litPrograms.Count + _savedPrograms >= WallpaperDialectHlsl.MaxPrograms &&
                                !_dialectPrograms.Exists(code => code.AsSpan().SequenceEqual(shader.Instructions)))
                                continue;
                            // If dispatch cannot afford this shader, retain
                            // the recognized legacy motion in its native draw.
                            if (shader.NativeFallback is { } corrected && !ReferenceEquals(native, corrected))
                                pass = Replace(corrected);
                            if (pass.TerminalMask && (pass.Visibility != null || !LocalShaderInputs(shader) ||
                                !TryReserveTerminalMask(shader, pass, out shader))) continue;
                            passes[i] = Replace(shader);
                            if (passes[i] is WallpaperSequence trial && !ValidLayout(effect, trial.Operators, step.OperationIndex))
                                continue;
                            if (!FitsWithCandidate(layers, null))
                            {
                                // Keep a parsed candidate only when it owns no new
                                // textures or bindings that rollback would release.
                                if (sequence == null && pass.Visibility == null && LocalShaderInputs(shader))
                                    RegisterNativeReplacement(pass, shader, TextureCheckpoint() == checkpoint);
                                RememberVariant(effect, step, _programBudgetHit
                                    ? "Keeping the native approximation at the distinct shader limit."
                                    : "Keeping the native approximation to meet the graph resource or sample budget.");
                                continue;
                            }
                            if (CompileDialect(effect, shader, step.OperationIndex) is not { } compiled) continue;
                            passes[i] = pass = Replace(compiled);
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

                        WallpaperPass Replace(WallpaperPass replacement)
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

        private void RegisterNativeReplacement(WallpaperPass pass, WallpaperDialect shader, bool sameTextures)
        {
            int reads = NativeReads(pass);
            if (reads <= 0) return;
            var substitute = shader.Samples <= reads ? shader : FoldWhiteMask(shader);
            if (substitute.Samples <= reads && (sameTextures ||
                Array.TrueForAll(substitute.Textures, image => image == null ||
                    ReferenceEquals(image, pass.Mask) || ReferenceEquals(image, pass.TimeOffset) ||
                    ReferenceEquals(image, pass.OpacityMask))))
                (_nativeReplacements ??= new(ReferenceEqualityComparer.Instance))[pass] = substitute;
        }

        // The terminal epilogue owns t3. A static input can move to a free
        // slot, but graph resources retain their declared binding indices.
        private static bool TryReserveTerminalMask(WallpaperDialect shader, WallpaperPass pass,
            out WallpaperDialect masked)
        {
            masked = shader with { OpacityMask = pass.OpacityMask, TerminalMask = true, ReplacesNativeKernel = true };
            if ((shader.TextureMask & 8) == 0) return true;
            if (shader.TextureMask == 15 || shader.Textures[3] == null) return false;
            int slot = (shader.TextureMask & 2) == 0 ? 1 : 2;
            var code = (WallpaperInstruction[])shader.Instructions.Clone();
            for (int i = 0; i < code.Length; i++)
                if (code[i] is { Op: WallpaperOpcode.Sample or WallpaperOpcode.Resolution, Index: 3 })
                    code[i] = code[i] with { Index = slot };
            var textures = (WallpaperPixels?[])shader.Textures.Clone();
            textures[slot] = textures[3];
            textures[3] = null;
            masked = masked with { Textures = textures, Instructions = code, TextureMask = (shader.TextureMask & 7) | 1 << slot };
            return true;
        }

        // A single draw already paid for its native kernel in the fixed
        // work budget. Matching or cheaper straight-line programs can use
        // those same reads after all other programs and targets are placed.
        // Never reassign unused taps to another operation.
        private static int NativeReads(WallpaperPass pass)
        {
            int phase = pass.TimeOffset == null ? 0 : 1;
            return pass switch
            {
                WallpaperWaves { StrengthScript: null, StrengthTrack: null } => 2 + phase,
                WallpaperShake => 2 + phase + (pass.OpacityMask != null && !pass.TerminalMask ? 2 : 0),
                WallpaperPulse pulse => 2 + ((float)pulse.NoiseAmount > 0 ? 1 : 0),
                WallpaperIris or WallpaperTint => 2,
                WallpaperSpin => 3,
                WallpaperRipple => 4,
                WallpaperFlow => 7,
                _ => -1
            };
        }

        // Neutral phase maps are frequently supplied as real white images.
        // Check the decoded bytes, not the asset name. ReadSlot returns zero
        // for non-finite UVs, so only fold bounded UV/resolution arithmetic.
        private static WallpaperDialect FoldWhiteMask(WallpaperDialect shader)
        {
            var code = shader.Instructions;
            int one = Array.IndexOf(code, new WallpaperInstruction(WallpaperOpcode.Literal, Value: 1));
            if (one < 0 || shader.Instructions.Length > 96) return shader;
            Span<double> bounds = stackalloc double[code.Length];
            for (int i = 0; i < code.Length; i++)
            {
                var op = code[i];
                bounds[i] = op.Op switch
                {
                    WallpaperOpcode.UV => 2,
                    WallpaperOpcode.Resolution => 16384,
                    WallpaperOpcode.Swizzle => bounds[op.A],
                    WallpaperOpcode.Construct => Math.Max(Math.Max(bounds[op.A], bounds[op.B]),
                        Math.Max(op.C < 0 ? 0 : bounds[op.C], op.D < 0 ? 0 : bounds[op.D])),
                    WallpaperOpcode.Multiply => bounds[op.A] * bounds[op.B],
                    WallpaperOpcode.Divide when code[op.B].Op == WallpaperOpcode.Swizzle &&
                        code[code[op.B].A].Op == WallpaperOpcode.Resolution => bounds[op.A],
                    _ => double.PositiveInfinity
                };
                if (op.Op != WallpaperOpcode.Sample || i <= one || op.Index == 0 || bounds[op.A] > 65536 ||
                    shader.Textures[op.Index] is not { Channels: 4, Encoded: false, BlockCompressed: false,
                        Atlas: null, Video: null, Stream: null, Data.Length: >= 4 and <= 262144 } map ||
                    map.Data.Length != (long)map.Width * map.Height * 4 || map.Data.AsSpan().ContainsAnyExcept((byte)255))
                    continue;
                var result = (WallpaperInstruction[])code.Clone();
                result[i] = new(WallpaperOpcode.Swizzle, one, Index: 0x400);
                if (Array.Exists(result, item => item.Index == op.Index &&
                    item.Op is WallpaperOpcode.Sample or WallpaperOpcode.Resolution)) continue;
                var textures = (WallpaperPixels?[])shader.Textures.Clone();
                textures[op.Index] = null;
                return shader with { Instructions = result, Textures = textures, TextureMask = shader.TextureMask & ~(1 << op.Index),
                    Samples = WallpaperDialectHlsl.SampleCost(result) };
            }
            return shader;
        }

        private void ReplaceNativeKernels(WallpaperLayer[] layers)
        {
            if (_nativeReplacements == null) return;
            // Only an existing filtered skin may need extra terminal reads for
            // folded faces. A fixed native kernel already covers its draw.
            // New skin replacements are priced after deformation each frame.
            bool dynamicCosts = Array.Exists(layers, static l => l.RasterizeText || l.Lighting != null ||
                l.Skin != null && l.Passes is [.., WallpaperDialect or WallpaperBlur or WallpaperSequence]);
            // BuildDialect reserves one slot per draw, including templates
            // installed after all ordinary layers and reused by every clone.
            int slots = WallpaperTargetPool.Capacity;
            if (_dynamicPlan != null)
                foreach (var template in _dynamicPlan.Templates)
                    if (template.Shader != null) slots--;
            foreach (var layer in layers)
            foreach (var pass in layer.Passes)
            {
                if (pass is WallpaperDialect) slots--;
                if (pass is WallpaperSequence sequence)
                    foreach (var op in sequence.Operators)
                        if (op is WallpaperDialect) slots--;
            }
            foreach (var layer in layers)
            {
                if (layer is not { Source: WallpaperLayerSource.Image, Text: null,
                    Lighting: null, Quad: null, ColorBlendMode: 0 } || layer.ImageDepth.Enabled ||
                    layer.Rig != null && layer.Skin == null ||
                    layer.Passes is [.., WallpaperSequence { ProjectedReads: not null }] or
                        [.., WallpaperDialect { TerminalMask: true }]) continue;
                var passes = layer.Passes;
                if (passes.Length > 1 && ProjectedColorFilter(layer, passes[^1], standalone: false)) continue;
                for (int i = 0; i < passes.Length; i++)
                {
                    if (slots <= 0) return;
                    if (dynamicCosts && (i == passes.Length - 1 || _storageRetries != null)) continue;
                    var pass = passes[i];
                    if (!_nativeReplacements.TryGetValue(pass, out var shader) ||
                        pass.Graph is not { History: null, Feedback.Length: 0, Steps: [var step] } graph ||
                        !_upgrades.TryGetValue(graph, out var effect) ||
                        shader.Instructions.Length > 96) continue;
                    if (_dialectPrograms.Count + _litPrograms.Count >= WallpaperDialectHlsl.MaxPrograms &&
                        !_dialectPrograms.Exists(code => code.AsSpan().SequenceEqual(shader.Instructions))) continue;
                    cancellation.ThrowIfCancellationRequested();
                    if (CompileDialect(effect, shader, step.OperationIndex) is { } compiled)
                    {
                        passes[i] = compiled with { Graph = graph, NativeFallback = pass, ReplacesNativeKernel = true };
                        slots--;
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
        private bool _allowStandaloneBlend;
        private bool _bindingText;

        private WallpaperDialect? TryDialect(WallpaperEffectIr effect, WallpaperRenderStep step,
            bool imageMaterial = false, bool imageQuad = false, WallpaperPass? native = null)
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
                    input.Kind is not (WallpaperInputKind.Resource or WallpaperInputKind.History) &&
                    !(input is { Kind: WallpaperInputKind.Layer, Slot: 1, LayerId: int producer } &&
                        _capturedLayers.Contains(producer) && effect.Graph?.CanLower == true)) return null;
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
            // Even a verified alias must use its authored bytes when a
            // dynamic binding requires translation instead of a native draw.
            string path = "shaders/" + (step.DeclaredShader ?? step.Shader);
            if (assets.ReadShader(path + ".vert", step.Scope) is not { } vertex ||
                assets.ReadShader(path + ".frag", step.Scope) is not { } fragment) return null;
            if ((_dialectBytes -= vertex.Length + fragment.Length) < 0) return null;
            var checkpoint = TextureCheckpoint();
            bool accepted = false;
            try
            {
                var mapped = ProjectMaterialValues(step);
                HashSet<string>? mappedReads = null;
                var switches = imageMaterial ? ImageSwitches(step.Shader, textures[1] == null && mask == 1) : null;
                var reader = new WallpaperDialectReader(textures, mask,
                    name => SameHeader(name, step.Scope) &&
                        (name != "common_fragment.h" || SameHeader("common_normal.h", step.Scope)) &&
                        (name != "common_composite.h" ||
                        SameHeader("common.h", step.Scope) && SameHeader("common_blending.h", step.Scope)),
                    Constant, Field(step.Material, "combos"), Field(step.Override, "combos"), switches)
                {
                    ImageQuad = imageQuad,
                    // TryReadSolid validates this source before lowering its
                    // effects. TextCoveragePS tints the opaque white texel
                    // with alpha one. Final layer opacity is applied later.
                    OpaqueFill = !imageMaterial && effect.Index == 0 && effect.Graph?.Steps is [var only] &&
                        ReferenceEquals(only, step) && step.Inputs is [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }] &&
                        effect.SourceId is int fillId && _objects.GetValueOrDefault(fillId) is
                            { Model: { Source: WallpaperLayerSource.Image, Texture: null, ImageProgram: null,
                                TextureBinding: null, Graph.Steps: [{ Shader: "flat" }] } } fill &&
                        fill.Index == effect.LayerIndex && MediaInstance(fill) == null,
                    EffectSize = effect.SourceId is int ownerId && _objects.GetValueOrDefault(ownerId) is { } item &&
                        item.Index == effect.LayerIndex && item.Model?.Source != WallpaperLayerSource.Fullscreen &&
                        Field(item.Instance, "size").ValueKind == JsonValueKind.String &&
                        Vector(item.Instance, "size") is var dimensions ?
                            new((float)dimensions.X, (float)dimensions.Y) : default,
                    // Exclude puppet geometry (which may have interior
                    // vertices) and direct shapes with custom corners.
                    EffectQuad = !imageMaterial && effect.SourceId is int sourceId &&
                        _objects.GetValueOrDefault(sourceId) is { Model: { } model } source &&
                        source.Index == effect.LayerIndex && Empty(Field(model.Model.Data, "puppet")),
                    // On local targets the draw's own MVP belongs to the FBO.
                    // Only a final planar draw can use the inverse layer rows
                    // as its inverse model-view-projection transform.
                    TerminalQuad = !imageMaterial && !_bindingText && _cameraTrack == null &&
                        effect.SourceId is int terminalId && _objects.GetValueOrDefault(terminalId) is
                            { Model.Source: WallpaperLayerSource.Image, Effects: [.., var last] } ownerQuad &&
                        ownerQuad.Index == effect.LayerIndex && effect.Instance.Equals(last.Instance) &&
                        !Enabled(ownerQuad.Instance, "perspective") &&
                        effect.Graph is { Steps: [var single], History: null, Feedback.Length: 0 } &&
                        ReferenceEquals(single, step),
                    MediaInputs = MediaInputs(step, mask, textures),
                    // Only a last-priority retry may replace an existing
                    // native fallback with an extra translated blur axis.
                    AllowSamplerRequirements = _retryingDepth && step.Shader == "effects/blur_precise_gaussian",
                    AllowCompactBlend = !imageMaterial && !imageQuad && native == null &&
                        (_bindingText || effect.Graph is { Steps.Length: 1, History: null, Feedback.Length: 0 } &&
                         WallpaperScriptLayers.Id(_scriptOwner) is int layerId &&
                         _objects.GetValueOrDefault(layerId) is { Model.Source: not WallpaperLayerSource.Image } owner &&
                         owner.Index == effect.LayerIndex ||
                         _allowStandaloneBlend && effect.Graph is { Steps.Length: 1, History: null, Feedback.Length: 0 } &&
                         Field(_scriptOwner, "effects") is { ValueKind: JsonValueKind.Array } effects &&
                         effects.GetArrayLength() == 1),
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
                if (!imageMaterial && !imageQuad && mapped == null && !_bindingText)
                    shader = ShareVariant(step, reader, vertex, fragment, shader);
                if (native != null)
                    shader = shader with { NativeFallback = reader.RefineMotion(native, shader) };
                // Frozen material values can drive branch selection, a loop
                // bound or packed literals without retaining a GPU slot.
                if (mappedReads != null && properties.Plan is { } plan)
                    plan.StaticKeys.UnionWith(mappedReads);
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
                    (mappedReads ??= new(StringComparer.Ordinal)).Add(entry.Name);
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
                if (_dialectPrograms.Count + _litPrograms.Count >= ProgramLimit && !FitsImagePrograms([shader]))
                {
                    _programBudgetHit = true;
                    Report(effect, WallpaperSceneLimitations.Budget, "Dialect program budget exceeded.", operation);
                    return null;
                }
                _dialectPrograms.Add(shader.Instructions);
            }
            try
            {
                if (_imagePrograms != null)
                {
                    var reservation = _imagePrograms.Find(item => item.Matches(shader));
                    if (reservation == null)
                    {
                        // Pruning can leave identical live code with different
                        // upload sizes or unused graph inputs. Keep the strict
                        // packet match and retry the original per-draw plan.
                        if (known) throw new ImageCompilationException(new InvalidDataException());
                        reservation = new(shader);
                        _imagePrograms.Add(reservation);
                    }
                    shader = shader with { Reservation = reservation };
                }
                else
                {
                    var program = WallpaperDialectCompiler.Compile(shader.Instructions, shader.Constants.Length,
                        shader.TextureMask, shader.Samples, cancellation);
                    shader = shader with { Program = program };
                }
                foreach (var pair in _sharedPrograms)
                {
                    if (!pair.Record(shader)) continue;
                    if (pair.Additive) _sharedAdditivePrograms++;
                    else _savedPrograms++;
                }
                return shader;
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
