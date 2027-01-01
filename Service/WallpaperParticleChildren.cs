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
        private sealed record ChildLink(string Path, ParticleTrigger Trigger, int MaxCount, float Probability,
            Vector3 Origin, Vector3 Scale, float Angle);

        private readonly Dictionary<string, ChildLink[]> _children = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<WallpaperParticle, JsonElement> _particleOwners = new(ReferenceEqualityComparer.Instance);
        private int _remainingChildLinks = 512;
        private int _remainingExpansions = 256;

        private void ReadChildLinks(string path, JsonElement array)
        {
            if (Empty(array) || _children.ContainsKey(path)) return;
            if (array.ValueKind != JsonValueKind.Array)
            {
                _limitations |= WallpaperSceneLimitations.UnsupportedObject;
                return;
            }
            if (array.GetArrayLength() == 0) return;
            var links = new List<ChildLink>();
            foreach (var item in array.EnumerateArray())
            {
                cancellation.ThrowIfCancellationRequested();
                if (_remainingChildLinks <= 0)
                {
                    _limitations |= WallpaperSceneLimitations.Budget;
                    break;
                }
                _remainingChildLinks--;
                try
                {
                    string name = WallpaperScenePackage.Normalize(Text(item, "name"));
                    var trigger = Text(item, "type") switch
                    {
                        "" or "static" => ParticleTrigger.Static,
                        "eventfollow" => ParticleTrigger.Follow,
                        "eventspawn" => ParticleTrigger.Spawn,
                        "eventdeath" => ParticleTrigger.Death,
                        _ => throw new NotSupportedException()
                    };
                    float count = Scalar(item, "maxcount", 10, 0, 100_000);
                    float probability = Scalar(item, "probability", 1, 0, 1);
                    var origin = ParticleVector(item, "origin");
                    var scale = ParticleVector(item, "scale", Vector3.One);
                    var angles = ParticleVector(item, "angles");
                    if (probability == 0 || scale.X == 0 || scale.Y == 0 ||
                        trigger != ParticleTrigger.Static && count == 0) continue;
                    if (angles.X != 0 || angles.Y != 0 || Scalar(item, "controlpointstartindex", 0) != 0 ||
                        Scalar(item, "flags", 0) != 0 || count != (int)count ||
                        trigger == ParticleTrigger.Static && probability != 1)
                        throw new NotSupportedException();
                    links.Add(new(name, trigger, (int)count, probability, origin, scale, angles.Z));
                }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException)
                {
                    _limitations |= WallpaperSceneLimitations.UnsupportedObject;
                }
            }
            _children.Add(path, [.. links]);
        }

        // Reserve each visible emitter family before optional script-driven
        // layers consume any spare slots. Final indices and dynamic transforms
        // depend on the completed root order and are assigned only at insertion.
        private readonly Dictionary<WallpaperParticle, List<(ChildLink Link, WallpaperLayer Child)>> _families =
            new(ReferenceEqualityComparer.Instance);
        private int _reservedChildren;
        private Dictionary<WallpaperParticle, ParticleDemand>? _childRequests;
        private List<ChildDemand>? _childDemands;

        // Device placement may add a direct sprite, never a new capture,
        // depth convention, audio subscription, path, or family of its own.
        private bool CanGrowChild(WallpaperParticle p, ChildLink link) =>
            !_children.ContainsKey(link.Path) && !p.SpriteAndTrail && p.Rope == null &&
            p.Path == null && p.Spawn.Path == null && p.Secondary.Path == null &&
            !p.Refract && !p.DepthTest && !p.DepthWrite && !p.Pixels.Encoded &&
            !p.NeedsAudio && p.Motion.Length <= 4 && p.Turbulence.Length <= 1 && p.Attractions.Length <= 1;

        private WallpaperParticle RememberChild(WallpaperParticle original, WallpaperParticle reserved,
            int requested, double area)
        {
            // An event's rate is per group. Only a static emitter had its
            // rate reduced in proportion to the initial simulation limit.
            double nominal = original.Trigger == ParticleTrigger.Static ? Math.Min(original.Count,
                Math.Ceiling(original.Lifetime.Y * original.Rate * original.Controls.Count)) : 0;
            (_childRequests ??= new(ReferenceEqualityComparer.Instance)).Add(reserved,
                new(-1, requested, original.Rate, nominal, area));
            return reserved;
        }

        private void ReserveChildren(List<WallpaperLayer> layers, double width, double height)
        {
            if (_particleOwners.Count == 0) return;
            var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in layers)
            {
                if (root.Particle != null && !_families.ContainsKey(root.Particle) &&
                    _particleOwners.TryGetValue(root.Particle, out var item))
                    Expand(item, WallpaperScenePackage.Normalize(Text(item, "particle")), root);
            }

            void Expand(JsonElement item, string path, WallpaperLayer parent)
            {
                if (!_children.TryGetValue(path, out var links)) return;
                ancestors.Add(path);
                var children = _families[parent.Particle!] = [];
                foreach (var link in links)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (_remainingEmitters == 0 || _remainingExpansions <= 0 ||
                        _remainingParticles <= 0 || ancestors.Count >= 5)
                    {
                        _limitations |= WallpaperSceneLimitations.Budget;
                        break;
                    }
                    _remainingExpansions--;
                    if (ancestors.Contains(link.Path) || parent.Particle!.Trigger != ParticleTrigger.Static)
                    {
                        _limitations |= WallpaperSceneLimitations.UnsupportedObject;
                        continue;
                    }
                    try
                    {
                        var child = MakeChild(parent, link, item, width, height);
                        if (child == null) continue;
                        children.Add((link, child));
                        _reservedChildren++;
                        Expand(item, link.Path, child);
                    }
                    catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException
                        or JsonException or UnauthorizedAccessException)
                    {
                        _limitations |= e is NotSupportedException
                            ? WallpaperSceneLimitations.UnsupportedObject : WallpaperSceneLimitations.MissingAsset;
                    }
                }
                ancestors.Remove(path);
            }
        }

        private void ExpandChildren(List<WallpaperLayer> layers)
        {
            if (_reservedChildren == 0) return;
            int availableEmitters = _remainingEmitters;
            if (_dynamicPlan != null)
                foreach (var item in _dynamicPlan.Templates) availableEmitters -= item.Emitters;
            var roots = layers.ToArray();
            layers.Clear();
            foreach (var root in roots) Insert(root);

            void Insert(WallpaperLayer layer, WallpaperParticle? particle = null)
            {
                int index = layers.Count;
                var placed = particle == null ? layer : layer with { Particle = particle };
                if (layer.Particle != null && _childRequests?.TryGetValue(layer.Particle, out var request) == true)
                {
                    if (layer.Particle.Count == 0)
                    {
                        // Only now are all ordinary split passes, templates and
                        // foreground sources known. Account for new uploads once.
                        if (availableEmitters <= 0 || _remainingSources <= 0 && !_sharedSprites.Contains(layer.Pixels))
                        {
                            Record(layer.SourceIndex, layer.SourceId, -1, "", WallpaperSceneLimitations.Budget,
                                "Child emitter or sprite source limit reached.", stage: WallpaperDiagnosticStage.Lowering);
                            return;
                        }
                        availableEmitters--;
                        if (_sharedSprites.Add(layer.Pixels)) _remainingSources--;
                    }
                    (_childDemands ??= []).Add(new(request with { Layer = index }, placed));
                    if (layer.Particle.Count == 0) return;
                }
                layers.Add(placed);
                if (layer.Particle == null || !_families.TryGetValue(layer.Particle, out var children)) return;
                foreach (var (link, child) in children)
                {
                    child.Layout = layer.Layout?.Child(link.Origin, link.Scale, link.Angle);
                    Insert(child, link.Trigger == ParticleTrigger.Static ? null : child.Particle! with { Parent = index });
                }
            }
        }

        private WallpaperLayer? MakeChild(WallpaperLayer layer, ChildLink link, JsonElement item,
            double width, double height)
        {
            var parent = layer.Particle!;
            bool dynamicRate = ParticleCanChange(item, "count");
            var particle = ReadParticle(item, dynamicRate, link);
            if (particle == null) return null;
            var basis = new WallpaperScriptPose.Placement(layer.CenterX, height - layer.CenterY,
                layer.Width, layer.Height, -layer.Rotation * Math.PI / 180, true, layer.Shear);
            var pose = basis.Append(link.Origin.X, link.Origin.Y, link.Scale.X, link.Scale.Y, link.Angle, true);
            double scaleX = pose.ScaleX, scaleY = pose.ScaleY;
            double scaleZ = parent.ScaleZ * link.Scale.Z;
            if (particle.Rope is { WorldEnd: true } && (scaleX == 0 || scaleY == 0))
                throw new NotSupportedException();
            if (Math.Abs(scaleX) > 100 || Math.Abs(scaleY) > 100 || Math.Abs(scaleZ) > 100 ||
                !(Math.Abs(pose.X) <= 1_000_000 && Math.Abs(pose.Y) <= 1_000_000 && Math.Abs(pose.Shear) <= 1e6))
                throw new NotSupportedException();
            particle = particle with
            {
                FocalScale = (particle.Flags & 4) != 0 ? _particleFocalScale : 0,
                ScaleZ = scaleZ,
                OriginZ = parent.OriginZ + parent.ScaleZ * link.Origin.Z
            };
            if (link.Trigger != ParticleTrigger.Static)
            {
                // One fixed-size pool per child definition, not one emitter per birth.
                int concurrent = link.Trigger == ParticleTrigger.Follow ? parent.Count : particle.Rate > 0 ? 2048 :
                    (int)Math.Min(2048, Math.Ceiling(parent.Rate * (particle.Lifetime.Y + particle.Spawn.Delay) *
                        Math.Max(dynamicRate ? 4 : 0, parent.Controls.Count)) + parent.Burst + 1);
                int groups = Math.Min(link.MaxCount, concurrent);
                double live = Math.Ceiling(particle.Lifetime.Y * particle.Rate *
                    Math.Max(dynamicRate ? 4 : 0, particle.Controls.Count));
                int perGroup = (int)Math.Min(particle.Count, live + particle.Burst);
                if (perGroup <= 0) return null;
                // Round starttime up to complete float ticks before the first
                // live step, with a coarser tick for large systems.
                float dt = particle.Count < 500 ? .05f : .2f;
                float warmup = 0;
                int ticks = 0;
                while (warmup < particle.StartTime)
                {
                    warmup += dt;
                    ticks++;
                }
                if (ticks > 240) _limitations |= WallpaperSceneLimitations.Budget;
                particle = particle with
                {
                    Trigger = link.Trigger, Probability = link.Probability,
                    Count = (int)Math.Min((long)groups * perGroup, int.MaxValue),
                    MaxGroups = groups, PerGroup = perGroup,
                    EventTransform = Matrix4x4.CreateScale(link.Scale) * Matrix4x4.CreateRotationZ(link.Angle) *
                        Matrix4x4.CreateTranslation(link.Origin),
                    WarmupTicks = ticks,
                    EventWarmup = (double)dt * ticks,
                    StartTime = parent.StartTime
                };
            }
            particle = ReserveParticle(particle, width, height, scaleX, scaleY, dynamicRate, child: link);
            if (particle == null) return null;
            return layer with
            {
                Pixels = particle.Pixels, Particle = particle,
                ParallaxOrigin = layer.ParallaxOrigin ?? new((float)layer.CenterX, (float)layer.CenterY),
                CenterX = pose.X, CenterY = height - pose.Y,
                Width = scaleX, Height = scaleY, Rotation = -pose.Angle * 180 / Math.PI, Shear = pose.Shear
            };
        }
    }
}
