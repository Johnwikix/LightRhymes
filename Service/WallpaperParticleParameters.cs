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

        private WallpaperParticle ReadOperators(JsonElement root, WallpaperParticle p, JsonElement overrides, float speed)
        {
            List<ParticleTurbulence>? noise = null;
            List<ParticleAttraction>? points = null;
            List<ParticlePathForce>? forces = null;
            var operators = Field(root, "operator");
            if (Empty(operators)) return p;
            if (operators.ValueKind != JsonValueKind.Array || operators.GetArrayLength() > 32)
                throw new NotSupportedException();
            // Preserve authored order: a force before movement acts on this step,
            // while a force following movement changes the next step's velocity.
            List<ParticleMotion> motion = [];
            bool movement = false;
            foreach (var item in operators.EnumerateArray())
            {
                string name = Text(item, "name").ToLowerInvariant();
                switch (name)
                {
                    case "vortex":
                        motion.RemoveAll(static command => command.Kind == ParticleMotionKind.Vortex);
                        p = p with { Vortex = ReadVortex(root, item) };
                        motion.Add(new(ParticleMotionKind.Vortex, ReadBlend(item)));
                        break;
                    case "movement" or "movementpath" when movement:
                        // The first translation operator owns integration, even
                        // if it has no gravity, or its current blend is zero.
                        break;
                    case "movement":
                    case "movementpath":
                        movement = true;
                        int flags = RopeCount(item, "flags", 0, 0, 3);
                        bool followPath = name == "movementpath";
                        p = p with
                        {
                            PathMotion = followPath ? ReadPathMotion(item, speed) : null,
                            Gravity = ParticleVector(item, "gravity"),
                            GravitySpeedLimit = Scalar(item, "gravityspeedlimit", 0, 0),
                            GravityWorldSpace = (flags & 1) != 0,
                            GravityOnlyWhenMoving = (flags & 2) != 0 || Enabled(item, "onlywhenmoving"),
                            Drag = Scalar(item, "drag", 0)
                        };
                        var blend = ReadBlend(item);
                        if (blend.HasValue && p.PathMotion?.EndBehavior == ParticlePathEnd.Delete)
                            throw new NotSupportedException();
                        motion.Add(new(followPath ? ParticleMotionKind.Path : ParticleMotionKind.Movement, blend));
                        break;
                    case "forcepath":
                        (forces ??= []).Add(new(PathInterval(item), Scalar(item, "strength", 10) * speed,
                            Scalar(item, "attraction", 10) * speed, Math.Max(0, Scalar(item, "damping", 0)),
                            Math.Max(0, Scalar(item, "radius", 0))));
                        motion.Add(new(ParticleMotionKind.PathForce, ReadBlend(item), forces.Count - 1));
                        break;
                    case "capvelocity":
                        motion.Add(new(ParticleMotionKind.CapVelocity, ReadBlend(item),
                            MaxSpeed: Scalar(item, "maxspeed", 100, 0)));
                        break;
                    case "angularmovement":
                        motion.RemoveAll(static command => command.Kind == ParticleMotionKind.Angular);
                        var torque = ParticleVector(item, "force");
                        p = p with
                        {
                            AngularForce = torque.Z,
                            TiltForce = new(torque.X, torque.Y),
                            AngularDrag = Scalar(item, "drag", 0)
                        };
                        motion.Add(new(ParticleMotionKind.Angular, ReadBlend(item)));
                        break;
                    case "alphafade":
                        p = p with
                        {
                            FadeIn = Scalar(item, "fadeintime", .5f, 0, 1),
                            FadeOut = Scalar(item, "fadeouttime", .5f, 0, 1),
                            FadeBlend = ReadBlend(item)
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
                        motion.Add(new(ParticleMotionKind.Turbulence, ReadBlend(item), noise.Count - 1));
                        break;
                    case "controlpointattract":
                        if (points?.Count >= 8) throw new NotSupportedException();
                        (points ??= []).Add(Attraction(root, item, overrides));
                        motion.Add(new(ParticleMotionKind.Attraction, ReadBlend(item), points.Count - 1));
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
                                ParticleColor(item, "startvalue", 1), ParticleColor(item, "endvalue", 1), ReadBlend(item))
                        };
                        break;
                    default: throw new NotSupportedException();
                }
            }
            if (!movement)
            {
                motion.RemoveAll(static command => command.Kind is not (ParticleMotionKind.Angular or ParticleMotionKind.PathForce));
                p = p with
                {
                    Vortex = null,
                    OscillatePosition = p.OscillatePosition is { OnlyWhenMoving: true } ? null : p.OscillatePosition
                };
                points = null;
                noise = null;
            }
            if (motion.Count > 0) p = p with { Motion = [.. motion] };
            if (forces != null) p = p with { PathForces = [.. forces] };
            if (noise != null) p = p with { Turbulence = [.. noise] };
            if (points != null)
                p = p with { Attractions = [.. points], UsesCursor = points.Exists(static point => point.Cursor) };
            return p;
        }

        private static ParticleBlend? ReadBlend(JsonElement item)
        {
            var blend = new ParticleBlend(Scalar(item, "blendinstart", 0, 0, 1),
                Scalar(item, "blendinend", 0, 0, 1), Scalar(item, "blendoutstart", 1, 0, 1),
                Scalar(item, "blendoutend", 1, 0, 1));
            return blend == new ParticleBlend(0, 0, 1, 1) ? null : blend;
        }

        private static ParticleCurve Curve(JsonElement item) =>
            new(Scalar(item, "starttime", 0), Scalar(item, "endtime", 1),
                Scalar(item, "startvalue", 1, 0, 100), Scalar(item, "endvalue", 0, 0, 100), ReadBlend(item));

        private static ParticleOscillation Oscillation(JsonElement item, float frequency, float low, float high) =>
            new(Pair(item, "frequencymin", "frequencymax", 1, frequency),
                Pair(item, "scalemin", "scalemax", low, high), Pair(item, "phasemin", "phasemax", 0, MathF.Tau),
                ParticleVector(item, "mask", new(1, 1, 0)), ReadBlend(item), Enabled(item, "onlywhenmoving"));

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
