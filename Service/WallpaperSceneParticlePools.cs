using System;
using System.Collections.Generic;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    internal const int BaseParticleSlots = 4096;
    internal int ParticleSlots { get; private init; } = BaseParticleSlots;
    internal int ExtraChildSlots { get; private init; }
    internal bool CanGrowParticles => _poolPlan != null;

    private readonly record struct ParticleDemand(int Layer, int Requested, double Rate, double Nominal, double Area);
    private readonly record struct ChildDemand(ParticleDemand Demand, WallpaperLayer Layer);
    private sealed record PoolPlan(ParticleDemand[] Demands, ChildDemand[] Children, WallpaperDiagnostic[] Diagnostics,
        int Omitted, WallpaperSceneLimitations Limitations);
    private PoolPlan? _poolPlan { get; init; }

    // Preserve the base allocation, including every template reservation.
    // Device placement also retains eligible, already decoded child sprites.
    private WallpaperScene PlanParticlePools(List<ParticleDemand> demands, List<ChildDemand>? children)
    {
        demands.Sort((a, b) =>
        {
            int left = a.Requested - Layers[a.Layer].Particle!.DrawCount;
            int right = b.Requested - Layers[b.Layer].Particle!.DrawCount;
            return left != right ? left.CompareTo(right) : a.Layer.CompareTo(b.Layer);
        });
        var plan = new PoolPlan([.. demands], children?.ToArray() ?? [], Diagnostics, OmittedDiagnostics, Limitations);
        return DescribeParticlePools(plan) with { _poolPlan = plan };
    }

    internal WallpaperScene GrowParticlePools(WallpaperSceneCapacity capacity)
    {
        if (_poolPlan is not { } plan ||
            TargetPlan != null && !ReferenceEquals(TargetPlan.Layers, Layers) ||
            TextSamples != null && !ReferenceEquals(TextSamples.Layers, Layers)) return this;
        var layers = (WallpaperLayer[])Layers.Clone();
        int remaining = capacity.ParticleSlots - BaseParticleSlots;
        int pending = plan.Demands.Length;
        double extraArea = 0;
        int work = 0;
        foreach (var demand in plan.Demands)
        {
            var layer = layers[demand.Layer];
            var p = layer.Particle!;
            int slots = Math.Min(Math.Min(demand.Requested, 32768), p.DrawCount + remaining / pending);
            pending--;
            if (slots <= p.DrawCount) continue;
            remaining -= slots - p.DrawCount;
            int count = Math.Max(p.Count, slots);
            // Only the new suffix draws against the optional fill account.
            double area = Math.Min(12, demand.Area * (slots - p.DrawCount));
            extraArea += area;
            work += count * (p.Motion.Length + 5 * p.Turbulence.Length);
            layers[demand.Layer] = layer with
            {
                Particle = p with
                {
                    Count = count,
                    StationaryCount = p.StationaryCount > 0 ? Math.Min(demand.Requested, 2 * slots) : 0,
                    Rate = count < demand.Nominal ? demand.Rate * count / demand.Nominal : demand.Rate,
                    CompactSlots = p.CanCompact ? slots : 0,
                    BaseDrawCount = p.DrawCount,
                    ExtraArea = area
                }
            };
        }
        // Price turbulence more heavily than a linear step. Preserve normal
        // ticks while bounding pre-roll and a discontinuous clock jump.
        int stepBudget = 96 * capacity.ParticleSlots;
        int steps = Math.Clamp(stepBudget / Math.Max(1, work), 1, 240);
        double areaScale = Math.Min(1, (capacity.ParticleSlots / 8192d) / Math.Max(1, extraArea));
        foreach (var demand in plan.Demands)
        {
            var layer = layers[demand.Layer];
            if (layer.Particle is not { BaseDrawCount: > 0 } p) continue;
            layers[demand.Layer] = layer with
            {
                Particle = p with { ExtraArea = p.ExtraArea * areaScale, ReplaySteps = steps }
            };
        }
        // Never redistribute an existing emitter's optional slots or area.
        // Children are direct draws, so graph ordinals stay unchanged.
        double spare = capacity.ParticleSlots / 8192d - extraArea;
        if (plan.Children.Length != 0 && remaining > 0 && spare > 0 &&
            GrowChildren(plan, layers, remaining, spare, stepBudget - steps * work, capacity) is { } grown)
            return grown;
        if (remaining == capacity.ParticleSlots - BaseParticleSlots) return this;
        var result = this with
        {
            Layers = layers,
            TargetPlan = TargetPlan == null ? null : TargetPlan with { Layers = layers },
            TextSamples = TextSamples == null ? null : TextSamples with { Layers = layers },
            ParticleSlots = capacity.ParticleSlots,
            _poolPlan = null
        };
        return result.DescribeParticlePools(plan);
    }

    private WallpaperScene? GrowChildren(PoolPlan plan, WallpaperLayer[] layers, int slots, double area, int stepBudget,
        WallpaperSceneCapacity capacity)
    {
        var upgrades = new WallpaperParticle?[plan.Children.Length];
        double wanted = 0;
        int added = 0, inserted = 0, work = 0;
        for (int i = 0; i < upgrades.Length; i++)
        {
            var (request, layer) = plan.Children[i];
            var p = layer.Particle!;
            // Isolated canvases have a separate local hierarchy. Inserting
            // new members would require replanning their relative poses.
            if (p.Count == 0 && Groups.Length != 0) continue;
            // Allow two sprite-sized slots per event particle for its group,
            // owner map, free list and link. A newly
            // linked parent may also need two pools of expired sprites.
            // Charge these conservatively even when siblings share history.
            int history = 0;
            if (p.Parent >= 0)
            {
                if (layers[p.Parent].Particle is not
                    { CompactSlots: 0, StationaryCount: 0, Count: <= 2048 } parent) continue;
                if (p.Count == 0) history = 2 * parent.Count;
            }
            int weight = p.Parent >= 0 ? 3 : 1;
            int share = (slots - history) / (upgrades.Length - i) / weight;
            int count = Math.Min(Math.Min(request.Requested, 2048), p.Count + share);
            if (count <= p.Count) continue;
            slots -= history + weight * (count - p.Count);
            work += count * (weight + p.Motion.Length + 5 * p.Turbulence.Length);
            double fill = Math.Min(12, request.Area * (count - p.Count));
            wanted += fill;
            added += count - p.Count;
            if (p.Count == 0) inserted++;
            upgrades[i] = p with
            {
                Count = count,
                Rate = count < request.Nominal ? request.Rate * count / request.Nominal : request.Rate,
                BaseDrawCount = p.Count,
                InsertedChild = p.Count == 0,
                ExtraArea = fill
            };
        }
        if (added == 0 || work > stepBudget) return null;
        int steps = Math.Min(240, stepBudget / work);

        // Positions refer to the unmodified base array. Consecutive omitted
        // siblings can all have the same position, including after its tail.
        var placed = new WallpaperLayer[layers.Length + inserted];
        var remap = new int[layers.Length];
        int cursor = 0, next = 0;
        double scale = wanted > area ? area / wanted : 1;
        for (int index = 0; index <= layers.Length; index++)
        {
            WallpaperParticle? replacement = null;
            while (next < upgrades.Length && plan.Children[next].Demand.Layer == index)
            {
                var child = plan.Children[next];
                var p = upgrades[next++];
                if (p == null) continue;
                p = p with { ExtraArea = p.ExtraArea * scale, ReplaySteps = steps };
                if (p.InsertedChild) placed[cursor++] = BindParent(child.Layer, p);
                else replacement = p;
            }
            if (index == layers.Length) break;
            remap[index] = cursor;
            var layer = layers[index];
            if (replacement != null) placed[cursor++] = BindParent(layer, replacement);
            else if (layer.Particle is { Parent: >= 0 } linked) placed[cursor++] = BindParent(layer, linked);
            else placed[cursor++] = layer;
        }
        var result = DescribeParticlePools(plan, layers, upgrades) with
        {
            Layers = placed,
            TargetPlan = TargetPlan == null ? null : TargetPlan with { Layers = placed },
            TextSamples = TextSamples == null ? null : TextSamples with { Layers = placed },
            ExtraChildSlots = added,
            ParticleSlots = capacity.ParticleSlots,
            _poolPlan = null
        };
        if (inserted > 0)
        {
            // The parser already charged the retained textures. Check final
            // row alignment and descriptor sharing against the decoded graph.
            try { result.ValidateUploads(default); }
            catch (Exception error) when (error is WallpaperSceneUnsupportedException or System.IO.InvalidDataException)
            {
                return null;
            }
        }
        return result;

        WallpaperLayer BindParent(WallpaperLayer layer, WallpaperParticle particle) =>
            layer with { Particle = particle.Parent < 0 ? particle : particle with { Parent = remap[particle.Parent] } };
    }

    private WallpaperScene DescribeParticlePools(PoolPlan plan, WallpaperLayer[]? roots = null,
        WallpaperParticle?[]? upgrades = null)
    {
        var diagnostics = new List<WallpaperDiagnostic>(plan.Diagnostics);
        int omitted = plan.Omitted;
        var limits = plan.Limitations;
        foreach (var demand in plan.Demands)
        {
            var layer = (roots ?? Layers)[demand.Layer];
            var p = layer.Particle!;
            if (p.StationaryCount > 0)
            {
                if (p.DrawCount < demand.Requested)
                    Limited(layer, $"Stationary particles: {p.StationaryCount}/{demand.Requested} retained, {p.DrawCount} visible slots.");
                continue;
            }
            if (p.Count < demand.Requested)
                Limited(layer, $"Simulated particles limited to {p.Count}/{demand.Requested}.");
            if (p.DrawCount < p.Count)
                Limited(layer, $"Particle visibility limited to {p.DrawCount} of {p.Count} simulated particles.");
            if (p.Controls.Count * p.Rate * Math.Max(p.StartTime, .25) > ParticleBirthLimit(p.DrawCount))
                limits |= WallpaperSceneLimitations.Budget;
        }
        for (int i = 0; i < plan.Children.Length; i++)
        {
            var (request, layer) = plan.Children[i];
            var p = upgrades?[i] ?? layer.Particle!;
            if (p.Count == 0)
                Limited(layer, $"Child emitter ({p.Trigger}) not admitted: 0/{request.Requested} particles.");
            else if (p.Count < request.Requested)
                Limited(layer, $"Child emitter ({p.Trigger}) limited to {p.Count}/{request.Requested} particles.");
            if (p.Controls.Count * p.Rate * Math.Max(p.StartTime, .25) > ParticleBirthLimit(p.DrawCount))
                limits |= WallpaperSceneLimitations.Budget;
        }
        return this with { Diagnostics = [.. diagnostics], OmittedDiagnostics = omitted, Limitations = limits };

        void Limited(WallpaperLayer layer, string reason)
        {
            limits |= WallpaperSceneLimitations.Budget;
            if (diagnostics.Count >= WallpaperSceneUnsupportedException.DiagnosticLimit) omitted++;
            else diagnostics.Add(new(layer.SourceIndex, -1, "", WallpaperSceneLimitations.Budget,
                reason, -1, layer.SourceId, WallpaperDiagnosticStage.Lowering));
        }
    }
}
