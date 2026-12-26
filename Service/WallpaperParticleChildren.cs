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
                        trigger == ParticleTrigger.Static && probability != 1 ||
                        trigger != ParticleTrigger.Static && angles.Z != 0)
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

        // Complete all top-level layers first so a fan-out cannot displace the backdrop,
        // exhaust its texture budget or create extra script bindings. Insert each group
        // beside its parent afterward, preserving the parent-before-child simulation order.
        private void ExpandChildren(List<WallpaperLayer> layers, double width, double height)
        {
            if (_particleOwners.Count == 0) return;
            var roots = layers.ToArray();
            layers.Clear();
            var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int free = 128 - roots.Length;
            foreach (var root in roots)
            {
                layers.Add(root);
                if (root.Particle != null && _particleOwners.TryGetValue(root.Particle, out var item))
                    Expand(item, WallpaperScenePackage.Normalize(Text(item, "particle")), layers.Count - 1);
            }

            void Expand(JsonElement item, string path, int index)
            {
                if (!_children.TryGetValue(path, out var links)) return;
                ancestors.Add(path);
                var parent = layers[index];
                foreach (var link in links)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (free == 0 || _remainingExpansions <= 0 || _remainingParticles <= 0 || ancestors.Count >= 5)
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
                        var child = MakeChild(parent, index, link, item, width, height);
                        if (child == null) continue;
                        layers.Add(child);
                        free--;
                        Expand(item, link.Path, layers.Count - 1);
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

        private WallpaperLayer? MakeChild(WallpaperLayer layer, int index, ChildLink link, JsonElement item,
            double width, double height)
        {
            var parent = layer.Particle!;
            bool dynamicRate = Array.Exists(layer.Scripts, static s => s.Field == WallpaperField.Rate);
            var particle = ReadParticle(item, dynamicRate, link);
            if (particle == null) return null;
            var (sin, cos) = Math.SinCos(layer.Rotation * Math.PI / 180);
            double x = layer.Width * link.Origin.X, y = layer.Height * link.Origin.Y;
            double scaleX = layer.Width * link.Scale.X, scaleY = layer.Height * link.Scale.Y;
            double scaleZ = parent.ScaleZ * link.Scale.Z;
            if (Math.Abs(scaleX) > 100 || Math.Abs(scaleY) > 100 || Math.Abs(scaleZ) > 100 ||
                Math.Abs(x) > 1_000_000 || Math.Abs(y) > 1_000_000)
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
                    (int)Math.Min(2048, Math.Ceiling(parent.Rate * particle.Lifetime.Y) + 1);
                int groups = Math.Min(link.MaxCount, concurrent);
                double live = Math.Ceiling(particle.Lifetime.Y * particle.Rate * (dynamicRate ? 4 : 1));
                int perGroup = (int)Math.Min(particle.Count, live + particle.Burst);
                if (perGroup <= 0) return null;
                particle = particle with
                {
                    Parent = index, Trigger = link.Trigger, Probability = link.Probability,
                    Count = (int)Math.Min((long)groups * perGroup, int.MaxValue),
                    MaxGroups = groups, PerGroup = perGroup,
                    ParentScale = link.Scale,
                    EventWarmup = particle.StartTime,
                    StartTime = parent.StartTime
                };
            }
            particle = ReserveParticle(particle, width, height, scaleX, scaleY, dynamicRate);
            if (particle == null) return null;
            return layer with
            {
                Pixels = particle.Pixels, Particle = particle,
                Layout = layer.Layout?.Child(link.Origin, link.Scale, link.Angle),
                CenterX = layer.CenterX + cos * x + sin * y, CenterY = layer.CenterY + sin * x - cos * y,
                Width = scaleX, Height = scaleY, Rotation = layer.Rotation - link.Angle * 180 / Math.PI
            };
        }
    }
}
