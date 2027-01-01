using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    // A device may reject a shader after the project has changed on disk.
    // Authorize a bypass only against this snapshot's original declarations.
    // A base material, generated quad, linked input or required opacity pass
    // is not an optional effect over an independently drawable color image.
    internal bool CanBypassImageEffect(WallpaperLayer layer, WallpaperPass pass)
    {
        if (Ir == null || (uint)layer.SourceIndex >= (uint)Ir.Objects.Length ||
            layer is not { Source: WallpaperLayerSource.Image, Particle: null, Text: null, Rig: null,
                Skin: null, Quad: null, Lighting: null, ImageDepth.Enabled: false, ColorBlendMode: 0,
                AdditionalComposition: false, Pixels: { Channels: 4, StraightAlpha: false, GlyphCoverage: false },
                SourceGraph.Steps: [{ Shader: "genericimage" or "genericimage2" or "genericimage3" or "genericimage4" }] } ||
            pass is not { Graph: { Feedback.Length: 0, History: null }, Visibility: null }) return false;

        var node = Ir.Objects[layer.SourceIndex];
        if (node.Model is not { Source: WallpaperLayerSource.Image, Issue: WallpaperSceneLimitations.None,
                Texture: not null, ImageProgram: null, TextureBinding: null, Lighting: false } model ||
            !ReferenceEquals(model.Graph, layer.SourceGraph)) return false;
        foreach (var effect in node.Effects)
            if (ReferenceEquals(effect.Graph, pass.Graph)) return !Loader.RequiresOutput(effect);
        return false;
    }

    private sealed partial class Loader
    {
        // A failed or truncated declaration must never turn a masked image into an
        // unmasked draw. Only a complete, known non-opacity stack may be skipped.
        internal static bool RequiresOutput(WallpaperEffectIr effect)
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
            ref double opacity, bool hasFade, bool requireComplete = false, bool group = false, bool solid = false,
            bool projectable = false, bool directBackdrop = false, bool fixedImage = false,
            WallpaperPixels? fixedPixels = null)
        {
            if (effects.Length == 0) return requireComplete ? null : [];
            List<WallpaperPass> passes = [];
            List<(int Index, WallpaperEffectIr Effect)>? uncompiled = null;
            for (int index = 0; index < effects.Length; index++)
            {
                var effect = effects[index];
                if (_linkedTails?.Contains((effect.LayerIndex, effect.Index)) == true) continue;
                // Keep the immutable logical resolution on this particular
                // invocation, including when admission is deferred.
                if (fixedImage && effects.Length == 1)
                    effect = effect with { FixedImage = new(width, height) };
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
                    if (!hidden && effect.Graph is { CanLower: false } pending && IsBackgroundRefraction(pending))
                    {
                        var key = (effect.LayerIndex, effect.Index);
                        _identityRefractions?.Remove(key);
                        if (!toggle && fixedImage && fixedPixels != null &&
                            IsIdentityRefraction(effect, pending, passes, fixedPixels))
                        {
                            (_identityRefractions ??= []).Add(key);
                            continue;
                        }
                    }
                    effect = ResolvePrograms(effect);
                    // A solid owns its rasterized color, unlike a backdrop
                    // capture. Bypassing its last stateless draw can present
                    // the complete prefix through the existing effect gate.
                    bool solidTerminal = toggle && solid && index == effects.Length - 1 && passes.Count > 0 &&
                        effect.Graph is { Steps: [{ Inputs: [{ Slot: 0, Kind: WallpaperInputKind.Resource, Resource: 0 }] }] };
                    // A linked local image is unresolved until its producer has
                    // been validated. It can still carry a bypass controller if
                    // that validation leaves an ordinary, stateless draw.
                    if (toggle && (requireComplete && !group && !solidTerminal && effects.Length != 1 ||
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
                    if (effect.Graph is not { CanLower: true } ||
                        ReadPass(effect, ref operation, deferSingleShader: requireComplete) is not { } pass)
                    {
                        _limitations |= effect.Issue;
                        if (effect.Graph is { CanLower: true } || effect.Issue == WallpaperSceneLimitations.None)
                            Report(effect, WallpaperSceneLimitations.Effect,
                                "Unsupported shader, bindings or material variant.", operation);
                        if (hidden && solidTerminal) continue;
                        if (RequiresOutput(effect) || requireComplete && !CanKeepGroup(index, effect)) return null;
                        continue;
                    }
                    var visibility = toggle ? BindEffectVisibility(effect, !hidden) : null;
                    if (hidden && visibility == null)
                    {
                        if (solidTerminal) continue;
                        return null;
                    }
                    pass = pass with { Graph = effect.Graph, Visibility = visibility };
                    if (pass is WallpaperOpacity { Visibility: null } alpha && effect.Graph.Feedback.Length == 0 &&
                        (!requireComplete || group && passes.Count != 0 && index == effects.Length - 1))
                    {
                        if (FoldOpacity(passes, alpha, effect.Index))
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
                    // A sparse retry reserves the entire chain in one replay,
                    // after the successor of each local output is known.
                    if (_retryingPulses && (!projectable || !PatchPulse(pass))) return null;
                    bool fits = _retryingPulses || _retryingDepth ||
                        ReservePass(pass, passes.Count, width, height, requireComplete);
                    if (_retryingDepth)
                    {
                        if (!projectable || DepthCapturePass(pass, index, width, height) is not { } lowered)
                            return null;
                        pass = lowered;
                        _usingProjection = true;
                    }
                    else if (!fits && !_programBudgetHit && projectable && index == 0 &&
                        CanRetryDepth(pass, effects))
                    {
                        _deferDepth = true;
                        _deferProjection = true;
                        return null;
                    }
                    // A later image may have claimed the last snapshot since
                    // the first trial. Capture the host into an idle rectangle
                    // and charge the sole consumer at the projected viewport.
                    if (!fits && directBackdrop && _candidateTargets.StorageRejected &&
                        effects.Length == 1 && pass is WallpaperDialect shader && CanCropCapture(shader))
                    {
                        if (_retryingProjection)
                        {
                            _deferProjection = true;
                            _deferCrop = true;
                            return null;
                        }
                        if (_captureAreaBudget >= (long)width * height)
                        {
                            pass = shader with { CropCapture = true };
                            fits = TryPlace(pass, 0, width, height, capture: true, terminal: true);
                            _usingProjection = fits;
                        }
                    }
                    if (!fits && projectable && PatchPulse(pass) && CanRetryPulses(effects))
                    {
                        _deferPulses = true;
                        _deferProjection = true;
                        return null;
                    }
                    if (!fits && !_programBudgetHit && projectable && CanProjectCapture(pass) &&
                        IsLastVisible(index) && (passes.Count == 0 || passes is [WallpaperDialect prefix] &&
                            CanProjectCapture(prefix) && (_projectionRetries == null || !_retryingProjection && !_retryingPrograms)))
                    {
                        if (!_retryingProjection && !_retryingPrograms)
                        {
                            _deferProjection = true;
                            return null;
                        }
                        // Only local outputs belong to the offscreen read pool.
                        // The final draw is always billed at the actual viewport.
                        fits = TryPlace(pass, passes.Count, width, height, capture: true, terminal: true);
                        if (passes.Count == 0 && !fits && !_programBudgetHit && InlineCapture(pass) is { } direct)
                        {
                            pass = direct;
                            fits = TryPlace(pass, 0, width, height, capture: false, terminal: true);
                        }
                        _usingProjection = fits;
                    }
                    // A solid is a white texel expanded and tinted into RGBA8.
                    // The first opacity draw can do the same quantization before
                    // applying its mask. The single terminal read then belongs
                    // to the viewport, not to a second local texture.
                    if (!fits && !_programBudgetHit && solid && index == effects.Length - 1 &&
                        passes is [WallpaperOpacity { Visibility: null, Graph: { Steps.Length: 1,
                            Feedback.Length: 0, History: null } } coverage] &&
                        pass is WallpaperDialect { Samples: 1, TerminalMask: false, Visibility: null,
                            NativeFallback: null, Graph: { Steps.Length: 1, Feedback.Length: 0, History: null } })
                    {
                        RollbackLayerBudget();
                        passes[0] = coverage with { FusedFill = true };
                        fits = TryPlace(passes[0], 0, width, height, capture: false) &&
                            TryPlace(pass, 1, width, height, capture: false, terminal: true);
                    }
                    if (!fits && _programBudgetHit && requireComplete && !group &&
                        WallpaperLayerMix.Match(pass) is { } mix)
                    {
                        pass = mix;
                        fits = ReservePass(pass, passes.Count, width, height, capture: true);
                    }
                    // A complete capture can run out of translated programs even
                    // when both adjacent color targets and the sample still fit.
                    // Require an unconditional successor: this kernel never draws
                    // a terminal layer, an atlas, a mask or a background snapshot.
                    if (!fits && _programBudgetHit && requireComplete && !group && passes.Count != 0 &&
                        index + 1 < effects.Length && !Switchable(effects[index + 1]) &&
                        Value(Field(effects[index + 1].Instance, "visible")).ValueKind != JsonValueKind.False &&
                        WallpaperScroll.Match(pass) is { } scroll)
                    {
                        pass = scroll;
                        fits = ReservePass(pass, passes.Count, width, height, capture: true);
                    }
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
                        if (hidden && solidTerminal || CanKeepGroup(index, effect)) continue;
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
                    if (pass is WallpaperDialect { HasProgram: false })
                        (uncompiled ??= []).Add((passes.Count, effect));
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
            // A capture cannot publish a prefix. Hold compiler slots until
            // every required draw fits, otherwise an unrenderable background
            // can evict an independent image's final multi-pass program.
            if (uncompiled != null)
            {
                foreach (var (index, effect) in uncompiled)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var shader = (WallpaperDialect)passes[index];
                    if (CompileDialect(effect, shader, shader.Graph!.Steps[0].OperationIndex) is not { } compiled)
                        return null;
                    passes[index] = compiled;
                }
            }
            return requireComplete && passes.Count == 0 ? null : [.. passes];

            bool IsLastVisible(int index)
            {
                foreach (var effect in effects.AsSpan(index + 1))
                    if (Switchable(effect) || Value(Field(effect.Instance, "visible")).ValueKind != JsonValueKind.False)
                        return false;
                return true;
            }

            // A transparent group owns actual child content. A failed optional
            // last filter must not discard an already complete opacity stack
            // and let those children escape onto the scene unmasked.
            bool CanKeepGroup(int index, WallpaperEffectIr effect) =>
                group && index == effects.Length - 1 && passes.Count > 0 &&
                effect.Graph is { History: null, Feedback.Length: 0, Steps.Length: 1 } &&
                !RequiresOutput(effect);
        }

        private static bool CanAttachMask(WallpaperPass pass) => pass.Visibility == null && pass.OpacityMask == null && pass is not
            (WallpaperSequence or WallpaperBlend or WallpaperBlur or WallpaperGlitterPrepare or
                WallpaperGlitterCombine or WallpaperDialect or WallpaperScroll or DeferredPass);

        private static bool SupportedBlend(int mode) => mode is 0 or 1 or 2 or 6 or 7 or 9 or 11 or 12 or 14 or 22 or >= 26 and <= 32;

        private static bool FoldOpacity(List<WallpaperPass> passes, WallpaperOpacity current, int effectIndex)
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
                LastOpacityIndex = effectIndex,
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
            var track = ReadAnimation(property, "c0", baseline, 1, 0, opacity: true, allowPaused: true);
            // A script may still bind when its timeline is malformed.
            if (!Empty(animation) && track == null)
                Report(effect, WallpaperSceneLimitations.Timeline,
                    "Unsupported timeline. Retaining the declared value.", step.OperationIndex);
            var script = Bind(property, field, track, paused, effect: effect.Instance,
                supplied: external && !hasScript ? new(baseline) : null);
            if (script != null)
            {
                IdentifyMaterial(script, effect, step);
                return (null, script);
            }
            if (hasScript || external)
                Report(effect, WallpaperSceneLimitations.Script,
                    "Unsupported scalar script. Retaining the declared value or track.", step.OperationIndex);
            return (track, null);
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
                if (!Empty(animation) && track == null)
                    Report(effect, WallpaperSceneLimitations.Timeline, "Invalid material timeline.", step.OperationIndex);
                if (script != null) track = null;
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

        private static bool CompleteChannels(JsonElement animation, int width) =>
            width is >= 1 and <= 4 && !Empty(Field(animation, "c0")) &&
            !Empty(Field(animation, "c1")) == (width >= 2) &&
            !Empty(Field(animation, "c2")) == (width >= 3) &&
            !Empty(Field(animation, "c3")) == (width >= 4);

        // A paused timeline holds its time-zero sample, even before a worker
        // starts or when there is no script at all. Inspect the whole property
        // before changing geometry. Relative keys still use the exported value.
        private bool TryPausedStart(JsonElement property, WallpaperField field, WallpaperScript.Value baseline,
            out WallpaperScript.Value start)
        {
            start = baseline;
            var animation = Field(property, "animation");
            if (!Enabled(Field(animation, "options"), "startpaused") || !baseline.Valid ||
                field is not (WallpaperField.Alpha or WallpaperField.Origin or WallpaperField.Angles or
                    WallpaperField.Color or WallpaperField.Scale) ||
                baseline.Size != (field == WallpaperField.Alpha ? 1 : 3) ||
                !CompleteChannels(animation, baseline.Size)) return false;
            var value = baseline;
            for (int i = 0; i < baseline.Size; i++)
            {
                string channel = i switch { 0 => "c0", 1 => "c1", _ => "c2" };
                if (!TryReadAnimation(property, channel, baseline.At(i), 1, 0, field == WallpaperField.Alpha,
                    allowPaused: true, inspectOnly: true, out _, out var sample)) return false;
                value = value.Set(i, sample.First);
            }
            start = value;
            return true;
        }

        private double LayerAlpha(JsonElement property)
        {
            TryPausedStart(property, WallpaperField.Alpha, new(Number(property, 1)), out var value);
            return Math.Clamp(value.X, 0, 1);
        }

        private (double X, double Y, double Z) LayerVector(JsonElement item, WallpaperField field, double fallback = 0)
        {
            string key = FieldName(field);
            var vector = Vector(item, key, fallback);
            TryPausedStart(Field(item, key), field, new(vector.X, vector.Y, vector.Z, Size: 3), out var value);
            return (value.X, value.Y, value.Z);
        }

        private WallpaperAnimation? ReadAnimation(JsonElement property, string channel, double baseline,
            double scale, double offset, bool opacity = false, bool allowPaused = false)
        {
            if (!TryReadAnimation(property, channel, baseline, scale, offset, opacity, allowPaused,
                inspectOnly: false, out var track, out _))
            {
                var animation = Field(property, "animation");
                if (!Empty(Field(animation, channel)) && (allowPaused || !Enabled(Field(animation, "options"), "startpaused")))
                    _limitations |= WallpaperSceneLimitations.Timeline;
            }
            return track;
        }

        // A singular rest pose may depend on a track that LinkPoses has not
        // bound yet. Inspect those keys under the same rules without reserving
        // frames twice or creating a second key buffer.
        private bool TryReadAnimation(JsonElement property, string channel, double baseline,
            double scale, double offset, bool opacity, bool allowPaused, bool inspectOnly, out WallpaperAnimation? track,
            out (double First, bool Moves) sample)
        {
            track = null;
            sample = default;
            var animation = Field(property, "animation");
            var keys = Field(animation, channel);
            if (keys.ValueKind != JsonValueKind.Array || keys.GetArrayLength() is < 1 or > 512 ||
                !inspectOnly && keys.GetArrayLength() > _remainingFrames) return false;
            var options = Field(animation, "options");
            bool paused = Enabled(options, "startpaused");
            double fps = Number(Field(options, "fps"));
            double length = Number(Field(options, "length"));
            string mode = Text(options, "mode");
            if (fps is < .01 or > 1000 || length < 1 || length / fps > 86400 ||
                mode is not ("loop" or "mirror" or "single") || !allowPaused && paused) return false;
            if (Enabled(animation, "relative")) offset = baseline;
            List<WallpaperKeyframe>? frames = inspectOnly ? null : new(keys.GetArrayLength());
            int count = 0;
            bool curved = false;
            bool integerFrames = length == (int)length;
            TimeSpan previous = default;
            foreach (var key in keys.EnumerateArray())
            {
                double frame = Number(Field(key, "frame"), -1);
                if (frame < 0 || frame > length)
                {
                    if (paused) return false;
                    continue;
                }
                double value = Number(Field(key, "value"), double.NaN) * scale + offset;
                if (!(Math.Abs(value) <= 1_000_000)) return false;
                TimeSpan time = TimeSpan.FromSeconds(frame / fps);
                if (count > 0 && time <= previous) return false;
                if (opacity) value = Math.Clamp(value, 0, 1);
                if (count++ == 0) sample.First = value;
                previous = time;
                sample.Moves |= value != baseline;
                integerFrames &= frame == (int)frame;
                var front = Field(key, "front");
                var back = Field(key, "back");
                bool step = Enabled(key, "step");
                curved |= !Empty(front) || !Empty(back) || step;
                if (!TryHandle(front, scale, out var outgoing) || !TryHandle(back, scale, out var incoming))
                    return false;
                sample.Moves |= outgoing.Y != 0 || incoming.Y != 0;
                frames?.Add(new(time, value)
                {
                    Frame = (int)frame, Back = incoming, Front = outgoing, Step = step
                });
            }
            // Constant axes of a multi-channel property may have a single key.
            if (count == 0 || curved && !integerFrames) return false;
            if (frames == null) return true;
            TimeSpan duration = TimeSpan.FromSeconds(length / fps);
            if (mode == "loop" && frames[^1].Time < duration && frames.Count < _remainingFrames &&
                Enabled(options, "wraploop")) frames.Add(frames[0] with { Time = duration, Frame = (int)length });
            _remainingFrames -= frames.Count;
            track = new(duration, mode != "single", mode == "mirror", [.. frames])
            {
                StartPaused = paused, Fps = curved ? fps : 0, ClampOpacity = opacity
            };
            return true;

            static bool TryHandle(JsonElement handle, double factor, out Vector2 tangent)
            {
                tangent = default;
                if (Empty(handle)) return true;
                if (handle.ValueKind != JsonValueKind.Object) return false;
                if (!Enabled(handle, "enabled")) return true;
                double x = Number(Field(handle, "x"), double.NaN);
                double y = Number(Field(handle, "y"), double.NaN) * factor;
                if (!(Math.Abs(x) <= 2 && Math.Abs(y) <= 1_000_000)) return false;
                tangent = new((float)x, (float)y);
                return true;
            }
        }
    }
}
