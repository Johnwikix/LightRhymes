using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed record WallpaperSequence(WallpaperPass[] Operators) : WallpaperPass(null, 0)
{
    // A non-null amount marks a complete optional terminal sequence. Its
    // final draw, plus this many local reads, require projection admission.
    internal int? ProjectedReads { get; init; }
    // A local producer prepends draws to the consumer's declared graph.
    internal WallpaperRenderGraph? Consumer { get; init; }
}

internal sealed record WallpaperCopy() : WallpaperPass(null, 0);
internal sealed record WallpaperGlitterPrepare(double Speed, float Density) : WallpaperPass(null, Speed);
internal sealed record WallpaperGlitterCombine(WallpaperPixels? Mask, float Scale, float Alpha, Vector3 Color, int Mode) : WallpaperPass(Mask, 0);
internal sealed record WallpaperSample() : WallpaperPass(null, 0);
internal sealed record WallpaperAccumulation(WallpaperPixels? Mask, float Rate) : WallpaperPass(Mask, 0);

internal sealed record WallpaperBlend(WallpaperPixels? Overlay, WallpaperPixels? Gradient, WallpaperPixels? Mask,
    float Multiply, int Mode, bool WriteAlpha, float GradientScale) : WallpaperPass(Mask, 0)
{
    internal bool InlineCapture { get; init; }
    internal WallpaperAnimation? MultiplyTrack { get; init; }
    internal WallpaperScript? MultiplyScript { get; init; }
    internal WallpaperTextureBinding? TextureBinding { get; init; }
}

internal sealed record WallpaperTextureBinding(string Type, string Name, string Fallback);

internal sealed record WallpaperBlur(WallpaperPixels? Mask, Vector2 Blur, int HorizontalKernel, int VerticalKernel,
    int Mode, int Composite, Vector3 Color, float Alpha, Vector2 Offset, bool BlurAlpha, bool Monochrome)
    : WallpaperPass(Mask, 0)
{
    internal bool Precise { get; init; }
}

internal sealed partial record WallpaperScene
{
    internal static bool IsVertical(WallpaperRenderStep step) => new EffectInputs(step).Combo("VERTICAL") == 1;

    // Only slots gated by a verified binary sampler switch. ENABLEMASK on the
    // precision blur is a separate capability and does not select the sampler.
    private static (int Slot, string Combo) MaskInput(string shader) => shader switch
    {
        "effects/opacity" or "effects/tint" or "effects/iris" or "effects/spin" or "effects/blur_combine" or
        "effects/waterripple" or "effects/waterwaves" or "effects/foliagesway" or "effects/godrays_downsample2"
            => (1, "MASK"),
        "effects/pulse" or "effects/motionblur_accumulation" or "effects/blur_precise_gaussian" or
        "effects/glitter_combine" => (2, "MASK"),
        "effects/shake" => (3, "MASK"),
        "effects/blend" => (7, "OPACITYMASK"),
        "effects/blendgradient" => (3, "OPACITYMASK"),
        _ => (-1, "")
    };

    private static JsonElement ComboValue(JsonElement material, JsonElement instance, string name)
    {
        var option = Field(Field(instance, "combos"), name);
        return option.ValueKind == JsonValueKind.Undefined ? Field(Field(material, "combos"), name) : option;
    }

