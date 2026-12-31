using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    internal static bool CanCropCapture(WallpaperPass pass)
    {
        if (pass is not WallpaperDialect { Samples: 1, TextureMask: 1, Visibility: null, NativeFallback: null,
            Mask: null, TimeOffset: null, TerminalMask: false, OpacityMask: null, LitInput: false,
            RepeatSource: false, Graph: { History: null, Feedback.Length: 0,
                Steps: [{ Inputs: [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }] }] } } shader)
            return false;
        var code = shader.Instructions;
        int read = Array.FindIndex(code, static op => op is { Op: WallpaperOpcode.Sample, Index: 0 });
        return read > 0 && (uint)code[read].A < read && code[code[read].A].Op == WallpaperOpcode.UV;
    }

    private sealed partial class Loader
    {
        private List<WallpaperObjectIr>? _projectedCaptures;
        private bool _retryingProjection;
        private bool _usingProjection;
        private bool _deferProjection;
        private bool _deferCrop;
        private int _captureAreaBudget;

        private int CaptureAreaBudget(List<WallpaperLayer> layers)
        {
            // Keep the old dynamic text sizes and their full per-frame sample
            // allowance. Probe a copy so the normal admission remains unchanged.
            if (!layers.Exists(static l => l.RasterizeText)) return _passPixels;
            var trial = new List<WallpaperLayer>(layers);
            ReserveDynamicText(trial);
            int spare = 0;
            if (FitsWithCandidate(trial, null))
                spare = trial.Exists(PreciseTextBlur) ? Math.Max(0, _passPixels - _raySamples) : _passPixels;
            FitsWithCandidate(layers, null);
            return spare;
        }

        // One direct sample of the local source can be evaluated from the
        // immediate FP16 snapshot. No shader-visible resource may reference
        // the temporary surface or use the result of another layer.
        private static WallpaperPass? InlineCapture(WallpaperPass pass)
        {
            if (pass is WallpaperBlend blend) return blend with { InlineCapture = true };
            if (pass is not WallpaperDialect shader || shader.Samples + 3 > WallpaperDialectHlsl.MaxSamples) return null;
            int source = -1;
            var ops = shader.Instructions;
            for (int i = 0; i < ops.Length; i++)
            {
                var op = ops[i];
                if (op.Op is WallpaperOpcode.Repeat or WallpaperOpcode.LinearGather or
                    WallpaperOpcode.KernelOffset or WallpaperOpcode.KernelSum or
                    WallpaperOpcode.TableOffset or WallpaperOpcode.TableSum or
                    WallpaperOpcode.Ddx or WallpaperOpcode.Ddy) return null;
                if (op is not { Op: WallpaperOpcode.Sample, Index: 0 }) continue;
                if (source >= 0 || (uint)op.A >= (uint)i || ops[op.A].Op != WallpaperOpcode.UV) return null;
                source = i;
            }
            if (source < 0) return null;
            var code = (WallpaperInstruction[])ops.Clone();
            code[source] = new(WallpaperOpcode.CapturedColor);
            return shader with { Instructions = code, Samples = WallpaperDialectHlsl.SampleCost(code) };
        }

        private static bool CanProjectCapture(WallpaperPass pass) =>
            pass is { Visibility: null, TerminalMask: false, OpacityMask: null,
                Graph: { Steps: [{ Inputs: [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }] }],
                    Feedback.Length: 0, History: null } } &&
            pass is WallpaperDialect { NativeFallback: null, LitInput: false, Mask: null, RepeatSource: false } or
                WallpaperBlend { Overlay: not null };

        private int ReleaseSnapshot(List<WallpaperLayer> layers, WallpaperObjectIr[] objects)
        {
            if (_remainingRefractions >= 2) return -1;
            for (int i = 0; i < layers.Count; i++)
                if (layers[i] is { Source: WallpaperLayerSource.Compose or WallpaperLayerSource.Fullscreen,
                    ReadBackdrop: false, ColorBlendMode: 0, MaterializeSource: true, Passes.Length: > 0,
                    Skin: null, Lighting: null, SourceIndex: >= 0 } layer && CanReadBackdrop(objects[layer.SourceIndex]))
                {
                    layers[i] = layer with { ReadBackdrop = true };
                    _remainingRefractions++;
                    return i;
                }
            return -1;
        }

        private bool CanReadBackdrop(WallpaperObjectIr node, bool blended = false, bool projected = false) =>
            node.Model is { Source: WallpaperLayerSource.Compose or WallpaperLayerSource.Fullscreen,
                Texture: null, ImageProgram: null, ImageDepth.Enabled: false } &&
            (Empty(Field(node.Instance, "copybackground")) || Enabled(node.Instance, "copybackground")) &&
            (blended || Number(Field(node.Instance, "colorBlendMode")) == 0) &&
            (Empty(Field(node.Instance, "parent")) || projected && node.ParentId.HasValue && GroupAncestor(node) == null) &&
            (node.Id is not int key || !_parentIds.Contains(key) ||
                _retryingExpanded && IndependentFullscreen(node, key));

        // A fullscreen post-process can also be a transform parent. Its
        // descendants still render independently in scene order. No child
        // may sample the transient source or require a shared group canvas.
        private bool IndependentFullscreen(WallpaperObjectIr node, int id) =>
            node.Model?.Source == WallpaperLayerSource.Fullscreen && !_exportRequests.Contains(id) &&
            Empty(Field(node.Instance, "children")) && GroupAncestor(node) == null;

        private bool UnfilteredComposition(WallpaperObjectIr node)
        {
            if (node.Model is not { Model.Origin: WallpaperAssetOrigin.Installation,
                    Material: { Origin: WallpaperAssetOrigin.Installation, Passes: [var pass] },
                    TextureBinding: null, ImageProgram: null, Issue: WallpaperSceneLimitations.None } ||
                pass.Shader is not ("passthrough" or "composelayer") ||
                assets.Contains($"shaders/{pass.Shader}.vert") || assets.Contains($"shaders/{pass.Shader}.frag"))
                return false;
            var item = node.Instance;
            foreach (var field in item.EnumerateObject())
            {
                switch (field.Name)
                {
                    case "image" or "id" or "name" or "parent" or "alignment" or "castshadow" or "solid" or
                        "disablepropagation" or "clampuvs" or "parallaxDepth" or "perspective" or "size" or
                        "origin" or "angles" or "scale" or "visible":
                        // Hierarchy, visibility and pointer controllers are bound independently.
                        continue;
                    // A saved-off stack is the same identity until a project
                    // property reload. Runtime visibility writers still need a gate.
                    case "effects" when field.Value.ValueKind == JsonValueKind.Array &&
                        field.Value.GetArrayLength() == node.Effects.Length &&
                        Array.TrueForAll(node.Effects, effect => !Switchable(effect) &&
                            Value(Field(effect.Instance, "visible")).ValueKind == JsonValueKind.False):
                    case "copybackground" when field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    case "colorBlendMode" or "brightness" when field.Value.ValueKind == JsonValueKind.Number:
                    case "alpha" or "color":
                        continue;
                    default:
                        return false;
                }
            }
            return true;
        }

        private bool IdentityComposition(JsonElement item) =>
            Number(Field(item, "colorBlendMode")) == 0 && Number(Field(item, "brightness"), 1) == 1 &&
            Field(item, "alpha").ValueKind is JsonValueKind.Number or JsonValueKind.Undefined &&
            Field(item, "color").ValueKind is JsonValueKind.String or JsonValueKind.Undefined &&
            Number(Field(item, "alpha"), 1) == 1 && Vector(item, "color", 1) == (1, 1, 1) &&
            !NeedsWriteSlot(item, Field(item, "color"), WallpaperField.Color) &&
            !NeedsWriteSlot(item, Field(item, "alpha"), WallpaperField.Alpha);

        private bool AdditionalComposition(WallpaperObjectIr node)
        {
            if (node.Model == null && Text(node.Instance, "shape") == "quad") return true;
            if (node.Model is not { Texture: null, Graph: not null } model) return false;
            if (model.Source != WallpaperLayerSource.Image && node.Effects is [var effect] &&
                Value(Field(effect.Instance, "visible")).ValueKind == JsonValueKind.False &&
                Switchable(effect)) return true;
            return model.Source switch
            {
                WallpaperLayerSource.Fullscreen => model.ImageProgram != null || !Enabled(node.Instance, "copybackground"),
                WallpaperLayerSource.Compose => Enabled(model.Model.Data, "projectlayer") ||
                    !Enabled(node.Instance, "copybackground") || Enabled(node.Instance, "perspective") ||
                    Number(Field(node.Instance, "colorBlendMode")) != 0 || node.Index == 0,
                WallpaperLayerSource.Image => !Empty(Field(node.Instance, "parent")) ||
                    Number(Field(node.Instance, "colorBlendMode")) != 0,
                _ => false
            };
        }

        private bool TryReadSolid(WallpaperObjectIr node, WallpaperScript[] bindings,
            WallpaperAnimation? fade, out WallpaperPass? mask, out bool rasterize)
        {
            mask = null;
            rasterize = false;
            var item = node.Instance;
            var instance = Field(item, "instance");
            if (!Empty(instance))
            {
                var textures = Field(instance, "textures");
                var combos = Field(instance, "combos");
                if (textures.ValueKind != JsonValueKind.Array || textures.GetArrayLength() != 1 ||
                    textures[0].ValueKind != JsonValueKind.String || textures[0].GetString() != "util/white" ||
                    !Empty(Field(instance, "usertextures")) && MediaInstance(node)?.Type != "user" ||
                    !Empty(Field(instance, "constantshadervalues")) ||
                    combos.ValueKind != JsonValueKind.Object || Number(Field(combos, "version")) != 2) return false;
                foreach (var combo in combos.EnumerateObject())
                    if (!combo.NameEquals("version")) return false;
            }
            // Only the built-in flat material has a uniform input. Custom
            // instance materials and geometry can instead be control layers.
            if (node.Model is not ({ Model.Origin: WallpaperAssetOrigin.Intrinsic } or
                { Material: { Origin: WallpaperAssetOrigin.Installation, Passes: [{ Shader: "flat" or
                    "genericimage2" or "genericimage4" }] }, Graph.Steps: [{ Shader: "flat" }] }) ||
                assets.Contains("shaders/flat.vert") || assets.Contains("shaders/flat.frag") ||
                !Empty(Field(item, "animationlayers"))) return false;
            if (node.Model.Material?.Passes is [{ Shader: var shader }] &&
                (assets.Contains($"shaders/{shader}.vert") || assets.Contains($"shaders/{shader}.frag"))) return false;
            if (PlainSolid(item) && !Array.Exists(node.Effects, Switchable)) return true;

            foreach (var field in item.EnumerateObject())
            {
                bool scripted = !Empty(Field(field.Value, "script"));
                bool animated = !Empty(Field(field.Value, "animation"));
                if (!scripted && !animated) continue;
                if (!scripted && field.NameEquals("alpha") && fade != null) continue;
                bool bound = false;
                foreach (var binding in bindings)
                {
                    if (!field.NameEquals(FieldName(binding.Field)) || scripted && !binding.HasSource ||
                        !_declarations.TryGetValue(binding, out var entry)) continue;
                    bound = !animated || entry.Tracks != null &&
                        Array.Exists(entry.Tracks, static track => track != null);
                    break;
                }
                if (!bound && (scripted || !StaticPausedLayerField(item, field))) return false;
            }

            // A uniform flat source is one white texel. A single opacity
            // operation samples its independent mask at the final layer UV,
            // so no image-sized intermediate or approximate bypass is needed.
            WallpaperEffectIr? opacity = null;
            foreach (var effect in node.Effects)
            {
                if (Switchable(effect))
                {
                    rasterize = true;
                    return true;
                }
                if (Value(Field(effect.Instance, "visible")).ValueKind == JsonValueKind.False) continue;
                if (opacity != null)
                {
                    rasterize = true;
                    return true;
                }
                opacity = ResolvePrograms(effect);
            }
            if (opacity == null) return true;
            if (opacity.Graph is not { CanLower: true, History: null, Feedback.Length: 0,
                    Steps: [{ Shader: "effects/opacity" } step] } graph ||
                !ExplicitMask(step, step.Shader) || UserTexture(step) != null || MappedValues(step) ||
                Animated(step.Material) || Animated(step.Override) ||
                step.DeclaredShader == null && CheckProgram(step, step.Shader, "effects/opacity/", mask: true)
                    != ShaderCompatibility.Installed)
            {
                rasterize = true;
                return true;
            }
            int operation = -1;
            if (ReadPass(opacity, ref operation, nativeOnly: true) is not WallpaperOpacity { Mask: not null } pass)
                return false;
            mask = pass with { Graph = graph };
            return true;
        }

        private bool StaticPausedLayerField(JsonElement item, JsonProperty field)
        {
            foreach (var candidate in LayerFields)
                if (field.NameEquals(FieldName(candidate)))
                    return !NeedsWriteSlot(item, field.Value, candidate) && TryPausedStart(field.Value, candidate,
                        WallpaperScript.InitialFor(field.Value, WallpaperField.Material), out _);
            return false;
        }

        // Direct effects get a planar quad whose local unit is the projection
        // height on BOTH axes. UVs are the authored points, not the unit square:
        // the shader applies its own inverse homography to these coordinates.
        private WallpaperLayer? ReadQuad(WallpaperObjectIr node, double height)
        {
            var item = node.Instance;
            var bindings = BindLayer(item, false);
            var pose = ReadPose(item, out _, dynamicVisibility:
                Array.Exists(bindings, static binding => binding.Field == WallpaperField.Visible));
            if (!AdmitPose(node, pose)) return null;
            if (node.Effects is not [{ Graph: { CanLower: true, History: null, Feedback.Length: 0,
                    Steps: [{ Kind: WallpaperOperationKind.Draw, Inputs: [{ Slot: 0, Resource: 0,
                        Kind: WallpaperInputKind.Resource }] } step] } graph } effect] ||
                Number(Field(item, "colorBlendMode")) != 0 || Enabled(item, "copybackground") ||
                new EffectInputs(step).Combo("DIRECTDRAW") != 1)
            {
                Report(node, WallpaperSceneLimitations.UnsupportedObject, "Unsupported direct quad.", skipped: true);
                return null;
            }
            bool hidden = Value(Field(effect.Instance, "visible")).ValueKind == JsonValueKind.False;
            var gate = Switchable(effect) ? BindEffectVisibility(effect, !hidden) : null;
            if (hidden && gate == null) return null;
            var inputs = new EffectInputs(step);
            var points = new Vector2[4];
            for (int i = 0; i < points.Length; i++)
            {
                var point = inputs.Constant("point" + i);
                var (x, y, _) = VectorValue(Value(point));
                if (Empty(point) || !Empty(Field(point, "animation")) || !Empty(Field(point, "script")) ||
                    !(Math.Abs(x) <= 32 && Math.Abs(y) <= 32)) throw new InvalidDataException();
                points[i] = new((float)x, (float)y);
            }
            // Reject folded geometry. One convex quad shades at most one
            // viewport, the amount reserved by the terminal sample budget.
            float winding = 0;
            for (int i = 0; i < 4; i++)
            {
                var a = points[(i + 1) & 3] - points[i];
                var b = points[(i + 2) & 3] - points[i];
                float cross = a.X * b.Y - a.Y * b.X;
                if (Math.Abs(cross) < 1e-7f || cross * winding < 0) throw new InvalidDataException();
                winding = cross;
            }
            int operation = -1;
            if (ReadPass(effect, ref operation, planOnly: true) is not WallpaperDialect shader ||
                Array.Exists(shader.Instructions, static op =>
                    op.Op == WallpaperOpcode.LinearGather ||
                    op.Index == 0 && op.Op is WallpaperOpcode.Sample or WallpaperOpcode.Resolution))
            {
                Report(node, WallpaperSceneLimitations.Effect, "Direct effect requires a self-contained shader.", skipped: true);
                return null;
            }
            shader = shader with { Graph = graph, Visibility = gate };
            if (!ReservePass(shader, 0, 1, 1, capture: false))
            {
                Report(node, WallpaperSceneLimitations.Budget, "Direct effect exceeds graph budget.", skipped: true);
                return null;
            }
            if (CompileDialect(effect, shader, operation) is not { } pass) return null;
            if (_solid == null)
            {
                var white = new WallpaperPixels(1, 1, [255, 255, 255, 255], false);
                if (!ReserveTexture(white)) return null;
                _solid = white;
            }
            var color = LayerVector(item, WallpaperField.Color, 1);
            float brightness = (float)Math.Clamp(Number(Field(item, "brightness"), 1), 0, 100);
            var alpha = Field(item, "alpha");
            double opacity = LayerAlpha(alpha);
            return new(_solid, pose.X, height - pose.Y, height * pose.ScaleX, height * pose.ScaleY,
                -pose.Angle * 180 / Math.PI, opacity)
            {
                Quad = points, SourceIndex = node.Index, SourceId = node.Id,
                Scripts = bindings, Passes = [pass], LocalSize = (height, height), Shear = pose.Shear,
                Tint = new Vector3((float)color.X, (float)color.Y, (float)color.Z) * brightness,
                Brightness = brightness, OpacityAnimation = ReadAnimation(alpha, "c0", opacity, 1, 0, opacity: true),
                Plane = new(Enabled(item, "perspective") ? _particleFocalScale : 0, pose.Z),
                ParallaxDepth = _parallax != null ? ReadDepth(item) : Vector2.Zero
            };
        }

        // A blend needs the color immediately below this layer, after the
        // previous model, particle or image draw. It shares the bounded FP16
        // snapshot with refraction. Never substitute a solid for a failed blend.
        private int LayerBlend(WallpaperObjectIr node, bool solid)
        {
            var field = Field(node.Instance, "colorBlendMode");
            double value = Number(field);
            if (value == 0 && Empty(Field(field, "script")) && Empty(Field(field, "animation"))) return 0;
            int mode = (int)value;
            if (mode != value || !SupportedBlend(mode) || !Empty(Field(field, "script")) ||
                !Empty(Field(field, "animation")))
            {
                Report(node, WallpaperSceneLimitations.Material, "Unsupported layer color blend.", skipped: solid);
                return -1;
            }
            if (_remainingRefractions <= 0)
            {
                Report(node, WallpaperSceneLimitations.Budget, "Layer blend snapshot limit exceeded.", skipped: solid);
                return -1;
            }
            _remainingRefractions--;
            return mode;
        }

        private void BindLayerBlends(WallpaperObjectIr[] objects, List<WallpaperLayer> layers)
        {
            // Give existing native captures priority. Both terminal pipelines
            // now read the same snapshot, including a shader's native fallback.
            for (int round = 0; round < 2; round++)
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (layer.SourceIndex < 0 || layer.Text != null || layer.Particle != null ||
                    layer.Source != WallpaperLayerSource.Image) continue;
                var node = objects[layer.SourceIndex];
                if (node.Model?.Texture == null || Number(Field(node.Instance, "colorBlendMode")) == 0)
                    continue;
                bool translated = layer.Passes is [.., WallpaperDialect or WallpaperSequence { Operators: [.., WallpaperDialect] }];
                if (translated != (round == 1)) continue;
                int mode = LayerBlend(node, solid: false);
                if (mode > 0) layers[i] = layer with { ColorBlendMode = mode };
            }
        }
    }
}
