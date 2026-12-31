using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal enum ParticlePathEnd { Automatic, Stop, Repeat, Mirror, Delete, Release }
internal enum ParticlePathTravel { Distance, Percent, Lifetime }
internal sealed record ParticlePathMotion(bool Additive, ParticlePathTravel Travel, ParticlePathEnd EndBehavior,
    Vector2 Range, Vector2 Speed, float Laps);
internal sealed record ParticlePathSpawn(Vector2 Range, Vector3 Direction, float Exponent, int Count, bool Mirror);
internal readonly record struct ParticlePathForce(Vector2 Range, float Strength, float Attraction, float Damping, float Radius);

// Arc lengths belong to the path layer's local space. Layer transforms affect
// rendered distance and tangent velocity, but not time to the next waypoint.
internal sealed partial class WallpaperParticlePath
{
    // Worst-case segment tests per particle across all force operators and
    // replay steps, including paths where every bounding box overlaps.
    internal const int ForceBudget = 2048;
    internal readonly record struct Knot(Vector3 Position, Vector3 Incoming, Vector3 Outgoing, bool Automatic);
    private readonly record struct Tangents(Vector3 Start, Vector3 End);
    private readonly record struct Bounds(Vector3 Min, Vector3 Max)
    {
        internal float DistanceSquared(Vector3 point) => Vector3.DistanceSquared(point, Vector3.Clamp(point, Min, Max));
    }

    private const int LeafSize = 4;
    private readonly Vector3[] _points;
    private readonly Tangents[] _tangents;
    private readonly double[] _distances;
    private int _last;
    private readonly int _quality;
    private uint _revision;
    internal int? SourceId { get; init; }
    internal WallpaperScriptPose? Pose { get; set; }
    internal readonly Matrix4x4 World;
    internal readonly bool Closed;
    internal double Length => _distances[_last];
    internal int SegmentCount => _last;

    internal WallpaperParticlePath(Span<Knot> knots, bool closed, int quality, Matrix4x4 world, int budget)
    {
        World = world;
        Closed = closed;
        _quality = quality;
        _points = new Vector3[budget + 1];
        _tangents = new Tangents[budget];
        _distances = new double[budget + 1];
        if (!Rebuild(knots)) throw new NotSupportedException();
        Array.Resize(ref _points, _last + 1);
        Array.Resize(ref _tangents, _last);
        Array.Resize(ref _distances, _last + 1);
    }

    // Animated handles can change subdivision topology. Reuse the full
    // reservation; never publish a partial curve when it exceeds capacity.
    private bool Rebuild(Span<Knot> knots)
    {
        SetAutomaticHandles(knots, Closed);
        int curves = Closed ? knots.Length : knots.Length - 1;
        int depth = 10;
        while (curves * ((1 << depth) + 1) > 65536) depth--;
        int tolerance = 1 << (2 * (2 - _quality));
        _last = 0;
        _points[0] = knots[0].Position;
        for (int i = 0; i < curves; i++)
        {
            ref readonly var a = ref knots[i];
            ref readonly var b = ref knots[(i + 1) % knots.Length];
            var outgoing = a.Position + a.Outgoing;
            var incoming = b.Position + b.Incoming;
            if (a.Position == b.Position && a.Outgoing == default && b.Incoming == default) continue;
            if (!Subdivide(a.Position, outgoing, incoming, b.Position, depth))
            {
                _last = 0;
                return false;
            }
        }
        for (int i = 1; i <= _last; i++)
            _distances[i] = _distances[i - 1] + Vector3.Distance(_points[i - 1], _points[i]);
        _revision++;
        return true;

        // de Casteljau subdivision preserves each original corner's independent
        // incoming and outgoing tangents without zero-length search segments.
        bool Subdivide(Vector3 a, Vector3 b, Vector3 c, Vector3 d, int remaining)
        {
            var chord = d - a;
            var first = Direction(b - a, c - a, chord);
            var last = Direction(d - c, d - b, chord);
            if (remaining == 0 || (Flat(b - a, chord, first) && Flat(d - c, chord, last)))
            {
                if (Vector3.DistanceSquared(_points[_last], d) <= 1e-14f) return true;
                if (_last >= _tangents.Length) return false;
                _tangents[_last] = new(Unit(first), Unit(last));
                _points[++_last] = d;
                return true;
            }
            var ab = (a + b) * .5f;
            var bc = (b + c) * .5f;
            var cd = (c + d) * .5f;
            var left = (ab + bc) * .5f;
            var right = (bc + cd) * .5f;
            var mid = (left + right) * .5f;
            return Subdivide(a, ab, left, mid, remaining - 1) &&
                Subdivide(mid, right, cd, d, remaining - 1);
        }

        static Vector3 Direction(Vector3 first, Vector3 second, Vector3 chord) =>
            first.LengthSquared() > 1.192093e-7f ? first : second.LengthSquared() > 1.192093e-7f ? second : chord;

        bool Flat(Vector3 handle, Vector3 chord, Vector3 direction)
        {
            float squared = chord.LengthSquared();
            float t = squared == 0 ? 0 : Math.Clamp(Vector3.Dot(handle, chord) / squared, 0, 1);
            return (handle - t * chord).LengthSquared() <= .0625f * tolerance &&
                Vector3.Dot(direction, chord) >= 0 &&
                Vector3.Cross(direction, chord).LengthSquared() <= .0025f * tolerance * direction.LengthSquared() * squared;
        }
    }

