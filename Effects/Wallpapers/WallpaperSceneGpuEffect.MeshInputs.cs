using System;
using System.Collections.Generic;
using System.Numerics;
using WinExSpectrumTest.Service;
using SpatialField = WinExSpectrumTest.Service.WallpaperSpatialField;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed partial class MeshRenderer
    {
        private List<(int Index, WallpaperLight Light)>? _lights;
        private List<Change>? _changes;

        // Draws of one animated instance are adjacent in this private list even
        // if transparency sorting changes their submission order each frame.
        private sealed class Instance(WallpaperScriptPose? pose, WallpaperSpatialInput? perspective,
            Matrix4x4 initial, bool initialPerspective)
        {
            internal Matrix4x4 World = initial;
            internal Matrix4x4 Normals;
            internal bool Hidden, Perspective, Negative;

            internal void Update(WallpaperScriptPlayer? scripts, double seconds)
            {
                Perspective = perspective == null ? initialPerspective : perspective.Read(scripts, seconds).X != 0;
                if (pose != null)
                {
                    var placement = pose.Evaluate(scripts, seconds);
                    Hidden = !placement.Visible || placement.Collapsed;
                    if (Hidden) return;
                    World = placement.World;
                }
                if (!Bounded(World) || !Matrix4x4.Invert(World, out var inverse) || !Bounded(inverse))
                {
                    Hidden = true;
                    return;
                }
                Normals = Matrix4x4.Transpose(inverse);
                Negative = World.GetDeterminant() < 0;
            }
        }

        private sealed record Change(Instance? Instance, Draw Draw, Model Initial,
            WallpaperSpatialInput[] Inputs, Vector3 LocalCenter, int Offset);

        private static bool Bounded(in Matrix4x4 matrix)
        {
            static bool Finite(float x, float y, float z) =>
                MathF.Abs(x) <= 1e8f && MathF.Abs(y) <= 1e8f && MathF.Abs(z) <= 1e8f;
            return Finite(matrix.M11, matrix.M12, matrix.M13) && Finite(matrix.M21, matrix.M22, matrix.M23) &&
                Finite(matrix.M31, matrix.M32, matrix.M33) && Finite(matrix.M41, matrix.M42, matrix.M43);
        }

        // Called after the host has completed the preceding submission. These
        // views read the same applied scene script frame as the image layers.
        private void UpdateSceneInputs(WallpaperScriptPlayer? scripts, double seconds, in WallpaperSceneCamera camera)
        {
            if (_lights != null)
                foreach (var (index, source) in _lights) UpdateLight(index, source, scripts, seconds);
            if (_changes == null) return;
            Instance? previous = null;
            foreach (var change in _changes)
            {
                var draw = change.Draw;
                // A discarded submission has no completion callback. Never
                // consume an old query when the next frame hides this draw.
                if (draw.Sprite != null) draw.Sprite.Pending = false;
                var model = change.Initial;
                if (change.Instance is { } instance)
                {
                    if (instance != previous)
                    {
                        instance.Update(scripts, seconds);
                        previous = instance;
                    }
                    draw.Hidden = instance.Hidden;
                    if (instance.Hidden) continue;
                    draw.Perspective = instance.Perspective;
                    draw.World = instance.World;
                    draw.Center = Vector3.Transform(change.LocalCenter, instance.World);
                    draw.Reverse = instance.Negative != (model.DeterminantSign < 0);
                    model.DeterminantSign = instance.Negative ? -1 : 1;
                    model.World = instance.World;
                    model.NormalMatrix = instance.Normals;
                }
                foreach (var input in change.Inputs)
                    UpdateParameter(ref model, input.Field, input.Read(scripts, seconds));
                if (draw.ShadowCoverage != null) draw.Shadow = ProjectionMode(model);
                if (draw.Sprite != null) UpdateBillboard(draw, draw.Sprite, camera, ref model);
                *(Model*)(_mapped + change.Offset) = model;
            }
        }

        private static Vector3 Color(Vector4 value) =>
            Vector3.Clamp(new(value.X, value.Y, value.Z), Vector3.Zero, new(64));

        private static void UpdateParameter(ref Model model, SpatialField key, Vector4 value)
        {
            float unit = Math.Clamp(value.X, 0, 1);
            float amount = Math.Clamp(value.X, 0, 64);
            switch (key)
            {
                case SpatialField.Color: model.Tint = new(Color(value), model.Tint.W); break;
                case SpatialField.Alpha: model.Tint.W = unit; break;
                case SpatialField.Brightness: model.Surface.W = amount; break;
                case SpatialField.Metallic: model.Surface.X = unit; break;
                case SpatialField.Roughness: model.Surface.Y = unit; break;
                case SpatialField.Light: model.Surface.Z = amount; break;
                case SpatialField.Reflectivity: model.Specular.W = amount; break;
                case SpatialField.AlphaCutoff: model.Cutoff = unit; break;
                case SpatialField.UvScrollSpeed:
                    model.RimScroll.Z = Math.Clamp(value.X, -4096, 4096);
                    model.RimScroll.W = Math.Clamp(value.Y, -4096, 4096);
                    break;
                case SpatialField.SpecularTint: model.Specular = new(Color(value), model.Specular.W); break;
                case SpatialField.TintFront: model.FrontTint = new(Color(value), model.FrontTint.W); break;
                case SpatialField.TintBack: model.BackTint = new(Color(value), model.BackTint.W); break;
                case SpatialField.TintPigmentation: model.BackTint.W = unit; break;
                case SpatialField.TintExponent: model.FrontTint.W = Math.Clamp(value.X, .01f, 128); break;
                case SpatialField.EmissiveColor: model.Emissive = new(Color(value), model.Emissive.W); break;
                case SpatialField.EmissiveBrightness: model.Emissive.W = amount; break;
                case SpatialField.RimAmount: model.RimScroll.X = amount; break;
                case SpatialField.RimExponent: model.RimScroll.Y = Math.Clamp(value.X, .01f, 128); break;
            }
        }

        private void UpdateLight(int index, WallpaperLight source, WallpaperScriptPlayer? scripts, double seconds)
        {
            var position = source.Position;
            var direction = source.Direction;
            var world = source.World;
            // Point lights consume position only, tubes use both endpoints.
            // A collapsed axis extinguishes a spot or directional light only
            // when its transformed forward vector no longer has a direction.
            bool oriented = source.Kind is WallpaperLightKind.Spot or WallpaperLightKind.Directional;
            bool visible = !oriented || direction.LengthSquared() > 1e-12f;
            if (source.Pose is { } pose)
            {
                var placement = pose.Evaluate(scripts, seconds);
                var matrix = placement.World;
                var axis = Vector3.TransformNormal(source.LocalDirection, matrix);
                visible = placement.Visible && Bounded(matrix) && (!oriented || axis.LengthSquared() > 1e-12f);
                if (visible)
                {
                    world = matrix;
                    if (oriented) direction = Vector3.Normalize(axis);
                    position = matrix.Translation;
                }
            }
            var color = source.Color;
            var tubeEnd = source.TubeEnd;
            var cascades = source.Cascades;
            float size = source.SourceSize;
            float radius = source.Radius, intensity = source.Intensity, exponent = source.Exponent;
            float inner = source.InnerCone, outer = source.OuterCone;
            var volume = source.Volume.GetValueOrDefault();
            bool cookie = source.UseCookie;
            foreach (var input in source.Inputs)
            {
                var value = input.Read(scripts, seconds);
                switch (input.Field)
                {
                    case SpatialField.Color: color = Color(value); break;
                    case SpatialField.Intensity: intensity = Math.Clamp(value.X, 0, 10000); break;
                    case SpatialField.Radius: radius = Math.Clamp(value.X, .001f, 1e7f); break;
                    case SpatialField.Exponent: exponent = Math.Clamp(value.X, 0, 128); break;
                    case SpatialField.InnerCone: inner = Cosine(value.X); break;
                    case SpatialField.OuterCone: outer = Cosine(value.X); break;
                    case SpatialField.CastVolume: volume = volume with { Enabled = value.X != 0 }; break;
                    case SpatialField.UseCookie: cookie = value.X != 0; break;
                    case SpatialField.VolumeDensity: volume = volume with { Density = Math.Clamp(value.X, 0, 10000) }; break;
                    case SpatialField.VolumeScattering: volume = volume with { Scattering = Math.Clamp(value.X, 0, 10000) }; break;
                    case SpatialField.VolumeExponent: volume = volume with { Exponent = Math.Clamp(value.X, 0, 128) }; break;
                    case SpatialField.VolumeDistance: volume = volume with { Distance = Math.Clamp(value.X, 0, 1e7f) }; break;
                    case SpatialField.LightSourceSize: size = Math.Clamp(value.X, 0, 1e7f); break;
                    case SpatialField.Cascade0: cascades.X = Math.Clamp(value.X, 0, 1e7f); break;
                    case SpatialField.Cascade1: cascades.Y = Math.Clamp(value.X, 0, 1e7f); break;
                    case SpatialField.Cascade2: cascades.Z = Math.Clamp(value.X, 0, 1e7f); break;
                    case SpatialField.TubeEnd:
                        tubeEnd = Vector3.Clamp(new(value.X, value.Y, value.Z), new(-1e7f), new(1e7f));
                        break;
                }
            }
            if (source.Kind == WallpaperLightKind.Tube) direction = Vector3.Transform(tubeEnd, world);
            bool shadow = source.ShadowInput == null ? source.CastShadow : source.ShadowInput.Read(scripts, seconds).X != 0;
            bool lit = visible && intensity > 0 && color != Vector3.Zero;
            UpdateCookie(index, source, lit && cookie, shadow, direction, world, outer, radius, size);
            if (source.Volume != null)
            {
                bool active = lit && volume.Enabled && volume.Density > 0 && volume.Scattering > 0 &&
                    (source.Kind != WallpaperLightKind.Spot || outer is > 0 and < 1) &&
                    (source.Kind != WallpaperLightKind.Directional || volume.Distance > 0);
                uint mask = 1u << index;
                VolumeMask = active ? VolumeMask | mask : VolumeMask & ~mask;
                ((Vector4*)_mapped)[73 + index] = active
                    ? new(volume.Density, volume.Scattering, volume.Exponent, volume.Distance) : default;
            }
            _shadows?.UpdateLight(index, position, direction, world, outer, radius, size, cascades, lit && shadow);
            for (int view = 0; view < CameraCount; view++)
            {
                var light = (Vector4*)(_mapped + view * CameraBytes) + 8 + 4 * index;
                light[0] = new(position, (float)source.Kind);
                light[1] = new(visible ? color * intensity : Vector3.Zero, radius);
                light[2] = new(direction, exponent);
                light[3] = new(Math.Max(inner, outer), outer, 0, 0);
            }

            static float Cosine(float degrees) => MathF.Cos(Math.Clamp(degrees, 0, 179.9f) * (MathF.PI / 180));
        }
    }
}