    // Resolve each slot separately. Material settings survive sparse instance overrides,
    // and the original JSON wrapper is retained for timeline and script bindings.
    private readonly struct EffectInputs(WallpaperRenderStep step)
    {
        internal (JsonElement Source, string Name) Find(string key, string? legacy = null)
        {
            var instance = Field(step.Override, "constantshadervalues");
            var material = Field(step.Material, "constantshadervalues");
            legacy ??= "ui_editor_properties_" + key;
            // Resolve old editor labels inside each scope before falling back to
            // any material default, including defaults under the modern name.
            string? alias = (step.Shader, key) switch
            {
                ("effects/pulse", "amount" or "phase" or "speed" or "bounds") => "pulse_" + key,
                ("effects/waterripple", "scale") => "ripple_scale",
                (_, "phasescale") => "phase_scale",
                (_, "animationspeed") => "animation_speed",
                (_, "ripplestrength") => "ripple_strength",
                (_, "scrollspeed") => "scroll_speed",
                (_, "scrolldirection") => "scroll_direction",
                (_, "noiseamount") => "noise_amount",
                (_, "noisespeed") => "noise_speed",
                (_, "noisesmoothness") => "noise_smoothness",
                (_, "noisescale") => "noise_scale",
                (_, "raythreshold") => "ray_threshold",
                (_, "raylength") => "ray_length",
                (_, "rayintensity") => "ray_intensity",
                (_, "blurscale") => "blur_scale",
                _ => null
            };
            string? oldLabel = alias == null ? null : "ui_editor_properties_" + alias;
            if (Field(instance, key).ValueKind != JsonValueKind.Undefined) return (instance, key);
            if (Field(instance, legacy).ValueKind != JsonValueKind.Undefined) return (instance, legacy);
            if (alias != null && Field(instance, alias).ValueKind != JsonValueKind.Undefined) return (instance, alias);
            if (oldLabel != null && Field(instance, oldLabel).ValueKind != JsonValueKind.Undefined) return (instance, oldLabel);
            if (Field(material, key).ValueKind != JsonValueKind.Undefined) return (material, key);
            if (Field(material, legacy).ValueKind != JsonValueKind.Undefined) return (material, legacy);
            if (alias != null && Field(material, alias).ValueKind != JsonValueKind.Undefined) return (material, alias);
            if (oldLabel != null && Field(material, oldLabel).ValueKind != JsonValueKind.Undefined) return (material, oldLabel);
            return (default, key);
        }

        internal JsonElement Constant(string key)
        {
            var (source, name) = Find(key);
            return Field(source, name);
        }

        internal int Combo(string name, int fallback = 0)
        {
            var option = ComboValue(step.Material, step.Override, name);
            return option.ValueKind == JsonValueKind.Undefined ? fallback :
                option.ValueKind == JsonValueKind.Number && option.TryGetInt32(out int value)
                    ? value : throw new InvalidDataException();
        }

        internal string? Texture(int slot)
        {
            var mask = MaskInput(step.Shader);
            if (slot == mask.Slot && Combo(mask.Combo, -1) == 0) return null;
            return TextureAt(step.Override, slot) ?? TextureAt(step.Material, slot);
        }

        private static string? TextureAt(JsonElement source, int slot)
        {
            var textures = Field(source, "textures");
            if (textures.ValueKind != JsonValueKind.Array || textures.GetArrayLength() <= slot ||
                textures[slot].ValueKind == JsonValueKind.Null) return null;
            if (textures[slot].ValueKind != JsonValueKind.String) throw new InvalidDataException();
            return textures[slot].GetString() is { Length: > 0 } key ? key : null;
        }
    }

