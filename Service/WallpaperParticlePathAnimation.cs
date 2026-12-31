using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperParticlePath
{
    internal enum Channel { Position, Incoming, Outgoing }

    internal readonly record struct Track(int Point, Channel Part, bool Mirror, Vector3 Initial,
        WallpaperAnimation?[]? Curves, WallpaperScript? Program)
    {
        internal Vector3 Sample(WallpaperScriptPlayer? player, double seconds)
        {
            if (Program is { Index: >= 0 } program && player?.HasResult(program) == true)
            {
                var value = player[program];
                if (Math.Abs(value.X) <= 1e6 && Math.Abs(value.Y) <= 1e6 && Math.Abs(value.Z) <= 1e6)
                    return new((float)value.X, (float)value.Y, (float)value.Z);
            }
            if (Curves == null) return Initial;
            return new((float)(Curves[0]?.Sample(seconds) ?? Initial.X),
                (float)(Curves[1]?.Sample(seconds) ?? Initial.Y),
                (float)(Curves[2]?.Sample(seconds) ?? Initial.Z));
        }
    }

    internal sealed class AnimationData(Knot[] knots, int capacity)
    {
        internal readonly Knot[] Knots = knots;
        internal readonly int Capacity = capacity;
        internal Track[] Tracks = [];
    }

    internal AnimationData? Animation { get; init; }
    internal int Capacity => Animation?.Capacity ?? SegmentCount;
    private readonly Knot[]? _animated;
    private bool _sampled;

    // Each render host owns a separate cache. Its emitters share local
    // geometry, never their simulation matrices or previous particle samples.
    private WallpaperParticlePath(WallpaperParticlePath source, AnimationData animation)
    {
        World = source.World;
        Closed = source.Closed;
        Pose = source.Pose;
        _quality = source._quality;
        Animation = animation;
        _animated = (Knot[])animation.Knots.Clone();
        _points = new Vector3[animation.Capacity + 1];
        _distances = new double[_points.Length];
        _tangents = new Tangents[animation.Capacity];
    }

    internal WallpaperParticlePath ForPlayback(Dictionary<WallpaperParticlePath, WallpaperParticlePath>? instances)
    {
        if (Animation == null) return this;
        if (instances != null && instances.TryGetValue(this, out var cached)) return cached;
        var path = new WallpaperParticlePath(this, Animation);
        instances?.Add(this, path);
        return path;
    }

    internal bool Update(WallpaperScriptPlayer? player, double seconds)
    {
        if (_animated == null) return Length > 1e-6;
        bool changed = !_sampled;
        foreach (ref readonly var track in Animation!.Tracks.AsSpan())
        {
            ref var knot = ref _animated[track.Point];
            var value = track.Sample(player, seconds);
            var updated = track.Part switch
            {
                Channel.Incoming => knot with { Incoming = value, Outgoing = track.Mirror ? -value : knot.Outgoing },
                Channel.Outgoing => knot with { Outgoing = value, Incoming = track.Mirror ? -value : knot.Incoming },
                _ => knot with { Position = value }
            };
            changed |= knot != updated;
            knot = updated;
        }
        if (changed)
        {
            _sampled = true;
            if (!Rebuild(_animated)) return false;
        }
        return Length > 1e-6;
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private void LinkPathAnimation(WallpaperParticlePath.AnimationData animation, JsonElement owner,
            List<WallpaperScript> programs)
        {
            _scriptOwner = owner;
            var points = Field(Field(owner, "path"), "points");
            List<WallpaperParticlePath.Track> tracks = [];
            for (int i = 0; i < animation.Knots.Length; i++)
            {
                var point = points[i];
                var knot = animation.Knots[i];
                int mode = RopeCount(point, "mode", 0, 0, 3);
                Add(i, "position", WallpaperParticlePath.Channel.Position, knot.Position, false);
                if (mode is not (1 or 2)) continue;
                Add(i, "incoming", WallpaperParticlePath.Channel.Incoming, knot.Incoming,
                    mode == 1 && Empty(Field(point, "outgoing")));
                Add(i, "outgoing", WallpaperParticlePath.Channel.Outgoing, knot.Outgoing,
                    mode == 1 && Empty(Field(point, "incoming")));
            }
            animation.Tracks = [.. tracks];

            void Add(int index, string name, WallpaperParticlePath.Channel part, Vector3 baseline, bool mirror)
            {
                var property = Field(points[index], name);
                var data = Field(property, "animation");
                bool scripted = Field(property, "script").ValueKind == JsonValueKind.String;
                if (!scripted && Empty(data)) return;
                var initial = new WallpaperScript.Value(baseline.X, baseline.Y, baseline.Z, Size: 3);
                var curves = Empty(data) ? null : ReadScriptTracks(property, WallpaperField.Material, initial);
                WallpaperScript? program = null;
                if (scripted)
                {
                    bool paused = Enabled(Field(data, "options"), "startpaused");
                    program = Bind(property, WallpaperField.Material, curves?[0], paused,
                        $"path.points[{index}].{name}", initial, tracks: curves);
                    if (program != null) programs.Add(program);
                }
                if (program != null || curves != null)
                    tracks.Add(new(index, part, mirror, baseline, curves, program));
            }
        }
    }
}
