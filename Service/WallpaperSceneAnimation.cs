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
        // One or two same-size intermediate targets are reused across all matching image layers.
        private readonly HashSet<(int Width, int Height, int Slot)> _scratch = [];
        private int _scratchPixels = 20 * 1024 * 1024;
        // The final effect is fused with the ordinary layer draw. Intermediate effects
        // run at full source resolution and have an independent render-work budget.
        private int _compositePixels = 192 * 1024 * 1024;
        private int _passPixels = 64 * 1024 * 1024;
        private int _remainingPasses = 128;
        private int _raySamples = 64 * 1024 * 1024;

        // Exclude static zero-alpha image stacks before charging texture memory. A later
        // color effect can restore alpha, so skip only chains composed entirely of opacity.
        private static bool IsFullyTransparent(JsonElement effects)
        {
            if (effects.ValueKind != JsonValueKind.Array) return false;
            bool hidden = false;
            foreach (var effect in effects.EnumerateArray())
            {
                if (Value(Field(effect, "visible")).ValueKind == JsonValueKind.False) continue;
                var passes = Field(effect, "passes");
                if (Text(effect, "file") != "effects/opacity/effect.json" ||
                    passes.ValueKind != JsonValueKind.Array || passes.GetArrayLength() != 1) return false;
                var values = Field(passes[0], "constantshadervalues");
                var alpha = Field(values, "alpha");
                if (alpha.ValueKind == JsonValueKind.Number && Number(alpha, 1) == 0) hidden = true;
            }
            return hidden;
        }

        private WallpaperPass[]? ReadPasses(JsonElement effects, int width, int height, ref double opacity, bool hasFade)
        {
            if (effects.ValueKind != JsonValueKind.Array) return [];
            List<WallpaperPass> passes = [];
            int pixelCount = checked(width * height);
            int index = -1;
            foreach (var effect in effects.EnumerateArray())
            {
                ++index;
                cancellation.ThrowIfCancellationRequested();
                if (Value(Field(effect, "visible")).ValueKind == JsonValueKind.False) continue;
                try
                {
                    if (ReadPass(effect) is not { } pass)
                    {
                        _limitations |= WallpaperSceneLimitations.Effect;
                        if (Text(effect, "file") == "effects/opacity/effect.json") return null;
                        continue;
                    }
                    if (pass is WallpaperOpacity alpha)
                    {
                        if (FoldOpacity(passes, alpha)) continue;
                        if (!hasFade && index == effects.GetArrayLength() - 1 && alpha.Track == null && alpha.Script == null)
                        {
                            if (alpha.Mask == null)
                            {
                                opacity *= alpha.Alpha;
                                continue;
                            }
                            // Apply the last mask at the unchanged output UV after the preceding effect.
                            // Interior masks must keep their position relative to any image displacement.
                            if (passes.Count > 0 && passes[^1].OpacityMask == null)
                            {
                                passes[^1] = passes[^1] with { OpacityMask = alpha.Mask, TerminalMask = true };
                                opacity *= alpha.Alpha;
                                continue;
                            }
                        }
                    }
                    var key = (width, height, (passes.Count - 1) & 1);
                    bool needsTarget = passes.Count > 0 && !_scratch.Contains(key);
                    int scratch = needsTarget ? pixelCount : 0;
                    int composite = passes.Count == 0 ? pixelCount : 0;
                    int draws = 1, work = pixelCount - composite;
                    long samples = 0;
                    int halfWidth = Math.Max(1, width / 2), halfHeight = Math.Max(1, height / 2);
                    if (pass is WallpaperGodRays rays)
                    {
                        int halfPixels = checked(halfWidth * halfHeight);
                        if (!_scratch.Contains((halfWidth, halfHeight, 2))) scratch += 2 * halfPixels;
                        draws += 4;
                        work += 4 * halfPixels;
                        samples = (long)rays.Samples * halfPixels;
                    }
                    if (passes.Count >= 12 || _remainingPasses < draws || _passPixels < work || _compositePixels < composite ||
                        _scratchPixels < scratch || _raySamples < samples)
                    {
                        _limitations |= WallpaperSceneLimitations.Budget;
                        if (pass is WallpaperGodRays) continue; // Cheaper following effects may still fit.
                        // An omitted opacity mask would expose a full foreground image over earlier layers.
                        int remaining = index;
                        foreach (var tail in effects.EnumerateArray())
                        {
                            if (remaining-- > 0) continue;
                            cancellation.ThrowIfCancellationRequested();
                            if (Text(tail, "file") == "effects/opacity/effect.json" &&
                                Value(Field(tail, "visible")).ValueKind != JsonValueKind.False) return null;
                        }
                        break;
                    }
                    if (needsTarget) _scratch.Add(key);
                    if (pass is WallpaperGodRays)
                    {
                        _scratch.Add((halfWidth, halfHeight, 2));
                        _scratch.Add((halfWidth, halfHeight, 3));
                    }
                    _scratchPixels -= scratch;
                    _remainingPasses -= draws;
                    _passPixels -= work;
                    _compositePixels -= composite;
                    _raySamples -= (int)samples;
                    passes.Add(pass);
                }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException)
                {
                    _limitations |= WallpaperSceneLimitations.MissingAsset;
                    if (Text(effect, "file") == "effects/opacity/effect.json") return null;
                }
            }
            return [.. passes];
        }

        private static bool SupportedBlend(int mode) => mode is 0 or 1 or 2 or 6 or 7 or 9 or 11 or 22 or >= 26 and <= 32;

        private static bool FoldOpacity(List<WallpaperPass> passes, WallpaperOpacity current)
        {
            if (current.Script != null || passes.Count > 0 && passes[^1] is WallpaperOpacity { Script: not null }) return false;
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

        private WallpaperPass? ReadPass(JsonElement effect)
        {
            var passes = Field(effect, "passes");
            if (passes.ValueKind != JsonValueKind.Array) return null;
            if (Text(effect, "file") == "effects/godrays/effect.json")
                return passes.GetArrayLength() == 5 ? ReadRays(passes) : null;
            if (passes.GetArrayLength() != 1) return null;
            var pass = passes[0];
            var textures = Field(pass, "textures");
            var values = Field(pass, "constantshadervalues");
            var combos = Field(pass, "combos");
            if (values.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in values.EnumerateObject())
                {
                    if (Field(property.Value, "animation").ValueKind != JsonValueKind.Undefined)
                        _limitations |= WallpaperSceneLimitations.Timeline;
                }
            }
            if (Number(Field(combos, "AUDIOPROCESSING")) != 0 || Number(Field(combos, "PERSPECTIVE")) != 0) return null;
            switch (Text(effect, "file"))
            {
                case "effects/opacity/effect.json":
                    var alpha = Field(values, "alpha");
                    double multiplier = Math.Clamp(Param(values, "alpha", 1), 0, 1);
                    var track = ReadAnimation(alpha, "c0", multiplier, 1, 0, opacity: true);
                    var script = Bind(alpha, WallpaperField.Opacity);
                    return new WallpaperOpacity(Mask(textures, 1), track == null && script == null ? multiplier : 1, track)
                    {
                        Script = script
                    };
                case "effects/tint/effect.json":
                    int mode = (int)Number(Field(combos, "BLENDMODE"), 30);
                    if (!SupportedBlend(mode)) return null;
                    var tint = Field(values, "color").ValueKind == JsonValueKind.Undefined &&
                        Field(values, "ui_editor_properties_color").ValueKind == JsonValueKind.Undefined
                        ? Vector3.UnitX : Color(values, "color", "ui_editor_properties_color");
                    return new WallpaperTint(Mask(textures, 1), tint, Math.Clamp(Param(values, "alpha", 1), 0, 1), mode);
                case "effects/iris/effect.json":
                    if (Number(Field(combos, "BACKGROUND")) != 0) return null;
                    return new WallpaperIris(Mask(textures, 1), Param(values, "speed", 1), Param(values, "phase", 0),
                        Pair(values, "scale", Vector2.One), Math.Clamp(Param(values, "rough", .2), .001, 1),
                        Param(values, "noiseamount", .5));
                case "effects/waterflow/effect.json":
                    return new WallpaperFlow(Mask(textures, 1) ?? throw new InvalidDataException(),
                        Param(values, "speed", 1), Param(values, "strength", 1),
                        Param(values, "phasescale", Param(values, "phase_scale", 2)),
                        Math.Clamp(Param(values, "feather", .4), .001, .5))
                    {
                        TimeOffset = Mask(textures, 2) ?? throw new InvalidDataException()
                    };
                case "effects/waterripple/effect.json":
                    if (Number(Field(combos, "SPECULAR")) != 0) return null;
                    return new WallpaperRipple(Mask(textures, 1),
                        Param(values, "animationspeed", Param(values, "animation_speed", .15)),
                        Param(values, "ripplestrength", Param(values, "ripple_strength", .1)),
                        Param(values, "scale", Param(values, "ripple_scale", 1)), Param(values, "ratio", 1),
                        Param(values, "scrollspeed", Param(values, "scroll_speed", 0)),
                        Param(values, "scrolldirection", Param(values, "scroll_direction", 0)))
                    {
                        TimeOffset = Mask(textures, 2) ?? throw new InvalidDataException()
                    };
                case "effects/waterwaves/effect.json":
                    return new WallpaperWaves(Mask(textures, 1), Param(values, "direction", 0),
                        Param(values, "speed", 5), Param(values, "scale", 200),
                        Math.Clamp(Param(values, "strength", .1), 0, 1), Math.Clamp(Param(values, "exponent", 1), .01, 10))
                    {
                        StrengthScript = Bind(Field(values, "strength"), WallpaperField.WaveStrength),
                        TimeOffset = Mask(textures, 2),
                        Secondary = Number(Field(combos, "DUALWAVES")) == 1
                            ? new(Param(values, "direction2", 0), Param(values, "speed2", 3),
                                Param(values, "scale2", 66), Math.Clamp(Param(values, "exponent2", 1), .01, 10),
                                Param(values, "offset2", 0)) : null
                    };
                case "effects/foliagesway/effect.json":
                    if (Number(Field(combos, "MODE")) != 0 || Param(values, "ratio", .3) < .001) return null;
                    return new WallpaperFoliage(Mask(textures, 1), Param(values, "speeduv", 5),
                        Param(values, "strength", .4), Param(values, "scale", .05),
                        Param(values, "ratio", .3), Param(values, "scrolldirection", 0),
                        Param(values, "phase", .5), Math.Clamp(Param(values, "power", 1), .001, 10))
                    {
                        TimeOffset = Noise(textures, 2)
                    };
                case "effects/spin/effect.json":
                    bool ellipse = Number(Field(combos, "ELLIPTICAL"), 1) != 0;
                    if (Number(Field(combos, "NOISE")) != 0 || (ellipse && Param(values, "ratio", 1) < .001)) return null;
                    return new WallpaperSpin(Mask(textures, 1), Param(values, "speed", 1),
                        Param(values, "phase", 0), Pair(values, "center", new(.5f)), Param(values, "size", .1),
                        Math.Max(0, Param(values, "feather", .002)), ellipse ? Param(values, "ratio", 1) : 1,
                        ellipse ? Param(values, "angle", 0) : 0, Number(Field(combos, "REPEAT"), 1) != 0);
                case "effects/shake/effect.json":
                    var friction = Pair(values, "friction", Vector2.One);
                    if (friction.X <= 0 || friction.Y <= 0) return null;
                    return new WallpaperShake(Mask(textures, 1) ?? throw new InvalidDataException(), Param(values, "speed", 1),
                        Math.Clamp(Param(values, "strength", .1), 0, 1), friction, Bounds(values),
                        (int)Math.Clamp(Number(Field(combos, "DIRECTION")), 0, 2))
                    {
                        TimeOffset = Mask(textures, 2),
                        Noise = Number(Field(combos, "NOISE")) != 0,
                        OpacityMask = Mask(textures, 3)
                    };
                case "effects/pulse/effect.json":
                    double noise = Math.Max(0, Param(values, "noiseamount", Param(values, "noise_amount", 0)));
                    int pulseMode = (int)Number(Field(combos, "BLENDMODE"), 9);
                    if (!SupportedBlend(pulseMode)) return null;
                    return new WallpaperPulse(Mask(textures, 2), Param(values, "speed", Param(values, "pulse_speed", 3)),
                        Param(values, "phase", Param(values, "pulse_phase", 0)),
                        Math.Clamp(Param(values, "amount", Param(values, "pulse_amount", 1)), 0, 2),
                        Bounds(values), Math.Clamp(Param(values, "power", 1), .001, 4),
                        Color(values, "tintlow", "ui_editor_properties_tint_low"),
                        Color(values, "tinthigh", "ui_editor_properties_tint_high"),
                        Number(Field(combos, "PULSEALPHA")) == 1, Number(Field(combos, "PULSECOLOR"), 1) == 1)
                    {
                        Mode = pulseMode,
                        NoiseAmount = noise,
                        NoiseSpeed = Param(values, "noisespeed", Param(values, "noise_speed", .5)),
                        TimeOffset = noise > 0 ? Noise(textures, 1) : null
                    };
                default:
                    return null;
            }
        }

        private WallpaperGodRays? ReadRays(JsonElement passes)
        {
            foreach (var stage in passes.EnumerateArray())
            {
                var constants = Field(stage, "constantshadervalues");
                if (constants.ValueKind != JsonValueKind.Object) continue;
                foreach (var property in constants.EnumerateObject())
                {
                    if (Field(property.Value, "script").ValueKind != JsonValueKind.Undefined)
                        _limitations |= WallpaperSceneLimitations.Script;
                    if (Field(property.Value, "animation").ValueKind != JsonValueKind.Undefined)
                        _limitations |= WallpaperSceneLimitations.Timeline;
                }
            }
            var lights = Field(passes[0], "constantshadervalues");
            var textures = Field(passes[0], "textures");
            var cast = Field(passes[1], "constantshadervalues");
            var combine = Field(passes[4], "combos");
            int mode = (int)Number(Field(combine, "BLENDMODE"), 9);
            bool directional = Number(Field(Field(passes[1], "combos"), "CASTER")) == 1;
            bool noise = Number(Field(Field(passes[0], "combos"), "NOISE"), 1) != 0;
            int samples = Number(Field(Field(passes[1], "combos"), "SAMPLES")) == 1 ? 50 : 30;
            int kernelX = (int)Number(Field(Field(passes[2], "combos"), "KERNEL"), 1);
            int kernelY = (int)Number(Field(Field(passes[3], "combos"), "KERNEL"), 1);
            if (!SupportedBlend(mode) || Number(Field(combine, "COPYBG")) != 0 ||
                kernelX is < 0 or > 2 || kernelY is < 0 or > 2) return null;
            var (s, c) = Math.SinCos(Param(cast, "direction", Math.PI));
            Vector2 origin = directional ? new((float)(-.5 * s), (float)(.5 * c)) : Pair(cast, "center", new(.5f));
            var horizontal = Field(passes[2], "constantshadervalues");
            var vertical = Field(passes[3], "constantshadervalues");
            Vector2 blur = new(Pair(horizontal, "blurscale", Pair(horizontal, "blur_scale", Vector2.One)).X,
                Pair(vertical, "blurscale", Pair(vertical, "blur_scale", Vector2.One)).Y);
            return new WallpaperGodRays(Mask(textures, 1),
                noise ? Param(lights, "noisespeed", Param(lights, "noise_speed", .15)) : 0,
                Param(lights, "raythreshold", Param(lights, "ray_threshold", .5)),
                Param(lights, "noiseamount", Param(lights, "noise_amount", .4)),
                Math.Max(.001, Param(lights, "noisesmoothness", Param(lights, "noise_smoothness", .2))),
                Param(lights, "noisescale", Param(lights, "noise_scale", 3)), origin, directional,
                Param(cast, "raylength", Param(cast, "ray_length", .5)),
                Param(cast, "rayintensity", Param(cast, "ray_intensity", 1)),
                Color(cast, "color", "ui_editor_properties_color"), samples, blur, kernelX, kernelY, mode)
            {
                TimeOffset = noise ? Noise(textures, 2, "util/clouds_256") : null
            };
        }

        private WallpaperPixels Noise(JsonElement textures, int slot, string fallback = "util/noise") =>
            Mask(textures, slot) ?? StaticMap(fallback);

        private WallpaperPixels StaticMap(string key) =>
            MaterialTexture(key) is { Atlas: null, Stream: null } pixels ? pixels : throw new InvalidDataException();

        private WallpaperPixels? Mask(JsonElement textures, int slot)
        {
            if (textures.ValueKind != JsonValueKind.Array || textures.GetArrayLength() <= slot ||
                textures[slot].ValueKind == JsonValueKind.Null) return null;
            if (textures[slot].ValueKind != JsonValueKind.String) throw new InvalidDataException();
            string key = WallpaperScenePackage.Normalize(textures[slot].GetString()!);
            if (key == "util/white") return null; // Full coverage, or a full-turn phase equivalent to zero.
            return StaticMap(key);
        }

        private static Vector3 Color(JsonElement values, string key, string legacyKey)
        {
            var color = Vector(values, Field(values, key).ValueKind == JsonValueKind.Undefined ? legacyKey : key, 1);
            return new((float)color.X, (float)color.Y, (float)color.Z);
        }

        private static Vector2 Pair(JsonElement values, string key, Vector2 fallback)
        {
            if (Field(values, key).ValueKind == JsonValueKind.Undefined) key = "ui_editor_properties_" + key;
            if (Field(values, key).ValueKind == JsonValueKind.Undefined) return fallback;
            var pair = Vector(values, key);
            return new((float)pair.X, (float)pair.Y);
        }

        private static Vector2 Bounds(JsonElement values)
        {
            var bounds = Pair(values, "bounds", Vector2.UnitY);
            if (bounds.Y - bounds.X < 1e-6f) throw new InvalidDataException();
            return bounds;
        }

        private static double Param(JsonElement values, string key, double fallback)
        {
            var field = Field(values, key);
            if (field.ValueKind == JsonValueKind.Undefined) field = Field(values, "ui_editor_properties_" + key);
            return Math.Clamp(Number(field, fallback), -10000, 10000);
        }

        // Interpret numeric tracks only. Script, easing code and external shaders are never loaded.
        private WallpaperAnimation? ReadAnimation(JsonElement property, string channel, double baseline,
            double scale, double offset, bool opacity = false)
        {
            var animation = Field(property, "animation");
            var keys = Field(animation, channel);
            if (keys.ValueKind != JsonValueKind.Array || keys.GetArrayLength() is < 2 or > 512 ||
                keys.GetArrayLength() > _remainingFrames) return null;
            var options = Field(animation, "options");
            double fps = Number(Field(options, "fps"));
            double length = Number(Field(options, "length"));
            string mode = Text(options, "mode");
            if (fps is < .01 or > 1000 || length < 1 || length / fps > 86400 ||
                mode is not ("loop" or "mirror" or "single") || Enabled(options, "startpaused")) return null;
            if (Enabled(animation, "relative")) offset = baseline;
            List<WallpaperKeyframe> frames = new(keys.GetArrayLength());
            foreach (var key in keys.EnumerateArray())
            {
                double frame = Number(Field(key, "frame"), -1);
                if (frame < 0 || frame > length) continue;
                double value = Number(Field(key, "value"), double.NaN) * scale + offset;
                if (!(Math.Abs(value) <= 1_000_000)) return null;
                TimeSpan time = TimeSpan.FromSeconds(frame / fps);
                if (frames.Count > 0 && time <= frames[^1].Time) return null;
                frames.Add(new(time, opacity ? Math.Clamp(value, 0, 1) : value));
            }
            if (frames.Count < 2) return null;
            TimeSpan duration = TimeSpan.FromSeconds(length / fps);
            if (mode == "loop" && frames[^1].Time < duration && frames.Count < _remainingFrames &&
                Enabled(options, "wraploop")) frames.Add(new(duration, frames[0].Value));
            _remainingFrames -= frames.Count;
            return new(duration, mode != "single", mode == "mirror", [.. frames]);
        }
    }
}