    private sealed partial class Loader
    {
        private WallpaperPass? ReadPass(WallpaperEffectIr effect, ref int operation, bool nativeOnly = false,
            bool planOnly = false, bool deferSingleShader = false)
        {
            var graph = effect.Graph!;
            nativeOnly |= graph.History != null;
            var steps = graph.Steps;
            if (graph.History is { } history &&
                (steps[history.ReadStep].Shader != "effects/motionblur_accumulation" ||
                 steps[history.WrittenResource - 1].Inputs[0].Resource != history.ReadStep + 1))
            {
                operation = history.ReadStep;
                return null;
            }
            var prepared = new WallpaperPass?[steps.Length];
            var start = TextureCheckpoint();
            bool nativeFallback = !nativeOnly;
            bool upgrade = false;
            foreach (var step in steps)
            {
                // The graph compiler has already checked the transfer type, dimensions,
                // lifetime and absence of overrides. Copy has no shader or draw state.
                if (step.Kind == WallpaperOperationKind.Copy) continue;
                operation = step.OperationIndex;
                if (!SupportedState(step.Material) || !SupportedState(step.Override) ||
                    !Empty(Field(step.Override, "usershadervalues"))) return null;
                // A generic feedback texture holds shader data, even for RGBA8.
                // Native color operators expect premultiplied image storage.
                bool native = graph.Feedback.Length == 0 && Empty(Field(step.Material, "usershadervalues")) &&
                    SupportedRouting(graph, step) && SupportedInputs(step) &&
                    SupportedOptions(step.Override, step.Shader) && SupportedOptions(step.Material, step.Shader, step.Override);
                bool mediaProgram = step.Shader is not ("effects/blend" or "effects/blendgradient") &&
                    HasSystemTexture(UserTextures(step));
                if (mediaProgram) native = false;
                var textureBinding = mediaProgram ? null : UserTexture(step);
                bool dynamicTexture = mediaProgram || textureBinding != null;
                if (textureBinding?.Type == "user" &&
                    SelectedTexture(textureBinding.Name, out var issue) == null && issue != WallpaperSceneLimitations.None)
                    Report(effect, issue, "Scene texture unavailable. Using the declared overlay.", operation);
                var compatibility = native ? InspectShader(step) : ShaderCompatibility.Incompatible;
                // Keep authored variants on the existing translation path. Only
                // a verified native image operator can omit the extra binding.
                var scoped = compatibility == ShaderCompatibility.Installed && !_bindingText ? effect : null;
                bool animated = dynamicTexture || Animated(step.Material, scoped) || Animated(step.Override, scoped);
                nativeFallback &= native && compatibility != ShaderCompatibility.Incompatible;
                if (textureBinding?.Type == "user" && ImportedTexture(textureBinding.Name) == null &&
                    step.LayerTexture == null && new EffectInputs(step).Texture(1) == null &&
                    (!native || compatibility == ShaderCompatibility.Incompatible))
                {
                    Report(effect, WallpaperSceneLimitations.Material, "Dynamic texture requires a native binding.", operation);
                    return null;
                }
                if (nativeOnly && (!native || compatibility == ShaderCompatibility.Incompatible)) return null;
                if (!nativeOnly && animated &&
                    (!native || compatibility == ShaderCompatibility.Incompatible ||
                     !NativeTimeline(step.Material, step.Shader) || !NativeTimeline(step.Override, step.Shader)))
                {
                    prepared[step.Output - 1] = TryDialect(effect, step);
                    if (prepared[step.Output - 1] == null && compatibility == ShaderCompatibility.Incompatible)
                        return null;
                }
                else if (native && compatibility is ShaderCompatibility.Variant or ShaderCompatibility.EditorVariant &&
                    step.DeclaredShader == null &&
                    graph.History == null && graph.Feedback.Length == 0 && step.Shader != "effects/opacity")
                    upgrade = true;
                else if (!nativeOnly && !animated && (!native || compatibility != ShaderCompatibility.Installed) && step.DeclaredShader == null)
                {
                    prepared[step.Output - 1] = TryDialect(effect, step);
                    if (native && compatibility is ShaderCompatibility.Variant or ShaderCompatibility.EditorVariant &&
                        prepared[step.Output - 1] is WallpaperDialect parsed)
                        prepared[step.Output - 1] = parsed with { NativeFallback = ReadSingle(effect, step) };
                    if (prepared[step.Output - 1] == null && compatibility == ShaderCompatibility.Incompatible)
                        return null;
                }
                if (prepared[step.Output - 1] == null && !native) return null;
                if (prepared[step.Output - 1] == null && compatibility == ShaderCompatibility.Variant)
                    RememberVariant(effect, step);
                var translated = prepared[step.Output - 1] as WallpaperDialect;
                CheckDynamicInputs(effect, step, step.Material, translated);
                CheckDynamicInputs(effect, step, step.Override, translated);
            }

            if (graph.History is { } previous)
                Report(effect, WallpaperSceneLimitations.Material,
                    "The first frame and resize use current pixels in place of missing history.", previous.ReadStep);
            foreach (var item in graph.Feedback)
                if (item.Read && item.Initial.Clear == null)
                    Report(effect, WallpaperSceneLimitations.Material, "An undefined history starts with transparent black.");

            // Compile one native instruction per draw. Routing, sizes, repeated
            // operators and independent branches are properties of the graph.
            var operators = new WallpaperPass[steps.Length];
            for (int i = 0; i < steps.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                operation = steps[i].OperationIndex;
                var op = prepared[i] ?? ReadSingle(effect, steps[i]);
                if (op == null) return null;
                operators[i] = op;
            }
            if (steps.Length > 1 && !ValidLayout(effect, operators, operation))
            {
                if (!nativeFallback) return null;
                ReleaseTextures(start);
                return ReadPass(effect, ref operation, nativeOnly: true);
            }
            // Match both 13-tap axes before reserving compiler slots. The
            // downsample stays native and the authored combine stays live.
            if (_retryingExpanded && operators.Length == 4 &&
                WallpaperAxisFilter.Match(new WallpaperSequence(operators) { Graph = graph },
                    translatedCombine: true) is { } convolution)
                operators = convolution.Operators;
            bool defer = deferSingleShader && !nativeFallback && operators is [WallpaperDialect];
            if (!planOnly && !defer && !CompileMaterial(effect, operators, nativeFallback, ref operation))
            {
                if (!nativeFallback) return null;
                ReleaseTextures(start);
                Report(effect, WallpaperSceneLimitations.Material,
                    "Shader compilation failed; trying the complete native approximation.", operation);
                return ReadPass(effect, ref operation, nativeOnly: true);
            }
            if (upgrade && _upgrades.Count < WallpaperTargetPool.Capacity)
                _upgrades[graph] = effect;
            return operators.Length == 1 ? operators[0] : new WallpaperSequence(operators);
        }

