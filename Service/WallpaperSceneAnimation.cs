using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        // A failed or truncated declaration must never turn a masked image into an
        // unmasked draw. Only a complete, known non-opacity stack may be skipped.
        private static bool RequiresOutput(WallpaperEffectIr effect)
        {
            var declarations = Field(effect.Descriptor?.Data ?? default, "passes");
            if (effect.Operations.Length == 0 || declarations.ValueKind != JsonValueKind.Array ||
                declarations.GetArrayLength() != effect.Operations.Length) return true;
            foreach (var operation in effect.Operations)
            {
                if (!operation.Active) continue;
                if (operation.Kind == WallpaperOperationKind.Unknown) return true;
                if (operation.Kind != WallpaperOperationKind.Draw) continue;
                if (operation.Material == null) return true;
                foreach (var pass in operation.Material.Passes)
                    if (pass.Shader == "opacity" || pass.Shader.EndsWith("/opacity", StringComparison.OrdinalIgnoreCase))
                        return true;
            }
            return false;
        }

        private bool Switchable(WallpaperEffectIr effect) =>
            _effectTargets.Contains(effect.Instance) ||
            Field(Field(effect.Instance, "visible"), "script").ValueKind == JsonValueKind.String;

        private WallpaperScript? BindEffectVisibility(WallpaperEffectIr effect, bool visible)
        {
            var property = Field(effect.Instance, "visible");
            var control = Bind(property, WallpaperField.Visible, name: "visible",
                supplied: new(visible ? 1 : 0), effect: effect.Instance);
            if (control == null)
                Report(effect, WallpaperSceneLimitations.Script, "No binding capacity for effect visibility.");
            return control;
        }

        private bool IsFullyTransparent(WallpaperEffectIr[] effects)
        {
            bool hidden = false;
            foreach (var effect in effects)
            {
                if (Value(Field(effect.Instance, "visible")).ValueKind == JsonValueKind.False) continue;
                if (Switchable(effect)) return false;
                if (effect.Graph is not { CanLower: true, Steps: [{ Shader: "effects/opacity" } step] }) return false;
                if (effect.Graph.Feedback.Length != 0 || InspectShader(step) != ShaderCompatibility.Installed) return false;
                var (source, name) = new EffectInputs(step).Find("alpha");
                // A mapped property can replace a zero material default. Only
                // an explicit instance literal still proves zero in this case.
                if (MappedValues(step) && !source.Equals(Field(step.Override, "constantshadervalues"))) continue;
                var alpha = Field(source, name);
                if (!WritesMaterial("alpha", name) && alpha.ValueKind == JsonValueKind.Number && Number(alpha, 1) == 0)
                    hidden = true;
            }
            return hidden;
        }

        private WallpaperPass[]? ReadPasses(WallpaperEffectIr[] effects, int width, int height,
            ref double opacity, bool hasFade, bool requireComplete = false)
        {
            if (effects.Length == 0) return requireComplete ? null : [];
            List<WallpaperPass> passes = [];
            for (int index = 0; index < effects.Length; index++)
            {
                var effect = effects[index];
                cancellation.ThrowIfCancellationRequested();
                bool hidden = Value(Field(effect.Instance, "visible")).ValueKind == JsonValueKind.False;
                bool toggle = Switchable(effect);
                if (hidden && !toggle) continue;
                int operation = -1;
                int failures = _textureBudgetFailures;
                var checkpoint = TextureCheckpoint();
                bool retained = false;
                try
                {
                    effect = ResolvePrograms(effect);
                    // A linked local image is unresolved until its producer has
                    // been validated. It can still carry a bypass controller if
                    // that validation leaves an ordinary, stateless draw.
                    if (toggle && (requireComplete && effects.Length != 1 ||
                        effect.Graph is not { History: null, Feedback.Length: 0 } graph ||
                        !graph.CanLower && !HasLayerInput(graph)))
                    {
                        Report(effect, WallpaperSceneLimitations.Script,
                            "Cannot bypass a partial composite, persistent or unresolved graph. Keeping saved visibility.");
                        toggle = false;
                    }
                    if (hidden && !(requireComplete && toggle))
                    {
                        if (toggle) DeferHiddenEffect(effect, passes);
                        continue;
                    }
                    if (!requireComplete && DeferOptionalPass(effect, passes)) continue;
                    effect = ResolveLayerInput(effect);
                    var beforeBindings = TextureCheckpoint();
                    if (effect.Graph is not { CanLower: true } || ReadPass(effect, ref operation) is not { } pass)
                    {
                        _limitations |= effect.Issue;
                        if (effect.Graph is { CanLower: true } || effect.Issue == WallpaperSceneLimitations.None)
                            Report(effect, WallpaperSceneLimitations.Effect,
                                "Unsupported shader, bindings or material variant.", operation);
                        if (requireComplete || RequiresOutput(effect)) return null;
                        continue;
                    }
                    var visibility = toggle ? BindEffectVisibility(effect, !hidden) : null;
                    if (hidden && visibility == null) return null;
                    pass = pass with { Graph = effect.Graph, Visibility = visibility };
                    if (pass is WallpaperOpacity { Visibility: null } alpha && !requireComplete && effect.Graph.Feedback.Length == 0)
                    {
                        if (FoldOpacity(passes, alpha))
                        {
                            retained = true;
                            continue;
                        }
                        if (!hasFade && index == effects.Length - 1 && alpha.Track == null && alpha.Script == null)
                        {
                            if (alpha.Mask == null)
                            {
                                opacity *= alpha.Alpha;
                                continue;
                            }
                            // Apply the last mask at the unchanged output UV after the preceding effect.
                            // Interior masks must keep their position relative to any image displacement.
                            if (passes.Count > 0 && passes[^1] is DeferredPass)
                                _deferredMasks.Add(effect.Graph);
                            if (passes.Count > 0 && CanAttachMask(passes[^1]))
                            {
                                passes[^1] = passes[^1] with { OpacityMask = alpha.Mask, TerminalMask = true };
                                opacity *= alpha.Alpha;
                                retained = true;
                                continue;
                            }
                        }
                    }
                    bool fits = ReservePass(pass, passes.Count, width, height, requireComplete);
                    // Mixing generic draws with native filters can exceed their shared
                    // sample budget. Retry only a fully recognized native graph.
                    if (!fits && pass is WallpaperSequence sequence && effect.Graph.Feedback.Length == 0 &&
                        Array.Exists(sequence.Operators, static op => op is WallpaperDialect))
                    {
                        ReleaseTextures(beforeBindings);
                        if (ReadPass(effect, ref operation, nativeOnly: true) is { } alternative)
                        {
                            pass = alternative with { Graph = effect.Graph, Visibility = visibility };
                            fits = ReservePass(pass, passes.Count, width, height, requireComplete);
                            if (fits) Report(effect, WallpaperSceneLimitations.Material,
                                "Using the complete native approximation to meet the draw budget.");
                        }
                    }
                    if (!fits)
                    {
                        Report(effect, WallpaperSceneLimitations.Budget, "Effect draw, target or sampling budget exceeded.");
                        if (requireComplete || RequiresOutput(effect)) return null;
                        if (pass is WallpaperGodRays or WallpaperBlur or WallpaperSequence or WallpaperDialect) continue;
                        // Stop decoding masks once no further full-size draw fits. Particle
                        // emitters and later layers share the texture budget with effects.
                        foreach (var tail in effects.AsSpan(index + 1))
                            if (Value(Field(tail.Instance, "visible")).ValueKind != JsonValueKind.False &&
                                RequiresOutput(tail)) return null;
                        RememberStorageRetry(effect, before: null);
                        break;
                    }
                    passes.Add(pass);
                    retained = true;
                }
                catch (Exception e) when (IsDeclarationError(e))
                {
                    if (_textureBudgetFailures != failures)
                        Report(effect, WallpaperSceneLimitations.Budget, "Effect texture budget exceeded.", operation);
                    else if (e is NotSupportedException)
                        Report(effect, WallpaperSceneLimitations.Effect, "Unsupported dynamic input or asset.", operation);
                    else
                        Report(effect, WallpaperSceneLimitations.MissingAsset, "Invalid effect parameters or texture.", operation);
                    if (!hidden && (requireComplete || RequiresOutput(effect))) return null;
                }
                finally
                {
                    if (!retained) ReleaseTextures(checkpoint);
                }
            }
            return requireComplete && passes.Count == 0 ? null : [.. passes];
        }

        private static bool CanAttachMask(WallpaperPass pass) => pass.Visibility == null && pass.OpacityMask == null && pass is not
            (WallpaperSequence or WallpaperBlend or WallpaperBlur or WallpaperGlitterPrepare or
                WallpaperGlitterCombine or WallpaperDialect or DeferredPass);

        private static bool SupportedBlend(int mode) => mode is 0 or 1 or 2 or 6 or 7 or 9 or 11 or 12 or 14 or 22 or >= 26 and <= 32;

        private static bool FoldOpacity(List<WallpaperPass> passes, WallpaperOpacity current)
        {
            if (current.Script != null || passes.Count > 0 && passes[^1] is WallpaperOpacity prior &&
                (prior.Script != null || prior.Visibility != null)) return false;
            if (current.Track == null && current.Alpha == 1 && current.Mask == null) return true;
            if (passes.Count == 0 || passes[^1] is not WallpaperOpacity last ||
                (last.Track != null && current.Track != null) ||
                (last.OpacityMask != null && current.Mask != null)) return false;

            // Group adjacent multipliers only. A displaced image must keep masks on their original side.
            passes[^1] = last with
            {
                Alpha = last.Alpha * current.Alpha,
                Track = last.Track ?? current.Track,
                Mask = last.Mask ?? current.Mask,
                TimeOffset = last.TimeOffset ?? (last.Mask != null ? current.Mask : null),
                OpacityMask = last.OpacityMask ?? (last.TimeOffset != null ? current.Mask : null)
            };
            return true;
        }

        // Each binding gets a separate immutable program, even when a material is
        // shared by two steps. The player owns its clock and registers.
        private (WallpaperAnimation? Track, WallpaperScript? Script) BindScalar(WallpaperEffectIr effect,
            WallpaperRenderStep step, JsonElement property, WallpaperField field, double baseline)
        {
            var animation = Field(property, "animation");
            bool paused = Enabled(Field(animation, "options"), "startpaused");
            bool hasScript = !Empty(Field(property, "script"));
            bool external = WritesMaterial(FieldName(field)) || WantsTrack(property, FieldName(field));
            var track = ReadAnimation(property, "c0", baseline, 1, 0, opacity: true, allowPaused: hasScript || external);
            var script = Bind(property, field, track, paused, effect: effect.Instance,
                supplied: external && !hasScript ? new(baseline) : null);
            if (script != null)
            {
                IdentifyMaterial(script, effect, step);
                return (null, script);
            }
            if (hasScript || external)
                Report(effect, WallpaperSceneLimitations.Script,
                    "Unsupported scalar script. Retaining only the declared value or unpaused track.", step.OperationIndex);
            if (!Empty(animation) && (paused || track == null))
                Report(effect, WallpaperSceneLimitations.Timeline,
                    "Paused or unsupported timeline. Retaining the declared value.", step.OperationIndex);
            return (paused ? null : track, null);
        }

        private WallpaperPass? ReadSingle(WallpaperEffectIr effect, WallpaperRenderStep step)
        {
            if (step.Kind == WallpaperOperationKind.Copy) return new WallpaperCopy();
            var values = new EffectInputs(step);
            switch (step.Shader)
            {
                case "effects/glitter_prepare":
                    return new WallpaperGlitterPrepare(Math.Clamp(Param(values, "speed", 1), 0, 2),
                        (float)Math.Clamp(Param(values, "density", .5), .01, 1))
                    {
                        TimeOffset = StaticMap(values.Texture(1) ?? "util/perlin_256")
                    };
                case "effects/glitter_combine":
                    return new WallpaperGlitterCombine(Mask(values, 2),
                        (float)Math.Clamp(Param(values, "scale", 1), .1, 5),
                        (float)Math.Clamp(Param(values, "alpha", 1), 0, 5),
                        Color(values, "color", "ui_editor_properties_color"), values.Combo("BLENDMODE", 32));
                case "effects/motionblur_accumulation":
                    return new WallpaperAccumulation(Mask(values, 2), (float)Math.Clamp(Param(values, "rate", .8), .01, 1));
                case "effects/motionblur_combine":
                    return new WallpaperSample();
                case "effects/blur_downsample4":
                case "effects/blur_gaussian":
                case "effects/blur_precise_gaussian":
                case "effects/blur_combine":
                    return ReadBlur(step);
                case "effects/godrays_downsample2":
                case "effects/godrays_cast":
                case "effects/godrays_gaussian":
                case "effects/godrays_combine":
                    return ReadRays(effect, step);
                case "effects/blend":
                case "effects/blendgradient":
                    return ReadBlend(effect, step);
                case "effects/opacity":
                    var alpha = values.Constant("alpha");
                    double multiplier = Math.Clamp(Param(values, "alpha", 1), 0, 1);
                    var (track, script) = BindScalar(effect, step, alpha, WallpaperField.Opacity, multiplier);
                    return new WallpaperOpacity(Mask(values, 1), track == null && script == null ? multiplier : 1, track)
                    {
                        Script = script
                    };
                case "effects/tint":
                    int mode = values.Combo("BLENDMODE", 30);
                    if (!SupportedBlend(mode)) return null;
                    var tint = values.Constant("color").ValueKind == JsonValueKind.Undefined &&
                        values.Constant("ui_editor_properties_color").ValueKind == JsonValueKind.Undefined
                        ? Vector3.UnitX : Color(values, "color", "ui_editor_properties_color");
                    return new WallpaperTint(Mask(values, 1), tint, Math.Clamp(Param(values, "alpha", 1), 0, 1), mode);
                case "effects/iris":
                    if (values.Combo("BACKGROUND") != 0) return null;
                    return new WallpaperIris(Mask(values, 1), Param(values, "speed", 1), Param(values, "phase", 0),
                        Pair(values, "scale", Vector2.One), Math.Clamp(Param(values, "rough", .2), .001, 1),
                        Param(values, "noiseamount", .5));
                case "effects/waterflow":
                    return new WallpaperFlow(Mask(values, 1) ?? throw new InvalidDataException(),
                        Param(values, "speed", 1), Param(values, "strength", 1),
                        Param(values, "phasescale", 2),
                        Math.Clamp(Param(values, "feather", .4), .001, .5))
                    {
                        TimeOffset = Mask(values, 2) ?? throw new InvalidDataException()
                    };
                case "effects/waterripple":
                    if (values.Combo("SPECULAR") != 0) return null;
                    return new WallpaperRipple(Mask(values, 1),
                        Param(values, "animationspeed", .15),
                        Param(values, "ripplestrength", .1),
                        Param(values, "scale", 1), Param(values, "ratio", 1),
                        Param(values, "scrollspeed", 0),
                        Param(values, "scrolldirection", 0))
                    {
                        TimeOffset = Mask(values, 2) ?? throw new InvalidDataException()
                    };
                case "effects/waterwaves":
                    double strength = Math.Clamp(Param(values, "strength", .1), 0, 1);
                    var wave = BindScalar(effect, step, values.Constant("strength"), WallpaperField.WaveStrength, strength);
                    return new WallpaperWaves(Mask(values, 1), Param(values, "direction", 0),
                        Param(values, "speed", 5), Param(values, "scale", 200),
                        strength, Math.Clamp(Param(values, "exponent", 1), .01, 10))
                    {
                        StrengthScript = wave.Script,
                        StrengthTrack = wave.Track,
                        TimeOffset = Mask(values, 2),
                        Secondary = values.Combo("DUALWAVES") == 1
                            ? new(Param(values, "direction2", 0), Param(values, "speed2", 3),
                                Param(values, "scale2", 66), Math.Clamp(Param(values, "exponent2", 1), .01, 10),
                                Param(values, "offset2", 0)) : null
                    };
                case "effects/foliagesway":
                    if (values.Combo("MODE") != 0 || Param(values, "ratio", .3) < .001) return null;
                    return new WallpaperFoliage(Mask(values, 1), Param(values, "speeduv", 5),
                        Param(values, "strength", .4), Param(values, "scale", .05),
                        Param(values, "ratio", .3), Param(values, "scrolldirection", 0),
                        Param(values, "phase", .5), Math.Clamp(Param(values, "power", 1), .001, 10))
                    {
                        TimeOffset = Noise(values, 2)
                    };
                case "effects/spin":
                    bool ellipse = values.Combo("ELLIPTICAL", 1) != 0;
                    if (values.Combo("NOISE") != 0 || (ellipse && Param(values, "ratio", 1) < .001)) return null;
                    return new WallpaperSpin(Mask(values, 1), Param(values, "speed", 1),
                        Param(values, "phase", 0), Pair(values, "center", new(.5f)), Param(values, "size", .1),
                        Math.Max(0, Param(values, "feather", .002)), ellipse ? Param(values, "ratio", 1) : 1,
                        ellipse ? Param(values, "angle", 0) : 0, values.Combo("REPEAT", 1) != 0);
                case "effects/shake":
                    var friction = Pair(values, "friction", Vector2.One);
                    if (friction.X <= 0 || friction.Y <= 0 ||
                        !TryBounds(values, descending: false, out var shakeBounds)) return null;
                    return new WallpaperShake(Mask(values, 1) ?? throw new InvalidDataException(), Param(values, "speed", 1),
                        Math.Clamp(Param(values, "strength", .1), 0, 1), friction, shakeBounds,
                        (int)Math.Clamp(values.Combo("DIRECTION"), 0, 2))
                    {
                        TimeOffset = Mask(values, 2),
                        Noise = values.Combo("NOISE") != 0,
                        OpacityMask = Mask(values, 3)
                    };
                case "effects/pulse":
                    double noise = Math.Max(0, Param(values, "noiseamount", 0));
                    int pulseMode = values.Combo("BLENDMODE", 9);
                    if (!SupportedBlend(pulseMode) || !TryBounds(values, descending: true, out var pulseBounds)) return null;
                    return new WallpaperPulse(Mask(values, 2), Param(values, "speed", 3),
                        Param(values, "phase", 0),
                        Math.Clamp(Param(values, "amount", 1), 0, 2),
                        pulseBounds, Math.Clamp(Param(values, "power", 1), .001, 4),
                        Color(values, "tintlow", "ui_editor_properties_tint_low"),
                        Color(values, "tinthigh", "ui_editor_properties_tint_high"),
                        values.Combo("PULSEALPHA") == 1, values.Combo("PULSECOLOR", 1) == 1)
                    {
                        Mode = pulseMode,
                        NoiseAmount = noise,
                        NoiseSpeed = Param(values, "noisespeed", .5),
                        TimeOffset = noise > 0 ? Noise(values, 1) : null
                    };
                default:
                    return null;
            }
        }

        private WallpaperGodRays ReadRays(WallpaperEffectIr effect, WallpaperRenderStep step)
        {
            var values = new EffectInputs(step);
            bool light = step.Shader == "effects/godrays_downsample2";
            bool directional = values.Combo("CASTER") == 1;
            bool noise = light && values.Combo("NOISE", 1) != 0;
            int kernel = values.Combo("KERNEL", 1);
            var (s, c) = Math.SinCos(Param(values, "direction", Math.PI));
            Vector2 origin = directional ? new((float)(-.5 * s), (float)(.5 * c)) : Pair(values, "center", new(.5f));
            double intensity = Param(values, "rayintensity", 1);
            WallpaperAnimation? track = null;
            WallpaperScript? script = null;
            if (step.Shader == "effects/godrays_cast")
            {
                const string key = "rayintensity";
                var (source, resolvedName) = values.Find(key);
                var property = Field(source, resolvedName);
                var animation = Field(property, "animation");
                bool paused = Enabled(Field(animation, "options"), "startpaused");
                track = ReadAnimation(property, "c0", intensity, 1, 0, allowPaused: true);
                script = BindMaterial(property, key, resolvedName, new((float)intensity, 0, 0, 0), 1,
                    track == null ? null : [track], paused, effect.Instance);
                if (script != null) IdentifyMaterial(script, effect, step);
                if (script == null && !Empty(Field(property, "script")))
                    Report(effect, WallpaperSceneLimitations.Script, "Material script has no executable binding.", step.OperationIndex);
                if (!Empty(animation) && (track == null || paused && script == null))
                    Report(effect, WallpaperSceneLimitations.Timeline, "Invalid or paused material timeline.", step.OperationIndex);
                if (paused || script != null) track = null;
            }
            return new WallpaperGodRays(light ? Mask(values, 1) : null,
                noise ? Param(values, "noisespeed", .15) : 0,
                Param(values, "raythreshold", .5),
                Param(values, "noiseamount", .4),
                Math.Max(.001, Param(values, "noisesmoothness", .2)),
                Param(values, "noisescale", 3), origin, directional,
                Param(values, "raylength", .5),
                intensity,
                Color(values, "color", "ui_editor_properties_color"), values.Combo("SAMPLES") == 1 ? 50 : 30,
                Pair(values, "blurscale", Vector2.One), kernel, kernel,
                values.Combo("BLENDMODE", 9))
            {
                TimeOffset = noise ? Noise(values, 2, "util/clouds_256") : null,
                IntensityTrack = track,
                IntensityScript = script
            };
        }

        private WallpaperPixels Noise(EffectInputs textures, int slot, string fallback = "util/noise") =>
            Mask(textures, slot) ?? StaticMap(fallback);

        private WallpaperPixels StaticMap(string key) =>
            MaterialTexture(key) is { Atlas: null, Stream: null } pixels ? pixels : throw new InvalidDataException();

        private WallpaperPixels? Mask(EffectInputs textures, int slot)
        {
            string? texture = textures.Texture(slot);
            if (string.IsNullOrEmpty(texture)) return null;
            string key = WallpaperScenePackage.Normalize(texture);
            if (key.Equals("util/white", StringComparison.OrdinalIgnoreCase) && WhiteOverride() == null) return null;
            return StaticMap(key);
        }

        private static readonly string[] TextureExtensions = [".tex", ".png", ".jpg", ".jpeg"];

        private static Vector3 Color(EffectInputs values, string key, string legacyKey)
        {
            var (source, name) = values.Find(key, legacyKey);
            var color = Vector(source, name, 1);
            return new((float)color.X, (float)color.Y, (float)color.Z);
        }

        private static Vector2 Pair(EffectInputs values, string key, Vector2 fallback)
        {
            var (source, name) = values.Find(key);
            if (source.ValueKind == JsonValueKind.Undefined) return fallback;
            var pair = Vector(source, name);
            return new((float)pair.X, (float)pair.Y);
        }

        private static bool TryBounds(EffectInputs values, bool descending, out Vector2 bounds)
        {
            // Pulse evaluates a signed smoothstep. Keep the authored order and
            // reject a degenerate threshold pair before looking up any mask.
            bounds = Pair(values, "bounds", Vector2.UnitY);
            float range = bounds.Y - bounds.X;
            return float.IsFinite(range) && (descending ? Math.Abs(range) : range) >= 1e-6f;
        }

        private static double Param(EffectInputs values, string key, double fallback) =>
            Math.Clamp(Number(values.Constant(key), fallback), -10000, 10000);

        // Interpret numeric keys only. A paused track requires an explicit controller.
        private WallpaperAnimation? ReadAnimation(JsonElement property, string channel, double baseline,
            double scale, double offset, bool opacity = false, bool allowPaused = false)
        {
            TryReadAnimation(property, channel, baseline, scale, offset, opacity, allowPaused,
                checkMotion: false, out var track);
            return track;
        }

        // A singular rest pose may depend on a track that LinkPoses has not
        // bound yet. Inspect those keys under the same rules without reserving
        // frames twice or creating a second key buffer.
        private bool TryReadAnimation(JsonElement property, string channel, double baseline,
            double scale, double offset, bool opacity, bool allowPaused, bool checkMotion, out WallpaperAnimation? track)
        {
            track = null;
            var animation = Field(property, "animation");
            var keys = Field(animation, channel);
            if (keys.ValueKind != JsonValueKind.Array || keys.GetArrayLength() is < 2 or > 512 ||
                !checkMotion && keys.GetArrayLength() > _remainingFrames) return false;
            var options = Field(animation, "options");
            double fps = Number(Field(options, "fps"));
            double length = Number(Field(options, "length"));
            string mode = Text(options, "mode");
            if (fps is < .01 or > 1000 || length < 1 || length / fps > 86400 ||
                mode is not ("loop" or "mirror" or "single") || !allowPaused && Enabled(options, "startpaused")) return false;
            if (Enabled(animation, "relative")) offset = baseline;
            List<WallpaperKeyframe>? frames = checkMotion ? null : new(keys.GetArrayLength());
            bool moves = false;
            int count = 0;
            TimeSpan previous = default;
            foreach (var key in keys.EnumerateArray())
            {
                double frame = Number(Field(key, "frame"), -1);
                if (frame < 0 || frame > length) continue;
                double value = Number(Field(key, "value"), double.NaN) * scale + offset;
                if (!(Math.Abs(value) <= 1_000_000)) return false;
                TimeSpan time = TimeSpan.FromSeconds(frame / fps);
                if (count > 0 && time <= previous) return false;
                count++;
                previous = time;
                moves |= value != baseline;
                frames?.Add(new(time, opacity ? Math.Clamp(value, 0, 1) : value));
            }
            if (count < 2) return false;
            if (frames == null) return moves;
            TimeSpan duration = TimeSpan.FromSeconds(length / fps);
            if (mode == "loop" && frames[^1].Time < duration && frames.Count < _remainingFrames &&
                Enabled(options, "wraploop")) frames.Add(new(duration, frames[0].Value));
            _remainingFrames -= frames.Count;
            track = new(duration, mode != "single", mode == "mirror", [.. frames]);
            return true;
        }
    }
}