    private static Vector3 Unit(Vector3 value) =>
        value.LengthSquared() > 1e-14f ? Vector3.Normalize(value) : default;

    // The circular tangent weights each unit chord by the opposite chord's
    // length. Endpoints reflect the neighbouring tangent across the only chord.
    private static void SetAutomaticHandles(Span<Knot> knots, bool closed)
    {
        for (int i = closed ? 0 : 1; i < (closed ? knots.Length : knots.Length - 1); i++)
        {
            ref var knot = ref knots[i];
            if (!knot.Automatic) continue;
            var before = knot.Position - knots[(i + knots.Length - 1) % knots.Length].Position;
            var after = knots[(i + 1) % knots.Length].Position - knot.Position;
            var tangent = Unit(Unit(before) * after.Length() + Unit(after) * before.Length());
            if (tangent == default) tangent = Unit(before + after);
            knot = knot with { Incoming = -Handle(tangent, before), Outgoing = Handle(tangent, after) };
        }
        if (closed) return;
        var start = knots[1].Position - knots[0].Position;
        var end = knots[^1].Position - knots[^2].Position;
        if (knots[0].Automatic)
            knots[0] = knots[0] with { Outgoing = Endpoint(start, -knots[1].Incoming) };
        if (knots[^1].Automatic)
            knots[^1] = knots[^1] with { Incoming = -Endpoint(end, knots[^2].Outgoing) };

        static Vector3 Handle(Vector3 tangent, Vector3 chord)
        {
            float scale = 1 + Vector3.Dot(tangent, Unit(chord));
            return scale > 1e-5f ? tangent * (2f / 3 * chord.Length() / scale) : default;
        }

        static Vector3 Endpoint(Vector3 chord, Vector3 adjacent)
        {
            if (adjacent == default) return chord / 3;
            var axis = Unit(chord);
            var direction = Unit(adjacent);
            return Handle(2 * Vector3.Dot(direction, axis) * axis - direction, chord);
        }
    }

    internal Vector3 Sample(double progress, out Vector3 tangent)
    {
        double distance = Math.Clamp(progress, 0, 1) * Length;
        int a = 0, b = _last;
        while (a + 1 < b)
        {
            int mid = (a + b) >> 1;
            if (_distances[mid] > distance) b = mid;
            else a = mid;
        }
        float t = (float)((distance - _distances[a]) / (_distances[b] - _distances[a]));
        ref readonly var handles = ref _tangents[a];
        tangent = Unit(Vector3.Lerp(handles.Start, handles.End, t));
        if (tangent == default) tangent = Unit(_points[b] - _points[a]);
        return Vector3.Lerp(_points[a], _points[b], t);
    }

    // A nonuniform scale changes which point is closest. Birth projection and
    // force operators both search the emitter's current simulation space.
    internal sealed class Index
    {
        private readonly WallpaperParticlePath _source;
        private readonly Vector3[] _points;
        private readonly Bounds[] _bounds;
        private Matrix4x4 _transform;
        private uint _revision;

