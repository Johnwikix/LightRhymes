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
        private WallpaperParticle ReadInitializers(JsonElement root, WallpaperParticle particle,
            float lifetime, float speed)
        {
            var initializers = Field(root, "initializer");
            if (initializers.ValueKind != JsonValueKind.Array || initializers.GetArrayLength() is < 2 or > 32)
                throw new NotSupportedException();
            foreach (var field in initializers.EnumerateArray())
            {
                float exponent = Scalar(field, "exponent", 1, .001f, 4096);
                switch (Text(field, "name"))
                {
                    case "mapsequencebetweencontrolpoints" when particle.Rope != null:
                        break; // ReadRope binds both control points.
                    case "lifetimerandom":
                        particle = particle with
                        {
                            Lifetime = PositiveRange(field, lifetime, 1e14f),
                            LifetimeExponent = exponent
                        };
                        break;
                    case "sizerandom":
                        particle = particle with { Size = PositiveRange(field, 1, 65536), SizeExponent = exponent };
                        break;
                    case "rotationrandom":
                        particle = particle with
                        {
                            Rotation = AngularRange(field, 0, MathF.Tau, out var lower, out var upper),
                            TiltMin = lower,
                            TiltMax = upper
                        };
                        break;
                    case "angularvelocityrandom":
                        particle = particle with
                        {
                            AngularVelocity = AngularRange(field, -1, 1, out var slow, out var fast),
                            SpinMin = slow,
                            SpinMax = fast
                        };
                        break;
                    case "alpharandom":
                        particle = particle with
                        {
                            Alpha = new(Scalar(field, "min", .05f, 0, 1), Scalar(field, "max", 1, 0, 1))
                        };
                        break;
                    case "colorrandom":
                        particle = particle with
                        {
                            Color = ParticleColor(field, "min", 255),
                            ColorMax = ParticleColor(field, "max", 255)
                        };
                        break;
                    case "velocityrandom":
                        particle = particle with
                        {
                            VelocityExponent = exponent,
                            VelocityMin = ParticleVector(field, "min", new(-32, -32, 0)) * speed,
                            VelocityMax = ParticleVector(field, "max", new(32, 32, 0)) * speed
                        };
                        break;
                    case "turbulentvelocityrandom":
                        var forward = ParticleVector(field, "forward", Vector3.UnitY);
                        var axis = ParticleVector(field, "right", Vector3.UnitZ);
                        if (forward.LengthSquared() < 1e-10f || axis.LengthSquared() < 1e-10f)
                            throw new InvalidDataException();
                        particle = particle with
                        {
                            WindForward = Vector3.Normalize(forward),
                            WindAxis = Vector3.Normalize(axis),
                            TurbulentVelocity = Turbulence(field, true, speed)
                        };
                        break;
                    default: throw new NotSupportedException();
                }
            }
            if (particle.Lifetime.Y <= 0 || particle.Size.Y <= 0) throw new InvalidDataException();
            return particle;
        }

        private static Vector2 PositiveRange(JsonElement item, float factor, float limit)
        {
            float min = Scalar(item, "min", float.NaN, 0, limit) * factor;
            float max = Scalar(item, "max", float.NaN, 0, limit) * factor;
            if (Math.Max(min, max) > limit) throw new InvalidDataException();
            return new(Math.Min(min, max), Math.Max(min, max));
        }

        private static Vector2 AngularRange(JsonElement item, float min, float max, out Vector2 lower, out Vector2 upper)
        {
            Vector3 ReadAngle(string key, float fallback)
            {
                var field = Field(item, key);
                return Empty(field) || Value(field).ValueKind == JsonValueKind.Number
                    ? new(0, 0, Scalar(item, key, fallback)) : ParticleVector(item, key);
            }
            var from = ReadAngle("min", min);
            var to = ReadAngle("max", max);
            lower = new(from.X, from.Y);
            upper = new(to.X, to.Y);
            return new(from.Z, to.Z);
        }

        private WallpaperParticle ReadOperators(JsonElement root, WallpaperParticle p, JsonElement overrides)
        {
            List<ParticleTurbulence>? noise = null;
            List<ParticleAttraction>? points = null;
            var operators = Field(root, "operator");
            if (operators.ValueKind != JsonValueKind.Array || operators.GetArrayLength() > 32)
                throw new NotSupportedException();
            foreach (var item in operators.EnumerateArray())
            {
                switch (Text(item, "name"))
                {
                    case "vortex":
                        p = p with { Vortex = ReadVortex(root, item) };
                        break;
                    case "movement":
                        p = p with { Gravity = ParticleVector(item, "gravity"), Drag = Scalar(item, "drag", 0, 0) };
                        break;
                    case "angularmovement":
                        var torque = ParticleVector(item, "force");
                        p = p with
                        {
                            AngularForce = torque.Z,
                            TiltForce = new(torque.X, torque.Y),
                            AngularDrag = Scalar(item, "drag", 0, 0)
                        };
                        break;
                    case "alphafade":
                        p = p with
                        {
                            FadeIn = Scalar(item, "fadeintime", .5f, 0, 1),
                            FadeOut = Scalar(item, "fadeouttime", .5f, 0, 1)
                        };
                        break;
                    case "oscillateposition":
                        p = p with { OscillatePosition = Oscillation(item, 5, 0, _cameraTrack == null ? 10 : .5f) };
                        break;
                    case "oscillatealpha":
                        p = p with { OscillateAlpha = Oscillation(item, 10, 0, 1) };
                        break;
                    case "oscillatesize":
                        p = p with { OscillateSize = Oscillation(item, 10, .8f, 1.2f) };
                        break;
                    case "turbulence":
                        if (noise?.Count >= 2) throw new NotSupportedException();
                        (noise ??= []).Add(Turbulence(item, false, 1));
                        break;
                    case "controlpointattract":
                        if (points?.Count >= 8) throw new NotSupportedException();
                        (points ??= []).Add(Attraction(root, item, overrides));
                        break;
                    case "sizechange" when p.SizeChange == null:
                        p = p with { SizeChange = Curve(item) };
                        break;
                    case "sizechange" when p.SecondSizeChange == null:
                        p = p with { SecondSizeChange = Curve(item) };
                        break;
                    case "alphachange":
                        p = p with { AlphaChange = Curve(item) };
                        break;
                    case "colorchange":
                        p = p with
                        {
                            ColorChange = new(Scalar(item, "starttime", 0), Scalar(item, "endtime", 1),
                                ParticleColor(item, "startvalue", 1), ParticleColor(item, "endvalue", 1))
                        };
                        break;
                    default: throw new NotSupportedException();
                }
            }
            if (noise != null) p = p with { Turbulence = [.. noise] };
            if (points != null)
                p = p with { Attractions = [.. points], UsesCursor = points.Exists(static point => point.Cursor) };
            return p;
        }

        private static ParticleCurve Curve(JsonElement item) =>
            new(Scalar(item, "starttime", 0), Scalar(item, "endtime", 1),
                Scalar(item, "startvalue", 1, 0, 100), Scalar(item, "endvalue", 0, 0, 100));

        private static ParticleOscillation Oscillation(JsonElement item, float frequency, float low, float high) =>
            new(Pair(item, "frequencymin", "frequencymax", 1, frequency),
                Pair(item, "scalemin", "scalemax", low, high), Pair(item, "phasemin", "phasemax", 0, MathF.Tau),
                ParticleVector(item, "mask", new(1, 1, 0)));

        private ParticleAudio ReadParticleAudio(JsonElement item)
        {
            float mode = Scalar(item, "audioprocessingmode", 0);
            if (mode == 0) return default;
            if (mode is not (1 or 2 or 3))
            {
                _limitations |= WallpaperSceneLimitations.UnsupportedObject;
                return default;
            }
            int first = Math.Min(15, RopeCount(item, "audioprocessingfrequencystart", 0, 0, int.MaxValue));
            int last = Math.Min(15, RopeCount(item, "audioprocessingfrequencyend", 1, 0, int.MaxValue));
            var range = ParticleVector(item, "audioprocessingbounds", new(.8f, 1, 0));
            if (range.X is < 0 or > 1 || range.Y is < 0 or > 1) throw new NotSupportedException();
            return new(Math.Min(first, last), Math.Max(first, last), range.X, range.Y,
                Scalar(item, "audioprocessingexponent", 2, .001f, 100), (int)mode);
        }

        private ParticleTurbulence Turbulence(JsonElement item, bool initializer, float speed)
        {
            return new(Pair(item, "speedmin", "speedmax", initializer ? 100 : 500, initializer ? 250 : 1000) * speed,
                Pair(item, "phasemin", "phasemax", 0, initializer ? .1f : 0),
                Scalar(item, "scale", initializer ? 1 : .01f), Scalar(item, "timescale", initializer ? 1 : 20),
                Scalar(item, "offset", 0), ParticleVector(item, "mask", new(1, 1, 0)), ReadParticleAudio(item));
        }

        private static ParticleAttraction Attraction(JsonElement root, JsonElement item, JsonElement overrides)
        {
            var points = Field(root, "controlpoint");
            var index = Scalar(item, "controlpoint", 0, 0, 7);
            if (points.ValueKind != JsonValueKind.Array || index >= points.GetArrayLength() || (int)index != index)
                throw new NotSupportedException();
            var point = points[(int)index];
            float flags = Scalar(point, "flags", 0);
            if (flags is not (0 or 1 or 2 or 3)) throw new NotSupportedException();
            bool cursor = ((int)flags & 1) != 0;
            string key = "controlpoint" + (int)index;
            Vector3? world = cursor || Empty(Field(overrides, key)) ? null : ParticleVector(overrides, key);
            Vector3 offset = world.HasValue ? Vector3.Zero : ParticleVector(point, "offset");
            return new(offset + ParticleVector(item, "origin"),
                Scalar(item, "scale", 512), Scalar(item, "threshold", 15, 0), cursor, world);
        }
    }
}