        private bool CompileMaterial(WallpaperEffectIr effect, WallpaperPass[] operators, bool nativeFallback,
            ref int operation)
        {
            // A live script can address a parameter the native draw lacks.
            // Try the checked image packet while its owning material is still
            // in scope. Only bodies fitting the existing physical limit qualify.
            bool previous = _retryingPrograms;
            if (nativeFallback && _imagePrograms != null && operators is [WallpaperDialect { Bindings.Length: > 0 }])
                _retryingPrograms = true;
            try { return CompileOperators(effect, operators, ref operation); }
            finally { _retryingPrograms = previous; }
        }

        private bool CompileOperators(WallpaperEffectIr effect, WallpaperPass[] operators, ref int operation)
        {
            // A single effect publishes all of its draws together. Don't
            // spend an isolated compiler slot on the prefix of an impossible
            // chain. Count only distinct instruction streams, as CompileDialect does.
            if (operators.Length > 1)
            {
                int free = ProgramLimit - _dialectPrograms.Count - _litPrograms.Count;
                for (int i = 0; i < operators.Length; i++)
                {
                    if (operators[i] is not WallpaperDialect shader || Known(shader.Instructions, i)) continue;
                    if (--free >= 0) continue;
                    if (FitsImagePrograms(operators)) break;
                    _programBudgetHit = true;
                    operation = effect.Graph!.Steps[i].OperationIndex;
                    Report(effect, WallpaperSceneLimitations.Budget, "Dialect program budget exceeded.", operation);
                    return false;
                }
            }
            for (int i = 0; i < operators.Length; i++)
                if (operators[i] is WallpaperDialect shader)
                {
                    operation = effect.Graph!.Steps[i].OperationIndex;
                    if (CompileDialect(effect, shader, operation) is not { } compiled) return false;
                    operators[i] = compiled;
                }
            return true;

            bool Known(WallpaperInstruction[] code, int before)
            {
                foreach (var previous in _dialectPrograms)
                    if (previous.AsSpan().SequenceEqual(code)) return true;
                for (int i = 0; i < before; i++)
                    if (operators[i] is WallpaperDialect prior && prior.Instructions.AsSpan().SequenceEqual(code))
                        return true;
                return false;
            }
        }

