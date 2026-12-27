using System;
using System.Numerics;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed partial class ParticleEmitter
    {
        private readonly record struct Knot(Vector3 Position, float Radius, Vector4 Color);
        private Knot[]? _knots;
        private Vector3[]? _history;
        private int[]? _recorded;
        private Vector3 _endPoint;
        private double _untilSample;
        private int _head;
        private int _run;
        private bool _tracking;

        internal bool IsRope => _config.Rope != null;
        internal bool RopeCursor => _config.Rope is { Cursor: true };

        internal bool TrackPointer(bool available)
        {
            // Retain fading segments on exit, but do not join them to the next stroke.
            if (available && !_tracking) _run++;
            _tracking = available;
            return available;
        }

        internal void InitializeRope(WallpaperRope rope, WallpaperLayer layer, int height)
        {
            _knots = new Knot[rope.Trail ? rope.Segments + 1 : _pool.Length];
            if (rope.Trail)
            {
                _history = new Vector3[_pool.Length * rope.Segments];
                _recorded = new int[_pool.Length];
            }
            _endPoint = rope.End;
            if (!rope.WorldEnd) return;
            double dx = rope.End.X - layer.CenterX, dy = height - rope.End.Y - layer.CenterY;
            var (sin, cos) = Math.SinCos(layer.Rotation * Math.PI / 180);
            _endPoint = new((float)((cos * dx + sin * dy) / layer.Width),
                (float)((sin * dx - cos * dy) / layer.Height), rope.End.Z);
        }

        private static void ApplyVortex(ref Sprite sprite, in ParticleVortex vortex, float dt)
        {
            var offset = sprite.Position - vortex.Center;
            if (vortex.Planar) offset -= Vector3.Dot(offset, vortex.Axis) * vortex.Axis;
            float radius = offset.Length();
            if (!(radius > 1e-6f)) return;
            float weight = Math.Clamp((radius - vortex.Inner) * vortex.InverseRange, 0, 1);
            float impulse = (vortex.Speed + weight * vortex.SpeedDelta) * dt;
            sprite.Velocity += Vector3.Cross(offset / radius, vortex.Axis) * impulse;
        }

        private void PrepareRope(ref Sprite sprite, long sequence, Vector3 cursor)
        {
            sprite.RopeRun = _run;
            var rope = _config.Rope!;
            var start = rope.Offset + (rope.Cursor ? cursor : Vector3.Zero);
            if (rope.Sequence == 0)
            {
                sprite.Position += start;
                sprite.SpawnPosition = sprite.Position;
                return;
            }
            int intervals = rope.Sequence - 1;
            int step = (int)(sequence % (rope.Mirror ? 2 * intervals : rope.Sequence));
            if (step > intervals) step = 2 * intervals - step;
            Vector3 axis = _endPoint - start;
            float squared = axis.LengthSquared();
            if (squared > 1e-12f)
                sprite.Position -= axis * (Vector3.Dot(axis, sprite.Position) / squared);
            sprite.Position += start + axis * (step / (float)intervals);
            sprite.SpawnPosition = sprite.Position;
        }

        private void UpdateTrails(double now)
        {
            var rope = _config.Rope!;
            if (!rope.Trail) return;
            int n = rope.Segments;
            // One timer per emitter. A late frame records the current point once, never
            // inventing points on a path that was not observed between render calls.
            _untilSample -= now - _lastTime;
            bool sample = _untilSample <= 0;
            if (sample)
            {
                _untilSample = rope.Length / n;
                _head = _head == 0 ? n - 1 : _head - 1;
            }
            for (int i = 0; i < _active; i++)
            {
                ref var sprite = ref _pool[i];
                int previous = sprite.HistorySlot;
                // Survivors compact toward lower slots in birth order, so the move
                // cannot overwrite any subsequent survivor's history.
                if (previous < 0) _recorded![i] = 0;
                else if (previous != i)
                {
                    _history.AsSpan(previous * n, n).CopyTo(_history.AsSpan(i * n, n));
                    _recorded![i] = _recorded[previous];
                }
                sprite.HistorySlot = i;
                if (!sample) continue;
                _history![i * n + _head] = sprite.Position;
                _recorded![i] = Math.Min(_recorded[i] + 1, n);
            }
        }

        private Knot EvaluateKnot(in Sprite sprite, double seconds, double opacity)
        {
            float age = (float)(seconds - sprite.Birth);
            float life = age / sprite.Life;
            var p = _config;
            double fade = life < p.FadeIn ? life / p.FadeIn : life > p.FadeOut ? (1 - life) / (1 - p.FadeOut) : 1;
            double alpha = sprite.Alpha * opacity * fade;
            if (p.AlphaChange is { } curve) alpha *= Curve(curve, life);
            if (p.OscillateAlpha is { } pulse) alpha *= Oscillate(pulse, age, sprite.Random);
            float size = sprite.Width;
            if (p.SizeChange is { } a) size *= Curve(a, life);
            if (p.SecondSizeChange is { } b) size *= Curve(b, life);
            if (p.OscillateSize is { } swell) size *= Oscillate(swell, age, sprite.Random);
            Vector3 color = sprite.Color;
            if (p.ColorChange is { } tint)
                color *= Vector3.Lerp(tint.StartValue, tint.EndValue, Progress(tint.StartTime, tint.EndTime, life));
            return new(sprite.Position, size, new(color, (float)alpha));
        }

        private int WriteRope(ParticleInstance* buffer, double seconds, double clipX,
            double clipY, double opacity, ref double budget)
        {
            var rope = _config.Rope!;
            var scaleToClip = new Vector2((float)clipX, (float)-clipY);
            var knots = _knots!;
            int written = 0;
            if (!rope.Trail)
            {
                int start = 0;
                for (int i = 0; i < _active; i++)
                {
                    knots[i] = EvaluateKnot(_pool[i], seconds, opacity);
                    if (i + 1 < _active && _pool[i + 1].RopeRun == _pool[i].RopeRun) continue;
                    int count = i + 1 - start;
                    float offset = 0, length = count - 1;
                    // During startup and for a two-point line the full texture spans the
                    // current knots. At steady emission keep V continuous as the oldest
                    // knot dies by measuring its remaining lifetime in emission intervals.
                    if (rope.SmoothUv && count > 2)
                    {
                        double lifetime = (_config.Lifetime.X + _config.Lifetime.Y) * .5;
                        double emissionRate = _config.Rate * _controls.Count;
                        double nominal = lifetime * emissionRate;
                        if (nominal > 2 && count >= nominal - 1)
                        {
                            double remaining = lifetime - (seconds - _pool[start].Birth);
                            offset = (float)Math.Clamp(remaining * emissionRate, 0, 1) - 1;
                            length = (float)(nominal - 2);
                        }
                    }
                    written += WriteStrip(buffer + First + written, knots.AsSpan(start, count), scaleToClip, offset, length, ref budget);
                    start = i + 1;
                }
                return written;
            }
            float phase = (float)Math.Clamp(1 - _untilSample * rope.Segments / rope.Length, 0, 1);
            for (int i = 0; i < _active; i++)
            {
                int count = _recorded![i];
                if (count == 0) continue;
                var head = EvaluateKnot(_pool[i], seconds, opacity);
                knots[0] = head;
                for (int j = 0; j < count; j++)
                {
                    int index = i * rope.Segments + (_head + j) % rope.Segments;
                    knots[j + 1] = head with { Position = _history![index] };
                }
                float length = count - 1 + (count < rope.Segments ? phase : 0);
                written += WriteStrip(buffer + First + written, knots.AsSpan(0, count + 1), scaleToClip, phase, length, ref budget);
            }
            return written;
        }

        private static Vector2 Right(Vector3 tangent, Vector3 fallback, float radius)
        {
            var axis = new Vector2(tangent.Y, -tangent.X);
            if (axis.LengthSquared() < 1e-10f) axis = new(fallback.Y, -fallback.X);
            return axis * (radius / Math.Max(axis.Length(), 1e-6f));
        }

        private int WriteStrip(ParticleInstance* output, ReadOnlySpan<Knot> knots, Vector2 scaleToClip,
            float phase, float length, ref double budget)
        {
            int count = knots.Length - 1;
            if (count < 1) return 0;
            var rope = _config.Rope!;
            int steps = rope.Subdivision + 1;
            int written = 0;
            // Rope runs oldest to newest and V decreases. Trail runs head to tail.
            // In a growing history the first interval occupies only its elapsed fraction.
            if (length <= 0) return 0;
            for (int i = 0; i < count; i++)
            {
                ref readonly var start = ref knots[i];
                ref readonly var end = ref knots[i + 1];
                Vector3 a = start.Position, d = end.Position;
                if (Vector3.DistanceSquared(a, d) < 1e-12f) continue;
                var first = d - knots[Math.Max(0, i - 1)].Position;
                var last = knots[Math.Min(count, i + 2)].Position - a;
                var left = Right(first, d - a, start.Radius);
                var right = Right(last, d - a, end.Radius);
                Vector3 b = a + .15f * first, c = d - .15f * last;
                float v0 = rope.Trail ? (i == 0 ? 0 : i - 1 + phase) / length : 1 - (i + phase) / length;
                float v1 = rope.Trail ? (i + phase) / length : 1 - (i + 1 + phase) / length;
                var previous = Edge(a, left, scaleToClip);
                var color = start.Color;
                float v = v0;
                for (int j = 1; j <= steps; j++)
                {
                    float s = (float)j / steps;
                    float t = s * s * (3 - 2 * s), u = 1 - t;
                    var position = a * (u * u * u) + b * (3 * u * u * t) + c * (3 * u * t * t) + d * (t * t * t);
                    var next = Edge(position, Vector2.Lerp(left, right, t), scaleToClip);
                    var nextColor = Vector4.Lerp(start.Color, end.Color, t);
                    float nextV = u * v0 + t * v1;
                    if (ReserveQuad(previous, next, ref budget))
                    {
                        output[written++] = new ParticleInstance
                        {
                            X = previous, Y = next, Color = new(v, nextV, (float)_config.Map, 0),
                            Current = color, Next = nextColor
                        };
                    }
                    previous = next;
                    color = nextColor;
                    v = nextV;
                }
            }
            return written;
        }

        private Vector4 Edge(Vector3 point, Vector2 width, Vector2 scaleToClip)
        {
            var axis = new Vector3(width, 0);
            if (!WorldSpace)
            {
                point = Vector3.Transform(point, _model);
                axis = Vector3.TransformNormal(axis, _model);
            }
            if (_transformCanvas)
            {
                point = ToCamera(point);
                axis = Vector3.TransformNormal(axis, _view.View);
            }
            float scale = (float)Project(point.Z);
            if (scale <= 0) return new(float.NaN);
            var center = (new Vector2(point.X, point.Y) + _cameraShift) * scaleToClip;
            var offset = new Vector2(axis.X, axis.Y) * scaleToClip;
            return new Vector4(center, offset.X, offset.Y) * scale;
        }

        private static bool ReserveQuad(Vector4 start, Vector4 end, ref double budget)
        {
            var delta = new Vector2(end.X - start.X, end.Y - start.Y);
            var a = new Vector2(start.Z, start.W);
            var b = new Vector2(end.Z, end.W);
            // Off-screen ribbons must not consume the budget for a later visible layer.
            static bool Outside(float p, float q, float r, float s) =>
                p - Math.Abs(r) > 1 && q - Math.Abs(s) > 1 ||
                p + Math.Abs(r) < -1 && q + Math.Abs(s) < -1;
            if (Outside(start.X, end.X, a.X, b.X) || Outside(start.Y, end.Y, a.Y, b.Y)) return false;
            // The two triangles can fold over at a tight turn. Count both absolute areas.
            static float Area(Vector2 u, Vector2 v) => Math.Abs(u.X * v.Y - u.Y * v.X);
            double cost = (Area(a, delta - b) + Area(b, delta - a)) * .25;
            if (!(cost > 0 && double.IsFinite(cost))) return false;
            cost = Math.Min(2, cost);
            if (cost > budget) return false;
            budget -= cost;
            return true;
        }
    }
}
