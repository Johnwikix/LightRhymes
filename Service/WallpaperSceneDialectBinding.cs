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
        private HashSet<WallpaperPass>? _zeroSampleRetries;
        private HashSet<WallpaperPass>? _programLimitedVariants;
        private Dictionary<WallpaperRenderStep, (WallpaperPass Native, WallpaperDialect? Program)>? _kernelRetries;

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
                            pending.Effect.LayerIndex != layer.SourceIndex ||
                            !ReferenceEquals(graph.Steps, pending.Effect.Graph?.Steps)) continue;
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

        private enum UpgradePhase { Ordinary, Weighted, Mask, Overlay, Shared, Controlled, Late, Storage, Recovered }

        // An expanded image has two plans. The device checks the preserved
        // one against the original, down to operator types and shader order.
        // Retry only the added graphs, never a pass common to both stacks.
        private void UpgradeRecovered(List<WallpaperLayer> layers)
        {
            if (_variants.Count == 0 || _upgrades.Count == 0) return;
            var replay = new List<WallpaperLayer>(layers.Count * 2);
            foreach (var layer in layers)
            {
                if (layer.BasePasses is { Length: > 0 } original)
                    replay.Add(layer with { Passes = original, BasePasses = null });
                replay.Add(layer);
            }
            UpgradeDialect(replay, UpgradePhase.Recovered);
        }

        private void UpgradeRemainingVariants(List<WallpaperLayer> layers)
        {
            if (!allowDialect || _upgrades.Count == 0) return;
            // Only the existing image packet planner can prove spare capacity.
            // Its limits apply to the complete plan, including the new cases.
            _retryingPrograms = _imagePrograms != null;
            try
            {
                UpgradeDialect(layers, UpgradePhase.Overlay);
                if (_programLimitedVariants != null) UpgradeDialect(layers, UpgradePhase.Shared);
                UpgradeDialect(layers, UpgradePhase.Controlled);
                UpgradeDialect(layers, UpgradePhase.Late);
            }
            finally { _retryingPrograms = false; }
        }

        // Retain a complete native plan first. A translated source never consumes
        // another admitted effect's draw or sample budget. Dynamic controllers
        // must stay on the native path unless their existing binding survives.
        private void UpgradeDialect(List<WallpaperLayer> layers, UpgradePhase phase = UpgradePhase.Ordinary,
            bool reserveShared = false)
        {
            if (!allowDialect || _upgrades.Count == 0) return;
            foreach (var layer in layers)
            {
                var passes = layer.Passes;
                for (int i = 0; i < passes.Length; i++)
                {
                    var pass = passes[i];
                    if (phase == UpgradePhase.Recovered && (!layer.OptionalStack ||
                        layer.BasePasses != null && Array.Exists(layer.BasePasses, p => ReferenceEquals(p, pass))))
                        continue;
                    // A local shake mask is part of the authored program (slot
                    // three). A folded opacity pass is a separate terminal read.
                    if (pass is WallpaperDialect or DeferredPass or WallpaperOpacity { FusedFill: true } ||
                        phase is not (UpgradePhase.Shared or UpgradePhase.Recovered or UpgradePhase.Storage) &&
                            (pass.OpacityMask != null) != (phase == UpgradePhase.Mask) ||
                        pass.OpacityMask != null && !pass.TerminalMask && pass is not WallpaperShake ||
                        pass.TerminalMask && (pass.OpacityMask == null || i != passes.Length - 1 || pass is WallpaperSequence) ||
                        pass.Graph is not { } graph || !_upgrades.TryGetValue(graph, out var effect)) continue;
                    for (int j = 0; j < graph.Steps.Length; j++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var step = graph.Steps[j];
                        var sequence = pass as WallpaperSequence;
                        if (step.Kind != WallpaperOperationKind.Draw || step.DeclaredShader != null ||
                            sequence?.Operators[j] is WallpaperDialect) continue;
                        if (phase is UpgradePhase.Recovered or UpgradePhase.Storage or UpgradePhase.Late)
                        {
                            if (!_variants.TryGetValue(step, out var known) || known.Reason != UnverifiedVariant ||
                                phase == UpgradePhase.Storage && ReferenceEquals(graph, effect.Graph) ||
                                !Empty(Field(step.Material, "usertextures")) ||
                                !Empty(Field(step.Override, "usertextures")) ||
                                Animated(step.Material) || Animated(step.Override)) continue;
                        }
                        else if (phase == UpgradePhase.Controlled)
                        {
                            if ((sequence?.Operators[j] ?? pass) is not
                                (WallpaperGodRays or WallpaperWaves) || MappedValues(step) ||
                                !Animated(step.Material) && !Animated(step.Override)) continue;
                        }
                        else if (phase == UpgradePhase.Shared)
                        {
                            // A newly folded mask or inline capture invalidates
                            // the earlier placement, even for the same IR step.
                            if (_programLimitedVariants?.Contains(pass) != true ||
                                pass is WallpaperBlend { InlineCapture: true }) continue;
                        }
                        else if (phase == UpgradePhase.Overlay)
                        {
                            // Reuse an already admitted overlay and its controller after ordinary
                            // upgrades. Inline sources require a proven, single direct UV read.
                            if (pass is not WallpaperBlend { Overlay: not null } ||
                                graph.Steps.Length != 1 || MappedValues(step)) continue;
                        }
                        else if (phase != UpgradePhase.Mask &&
                            (step.Shader is "effects/godrays_cast" or "effects/blur_combine") != (phase == UpgradePhase.Weighted) ||
                            !Empty(Field(step.Material, "usertextures")) || !Empty(Field(step.Override, "usertextures")) ||
                            Animated(step.Material) || Animated(step.Override)) continue;
                        var checkpoint = TextureCheckpoint();
                        bool retained = false;
                        try
                        {
                            var native = sequence?.Operators[j] ?? pass;
                            if (InspectShader(step) is not (ShaderCompatibility.Variant or ShaderCompatibility.EditorVariant) ||
                                TryDialect(effect, step, native: native,
                                    foldZeroSamples: phase == UpgradePhase.Late,
                                    retainController: phase is UpgradePhase.Overlay or UpgradePhase.Controlled)
                                    is not { } shader) continue;
                            if (native is WallpaperBlend { InlineCapture: true })
                            {
                                if (!layer.InlineCapture || InlineCapture(shader) is not WallpaperDialect direct) continue;
                                shader = direct;
                            }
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
                            if (phase == UpgradePhase.Late && native is WallpaperPulse &&
                                layer.Source is WallpaperLayerSource.Compose or WallpaperLayerSource.Fullscreen &&
                                i == passes.Length - 1 && graph.Steps.Length == 1 && pass.Visibility == null &&
                                LocalShaderInputs(shader) && shader.Samples <= NativeReads(native))
                                shader = shader with { ReplacesNativeKernel = true };
                            passes[i] = Replace(shader);
                            if (passes[i] is WallpaperSequence trial && !ValidLayout(effect, trial.Operators, step.OperationIndex))
                                continue;
                            if (phase is UpgradePhase.Recovered or UpgradePhase.Storage)
                            {
                                // Translation changes the reads and program slots,
                                // never the graph's target sizes or draw clock.
                                if (phase == UpgradePhase.Recovered && !FitsExpandedReads(layers) ||
                                    !FitsWithCandidate(layers, null, packing: true))
                                    continue;
                            }
                            else if (!FitsWithCandidate(layers, null))
                            {
                                // Keep a parsed candidate only when it owns no new
                                // textures or bindings that rollback would release.
                                if (sequence == null && pass.Visibility == null && LocalShaderInputs(shader))
                                    RegisterNativeReplacement(pass, shader, TextureCheckpoint() == checkpoint);
                                if (shader.NativeFallback is { } fallback && !shader.HasDynamicInputs &&
                                    !shader.LitInput && !pass.TerminalMask && pass.Visibility == null &&
                                    (LocalShaderInputs(shader) || fallback is WallpaperGodRays &&
                                        step.Shader == "effects/godrays_cast" && shader.TextureMask == 1))
                                {
                                    // Never hold a reference to a decoded map that rollback will release.
                                    var committed = TextureCheckpoint() == checkpoint ? shader : null;
                                    (_kernelRetries ??= new(ReferenceEqualityComparer.Instance))[step] =
                                        (sequence == null ? pass : native, committed);
                                }
                                if (phase is not (UpgradePhase.Overlay or UpgradePhase.Shared) && _programBudgetHit &&
                                    _imagePrograms != null && pass is not WallpaperSequence)
                                    (_programLimitedVariants ??= new(ReferenceEqualityComparer.Instance)).Add(pass);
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
            if (substitute.Samples > reads)
            {
                if (pass is WallpaperPulse { NoiseAmount: 0, OpacityMask: null, Patch: null })
                    (_zeroSampleRetries ??= new(ReferenceEqualityComparer.Instance)).Add(pass);
                return;
            }
            if (sameTextures ||
                Array.TrueForAll(substitute.Textures, image => image == null ||
                    ReferenceEquals(image, pass.Mask) || ReferenceEquals(image, pass.TimeOffset) ||
                    ReferenceEquals(image, pass.OpacityMask)))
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

        // Wait until both stacks are placed. Charging a replacement as a new
        // variable-cost pass during expanded replay can displace a later draw.
        private void RetryNativeKernels(List<WallpaperLayer> layers, bool expanded)
        {
            if (_compilerUnavailable || _zeroSampleRetries == null &&
                (_nativeReplacements == null || _imagePrograms == null)) return;
            // A separate projected capture competes with other terminal draws
            // for spare local reads. Its viewport charge is known only at draw
            // time. Keep the existing local reserve for projection recovery.
            if (layers.Exists(static layer => layer.ProjectedCapture && layer.MaterializeSource)) return;
            _retryingExpanded = expanded;
            _retryingPrograms = _imagePrograms != null;
            try { ReplaceNativeKernels(layers, retry: true); }
            finally
            {
                _retryingPrograms = false;
                _retryingExpanded = false;
            }
        }

        private int RemainingDialectSlots(List<WallpaperLayer> layers)
        {
            // BuildDialect reserves one slot per draw, including templates
            // installed after all ordinary layers and reused by every clone.
            int slots = WallpaperTargetPool.Capacity;
            if (_dynamicPlan != null)
                foreach (var template in _dynamicPlan.Templates)
                    if (template.Shader != null) slots--;
            foreach (var layer in layers)
            {
                CountSlots(layer.Passes);
                if (layer.BasePasses != null) CountSlots(layer.BasePasses);
            }
            return slots;

            void CountSlots(WallpaperPass[] passes)
            {
                foreach (var pass in passes)
                {
                    if (pass is WallpaperDialect) slots--;
                    if (pass is WallpaperSequence sequence)
                        foreach (var op in sequence.Operators)
                            if (op is WallpaperDialect) slots--;
                }
            }
        }

        private void ReplaceNativeKernels(List<WallpaperLayer> layers, bool retry = false)
        {
            if (!retry && _nativeReplacements == null) return;
            // Only an existing filtered skin may need extra terminal reads for
            // folded faces. A fixed native kernel already covers its draw.
            // New skin replacements are priced after deformation each frame.
            bool dynamicCosts = layers.Exists(static l => l.RasterizeText || l.Lighting != null ||
                l.Skin != null && l.Passes is [.., WallpaperDialect or WallpaperBlur or WallpaperSequence]);
            int slots = RemainingDialectSlots(layers);
            foreach (var layer in layers)
            {
                if (layer is not { Source: WallpaperLayerSource.Image, Text: null,
                    Lighting: null, Quad: null, ColorBlendMode: 0 } || layer.ImageDepth.Enabled || layer.ExpandedLayer ||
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
                    if (pass.Graph is not { History: null, Feedback.Length: 0, Steps: [var step] } graph ||
                        !_upgrades.TryGetValue(graph, out var effect)) continue;
                    cancellation.ThrowIfCancellationRequested();
                    if (retry && _zeroSampleRetries?.Remove(pass) == true)
                        RetryZeroSample(effect, step, pass);
                    if (_nativeReplacements == null || !_nativeReplacements.TryGetValue(pass, out var shader) ||
                        shader.Instructions.Length > 96) continue;
                    int original = -1;
                    if (layer.BasePasses is { } prior)
                    {
                        original = Array.FindIndex(prior, item => ReferenceEquals(item, pass));
                        if (slots < 2 || original < 0) continue;
                        // A former terminal made local by an insertion has
                        // its own extra-read charge in the expanded plan.
                        if (original == prior.Length - 1 && i != passes.Length - 1)
                        {
                            passes[i] = shader with { Graph = graph };
                            bool fits = FitsExpandedReads(layers);
                            passes[i] = pass;
                            if (!fits) continue;
                        }
                    }
                    if (_dialectPrograms.Count + _litPrograms.Count >= ProgramLimit &&
                        !_dialectPrograms.Exists(code => code.AsSpan().SequenceEqual(shader.Instructions)) &&
                        !FitsImagePrograms([shader])) continue;
                    if (CompileDialect(effect, shader, step.OperationIndex) is { } compiled)
                    {
                        passes[i] = compiled with { Graph = graph, NativeFallback = pass, ReplacesNativeKernel = true };
                        if (original >= 0) layer.BasePasses![original] = passes[i];
                        slots -= original >= 0 ? 2 : 1;
                    }
                }
            }
        }

        private void RetryZeroSample(WallpaperEffectIr effect, WallpaperRenderStep step, WallpaperPass pass)
        {
            // The static native weight is only a hint. The reader must prove
            // the authored operand itself is immutable, zero and multiplied
            // by a finite UNORM fetch. Script collection has already finished.
            if (MappedValues(step) || Animated(step.Material) || Animated(step.Override) ||
                !Empty(Field(step.Material, "usertextures")) || !Empty(Field(step.Override, "usertextures"))) return;
            var checkpoint = TextureCheckpoint();
            try
            {
                if (TryDialect(effect, step, native: pass, foldZeroSamples: true) is { } shader &&
                    LocalShaderInputs(shader) && shader.Samples <= NativeReads(pass))
                    RegisterNativeReplacement(pass, shader, TextureCheckpoint() == checkpoint);
            }
            catch (Exception error) when (IsDeclarationError(error)) { }
            finally { ReleaseTextures(checkpoint); }
        }

        private bool Animated(JsonElement source, WallpaperEffectIr? effect = null)
        {
            var values = Field(source, "constantshadervalues");
            if (values.ValueKind != JsonValueKind.Object) return false;
            foreach (var item in values.EnumerateObject())
                if ((effect == null ? WritesMaterial(item.Name) : WritesMaterial(effect, item.Name)) ||
                    !Empty(Field(item.Value, "animation")) ||
                    !Empty(Field(item.Value, "script"))) return true;
            return false;
        }
        private bool _allowStandaloneBlend;
        private bool _bindingText;

        // A multi-pass effect can toggle a shader option by omitting it
        // from one material and enabling it in another. Only the same shader
        // in the same graph and resource scope establishes this convention.
        private static HashSet<string>? SiblingSwitches(WallpaperEffectIr effect, WallpaperRenderStep step)
        {
            if (effect.Graph is not { Steps.Length: > 1 } graph) return null;
            HashSet<string>? switches = null;
            int remaining = 64;
            foreach (var other in graph.Steps)
            {
                if (ReferenceEquals(other, step) || other.Scope != step.Scope ||
                    (other.DeclaredShader ?? other.Shader) != (step.DeclaredShader ?? step.Shader) ||
                    Field(other.Material, "combos") is not { ValueKind: JsonValueKind.Object } options) continue;
                foreach (var option in options.EnumerateObject())
                {
                    if (--remaining < 0) return null;
                    if (option.Value.ValueKind != JsonValueKind.Number || !option.Value.TryGetInt32(out int n) ||
                        n != 1) continue;
                    (switches ??= new(StringComparer.Ordinal)).Add(option.Name);
                }
            }
            return switches;
        }

        private WallpaperDialect? TryDialect(WallpaperEffectIr effect, WallpaperRenderStep step,
            bool imageMaterial = false, bool imageQuad = false, WallpaperPass? native = null,
            bool retainController = false, bool foldZeroSamples = false)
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
                    TerminalTextQuad = _bindingText && native == null && !imageMaterial && !imageQuad &&
                        effect.SourceId is int textId && _objects.GetValueOrDefault(textId) is
                            { Effects: [.., var textLast] } textOwner &&
                        textOwner.Index == effect.LayerIndex && effect.Instance.Equals(textLast.Instance) &&
                        effect.Graph is { Steps: [var textStep], History: null, Feedback.Length: 0 } &&
                        ReferenceEquals(textStep, step) &&
                        step.Inputs is [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }],
                    ReducedIntermediate = !imageMaterial && !imageQuad && !_bindingText && native == null &&
                        effect.Graph is { History: null, Feedback.Length: 0 } local &&
                        step.Output > 0 && step.Output < local.Steps.Length &&
                        local.Resources[step.Output].Scale >= 2 &&
                        step.Inputs is [{ Slot: 0, Kind: WallpaperInputKind.Resource }],
                    FixedImage = !imageMaterial && !imageQuad && native == null && !_bindingText &&
                        effect.FixedImage.X > 0 &&
                        step.Inputs is [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }] &&
                        effect.Graph is { Steps.Length: 1, History: null, Feedback.Length: 0 } &&
                        !MappedValues(step) && !Animated(step.Material) && !Animated(step.Override)
                            ? effect.FixedImage : default,
                    FoldZeroSamples = foldZeroSamples,
                    SiblingSwitches = imageMaterial ? null : SiblingSwitches(effect, step),
                    // Direct quads opt in explicitly. A regular image effect
                    // with a previous framebuffer is the opposite host path.
                    FramebufferEffect = !imageMaterial && !imageQuad && effect.SourceId is int frameId &&
                        _objects.GetValueOrDefault(frameId) is { Model: not null } frame &&
                        frame.Index == effect.LayerIndex && Empty(Field(frame.Instance, "shape")) &&
                        step.Inputs is [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }],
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
                    ProjectProperties = properties,
                    IsScriptTarget = _materialWrites.Count == 0 ? null :
                        key => WritesMaterial(key, values.Find(key).Name)
                };
                // Auxiliary material channels (e.g. packed normals) are
                // straight data even where alpha is zero. Reuse the bounded,
                // uncropped material texture path also used for meshes.
                var shader = reader.Parse(vertex, fragment, imageQuad || mapped != null
                    ? key => MeshTexture(key) : StaticDialectMap, step.LayerTexture);
                if (retainController)
                {
                    WallpaperDialect? retained = native switch
                    {
                        WallpaperBlend blend => RetainOverlay(blend, values, reader, shader),
                        WallpaperGodRays rays when step.Shader == "effects/godrays_cast" =>
                            RetainScalar(values, reader, shader, "rayintensity", (float)rays.Intensity,
                                rays.IntensityTrack, rays.IntensityScript),
                        WallpaperWaves waves => RetainScalar(values, reader, shader, "strength", (float)waves.Strength,
                            waves.StrengthTrack, waves.StrengthScript),
                        _ => null
                    };
                    if (retained == null) return null;
                    shader = retained;
                }
                else shader = BindParameters(effect, step, reader, shader);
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

        // The script owner's scope has closed by the time an optional upgrade runs.
        // A native scalar script or track can be reused only for that same input.
        // Never bind another script, reinterpret a media slot as a static fallback,
        // or lose a controller through constant folding.
        private WallpaperDialect? RetainOverlay(WallpaperBlend native, EffectInputs values,
            WallpaperDialectReader reader, WallpaperDialect shader)
        {
            if (native.Overlay == null || !ReferenceEquals(native.Overlay, shader.Textures[1]) ||
                shader.Audio.Length != 0 || shader.Bands != null ||
                (native.TextureBinding?.Type == "system") != (native.Overlay.Media != WallpaperMediaSlot.None))
                return null;
            return RetainScalar(values, reader, shader, "multiply", native.Multiply, native.MultiplyTrack,
                native.MultiplyScript);
        }

        private WallpaperDialect? RetainScalar(EffectInputs values, WallpaperDialectReader reader,
            WallpaperDialect shader, string parameter, float initial, WallpaperAnimation? track, WallpaperScript? script)
        {
            if (shader.Audio.Length != 0 || shader.Bands != null) return null;
            bool controlled = script != null || track != null;
            int target = -1;
            var (_, name) = values.Find(parameter);
            foreach (var (slot, width, key, property) in reader.Parameters)
            {
                if (controlled && key == parameter)
                {
                    if (target != -1 || width != 1 || shader.Constants[slot].X != initial ||
                        !property.Equals(values.Constant(key))) return null;
                    target = slot;
                }
                else if (WritesMaterial(key, values.Find(key).Name) || !Empty(Field(property, "animation")) ||
                    !Empty(Field(property, "script"))) return null;
            }
            if (!controlled) return shader;
            if (target < 0) return null;
            return shader with
            {
                Bindings = [new(target, 1, name, track == null ? null : [track], script)]
            };
        }

        private WallpaperPixels StaticDialectMap(string key)
        {
            // An auxiliary sampler may name an installed sprite. Keep even
            // malformed project overrides authoritative, including PNG/JPEG.
            // These are data channels, so use the bounded straight-alpha cache.
            if (WallpaperBuiltinTextures.IsSpriteMap(key) && ProjectTexture("materials/" + key) == null)
                return MeshTexture(key);
            return StaticMap(key);
        }

        private WallpaperPixels StaticMip(string path, int mip, bool straight)
        {
            try
            {
                return Texture(WallpaperScenePackage.Normalize(path), false, mip, straight) ?? throw new InvalidDataException();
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
