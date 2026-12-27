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
                WallpaperLayerSource.Image => !Empty(Field(node.Instance, "parent")) ||
                    Number(Field(node.Instance, "colorBlendMode")) != 0,
                _ => false
            };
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
            var color = Vector(item, "color", 1);
            float brightness = (float)Math.Clamp(Number(Field(item, "brightness"), 1), 0, 100);
            var alpha = Field(item, "alpha");
            double opacity = Math.Clamp(Number(alpha, 1), 0, 1);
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
            if (value == 0) return 0;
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
            // Resolve the final shader first. A custom terminal writes directly
            // to the scene with its own root signature and cannot read this SRV.
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (layer.SourceIndex < 0 || layer.Text != null || layer.Particle != null ||
                    layer.Source != WallpaperLayerSource.Image) continue;
                var node = objects[layer.SourceIndex];
                if (node.Model?.Texture == null || Number(Field(node.Instance, "colorBlendMode")) == 0)
                    continue;
                if (layer.Passes is [.., WallpaperDialect or WallpaperSequence { Operators: [.., WallpaperDialect] }])
                {
                    Report(node, WallpaperSceneLimitations.Material, "Custom terminal does not support layer blending.");
                    continue;
                }
                int mode = LayerBlend(node, solid: false);
                if (mode > 0) layers[i] = layer with { ColorBlendMode = mode };
            }
        }
    }
}
