using System;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperParticle
{
    internal WallpaperRope? Rope { get; init; }
    internal ParticleVortex? Vortex { get; init; }
}

internal readonly record struct ParticleVortex(Vector3 Center, Vector3 Axis, float Inner, float InverseRange,
    float Speed, float SpeedDelta, bool Planar, ParticleAudio Audio);

internal sealed record WallpaperRope(int Segments, int Subdivision, double Length)
{
    internal bool Trail => Segments > 0;
    internal int QuadsPerParticle => Math.Max(1, Segments) * (Subdivision + 1);
    internal bool SmoothUv { get; init; } = true;
    internal bool Cursor { get; init; }
    internal Vector3 Offset { get; init; }
    internal Vector3 End { get; init; }
    internal bool WorldEnd { get; init; }
    internal int Sequence { get; init; }
    internal bool Mirror { get; init; }
}

internal sealed partial record WallpaperScene
{
    internal const int MaxRopeQuads = 32768;

    private sealed partial class Loader
    {
        private int _ropeQuads = MaxRopeQuads;

        private int ReserveRope(WallpaperRope rope, int live)
        {
            int count = Math.Min(live, _ropeQuads / rope.QuadsPerParticle);
            if (count < 1 || (!rope.Trail && count < 2)) return 0;
            _ropeQuads -= count * rope.QuadsPerParticle;
            return count;
        }

        private WallpaperRope ReadRope(JsonElement renderer, JsonElement root, JsonElement overrides)
        {
            bool trail = Text(renderer, "name") == "ropetrail";
            int segments = trail ? RopeCount(renderer, "segments", 4, 2, 32) : 0;
            int subdivision = RopeCount(renderer, "subdivision", trail ? 1 : 4, 0, 32);
            double length = trail ? Scalar(renderer, "length", 1, .001f, 600) : 0;
            if (Enabled(renderer, "uvscrolling") || Enabled(renderer, "fadealpha") ||
                Enabled(renderer, "fadesize") || Scalar(renderer, "uvscale", 1) != 1)
                throw new NotSupportedException();

            var points = Field(root, "controlpoint");
            var origin = Point(points, 0);
            float flags = Scalar(origin, "flags", 0);
            if (flags is not (0 or 1)) throw new NotSupportedException();
            var rope = new WallpaperRope(segments, subdivision, length)
            {
                Cursor = flags == 1,
                SmoothUv = Empty(Field(renderer, "uvsmoothing")) || Enabled(renderer, "uvsmoothing"),
                Offset = ParticleVector(origin, "offset")
            };
            var initializers = Field(root, "initializer");
            if (initializers.ValueKind != JsonValueKind.Array) return rope;
            foreach (var init in initializers.EnumerateArray())
            {
                if (Text(init, "name") != "mapsequencebetweencontrolpoints") continue;
                if (rope.Sequence != 0 || Scalar(init, "flags", 0) != 0 ||
                    Scalar(init, "controlpointstart", 0) != 0 || Scalar(init, "controlpointend", 1) != 1 ||
                    Text(init, "bounds") is not ("" or "0 1") || Text(init, "limitbehavior") is not ("mirror" or "loop"))
                    throw new NotSupportedException();
                var end = Point(points, 1);
                float endFlags = Scalar(end, "flags", 0);
                if (endFlags is not (0 or 2)) throw new NotSupportedException();
                bool world = endFlags == 2 && !Empty(Field(overrides, "controlpoint1"));
                rope = rope with
                {
                    End = world ? ParticleVector(overrides, "controlpoint1") : ParticleVector(end, "offset"),
                    WorldEnd = world,
                    Sequence = RopeCount(init, "count", 32, 2, 65536),
                    Mirror = Text(init, "limitbehavior") == "mirror"
                };
            }
            return rope;
        }

        private static JsonElement Point(JsonElement points, int index) =>
            points.ValueKind == JsonValueKind.Array && points.GetArrayLength() > index ? points[index] : default;

        private static int RopeCount(JsonElement item, string name, int fallback, int min, int max)
        {
            var field = Field(item, name);
            if (Empty(field)) return fallback;
            double value = Number(field, double.NaN);
            if (value < min || value > max || value != Math.Floor(value)) throw new NotSupportedException();
            return (int)value;
        }

        private ParticleVortex ReadVortex(JsonElement root, JsonElement item)
        {
            int index = RopeCount(item, "controlpoint", 0, 0, 7);
            var point = Point(Field(root, "controlpoint"), index);
            float flags = Scalar(item, "flags", 0);
            if (flags is not (0 or 1) || Scalar(point, "flags", 0) != 0)
                throw new NotSupportedException();
            var axis = ParticleVector(item, "axis", Vector3.UnitZ);
            axis = axis.LengthSquared() > 1e-12f ? Vector3.Normalize(axis) : Vector3.UnitZ;
            bool world = _cameraTrack != null;
            float inner = Scalar(item, "distanceinner", world ? 1 : 500);
            float outer = Scalar(item, "distanceouter", world ? 2 : 650);
            float speed = Scalar(item, "speedinner", world ? 1 : 2500);
            float delta = Scalar(item, "speedouter", 0) - speed;
            return new(ParticleVector(point, "offset") + ParticleVector(item, "offset"), axis, inner,
                outer == inner ? 0 : 1 / (outer - inner), speed, delta, flags == 1, ReadParticleAudio(item));
        }
    }
}
