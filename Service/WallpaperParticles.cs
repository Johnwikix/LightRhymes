using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    internal bool NeedsParticleAudio =>
        Array.Exists(Layers, static layer => layer.Particle?.NeedsAudio == true) ||
        DynamicPlan is { } plan && Array.Exists(plan.Templates, static item => item.Particle?.NeedsAudio == true);

    private sealed partial class Loader
    {
        private WallpaperObjectIr? _lastParticle;
        private bool _retryLastParticle;

        private readonly record struct ParticleRequest(WallpaperObjectIr Node, WallpaperParticle Original,
            int Requested, double Area, bool DynamicRate);
        private Dictionary<WallpaperParticle, ParticleRequest>? _particleRequests;
        private List<ParticleDemand>? _poolDemands;

        private void CheckParticleBirthBudget(WallpaperParticle particle, int maximum, bool dynamicRate)
        {
            if ((dynamicRate && particle.Count < maximum) ||
                (dynamicRate ? 1000 : particle.Controls.Count) * particle.Rate *
                    Math.Max(particle.StartTime, .25) > ParticleBirthLimit(particle.DrawCount))
                _limitations |= WallpaperSceneLimitations.Budget;
        }

        // Maximum quad area is a conservative first reservation, not a limit
        // on how many particles can be simulated. Reuse only slots left after
        // the children, templates and stationary bursts have been placed.
        private void CompleteParticlePools(List<WallpaperLayer> layers)
        {
            if (_particleRequests == null) return;
            List<(int Index, int Missing)> pending = new(_particleRequests.Count);
            for (int i = 0; i < layers.Count; i++)
            {
                if (layers[i].Particle is not { } p || !_particleRequests.TryGetValue(p, out var request)) continue;
                // Event instances reserve owner and history storage against
                // their parent's original pool. Static descendants are independent.
                if (i + 1 < layers.Count && HasParticleEvents(layers, i))
                {
                    ReportCapacity(p, request);
                    continue;
                }
                pending.Add((i, request.Requested - p.Count));
            }
            pending.Sort(static (a, b) => a.Missing != b.Missing
                ? a.Missing.CompareTo(b.Missing) : a.Index.CompareTo(b.Index));
            int remaining = pending.Count;
            foreach (var (index, missing) in pending)
            {
                var layer = layers[index];
                var p = layer.Particle!;
                var request = _particleRequests[p];
                int add = Math.Min(missing, _remainingParticles / remaining);
                int slots = p.Count + add;
                int count = p.CanCompact ? Math.Min(request.Requested, slots * 2) : slots;
                if (count > p.Count)
                {
                    // Unused fill is divided separately. A particle can survive
                    // off screen, then become visible without being born again.
                    double reserved = p.Count * request.Area;
                    double extra = Math.Max(0, Math.Min(add * request.Area,
                        Math.Min(12 - reserved, _remainingParticleArea / remaining)));
                    var original = request.Original;
                    double nominal = Math.Min(original.Count,
                        Math.Ceiling(original.Lifetime.Y * original.Rate * original.Controls.Count));
                    p = p with
                    {
                        Count = count,
                        CompactSlots = count > slots ? slots : 0,
                        Rate = count < nominal ? original.Rate * count / nominal : original.Rate,
                        ReservedCount = p.Count,
                        ReservedArea = reserved + extra
                    };
                    _remainingParticles -= add;
                    _remainingParticleArea -= extra;
                    layers[index] = layer with { Particle = p };
                }
                // Only independent streams can grow without resizing child,
                // rope, path or playback state already linked to this pool.
                if (p.DrawCount < request.Requested && p.Parent < 0 && p.Trigger == ParticleTrigger.Static &&
                    !p.SpriteAndTrail && p.Rope == null && p.Path == null && p.Spawn.Path == null &&
                    p.Secondary.Path == null && p.Motion.Length <= 4 && p.Turbulence.Length <= 1 &&
                    p.Attractions.Length <= 1 && !request.DynamicRate)
                {
                    var original = request.Original;
                    double nominal = Math.Min(original.Count,
                        Math.Ceiling(original.Lifetime.Y * original.Rate * original.Controls.Count));
                    (_poolDemands ??= []).Add(new(index, request.Requested, original.Rate, nominal, request.Area));
                }
                else ReportCapacity(p, request);
                remaining--;
            }
            _particleRequests = null;

            void ReportCapacity(WallpaperParticle p, ParticleRequest request)
            {
                if (p.Count < request.Requested)
                    Report(request.Node, WallpaperSceneLimitations.Budget,
                        $"Simulated particles limited to {p.Count}/{request.Requested}.");
                if (p.CompactSlots > 0)
                    Report(request.Node, WallpaperSceneLimitations.Budget,
                        $"Particle visibility limited to {p.DrawCount} of {p.Count} simulated particles.");
                CheckParticleBirthBudget(p, request.Original.Count, request.DynamicRate);
            }

            static bool HasParticleEvents(List<WallpaperLayer> layers, int parent)
            {
                for (int i = parent + 1; i < layers.Count; i++)
                    if (layers[i].Particle?.Parent == parent) return true;
                return false;
            }
        }

        // A rotated strip of width s crosses a horizontal scanline over at
        // most s / |cos(angle)|. Translation, including parallax and wind,
        // never increases this bound. Only reclaim the difference for fixed
        // planar axes on the authored canvas. Keep ProjectSprite's original
        // per-frame viewport check so existing emitters retain their priority
        // even when a different aspect ratio crops the reference canvas.
        private void ReclaimClippedSprites(List<WallpaperLayer> layers, double width, double height)
        {
            if (_cameraTrack != null || _cameraRig != null || _cameraShake.Enabled || _zoom != 1 ||
                width != (int)width || height != (int)height) return;
            foreach (var layer in layers)
            {
                if (layer is not { Particle: { Flags: 0, HasTrail: false, Rope: null,
                        Orientation: ParticleOrientation.Screen, AngularForce: 0, SizeChange: null,
                        SecondSizeChange: null, OscillateSize: null } p,
                    Width: 1, Height: 1, Rotation: 0, Shear: 0, Scripts.Length: 0, Layout: null } ||
                    p.AngularVelocity != default || p.Tilt != default || p.TiltMin != default || p.TiltMax != default ||
                    p.SpinMin != default || p.SpinMax != default || p.TiltForce != default ||
                    layer.SourceId is not int id || !_objects.TryGetValue(id, out var node) ||
                    node is not { ParentId: null } || node.Index != layer.SourceIndex ||
                    ParticleCanChange(node.Instance, "size")) continue;
                double angle = Math.Max(Math.Abs(p.Rotation.X), Math.Abs(p.Rotation.Y));
                if (angle + .00001 >= Math.PI / 2) continue;
                // Round outward for single precision size and rotation interpolation.
                double strip = p.Size.Y * p.Controls.Size * 1.00001 / (width * Math.Cos(angle + .00001));
                double billed = ParticleArea(p, width, height, 1, 1);
                if (strip > 0 && strip < billed) _remainingParticleArea += (billed - strip) * p.Count;
            }
        }

        // Small bursts finish first, then larger ones split the unclaimed
        // slots. Keep painter order and the original 12/16-screen fill limits.
        private void CompleteStationaryBursts(List<WallpaperLayer> layers, double width, double height)
        {
            List<(int Index, int Extra, double Area)>? requests = null;
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (layer.Particle is not { StationaryCount: > 0 } p) continue;
                double area = ParticleArea(p, width, height, layer.Width, layer.Height);
                (requests ??= []).Add((i, p.StationaryCount - p.Count, area));
            }
            if (requests == null) return;
            requests.Sort(static (a, b) => a.Extra != b.Extra ? a.Extra.CompareTo(b.Extra) : a.Index.CompareTo(b.Index));
            int left = requests.Count;
            foreach (var (index, extra, area) in requests)
            {
                var layer = layers[index];
                var p = layer.Particle!;
                int add = Math.Min(extra, _remainingParticles / left);
                if (area > 0)
                {
                    double fill = Math.Min(12 - area * p.Count, _remainingParticleArea / left);
                    add = (int)Math.Min(add, Math.Max(0, Math.Floor(fill / area)));
                }
                left--;
                _remainingParticles -= add;
                _remainingParticleArea -= area * add;
                int capacity = p.Count + add;
                // Each compact point costs less than half a simulated particle.
                // Visibility is evaluated every frame against the live camera.
                int retained = Math.Min(p.StationaryCount, capacity * 2);
                if (capacity < p.StationaryCount)
                    Record(layer.SourceIndex, layer.SourceId, -1, "", WallpaperSceneLimitations.Budget,
                        $"Stationary particles: {retained}/{p.StationaryCount} retained, {capacity} visible slots.",
                        stage: WallpaperDiagnosticStage.Lowering);
                layers[index] = layer with { Particle = p with { Count = capacity, StationaryCount = retained } };
            }
        }

        private WallpaperParticle? ReadParticle(JsonElement item, bool dynamicRate = false, ChildLink? child = null,
            string? registeredPath = null)
        {
            string path = registeredPath ?? child?.Path ?? WallpaperScenePackage.Normalize(Text(item, "particle"));
            using var file = assets.ReadJson(path) ?? throw new InvalidDataException();
            var root = file.RootElement;
            var emitter = Field(root, "emitter");
            if (emitter.ValueKind != JsonValueKind.Array || emitter.GetArrayLength() is < 1 or > 2)
                throw new NotSupportedException();
            var source = emitter[0];
            bool triggered = child != null && child.Trigger != ParticleTrigger.Static;
            float rate = Scalar(source, "rate", 10, 0, 100_000);
            float instantaneous = Scalar(source, "instantaneous", 0, 0, 100_000);
            if ((int)instantaneous != instantaneous)
                throw new NotSupportedException();
            // Duration stops the rate stream, never expires the initial burst.
            bool singleBurst = rate == 0 && instantaneous > 0 && !triggered;
            float duration = Scalar(source, "duration", 0, 0, singleBurst ? 86_400 : 600);
            float secondaryRate = 0;
            if (emitter.GetArrayLength() == 2)
            {
                // Independent continuous streams share the particle pool.
                // Bursts, event groups and ropes require different scheduling.
                var second = emitter[1];
                if (triggered || duration != 0 || instantaneous != 0 || rate == 0 ||
                    Scalar(source, "flags", 0) != 0 || Scalar(second, "flags", 0) != 0 ||
                    Scalar(second, "duration", 0) != 0 || Scalar(second, "instantaneous", 0) != 0)
                    throw new NotSupportedException();
                secondaryRate = Scalar(second, "rate", 10, .0001f, 100_000);
                rate += secondaryRate;
                if (rate > 100_000) throw new NotSupportedException();
            }

            var overrides = Field(item, "instanceoverride");
            if (!Empty(overrides))
            {
                if (overrides.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
                foreach (var field in overrides.EnumerateObject())
                {
                    if (field.Name is not ("id" or "size" or "count" or "lifetime" or "speed" or "rate" or
                        "alpha" or "colorn" or "color" or "brightness") &&
                        !(field.Name is [.., >= '0' and <= '7'] && field.Name.Length == 13 &&
                            field.Name.StartsWith("controlpoint", StringComparison.Ordinal)))
                        _limitations |= WallpaperSceneLimitations.UnsupportedObject;
                    if (field.Name is not ("alpha" or "rate") && !Empty(Field(field.Value, "script")))
                        _limitations |= WallpaperSceneLimitations.Script;
                    if (!field.NameEquals("alpha") && !Empty(Field(field.Value, "animation")))
                        _limitations |= WallpaperSceneLimitations.Timeline;
                }
            }

            var flags = Scalar(root, "flags", 0);
            if (flags != (int)flags || ((int)flags & ~0x17) != 0) throw new NotSupportedException();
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
                if (renderers.ValueKind != JsonValueKind.Array || renderers.GetArrayLength() > 2)
                    throw new NotSupportedException();
                if (renderers.GetArrayLength() == 1) renderer = renderers[0];
                if (renderers.GetArrayLength() == 2)
                {
                    int trail = Text(renderers[0], "name") == "spritetrail" ? 0 : 1;
                    renderer = renderers[trail];
                    var sprite = renderers[1 - trail];
                    if (Text(renderer, "name") != "spritetrail" || Text(sprite, "name") != "sprite" ||
                        Text(sprite, "orientation") is not ("" or "screen") ||
                        Text(renderer, "orientation") is not ("" or "screen") ||
                        Scalar(renderer, "flags", 0) != 0 || Scalar(sprite, "flags", 0) != 0)
                        throw new NotSupportedException();
                }
            }
            string kind = Text(renderer, "name");
            bool rope = kind is "rope" or "ropetrail";
            float emitterFlags = Scalar(source, "flags", 0);
            if (emitterFlags is not (0 or 2) || triggered && emitterFlags != 0) throw new NotSupportedException();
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
            var controls = ParticleControls(overrides);
            if (count != MathF.Truncate(count)) throw new InvalidDataException();
            if (count < 1 || rate == 0 && instantaneous == 0 && !_queriesParticles) return null;
            if (rope && (triggered || instantaneous != 0 || duration != 0 || secondaryRate > 0))
                throw new NotSupportedException();
            float delay = Scalar(source, "delay", 0, 0, 86_400);
            if (delay > 0 && rope) throw new NotSupportedException();
            float speed = ((int)flags & 0x10) == 0 ? Multiplier(overrides, "speed") : 1;
            float lifetime = Multiplier(overrides, "lifetime");
            if (lifetime == 0 || controls.Size == 0 && !ParticleCanChange(item, "size")) return null;
            if (controls.Count == 0 && instantaneous == 0 && !dynamicRate && !_queriesParticles) return null;
            if (controls.Rate == 0 && !ParticleCanChange(item, "rate") && !_queriesParticles) return null;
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
                LimitOnePerFrame = emitterFlags == 2,
                Animation = mode,
                Rope = rope ? ReadRope(renderer, root, overrides) : null,
                SequenceMultiplier = Scalar(root, "sequencemultiplier", 1, 0, 100),
                TrailLength = kind == "spritetrail" ? Scalar(renderer, "length", .05f, 0, 100) : 0,
                TrailMinLength = kind == "spritetrail" ? Scalar(renderer, "minlength", 0, 0, 1000) : 0,
                TrailMaxLength = kind == "spritetrail" ? Scalar(renderer, "maxlength", 10, 0, 1000) : 0,
                SpriteAndTrail = !Empty(renderers) && renderers.GetArrayLength() == 2,
                TrailFirst = kind == "spritetrail" && Text(renderers[0], "name") == "spritetrail",
                Spawn = SpawnSource(source, speed) with { Delay = delay },
                Secondary = secondaryRate > 0 ? SpawnSource(emitter[1], speed) with
                {
                    Delay = Scalar(emitter[1], "delay", 0, 0, 86_400)
                } : default,
                SecondaryFraction = secondaryRate > 0 ? secondaryRate / (double)rate : 0
            };
            if (kind == "spritetrail" && (!particle.HasTrail || particle.TrailMinLength > particle.TrailMaxLength))
                throw new NotSupportedException();
            particle = ReadInitializers(root, particle, lifetime, speed);
            if (particle.Size.Y * controls.Size > 65536) throw new InvalidDataException();
            particle = ReadOperators(root, particle, overrides, speed);
            if (particle.Spawn.Path != null || particle.Secondary.Path != null || particle.PathMotion != null ||
                particle.PathForces.Length > 0)
            {
                if (particle.Rope is { Sequence: > 0 }) throw new NotSupportedException();
                var geometry = ResolveParticlePath(item);
                if (geometry != null && geometry.Capacity * particle.PathForces.Length > WallpaperParticlePath.ForceBudget)
                {
                    _limitations |= WallpaperSceneLimitations.Budget;
                    throw new NotSupportedException();
                }
                if (geometry == null && (particle.Spawn.Path != null || particle.Secondary.Path != null))
                    throw new NotSupportedException();
                var motion = particle.PathMotion;
                if (motion is { EndBehavior: ParticlePathEnd.Automatic })
                    motion = motion with { EndBehavior = geometry is { Closed: true } ? ParticlePathEnd.Repeat : ParticlePathEnd.Stop };
                particle = particle with { Path = geometry, PathMotion = motion };
            }
            // Long runs are safe only when no force integration or dependent
            // emission needs replay. Retain legacy fixed-pool spawner presets.
            if (particle.Lifetime.Y > 600)
            {
                var operators = Field(root, "operator");
                bool spawner = particle.Lifetime.X >= 1e10f && particle.Count <= 2048 &&
                    (Empty(operators) || operators.GetArrayLength() == 0);
                bool independent = child == null && registeredPath == null && !HasChildren(root);
                if (!spawner && !(independent && particle.StationaryBurst && particle.Lifetime.Y <= 86_400))
                    throw new NotSupportedException();
            }
            // A long pre-roll can skip expired births only for an independent
            // constant-rate emitter. Keep the existing birth and substep limits.
            if (startTime > 120 && (child != null || registeredPath != null || !Empty(Field(root, "children")) ||
                dynamicRate || rope || particle.Lifetime.Y > 120 ||
                rate * controls.Count * startTime > ParticleBirthLimit(Math.Min((int)count, 2048))))
                throw new NotSupportedException();
            ReadChildLinks(path, Field(root, "children"));
            return particle;
        }

        private ParticleSpawn SpawnSource(JsonElement source, float speed)
        {
            if (Text(source, "name").Equals("layerpath", StringComparison.OrdinalIgnoreCase))
                return ReadPathSpawn(source, speed);
            bool box = Text(source, "name") switch
            {
                "boxrandom" => true,
                "sphererandom" => false,
                _ => throw new NotSupportedException()
            };
            if (Scalar(source, "controlpoint", 0) != 0 || Scalar(source, "cone", 0) != 0)
                throw new NotSupportedException();
            // Sphere defaults to a flattened volume in both scene types.
            // Only the box enables the depth axis in a 3D project by default.
            return new(box, ParticleVector(source, "origin"),
                ParticleVector(source, "directions", box && _cameraTrack != null ? Vector3.One : new(1, 1, 0)),
                ParticleVector(source, "sign"),
                box ? ParticleVector(source, "distancemin") : new(Scalar(source, "distancemin", 0, 0)),
                box ? ParticleVector(source, "distancemax", _cameraTrack == null ? new(256, 256, 0) : Vector3.One)
                    : new(Scalar(source, "distancemax", _cameraTrack == null ? 256 : 1, 0)),
                Pair(source, "speedmin", "speedmax", 0, 0) * speed, ReadParticleAudio(source));
        }

        private static bool HasChildren(JsonElement root)
        {
            var children = Field(root, "children");
            return !Empty(children) && (children.ValueKind != JsonValueKind.Array || children.GetArrayLength() > 0);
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