        private bool ValidLayout(WallpaperEffectIr effect, WallpaperPass[] operators, int operation)
        {
            Span<bool> colors = stackalloc bool[WallpaperTargetPool.Capacity + 1];
            if (effect.Graph!.TryDataLayout(operators, colors)) return true;
            Report(effect, WallpaperSceneLimitations.Material,
                "The graph requires incompatible color and data representations.", operation);
            return false;
        }

        private static bool SupportedRouting(WallpaperRenderGraph graph, WallpaperRenderStep step)
        {
            if (step.Kind != WallpaperOperationKind.Draw || step.Inputs.Length is 0 or > 2 ||
                step.Inputs[0] is not { Slot: 0, Kind: WallpaperInputKind.Resource }) return false;
            // Validate each edge, including secondary inputs. Only channel-wise
            // filters and consumers of a single red channel accept narrow targets.
            foreach (var input in step.Inputs)
            {
                if (input.Kind != WallpaperInputKind.Resource) continue;
                if ((uint)input.Resource >= (uint)step.Output) return false;
                if (graph.Resources[input.Resource].Format is "r16f" or "rg1616f") return false;
                if (graph.Resources[input.Resource].Format is not ("r8" or "rg88")) continue;
                if ((step.Shader, input.Slot) is not
                    ("effects/motionblur_combine" or "effects/blur_gaussian" or "effects/blur_downsample4", 0)
                    and not ("effects/glitter_combine", 1)) return false;
            }
            bool final = step.Output == graph.Steps.Length;
            int first = step.Inputs[0].Resource;
            int second = step.Inputs.Length == 1 ? -1 : step.Inputs[1].Slot;
            if (step.Shader == "effects/motionblur_accumulation")
                return graph.History != null && !final && first == 0 && second == 1 && step.Inputs[1].Kind == WallpaperInputKind.History;
            if (second >= 0 && step.Inputs[1].Kind != WallpaperInputKind.Resource) return false;
            return step.Shader switch
            {
                "effects/blur_combine" => first > 0 && second == 2,
                "effects/blur_precise_gaussian" when second == 1 => first > 0 && IsVertical(step),
                "effects/godrays_downsample2" => !final && second < 0,
                "effects/godrays_cast" or "effects/godrays_gaussian" => !final && first > 0 && second < 0,
                "effects/godrays_combine" => first > 0 && second == 1,
                "effects/glitter_combine" => second == 1 && step.Inputs[1].Resource > 0,
                "effects/blend" or "effects/blendgradient" => second < 0 || second == 1 && step.Inputs[1].Resource > 0,
                _ => second < 0
            };
        }

        // Bit n permits a material texture at slot n. Render targets are validated
        // independently above. Never discard higher slots just to fit the native root signature.
        private static bool SupportedInputs(WallpaperRenderStep step)
        {
            int allowed = step.Shader switch
            {
                "effects/blend" => 0b1000_0010,
                "effects/blendgradient" => 0b1110,
                "effects/motionblur_accumulation" or "effects/glitter_combine" => 0b0100,
                "effects/glitter_prepare" => 0b0010,
                "effects/motionblur_combine" => 0,
                "effects/shake" => 0b1110,
                "effects/waterflow" or "effects/waterripple" or "effects/waterwaves" or "effects/pulse" or
                "effects/foliagesway" or "effects/godrays_downsample2" => 0b0110,
                "effects/opacity" or "effects/tint" or "effects/iris" or "effects/spin" or "effects/blur_combine" => 0b0010,
                "effects/blur_precise_gaussian" => IsVertical(step) ? 0b0100 : 0,
                "effects/blur_downsample4" or "effects/blur_gaussian" or "effects/godrays_cast" or
                "effects/godrays_gaussian" or "effects/godrays_combine" => 0,
                _ => -1
            };
            if (allowed == -1 || step.Inputs.Length == 0) return false;
            foreach (var binding in step.Inputs) allowed |= 1 << binding.Slot;
            var inputs = new EffectInputs(step);
            var mask = MaskInput(step.Shader);
            if (mask.Slot >= 0 && inputs.Combo(mask.Combo) == 1 && inputs.Texture(mask.Slot) == null)
                return false;
            for (int slot = 0; slot < 10; slot++)
                if ((allowed & 1 << slot) == 0 && !string.IsNullOrEmpty(inputs.Texture(slot))) return false;
            return true;
        }

