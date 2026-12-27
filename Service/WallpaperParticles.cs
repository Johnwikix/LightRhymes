using System;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private WallpaperParticle? ReadParticle(JsonElement item, bool dynamicRate = false, ChildLink? child = null,
            string? registeredPath = null)
        {
            string path = registeredPath ?? child?.Path ?? WallpaperScenePackage.Normalize(Text(item, "particle"));
            using var file = assets.ReadJson(path) ?? throw new InvalidDataException();
            var root = file.RootElement;
            var emitter = Field(root, "emitter");
            if (emitter.ValueKind != JsonValueKind.Array || emitter.GetArrayLength() != 1)
                throw new NotSupportedException();
            var source = emitter[0];
            bool box = Text(source, "name") switch
            {
                "boxrandom" => true,
                "sphererandom" => false,
                _ => throw new NotSupportedException()
            };
            if (Scalar(source, "controlpoint", 0) != 0 ||
                Scalar(source, "delay", 0) != 0 || Scalar(source, "cone", 0) != 0)
                throw new NotSupportedException();
            bool triggered = child != null && child.Trigger != ParticleTrigger.Static;
            float duration = Scalar(source, "duration", 0, 0, 600);
            float instantaneous = Scalar(source, "instantaneous", 0, 0, 100_000);
            if ((int)instantaneous != instantaneous)
                throw new NotSupportedException();

            var overrides = Field(item, "instanceoverride");
            if (!Empty(overrides))
            {
                if (overrides.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
                foreach (var field in overrides.EnumerateObject())
                {
                    if (field.Name is not ("id" or "size" or "count" or "lifetime" or "speed" or "rate" or
                        "alpha" or "colorn" or "color" or "brightness"))
                        _limitations |= WallpaperSceneLimitations.UnsupportedObject;
                    if (field.Name is not ("alpha" or "rate") && !Empty(Field(field.Value, "script")))
                        _limitations |= WallpaperSceneLimitations.Script;
                    if (!field.NameEquals("alpha") && !Empty(Field(field.Value, "animation")))
                        _limitations |= WallpaperSceneLimitations.Timeline;
                }
            }

            var flags = Scalar(root, "flags", 0);
            if (flags is < 0 or > 7 || (int)flags != flags) throw new NotSupportedException();
            var mode = Text(root, "animationmode") switch
            {
                "" => WallpaperParticleAnimation.Lifetime,
                "randomframe" => WallpaperParticleAnimation.RandomFrame,
                "sequence" => WallpaperParticleAnimation.Sequence,
                _ => throw new NotSupportedException()
            };
            // An omitted renderer is a screen-aligned sprite.
            var renderers = Field(root, "renderer");
            JsonElement renderer = default;
            if (!Empty(renderers))
            {
                if (renderers.ValueKind != JsonValueKind.Array || renderers.GetArrayLength() > 1)
                    throw new NotSupportedException();
                if (renderers.GetArrayLength() == 1) renderer = renderers[0];
            }
            string kind = Text(renderer, "name");
            bool rope = kind is "rope" or "ropetrail";
            float emitterFlags = Scalar(source, "flags", 0);
            if (emitterFlags != 0 && !(rope && emitterFlags == 2)) throw new NotSupportedException();
            float renderFlags = Scalar(renderer, "flags", 0);
            if (kind is not ("" or "sprite" or "spritetrail" or "rope" or "ropetrail") ||
                renderFlags is not (0 or 1)) throw new NotSupportedException();
            ParticleOrientation orientation = Text(renderer, "orientation") switch
            {
                "" or "screen" => ParticleOrientation.Screen,
                "upright" => ParticleOrientation.Upright,
                "fixed" => ParticleOrientation.Fixed,
                _ => throw new NotSupportedException()
            };
            var axis = orientation == ParticleOrientation.Screen ? Vector3.UnitY :
                ParticleVector(renderer, "axis", Vector3.UnitY);
            if (axis.LengthSquared() < 1e-10f) throw new InvalidDataException();

            float count = Scalar(root, "maxcount", float.NaN, 0, 1_000_000);
            float rate = Scalar(source, "rate", 10, 0, 100_000);
            var controls = ParticleControls(overrides);
            if (count < 1 || rate == 0 && instantaneous == 0 && !_queriesParticles) return null;
            if (rope && (triggered || instantaneous != 0 || duration != 0))
                throw new NotSupportedException();
            float speed = Multiplier(overrides, "speed");
            float lifetime = Multiplier(overrides, "lifetime");
            if (lifetime == 0 || controls.Size == 0 && !ParticleCanChange(item, "size")) return null;
            if (controls.Count == 0 && instantaneous == 0 && !dynamicRate && !_queriesParticles) return null;
            if (controls.Rate == 0 && !ParticleCanChange(item, "rate") && !_queriesParticles) return null;
            if (Scalar(source, "audioprocessingmode", 0) != 0)
                _limitations |= WallpaperSceneLimitations.UnsupportedObject;
            var material = ReadParticleMaterial(Text(root, "material"));
            if (material.Palette != null && (kind is not ("" or "sprite") || orientation != ParticleOrientation.Screen))
                throw new NotSupportedException();
            if (rope && (material.Pixels.Atlas != null || material.Refract || material.DepthTest || material.DepthWrite ||
                renderFlags != 0 || orientation != ParticleOrientation.Screen)) throw new NotSupportedException();
            float startTime = Scalar(root, "starttime", 0, 0, 600);
            var particle = new WallpaperParticle(material.Pixels, (int)count, rate,
                startTime, default, default, default, Vector2.One, Vector3.One, 0, 1)
            {
                Controls = controls,
                MaterialBrightness = material.Brightness,
                Map = material.Map,
                Palette = material.Palette,
                Additive = material.Additive,
                Refract = material.Refract,
                RefractAmount = material.Amount,
                Normal = material.Normal,
                NormalFormat = material.NormalFormat,
                DepthTest = material.DepthTest,
                DepthWrite = material.DepthWrite,
                CullBack = material.CullBack,
                Orientation = orientation,
                LockOrientation = renderFlags == 1,
                Axis = Vector3.Normalize(axis),
                Flags = (int)flags,
                Burst = (int)instantaneous,
                Duration = duration,
                EmitEveryFrame = emitterFlags == 2,
                Animation = mode,
                Rope = rope ? ReadRope(renderer, root, overrides) : null,
                SequenceMultiplier = Scalar(root, "sequencemultiplier", 1, 0, 100),
                TrailLength = kind == "spritetrail" ? Scalar(renderer, "length", .05f, 0, 100) : 0,
                TrailMaxLength = kind == "spritetrail" ? Scalar(renderer, "maxlength", 10, 0, 1000) : 0,
                Box = box,
                Origin = ParticleVector(source, "origin"),
                Directions = ParticleVector(source, "directions", new(1, 1, 0)),
                Sign = ParticleVector(source, "sign"),
                MinDistance = box ? ParticleVector(source, "distancemin") : new(Scalar(source, "distancemin", 0, 0)),
                MaxDistance = box ? ParticleVector(source, "distancemax", new(256, 256, 0))
                    : new(Scalar(source, "distancemax", 256, 0)),
                RadialSpeed = Pair(source, "speedmin", "speedmax", 0, 0) * speed
            };
            particle = ReadInitializers(root, particle, lifetime, speed);
            if (particle.Size.Y * controls.Size > 65536) throw new InvalidDataException();
            particle = ReadOperators(root, particle);
            // A long pre-roll can skip expired births only for an independent
            // constant-rate emitter. Keep the existing birth and substep limits.
            if (startTime > 120 && (child != null || registeredPath != null || !Empty(Field(root, "children")) ||
                dynamicRate || rope || particle.Lifetime.Y > 120 ||
                rate * controls.Count * startTime > ParticleBirthLimit(Math.Min((int)count, 2048))))
                throw new NotSupportedException();
            ReadChildLinks(path, Field(root, "children"));
            return particle;
        }

        private static bool Empty(JsonElement field) => field.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;

        private static float Scalar(JsonElement obj, string key, float fallback,
            float min = -100_000, float max = 100_000)
        {
            var field = Field(obj, key);
            double value = Empty(field) ? fallback : Number(field, double.NaN);
            if (!(value >= min && value <= max)) throw new InvalidDataException();
            return (float)value;
        }

        private static float Multiplier(JsonElement overrides, string key) => Scalar(overrides, key, 1, 0, 100);

        private static Vector2 Pair(JsonElement obj, string a, string b, float low, float high) =>
            new(Scalar(obj, a, low), Scalar(obj, b, high));

        private static Vector3 ParticleVector(JsonElement obj, string key, Vector3 fallback = default)
        {
            if (Empty(Field(obj, key))) return fallback;
            var (x, y, z) = Vector(obj, key);
            return new((float)x, (float)y, (float)z);
        }

        private static Vector3 ParticleColor(JsonElement obj, string key, int max)
        {
            var color = ParticleVector(obj, key, new(max));
            if (color.X < 0 || color.Y < 0 || color.Z < 0 || color.X > max || color.Y > max || color.Z > max)
                throw new InvalidDataException();
            return color / max;
        }
    }
}