        internal Index(WallpaperParticlePath source)
        {
            _source = source;
            _points = new Vector3[source._points.Length];
            // Four segments per leaf and at most ten levels at the path limit.
            int leaves = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, (source._tangents.Length + LeafSize - 1) / LeafSize));
            _bounds = new Bounds[2 * leaves];
        }

        internal void Refit(in Matrix4x4 transform)
        {
            if (_revision == _source._revision && _transform == transform) return;
            _revision = _source._revision;
            _transform = transform;
            for (int i = 0; i <= _source._last; i++)
                _points[i] = Vector3.Transform(_source._points[i], transform);
            BuildBounds(1, 0, _source._last);
        }

        private Bounds BuildBounds(int node, int first, int last)
        {
            if (last - first <= LeafSize)
            {
                var min = _points[first];
                var max = min;
                for (int i = first + 1; i <= last; i++)
                {
                    min = Vector3.Min(min, _points[i]);
                    max = Vector3.Max(max, _points[i]);
                }
                return _bounds[node] = new(min, max);
            }
            int mid = (first + last) >> 1;
            var left = BuildBounds(2 * node, first, mid);
            var right = BuildBounds(2 * node + 1, mid, last);
            return _bounds[node] = new(Vector3.Min(left.Min, right.Min), Vector3.Max(left.Max, right.Max));
        }

        internal double Nearest(Vector3 point, Vector2 range)
        {
            double start = Math.Min(range.X, range.Y) * _source.Length;
            double end = Math.Max(range.X, range.Y) * _source.Length;
            double best = start;
            float error = float.PositiveInfinity;
            Search(1, 0, _source._last, point, start, end, ref best, ref error);
            return best / _source.Length;
        }

        private void Search(int node, int first, int last, Vector3 point, double start, double end, ref double best, ref float error)
        {
            var distances = _source._distances;
            if (distances[first] > end || distances[last] < start) return;
            if (last - first > LeafSize)
            {
                int mid = (first + last) >> 1;
                float left = _bounds[2 * node].DistanceSquared(point);
                float right = _bounds[2 * node + 1].DistanceSquared(point);
                // Test the farther box against the improved bound from the near
                // branch. Keep ties for the earliest segment at a crossing.
                if (left <= right && left <= error) Search(2 * node, first, mid, point, start, end, ref best, ref error);
                if (right <= error) Search(2 * node + 1, mid, last, point, start, end, ref best, ref error);
                if (left > right && left <= error) Search(2 * node, first, mid, point, start, end, ref best, ref error);
                return;
            }
            for (int i = first + 1; i <= last; i++)
            {
                if (distances[i] < start || distances[i - 1] > end) continue;
                Vector3 delta = _points[i] - _points[i - 1];
                Vector3 relative = point - _points[i - 1];
                float length = delta.LengthSquared();
                float t = length <= 1e-12f ? 0 : Math.Clamp(Vector3.Dot(relative, delta) / length, 0, 1);
                double span = distances[i] - distances[i - 1];
                if (distances[i - 1] < start) t = Math.Max(t, (float)((start - distances[i - 1]) / span));
                if (distances[i] > end) t = Math.Min(t, (float)((end - distances[i - 1]) / span));
                float squared = (relative - t * delta).LengthSquared();
                if (squared > error) continue;
                double candidate = double.Lerp(distances[i - 1], distances[i], t);
                if (squared == error && candidate >= best) continue;
                error = squared;
                best = candidate;
                if (error == 0) break;
            }
        }
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly Dictionary<int, WallpaperParticlePath?> _particlePaths = [];
        private int _pathSamplesRemaining = 32768;

        private static Vector2 PathInterval(JsonElement item) =>
            Vector2.Clamp(Pair(item, "start", "end", 0, 1), Vector2.Zero, Vector2.One);

        private ParticleSpawn ReadPathSpawn(JsonElement item, float speed)
        {
            int count = Enabled(item, "sequential")
                ? Math.Max(1, (int)MathF.Ceiling(Scalar(item, "sequencecount", 32))) : 0;
            string behavior = Text(item, "limitbehavior");
            if (behavior is not ("" or "mirror" or "repeat" or "loop"))
                throw new NotSupportedException();
            var direction = ParticleVector(item, "direction", Vector3.UnitX);
            if (direction.LengthSquared() <= 1e-12f) direction = Vector3.UnitX;
            var placement = new ParticlePathSpawn(PathInterval(item), Vector3.Normalize(direction),
                Math.Max(.0001f, Scalar(item, "exponent", 1)), count, behavior == "mirror");
            return new(false, default, default, default, default, default,
                Pair(item, "speedmin", "speedmax", 0, 0) * speed, ReadParticleAudio(item), placement);
        }

        private static ParticlePathMotion ReadPathMotion(JsonElement item, float speed) =>
            new(Scalar(item, "mode", 0) >= 1,
                (ParticlePathTravel)Math.Clamp((int)Scalar(item, "travelmode", 0), 0, 2),
                (ParticlePathEnd)Math.Clamp((int)Scalar(item, "endbehavior", 0), 0, 5),
                PathInterval(item), Pair(item, "speedmin", "speedmax", 100, 100) * speed,
                Scalar(item, "laps", 1, 0));

        private WallpaperParticlePath? ResolveParticlePath(JsonElement item)
        {
            var dependencies = Field(item, "dependencies");
            if (Empty(dependencies)) return null;
            if (dependencies.ValueKind != JsonValueKind.Array || dependencies.GetArrayLength() > 128)
                throw new NotSupportedException();
            int? id = null;
            foreach (var dependency in dependencies.EnumerateArray())
            {
                if (Text(dependency, "type") != "path" || Scalar(dependency, "index", 0) != 0) continue;
                if (WallpaperScriptLayers.Id(dependency) is not int key) throw new NotSupportedException();
                id = key;
                break;
            }
            if (!id.HasValue || !_objects.TryGetValue(id.Value, out var node)) return null;
            if (node == null) throw new NotSupportedException();
            if (_particlePaths.TryGetValue(id.Value, out var cached)) return cached;
            var owner = node.Instance;
            var path = Field(owner, "path");
            var points = Field(path, "points");
            if (points.ValueKind != JsonValueKind.Array) throw new NotSupportedException();
            int count = points.GetArrayLength();
            if (count < 2) return null;
            // Reject cycles before linking the transform graph. A hidden
            // path still supplies geometry, even under a hidden parent.
            for (int depth = 0; ; depth++)
            {
                if (depth >= 32) throw new NotSupportedException();
                if (node.ParentId is not int parent) break;
                if (!_objects.TryGetValue(parent, out node) || node == null) throw new NotSupportedException();
            }
            var pose = ReadPose(owner, out _, dynamicVisibility: true);
            bool closed = Enabled(path, "closed");
            int quality = Math.Clamp((int)Scalar(owner, "pathquality", 1), 0, 2);
            int curves = closed ? count : count - 1;
            if (curves > 256 || _pathSamplesRemaining <= 0)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                throw new NotSupportedException();
            }
            var knots = new WallpaperParticlePath.Knot[count];
            bool animated = false;
            for (int i = 0; i < count; i++)
            {
                var point = points[i];
                int mode = RopeCount(point, "mode", 0, 0, 3);
                if (Empty(Field(point, "position"))) throw new InvalidDataException();
                animated |= Changes(Field(point, "position")) || mode is 1 or 2 &&
                    (Changes(Field(point, "incoming")) || Changes(Field(point, "outgoing")));
                var incoming = ParticleVector(point, "incoming");
                var outgoing = ParticleVector(point, "outgoing");
                if (mode == 1)
                {
                    if (Empty(Field(point, "incoming"))) incoming = -outgoing;
                    if (Empty(Field(point, "outgoing"))) outgoing = -incoming;
                }
                knots[i] = new(ParticleVector(point, "position"), mode == 3 ? default : incoming,
                    mode == 3 ? default : outgoing, mode == 0);
            }
            try
            {
                int capacity = Math.Min(2048, _pathSamplesRemaining);
                var result = new WallpaperParticlePath(knots, closed, quality, pose.World, capacity)
                {
                    SourceId = id,
                    Animation = animated ? new(knots, capacity) : null
                };
                _pathSamplesRemaining -= result.Capacity;
                _particlePaths[id.Value] = animated || result.Length > 1e-6 ? result : null;
            }
            catch (NotSupportedException)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                throw;
            }
            return _particlePaths[id.Value];

            static bool Changes(JsonElement field) => !Empty(Field(field, "script")) || !Empty(Field(field, "animation"));
        }
    }
}