        private WallpaperBlend? ReadBlend(WallpaperEffectIr effect, WallpaperRenderStep step)
        {
            var values = new EffectInputs(step);
            bool gradient = step.Shader == "effects/blendgradient";
            bool routed = step.Inputs.Length == 2;
            var binding = UserTexture(step);
            bool system = binding?.Type == "system";
            var selected = binding?.Type == "user" ? ImportedTexture(binding.Name) : null;
            var image = routed || system && binding!.Fallback == "util/white" ? null :
                selected ?? step.LayerTexture ?? StaticMap(values.Texture(1) ?? "util/white");
            if (system)
            {
                if (MediaTexture(binding!, image) is { } overlay) image = overlay;
                else Report(effect, WallpaperSceneLimitations.Material,
                    "Media texture unavailable. Using the declared overlay.", step.OperationIndex);
            }
            if (!routed && image is not { Atlas: null, Stream: null }) return null;
            double multiply = Math.Clamp(Param(values, "multiply", 1), 0, 1);
            var amount = BindScalar(effect, step, values.Constant("multiply"), WallpaperField.BlendMultiply, multiply);
            return new WallpaperBlend(image, gradient ? Noise(values, 2, "util/clouds_256") : null,
                Mask(values, gradient ? 3 : 7), (float)multiply,
                values.Combo("BLENDMODE", gradient ? 0 : 2), values.Combo("WRITEALPHA") == 1,
                Math.Clamp((float)Param(values, "gradientscale", .05), .0001f, 1))
            {
                TextureBinding = binding,
                MultiplyTrack = amount.Track,
                MultiplyScript = amount.Script
            };
        }

        private static WallpaperTextureBinding? UserTexture(WallpaperRenderStep step)
        {
            var bindings = UserTextures(step);
            if (Empty(bindings)) return null;
            // The static image in slot 1 belongs to the material, including
            // packaged blend variants. Never treat a user property or system
            // binding name as an asset name.
            var shader = step.Shader.AsSpan(step.Shader.LastIndexOf('/') + 1);
            if (!(shader is "blend" or "blendgradient") || step.Inputs.Length != 1 ||
                bindings.ValueKind != JsonValueKind.Array || bindings.GetArrayLength() != 2 ||
                bindings[0].ValueKind != JsonValueKind.Null)
                throw new NotSupportedException();
            return TextureBinding(bindings[1], new EffectInputs(step).Texture(1) ?? "util/white");
        }

        private static WallpaperTextureBinding TextureBinding(JsonElement binding, string fallback)
        {
            if (binding.ValueKind == JsonValueKind.String && binding.GetString() is { Length: > 0 and <= 256 } name)
                return new("user", name, fallback);
            if (Text(binding, "type") == "system" &&
                Text(binding, "name") is "$mediaThumbnail" or "$mediaPreviousThumbnail")
            {
                foreach (var field in binding.EnumerateObject())
                    if (field.Name is not ("type" or "name")) throw new NotSupportedException();
                return new("system", Text(binding, "name"), fallback);
            }
            throw new NotSupportedException();
        }

        private static bool SupportedState(JsonElement source) =>
            State(source, "blending", "normal") && State(source, "cullmode", "nocull") &&
            State(source, "depthtest", "disabled") && State(source, "depthwrite", "disabled");

