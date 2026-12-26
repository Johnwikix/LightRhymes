using System;
using System.Collections.Generic;
using System.Numerics;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    // Matches ParticleVS. GpuGraphics fences each non-buffered frame before this upload is reused.
    private struct ParticleInstance
    {
        internal Vector4 X, Y, Color, Current, Next;
    }

    private sealed partial class ParticleEmitter
    {
        private struct Sprite
        {
            internal int HistorySlot;
            internal int RopeRun;
            internal int Group;
            internal long Sequence;
            internal Vector3 SpawnPosition;
            internal double Birth;
            internal float Life, Width, Alpha, Rotation, Spin, Random;
            internal Vector3 Position, Velocity, Color;
        }

        private double _focalLength;
        internal void SetProjection(double verticalSpan) => _focalLength = verticalSpan * _config.FocalScale;

        // A billboard is parallel to the image plane. Perspective scales both its center
        // about the view center and its axes. Clip the depth before performing the divide.
        private double Project(float z)
        {
            if (_focalLength == 0) return 1;
            double depth = _focalLength - (_config.OriginZ + z * _config.ScaleZ);
            return depth >= 5 && depth <= Math.Max(15000, _focalLength + 1000) ? _focalLength / depth : 0;
        }
        private readonly Sprite[] _pool;
        private readonly PriorityQueue<byte, double>? _deaths;
        private readonly WallpaperParticle _config;
        private readonly uint _seed;
        private readonly bool _dynamicRate;
        private long _lastBirth;
        private double _emissions;
        private double _lastTime;
        private int _active;

        internal int First { get; }
        internal bool Additive => _config.Additive;
        internal bool Cursor => _config.Attraction is { Cursor: true };

        internal ParticleEmitter(WallpaperParticle config, int index, int first, bool dynamicRate)
        {
            First = first;
            _seed = unchecked((uint)(index + 1) * 2654435761u);
            _pool = new Sprite[config.Count];
            _dynamicRate = dynamicRate;
            if (config.Parent < 0 && (dynamicRate || config.EmitEveryFrame ||
                config.Count < Math.Ceiling(config.Rate * config.Lifetime.Y)))
                _deaths = new(config.Count);
            // Keep atlas metadata but release the original CPU pixel array after initialization.
            _config = config with { Pixels = config.Pixels with { Data = [] } };
        }

        private static float Unit(ref uint state)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return (state >> 8) * (1f / 16777216f);
        }

        private static float Range(Vector2 range, float t) => range.X + (range.Y - range.X) * t;

        private static Vector3 Sample(Vector3 min, Vector3 max, ref uint state) =>
            min + (max - min) * new Vector3(Unit(ref state), Unit(ref state), Unit(ref state));

        private Sprite Create(long sequence, double birth)
        {
            var config = _config;
            uint state = unchecked(_seed + (uint)sequence * 747796405u);
            float life = Range(config.Lifetime, MathF.Pow(Unit(ref state), config.LifetimeExponent));
            Vector3 offset;
            if (config.Box)
            {
                var direction = Sample(-Vector3.One, Vector3.One, ref state) * config.Directions;
                var extent = Vector3.Abs(direction) * (config.MaxDistance - config.MinDistance) + config.MinDistance;
                offset = new(MathF.CopySign(extent.X, direction.X), MathF.CopySign(extent.Y, direction.Y),
                    MathF.CopySign(extent.Z, direction.Z));
            }
            else
            {
                // Project a uniform sphere volume onto the requested axes before applying the inner radius.
                var (s, c) = MathF.SinCos(Unit(ref state) * MathF.Tau);
                float axis = Unit(ref state) * 2 - 1;
                float radial = MathF.Sqrt(1 - axis * axis);
                offset = new Vector3(axis, radial * c, radial * s) * config.Directions * MathF.Cbrt(Unit(ref state));
                float length = offset.Length();
                if (length > 0)
                    offset *= config.MinDistance / length + config.MaxDistance - config.MinDistance;
            }
            if (config.Sign.X != 0) offset.X = MathF.CopySign(offset.X, config.Sign.X);
            if (config.Sign.Y != 0) offset.Y = MathF.CopySign(offset.Y, config.Sign.Y);
            if (config.Sign.Z != 0) offset.Z = MathF.CopySign(offset.Z, config.Sign.Z);
            Vector3 velocity = Sample(config.VelocityMin, config.VelocityMax, ref state);
            if (config.RadialSpeed != Vector2.Zero && offset.LengthSquared() > 0)
                velocity += Vector3.Normalize(offset) * Range(config.RadialSpeed, Unit(ref state));
            if (config.TurbulentVelocity is { } wind)
            {
                float time = ((float)birth + Range(wind.Phase, Unit(ref state))) * wind.TimeScale;
                var (sin, cos) = MathF.SinCos(ParticleNoise.Line(time) * MathF.PI * wind.Scale + wind.Offset);
                velocity += new Vector3(-sin, cos, 0) * Range(wind.Speed, Unit(ref state));
            }
            return new()
            {
                Sequence = sequence, HistorySlot = -1, Birth = birth, Life = life,
                SpawnPosition = config.Origin + offset, Position = config.Origin + offset, Velocity = velocity,
                Width = Range(config.Size, MathF.Pow(Unit(ref state), config.SizeExponent)),
                Alpha = Range(config.Alpha, Unit(ref state)),
                Rotation = Range(config.Rotation, Unit(ref state)),
                Spin = Range(config.AngularVelocity, Unit(ref state)),
                Color = Vector3.Lerp(config.Color, config.ColorMax, Unit(ref state)),
                Random = Unit(ref state)
            };
        }

        private void Advance(double now, Vector3 cursor, double rateMultiplier)
        {
            if (now <= _lastTime) return;
            _expiredCount = 0;
            double first = Math.Max(_lastTime, now - _config.Lifetime.Y);
            int retained = 0;
            // Preserve birth order, especially for overlapping translucent sprites.
            for (int i = 0; i < _active; i++)
            {
                ref var sprite = ref _pool[i];
                if (now - sprite.Birth < sprite.Life) _pool[retained++] = sprite;
                else if (_groups != null) _groups[sprite.Group].Count--;
                else Expire(ref sprite, now, cursor);
            }
            _active = retained;
            double rate = _dynamicRate ? _config.Rate * Math.Clamp(rateMultiplier, 0, 100) : _config.Rate;
            if (_parent != null) EmitChildren(now, rate);
            else Emit(now, first, rate, cursor);
            for (int i = 0; i < _active; i++)
            {
                ref var sprite = ref _pool[i];
                double from = Math.Max(sprite.Birth, first);
                if (from < now) Integrate(ref sprite, from, now, cursor);
            }
            if (_config.Rope != null) UpdateTrails(now);
            _lastTime = now;
        }

        private void Emit(double now, double first, double rate, Vector3 cursor)
        {
            // Integrate rate over this interval only. Changes, including a zero rate, must
            // neither move live particles' birth times nor discard a fractional emission.
            double previous = _emissions;
            _emissions = _dynamicRate ? previous + (now - _lastTime) * rate : now * rate;
            long newest = (long)Math.Floor(_emissions);
            bool force = _config.EmitEveryFrame && rate > 0 && newest == (long)Math.Floor(previous);
            long oldest = Math.Max((long)Math.Floor(previous), newest - WallpaperScene.ParticleBirthLimit(_pool.Length));
            if (_deaths == null) oldest = Math.Max(oldest, (long)Math.Floor(Math.Max(0, first - _eventWindow) * rate));
            if (force) newest++;
            for (long emission = oldest; emission < newest; emission++)
            {
                double birth = force ? now : _dynamicRate
                    ? _lastTime + (emission + 1 - previous) / rate
                    : (emission + 1) / rate;
                long sequence = _config.EmitEveryFrame ? _lastBirth++ : emission;
                // Test the cap at the time of birth, not at the end of the current frame.
                // An expired particle can still have prevented a birth between two render calls.
                if (_deaths != null)
                {
                    while (_deaths.TryPeek(out _, out double death) && death <= birth) _deaths.Dequeue();
                    if (_deaths.Count == _pool.Length) continue;
                }
                if (_active >= _pool.Length) break;
                var sprite = Create(sequence, birth);
                if (_config.Rope != null) PrepareRope(ref sprite, sequence, cursor);
                _deaths?.Enqueue(0, birth + sprite.Life);
                if (now - birth < sprite.Life) _pool[_active++] = sprite;
                else Expire(ref sprite, now, cursor);
            }
        }

        private void Integrate(ref Sprite sprite, double from, double to, Vector3 cursor)
        {
            var p = _config;
            // Bounded substeps for pre-warm or discontinuities. Constant velocity needs only one step.
            double delta = to - from;
            int steps = p.Turbulence == null && p.Attraction == null && p.Vortex == null && p.Gravity == Vector3.Zero &&
                p.Drag == 0 && p.AngularDrag == 0 && p.AngularForce == 0 ? 1 :
                Math.Clamp((int)Math.Ceiling(delta * 60 - 1e-7), 1, 240);
            float dt = (float)(delta / steps);
            for (int i = 0; i < steps; i++)
            {
                sprite.Velocity += p.Gravity * dt;
                sprite.Position += sprite.Velocity * dt;
                sprite.Velocity *= 1 - Math.Min(.99999988f, p.Drag * dt);
                sprite.Spin += p.AngularForce * dt;
                sprite.Rotation += sprite.Spin * dt;
                sprite.Spin *= 1 - Math.Min(.99999988f, p.AngularDrag * dt);
                if (p.Vortex is { } vortex) ApplyVortex(ref sprite, vortex, dt);
                if (p.Turbulence is { } field)
                {
                    float time = (float)(from + (i + 1) * dt);
                    var point = (sprite.Position + new Vector3(time * field.TimeScale +
                        Range(field.Phase, sprite.Random))) * field.Scale;
                    sprite.Velocity += ParticleNoise.Field(point, field.Mask) * (Range(field.Speed, sprite.Random) * dt);
                }
                if (p.Attraction is { } attraction)
                {
                    Vector3 center = attraction.Origin + (attraction.Cursor ? cursor : Vector3.Zero);
                    var direction = center - sprite.Position;
                    float distance = direction.Length();
                    if (distance > 0 && distance < attraction.Threshold)
                    {
                        float amount = (1 - distance / attraction.Threshold) * attraction.Scale * dt;
                        sprite.Velocity += direction * (Math.Min(distance, amount) / distance);
                    }
                }
            }
        }

        private static float Progress(float start, float end, float t) =>
            end > start ? Math.Clamp((t - start) / (end - start), 0, 1) : t < start ? 0 : 1;

        private static float Curve(in ParticleCurve curve, float t) =>
            curve.StartValue + (curve.EndValue - curve.StartValue) * Progress(curve.StartTime, curve.EndTime, t);

        private static float Oscillate(in ParticleOscillation wave, float age, float random)
        {
            float t = (age + Range(wave.Phase, random)) * Range(wave.Frequency, random);
            return Range(wave.Scale, random * (.5f + .5f * MathF.Sin(t)));
        }

        private void Frames(WallpaperAtlas? atlas, float age, float fraction, float random,
            out Vector4 current, out Vector4 next, out float blend)
        {
            blend = 0;
            if (atlas == null)
                current = next = new(0, 0, 1, 1);
            else if (_config.Animation == WallpaperParticleAnimation.RandomFrame)
                current = next = atlas.FrameAtIndex((int)(random * atlas.FrameCount));
            else
            {
                double progress = (_config.Animation == WallpaperParticleAnimation.Sequence && atlas.Duration > 0
                    ? age / atlas.Duration : fraction) * _config.SequenceMultiplier;
                atlas.FramePairAt(progress - Math.Floor(progress), out current, out next, out blend);
            }
        }

        internal int Write(ParticleInstance* buffer, in Layer layer, Vector3 cursor, double elapsed, double clipX, double clipY,
            double x, double y, double sin, double cos, double opacity, ref double budget, double rateMultiplier = 1)
        {
            var p = _config;
            double seconds = elapsed + p.StartTime;
            Advance(seconds, cursor, rateMultiplier);
            if (_config.Rope != null)
                return WriteRope(buffer, layer, seconds, clipX, clipY, x, y, sin, cos, opacity, ref budget);
            double aspect = (double)(layer.Atlas?.Height ?? layer.PixelHeight) / (layer.Atlas?.Width ?? layer.PixelWidth);
            double xx = cos * layer.Width, xy = -sin * layer.Height;
            double yx = sin * layer.Width, yy = cos * layer.Height;
            int visible = 0;
            for (int i = 0; i < _active; i++)
            {
                ref readonly var sprite = ref _pool[i];
                float age = (float)(seconds - sprite.Birth);
                float fraction = age / sprite.Life;
                double fade = fraction < p.FadeIn ? fraction / p.FadeIn :
                    fraction > p.FadeOut ? (1 - fraction) / (1 - p.FadeOut) : 1;
                double alpha = sprite.Alpha * fade * opacity;
                if (p.AlphaChange is { } alphaCurve) alpha *= Curve(alphaCurve, fraction);
                if (p.OscillateAlpha is { } pulse) alpha *= Oscillate(pulse, age, sprite.Random);
                if (alpha <= 0) continue;
                double size = sprite.Width;
                if (p.SizeChange is { } a) size *= Curve(a, fraction);
                if (p.SecondSizeChange is { } b) size *= Curve(b, fraction);
                if (p.OscillateSize is { } swell) size *= Oscillate(swell, age, sprite.Random);
                if (size <= 0) continue;
                Vector3 position = sprite.Position;
                if (p.OscillatePosition is { } wave)
                {
                    float frequency = Range(wave.Frequency, sprite.Random);
                    float phase = Range(wave.Phase, sprite.Random) * frequency;
                    var (u, v) = MathF.SinCos(phase + age * frequency);
                    var (u0, v0) = MathF.SinCos(phase);
                    position += new Vector3(u - u0, v - v0, u0 - u) * wave.Mask * Range(wave.Scale, sprite.Random);
                }
                double perspective = Project(position.Z);
                if (perspective <= 0) continue;
                double cx = (x + xx * position.X - xy * position.Y) * clipX * perspective;
                double cy = (y + yx * position.X - yy * position.Y) * clipY * perspective;
                size *= perspective;
                var (s, c) = Math.SinCos(sprite.Rotation);
                double height = size * aspect;
                if (p.TrailLength > 0)
                {
                    var speed = new Vector2(sprite.Velocity.X, sprite.Velocity.Y);
                    double length = speed.Length();
                    if (length <= 1e-6) continue;
                    s = speed.X / length;
                    c = speed.Y / length;
                    height *= Math.Min(length * p.TrailLength, p.TrailMaxLength);
                }
                double ax = (xx * c + xy * s) * clipX * size;
                double ay = (yx * c + yy * s) * clipY * size;
                double bx = (xy * c - xx * s) * clipX * height;
                double by = (yy * c - yx * s) * clipY * height;
                if (Math.Abs(cx) > 1 + .5 * (Math.Abs(ax) + Math.Abs(bx)) ||
                    Math.Abs(cy) > 1 + .5 * (Math.Abs(ay) + Math.Abs(by))) continue;
                double coverage = Math.Min(1, Math.Abs(ax * by - ay * bx) * .25);
                if (!(coverage <= budget)) continue;
                budget -= coverage;
                Vector3 color = sprite.Color;
                if (p.ColorChange is { } tint)
                    color *= Vector3.Lerp(tint.StartValue, tint.EndValue, Progress(tint.StartTime, tint.EndTime, fraction));
                Frames(layer.Atlas, age, fraction, sprite.Random, out var current, out var next, out float blend);
                // Single stores only: mapped upload memory may be write-combined.
                buffer[First + visible++] = new ParticleInstance
                {
                    X = new((float)ax, (float)bx, (float)cx, (float)alpha),
                    Y = new((float)ay, (float)by, (float)cy, blend),
                    Color = new(color, (float)p.Map), Current = current, Next = next
                };
            }
            return visible;
        }
    }
}
