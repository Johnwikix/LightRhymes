using System;
using System.Collections.Generic;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    internal const int BaseParticleSlots = 4096;
    internal int ParticleSlots { get; private init; } = BaseParticleSlots;
    internal bool CanGrowParticles => _poolPlan != null;

    private readonly record struct ParticleDemand(int Layer, int Requested, double Rate, double Nominal, double Area);
    private sealed record PoolPlan(ParticleDemand[] Demands, WallpaperDiagnostic[] Diagnostics,
        int Omitted, WallpaperSceneLimitations Limitations);
    private PoolPlan? _poolPlan { get; init; }

    // Preserve the base allocation, including every template reservation.
    // Device placement needs only the admitted layers, never a second decode.
    private WallpaperScene PlanParticlePools(List<ParticleDemand> demands)
    {
        demands.Sort((a, b) =>
        {
            int left = a.Requested - Layers[a.Layer].Particle!.DrawCount;
            int right = b.Requested - Layers[b.Layer].Particle!.DrawCount;
            return left != right ? left.CompareTo(right) : a.Layer.CompareTo(b.Layer);
        });
        var plan = new PoolPlan([.. demands], Diagnostics, OmittedDiagnostics, Limitations);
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
                    Rate = count < demand.Nominal ? demand.Rate * count / demand.Nominal : demand.Rate,
                    CompactSlots = p.CanCompact ? slots : 0,
                    BaseDrawCount = p.DrawCount,
                    ExtraArea = area
                }
            };
        }
        if (remaining == capacity.ParticleSlots - BaseParticleSlots) return this;

        // Price turbulence more heavily than a linear step. Preserve normal
        // ticks while bounding pre-roll and a discontinuous clock jump.
        int steps = Math.Clamp(96 * capacity.ParticleSlots / Math.Max(1, work), 1, 240);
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
        // Only particle records changed. Keep the image leases and text
        // accounting tied to the exact array the renderer will consume.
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

    private WallpaperScene DescribeParticlePools(PoolPlan plan)
    {
        var diagnostics = new List<WallpaperDiagnostic>(plan.Diagnostics);
        int omitted = plan.Omitted;
        var limits = plan.Limitations;
        foreach (var demand in plan.Demands)
        {
            var layer = Layers[demand.Layer];
            var p = layer.Particle!;
            if (p.Count < demand.Requested)
                Limited(layer, $"Simulated particles limited to {p.Count}/{demand.Requested}.");
            if (p.DrawCount < p.Count)
                Limited(layer, $"Particle visibility limited to {p.DrawCount} of {p.Count} simulated particles.");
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