        private static bool State(JsonElement source, string name, string expected)
        {
            var state = Field(source, name);
            return state.ValueKind == JsonValueKind.Undefined ||
                state.ValueKind == JsonValueKind.String && state.ValueEquals(expected);
        }

        private static bool SupportedOptions(JsonElement source, string shader, JsonElement overrides = default)
        {
            var options = Field(source, "combos");
            var replacements = Field(overrides, "combos");
            if (options.ValueKind == JsonValueKind.Undefined) return true;
            if (options.ValueKind != JsonValueKind.Object) return false;
            int count = 0;
            foreach (var option in options.EnumerateObject())
            {
                if (++count > 128) return false;
                if (Field(replacements, option.Name).ValueKind != JsonValueKind.Undefined) continue;
                if (option.Value.ValueKind != JsonValueKind.Number || !option.Value.TryGetInt32(out int value)) return false;
                bool valid = (shader, option.Name) switch
                {
                    ("effects/shake" or "effects/pulse", "AUDIOPROCESSING") or
                    ("effects/waterripple", "PERSPECTIVE" or "SPECULAR") or
                    ("effects/godrays_combine", "COPYBG") or
                    ("effects/foliagesway", "MODE") or ("effects/iris", "BACKGROUND") => value == 0,
                    ("effects/blend" or "effects/blendgradient", "TRANSFORMUV" or "TRANSFORMREPEAT" or "EDGEGLOW") => value == 0,
                    ("effects/blend", "NUMBLENDTEXTURES") => value == 1,
                    ("effects/tint" or "effects/pulse" or "effects/godrays_combine" or "effects/glitter_combine" or
                        "effects/blur_combine" or "effects/blend" or "effects/blendgradient", "BLENDMODE") => SupportedBlend(value),
                    ("effects/blur_combine", "COMPOSITE") => value is >= 0 and <= 3,
                    ("effects/godrays_gaussian" or "effects/blur_gaussian" or "effects/blur_precise_gaussian", "KERNEL") or
                    ("effects/shake", "DIRECTION") => value is >= 0 and <= 2,
                    ("effects/blend" or "effects/blendgradient", "WRITEALPHA") or
                    ("effects/shake" or "effects/godrays_downsample2", "NOISE") or
                    ("effects/pulse", "PULSEALPHA" or "PULSECOLOR") or
                    ("effects/spin", "REPEAT" or "ELLIPTICAL" or "NOISE") or
                    ("effects/waterwaves", "DUALWAVES") or
                    ("effects/blur_gaussian" or "effects/godrays_gaussian" or "effects/blur_precise_gaussian", "VERTICAL") or
                    ("effects/blur_precise_gaussian", "ENABLEMASK" or "BLURALPHA") or
                    ("effects/blur_combine", "BLURALPHA" or "COMPOSITEMONO") or
                    ("effects/godrays_cast", "SAMPLES" or "CASTER") => value is 0 or 1,
                    (_, "MASK" or "OPACITYMASK") => MaskInput(shader).Combo == option.Name && value is 0 or 1,
                    _ => false
                };
                if (!valid) return false;
            }
            return true;
        }

        private bool NativeTimeline(JsonElement source, string shader)
        {
            var constants = Field(source, "constantshadervalues");
            if (constants.ValueKind != JsonValueKind.Object) return true;
            foreach (var property in constants.EnumerateObject())
                if ((WritesMaterial(property.Name) || !Empty(Field(property.Value, "script")) ||
                    !Empty(Field(property.Value, "animation"))) &&
                    (shader, property.Name) is not (("effects/opacity", "alpha" or "ui_editor_properties_alpha") or
                     ("effects/waterwaves", "strength" or "ui_editor_properties_strength") or
                     ("effects/godrays_cast", "rayintensity" or "ui_editor_properties_rayintensity" or
                         "ray_intensity" or "ui_editor_properties_ray_intensity") or
                     ("effects/blend" or "effects/blendgradient", "multiply" or "ui_editor_properties_multiply")))
                    return false;
            return true;
        }

        private void CheckDynamicInputs(WallpaperEffectIr effect, WallpaperRenderStep step, JsonElement source,
            WallpaperDialect? translated)
        {
            var constants = Field(source, "constantshadervalues");
            if (constants.ValueKind == JsonValueKind.Undefined) return;
            if (constants.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            int count = 0;
            foreach (var property in constants.EnumerateObject())
            {
                if (++count > 128) throw new NotSupportedException();
                var value = property.Value;
                bool writable = WritesMaterial(effect, property.Name);
                if (!writable && value.ValueKind != JsonValueKind.Object) continue;
                bool track = !Empty(Field(value, "animation"));
                bool script = writable || !Empty(Field(value, "script"));
                if (translated != null && (track || script))
                {
                    if (Array.Exists(translated.Bindings, item => item.Name == property.Name &&
                        (!writable || item.Script != null))) continue;
                    Report(effect, script ? WallpaperSceneLimitations.Script : WallpaperSceneLimitations.Timeline,
                        "Dynamic material attribute not read by this shader variant.", step.OperationIndex);
                    continue;
                }
                var user = Field(value, "user");
                if (!Empty(user) &&
                    (track || script || user.ValueKind != JsonValueKind.String ||
                     Field(_defaults, user.GetString()!).ValueKind != JsonValueKind.Object))
                    Report(effect, WallpaperSceneLimitations.Material,
                        "Unresolved or mixed user property. Retaining the authored baseline.", step.OperationIndex);
                if (!track && !script) continue;
                // These operators validate the selected property (including
                // legacy aliases) when BindScalar or ReadRays builds its track.
                if ((step.Shader, property.Name) is
                    ("effects/opacity", "alpha" or "ui_editor_properties_alpha") or
                    ("effects/waterwaves", "strength" or "ui_editor_properties_strength") or
                    ("effects/godrays_cast", "rayintensity" or "ui_editor_properties_rayintensity" or
                        "ray_intensity" or "ui_editor_properties_ray_intensity") or
                    ("effects/blend" or "effects/blendgradient", "multiply" or "ui_editor_properties_multiply")) continue;
                if (script && track) _limitations |= WallpaperSceneLimitations.Timeline;
                Report(effect, script ? WallpaperSceneLimitations.Script : WallpaperSceneLimitations.Timeline,
                    "No dynamic material binding. Using the declared value.", step.OperationIndex);
            }
        }

        private WallpaperBlur? ReadBlur(WallpaperRenderStep step)
        {
            var values = new EffectInputs(step);
            bool precise = step.Shader == "effects/blur_precise_gaussian";
            bool combine = step.Inputs.Length == 2;
            int kernel = values.Combo("KERNEL");
            int slot = precise ? 2 : 1;
            if (precise && ((!combine && values.Combo("BLURALPHA", 1) == 0) ||
                (!combine || values.Combo("ENABLEMASK") == 0) && values.Texture(slot) != null)) return null;
            var scale = Pair(values, "scale", Vector2.One);
            // Both native Gaussian vertex programs declare g_Scale as a
            // linked vec2. Horizontal and vertical passes read different axes.
            if (precise || step.Shader == "effects/blur_gaussian")
            {
                var (source, key) = values.Find("scale");
                if (properties.TryLinkedSlider(Field(source, key), out float linked)) scale = new(linked);
            }
            return new WallpaperBlur(combine ? Mask(values, slot) : null, scale,
                kernel, kernel, values.Combo("BLENDMODE"), values.Combo("COMPOSITE"),
                Color(values, "compositecolor", "ui_editor_properties_color"),
                (float)Param(values, "compositealpha", 1), Pair(values, "compositeoffset", Vector2.Zero),
                values.Combo("BLURALPHA", 1) == 1, values.Combo("COMPOSITEMONO") == 1) { Precise = precise };
        }

    }
}
