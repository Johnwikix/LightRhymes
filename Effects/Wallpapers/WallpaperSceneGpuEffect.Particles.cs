using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    internal int ParticleFillSkips { get; private set; }

    // Matches ParticleVS. GpuGraphics fences each non-buffered frame before this upload is reused.
    private struct ParticleInstance
    {
        internal Vector4 X, Y, Color, Current, Next, Projection, Tangents;
    }

    private sealed partial class ParticleEmitter
    {
        internal int FillSkips { get; private set; }
        internal bool FinalInOrder { get; set; }

        private struct Sprite
        {
            internal int HistorySlot;
            internal int RopeRun;
            internal int Group;
            internal long Sequence;
            internal Vector3 SpawnPosition;
            internal double Birth, Death, CreatedAt;
            internal PathState Path;
            internal float Life, Width, Alpha, Rotation, Spin, Random;
            internal Vector3 Position, Velocity, Color;
            internal Vector2 Tilt, TiltSpeed;
        }

        // No death queue, velocity integration or per-frame pool compaction.
        // Keep the birth pose even for points outside the current viewport.
        private readonly record struct StationarySprite(Vector3 Position, Vector3 Color, Vector2 Tilt,
            float Width, float Alpha, float Rotation, float Random, Vector2 InitialWave);
        private readonly StationarySprite[]? _stationary;
        private readonly CompactSprite[]? _compact;

        private struct CompactSprite(in Sprite source)
        {
            internal double Birth = source.Birth;
            internal Vector3 Position = source.Position, Velocity = source.Velocity, Color = source.Color;
            internal float Life = source.Life, Width = source.Width, Alpha = source.Alpha;
            internal float Rotation = source.Rotation, Random = source.Random;

            internal readonly Sprite Expand() => new()
            {
                Birth = Birth, Death = Birth + Life, Life = Life,
                Position = Position, Velocity = Velocity, Color = Color,
                Width = Width, Alpha = Alpha, Rotation = Rotation, Random = Random
            };
        }

        private double _focalLength;
        internal float CanvasDistance => (float)_focalLength;
        private Vector2 _cameraShift;
        internal void SetCameraShift(Vector2 shift) => _cameraShift = new(shift.X, -shift.Y);
        internal void SetProjection(double verticalSpan, double overrideScale = 0) =>
            _focalLength = verticalSpan * (_projectionScale > 0 && overrideScale > 0 ? overrideScale : _projectionScale);

        // Rope edges are already positioned in world space before this divide.
        private double Project(float z)
        {
            if (_focalLength == 0) return 1;
            double depth = _focalLength - z;
            return depth >= 5 && depth <= Math.Max(15000, _focalLength + 1000) ? _focalLength / depth : 0;
        }
        private readonly Sprite[] _pool;
        private readonly PriorityQueue<byte, double>? _deaths;
        private readonly WallpaperParticle _config;
        private readonly Vector3[] _attractionCenters;
        private readonly uint _seed;
        private readonly bool _dynamicRate;
        private readonly bool _constantMotion;
        private long _lastBirth;
        private double _streamStart = -1;
        private bool _burstPending = true;
        private long _resumeRateAfter;
        private double _emissions;
        private double _secondaryEmissions;
        private float _windGain = 1;
        private Vector2 _turbulenceGain = Vector2.One;
        private float _primaryGain = 1, _secondaryGain = 1;
        private double _lastTime;
        private double _elapsed;
        private WallpaperParticleControls _controls;
        internal WallpaperParticleControls Defaults => _config.Controls;
        private int _active;
        private float _originZ, _scaleZ;
        private Vector2 _tilt;
        private Vector3 _instanceColor = Vector3.One;
        private double _projectionScale;
        private WallpaperParticlePlayback _playback = new(0, 1, 0);
        private int _pendingEmission;

        internal int First { get; }
        internal bool Additive => _config.Additive;
        internal bool Cursor => _config.UsesCursor;

        internal ParticleEmitter(WallpaperParticle config, int index, int first, bool dynamicRate,
            Dictionary<WallpaperParticlePath, WallpaperParticlePath>? paths = null)
        {
            First = first;
            if (config.ReplaySteps > 0) _maxSteps = Math.Min(_maxSteps, config.ReplaySteps);
            _attractionCenters = config.Attractions.Length == 0 ? [] : new Vector3[config.Attractions.Length];
            _seed = unchecked((uint)(index + 1) * 2654435761u);
            if (config.StationaryCount > 0)
            {
                if (dynamicRate || config.Parent >= 0 || !config.StationaryBurst ||
                    config.StationaryCount > Math.Min(config.Burst, 2 * config.Count) ||
                    sizeof(StationarySprite) * 2 > sizeof(Sprite)) throw new InvalidDataException();
                _pool = [];
                _stationary = new StationarySprite[config.StationaryCount];
            }
            else if (config.CompactSlots != 0)
            {
                // Allow for a 16-byte (byte, double) expiry queue node even
                // for a stream that does not need one. No extra upload slots.
                if (!config.CanCompact || config.CompactSlots <= 0 || config.Count > 2 * config.CompactSlots ||
                    (sizeof(CompactSprite) + 16) * 2 > sizeof(Sprite)) throw new InvalidDataException();
                _pool = [];
                _compact = new CompactSprite[config.Count];
            }
            else _pool = new Sprite[config.Count];
            _dynamicRate = dynamicRate || config.Spawn.Audio.Enabled || config.SecondaryFraction > 0;
            if (config.Path is { } path)
            {
                var geometry = path.ForPlayback(paths);
                if (geometry != path) config = config with { Path = geometry };
                if (config.PathForces.Length != 0 || config.PathMotion != null &&
                    (config.Spawn.Path == null || config.SecondaryFraction > 0 && config.Secondary.Path == null))
                    _pathIndex = new(geometry);
                _livePathDeath = config.PathMotion?.EndBehavior == ParticlePathEnd.Delete &&
                    (geometry.Animation != null || Array.Exists(config.Motion,
                        static op => op.Kind == ParticleMotionKind.Path && op.Blend != null));
            }
            _constantMotion = config.Gravity == default && config.Drag == 0 && config.AngularDrag == 0 &&
                config.AngularForce == 0 && config.TiltForce == default &&
                Array.TrueForAll(config.Motion, static command => command.Blend == null &&
                    command.Kind is ParticleMotionKind.Movement or ParticleMotionKind.Angular or ParticleMotionKind.Path);
            _originZ = (float)config.OriginZ;
            _scaleZ = (float)config.ScaleZ;
            _tilt = config.Tilt;
            _projectionScale = config.FocalScale;
            if (_stationary == null && config.Parent < 0 && (_dynamicRate || config.LimitOnePerFrame ||
                config.Count < config.Burst + Math.Ceiling(config.Rate * config.Controls.Count * config.Lifetime.Y)))
                _deaths = new(config.Count);
            // Keep atlas metadata but release the original CPU pixel array after initialization.
            _config = config with { Pixels = config.Pixels with { Data = [] }, Normal = null };
        }

        // Standalone sprite emitters have no group or rope history to reset.
        internal void Restart()
        {
            _active = 0;
            _expiredCount = 0;
            _lastBirth = 0;
            _streamStart = -1;
            _burstPending = true;
            _resumeRateAfter = 0;
            _lastTime = 0;
            _elapsed = 0;
            _emissions = 0;
            _secondaryEmissions = 0;
            _primaryPathSequence = 0;
            _secondaryPathSequence = 0;
            _deaths?.Clear();
        }

        private void ResetPlayback()
        {
            _playback = new(0, 1, 0);
            _pendingEmission = 0;
        }

        internal void ApplyPlayback(WallpaperParticlePlayback next, double start)
        {
            if (_playback.Epoch != next.Epoch || _playback.State == 0 && next.State == 1)
            {
                Restart();
                StartedAt = start;
                _pendingEmission = 0;
            }
            int previous = _playback.Epoch == next.Epoch ? _playback.Requested : 0;
            int requested = Math.Clamp(next.Requested - previous, 0, _config.Count);
            _pendingEmission = Math.Min(_pendingEmission + requested, _config.Count);
            _playback = next;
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

        private Sprite Create(long sequence, double birth, bool secondary = false)
        {
            var config = _config;
            var spawn = secondary ? config.Secondary : config.Spawn;
            uint state = unchecked(_seed + (uint)sequence * 747796405u);
            float life = Range(config.Lifetime, MathF.Pow(Unit(ref state), config.LifetimeExponent));
            Vector3 offset;
            Vector3 pathDirection = default;
            double? progress = null;
            if (spawn.Path is { } placement)
                progress = SpawnAlongPath(placement, secondary, ref state, out offset, out pathDirection);
            else if (spawn.Box)
            {
                var direction = Sample(-Vector3.One, Vector3.One, ref state) * spawn.Directions;
                var extent = Vector3.Abs(direction) * (spawn.MaxDistance - spawn.MinDistance) + spawn.MinDistance;
                offset = new(MathF.CopySign(extent.X, direction.X), MathF.CopySign(extent.Y, direction.Y),
                    MathF.CopySign(extent.Z, direction.Z));
            }
            else
            {
                // Project a uniform sphere volume onto the requested axes before applying the inner radius.
                var (s, c) = MathF.SinCos(Unit(ref state) * MathF.Tau);
                float axis = Unit(ref state) * 2 - 1;
                float radial = MathF.Sqrt(1 - axis * axis);
                offset = new Vector3(axis, radial * c, radial * s) * spawn.Directions * MathF.Cbrt(Unit(ref state));
                float length = offset.Length();
                if (length > 0)
                    offset *= spawn.MinDistance / length + spawn.MaxDistance - spawn.MinDistance;
            }
            if (spawn.Sign.X != 0) offset.X = MathF.CopySign(offset.X, spawn.Sign.X);
            if (spawn.Sign.Y != 0) offset.Y = MathF.CopySign(offset.Y, spawn.Sign.Y);
            if (spawn.Sign.Z != 0) offset.Z = MathF.CopySign(offset.Z, spawn.Sign.Z);
            Vector3 velocity;
            if (config.VelocityExponent == 1)
                velocity = Sample(config.VelocityMin, config.VelocityMax, ref state);
            else
            {
                float power = config.VelocityExponent;
                var fraction = new Vector3(MathF.Pow(Unit(ref state), power), MathF.Pow(Unit(ref state), power),
                    MathF.Pow(Unit(ref state), power));
                velocity = config.VelocityMin + (config.VelocityMax - config.VelocityMin) * fraction;
            }
            if (spawn.Path != null)
                pathDirection *= Range(spawn.RadialSpeed, Unit(ref state));
            else if (spawn.RadialSpeed != Vector2.Zero && offset.LengthSquared() > 0)
                velocity += Vector3.Normalize(offset) * Range(spawn.RadialSpeed, Unit(ref state));
            if (config.TurbulentVelocity is { } wind)
            {
                float time = ((float)birth + Range(wind.Phase, Unit(ref state))) * wind.TimeScale;
                var (sin, cos) = MathF.SinCos(ParticleNoise.Line(time) * MathF.PI * wind.Scale + wind.Offset);
                var axis = config.WindAxis;
                var forward = config.WindForward;
                var direction = cos * forward + sin * Vector3.Cross(axis, forward) +
                    (1 - cos) * Vector3.Dot(axis, forward) * axis;
                velocity += direction * (Range(wind.Speed, Unit(ref state)) * _windGain);
            }
            // Path positions and radial speeds already use simulation space.
            // Random and turbulent velocity initializers use emitter axes.
            if (spawn.Path != null)
                velocity = (WorldSpace ? Vector3.TransformNormal(velocity, _model) : velocity) + pathDirection;
            // Sample all randomized channels, even when a color override is
            // active, so the remaining seed sequence stays reproducible.
            var particle = new Sprite
            {
                Sequence = sequence, HistorySlot = -1, CreatedAt = _lastTime,
                Birth = birth, Death = birth + life, Life = life,
                SpawnPosition = spawn.Origin + offset, Position = spawn.Origin + offset, Velocity = velocity,
                Width = Math.Min(65536, Range(config.Size, MathF.Pow(Unit(ref state), config.SizeExponent)) * _controls.Size),
                Alpha = Range(config.Alpha, Unit(ref state)) * _controls.Alpha,
                Rotation = Range(config.Rotation, Unit(ref state)),
                Spin = Range(config.AngularVelocity, Unit(ref state)),
                Color = Vector3.Lerp(config.Color, config.ColorMax, Unit(ref state)),
                Random = Unit(ref state),
                Tilt = config.TiltMin + (config.TiltMax - config.TiltMin) * new Vector2(Unit(ref state), Unit(ref state)),
                TiltSpeed = config.SpinMin + (config.SpinMax - config.SpinMin) * new Vector2(Unit(ref state), Unit(ref state))
            };
            particle.Color = (_controls.Color ?? particle.Color) * (config.MaterialBrightness * _controls.Brightness);
            if (config.PathMotion is { } motion) StartPath(ref particle, motion, progress, ref state);
            return particle;
        }

        private void Advance(double now, Vector3 cursor, double rateMultiplier)
        {
            if (_stationary != null)
            {
                if (now >= _config.Lifetime.Y) _active = 0;
                else if (_active == 0 && now > 0)
                {
                    for (int i = 0; i < _stationary.Length; i++)
                    {
                        var s = Create(i, 0);
                        if (WorldSpace) PlaceInWorld(ref s);
                        var initial = _config.OscillatePosition is { } wave ? PositionWave(wave, 0, s.Random) : default;
                        _stationary[i] = new(s.Position, s.Color, s.Tilt, s.Width, s.Alpha, s.Rotation, s.Random, initial);
                    }
                    _active = _stationary.Length;
                }
                _lastTime = now;
                return;
            }
            if (now <= _lastTime)
            {
                if (_pendingEmission > 0) EmitRequested(now);
                return;
            }
            _expiredCount = 0;
            double first = Math.Max(_lastTime, now - _config.Lifetime.Y);
            if (_compact != null)
            {
                AdvanceCompact(now, first, cursor, rateMultiplier);
                _lastTime = now;
                return;
            }
            int retained = 0;
            // Preserve birth order, especially for overlapping translucent sprites.
            for (int i = 0; i < _active; i++)
            {
                ref var sprite = ref _pool[i];
                if (now < sprite.Death) _pool[retained++] = sprite;
                else if (_groups != null) _groups[sprite.Group].Count--;
                else Expire(ref sprite, cursor);
            }
            _active = retained;
            double rate = _config.Rate * rateMultiplier;
            if (_parent != null)
            {
                AdvanceChildren(now, rate * _primaryGain, cursor);
                _lastTime = now;
                return;
            }
            if (_config.SecondaryFraction != 0) EmitPair(now, rate, cursor);
            else Emit(now, first, rate * _primaryGain, cursor);
            if (_pendingEmission > 0) EmitRequested(now);
            retained = 0;
            for (int i = 0; i < _active; i++)
            {
                ref var sprite = ref _pool[i];
                double from = Math.Max(sprite.Birth, first);
                if (from < now) Integrate(ref sprite, from, now, cursor);
                if (!_livePathDeath) continue;
                if (sprite.Death <= now)
                {
                    if (_expired != null && _expiredCount < _expired.Length && sprite.Death > _lastTime)
                        _expired[_expiredCount++] = sprite;
                    continue;
                }
                if (i != retained) _pool[retained] = sprite;
                retained++;
            }
            if (_livePathDeath && retained != _active)
            {
                _active = retained;
                // A moving endpoint invalidates the deadline predicted at birth.
                if (_deaths != null)
                {
                    _deaths.Clear();
                    for (int i = 0; i < retained; i++) _deaths.Enqueue(0, _pool[i].Death);
                }
            }
            if (_config.Rope != null) UpdateTrails(now);
            _lastTime = now;
        }

        private void Store(in Sprite particle)
        {
            if (_compact != null) _compact[_active++] = new(particle);
            else _pool[_active++] = particle;
        }

        private void AdvanceCompact(double now, double first, Vector3 cursor, double rateMultiplier)
        {
            var points = _compact!;
            int retained = 0;
            for (int i = 0; i < _active; i++)
            {
                ref var point = ref points[i];
                if (point.Birth + point.Life <= now) continue;
                if (i != retained) points[retained] = point;
                retained++;
            }
            _active = retained;
            Emit(now, first, _config.Rate * rateMultiplier * _primaryGain, cursor);
            if (_pendingEmission > 0) EmitRequested(now);
            if (_config.Motion.Length == 0) return;
            for (int i = 0; i < _active; i++)
            {
                ref var point = ref points[i];
                var sprite = point.Expand();
                Integrate(ref sprite, Math.Max(point.Birth, first), now, cursor);
                point.Position = sprite.Position;
                point.Velocity = sprite.Velocity;
            }
        }

        private void EmitRequested(double now)
        {
            // Only independent sprite systems get a playback binding. Reuse the
            // admitted pool, including for explicit bursts while emission is paused.
            int requested = Math.Min(_pendingEmission, _config.Count - _active);
            _pendingEmission = 0;
            if (!_pathAvailable && _config.Spawn.Path != null) return;
            while (_deaths!.TryPeek(out _, out double death) && death <= now) _deaths.Dequeue();
            int limit = Math.Min(requested, WallpaperScene.ParticleBirthLimit(_config.DrawCount));
            for (int i = 0; i < limit && _deaths.Count < _config.Count; i++)
            {
                var particle = Create(-(long)_playback.Requested + i, now);
                if (WorldSpace) PlaceInWorld(ref particle);
                if (particle.Death <= now) continue;
                _deaths.Enqueue(0, particle.Death);
                Store(particle);
            }
        }

        private void EmitPair(double now, double rate, Vector3 cursor)
        {
            if (_active == _pool.Length && (_config.Spawn.Delay > 0 || _config.Secondary.Delay > 0 ||
                _config.Spawn.Path != null || _config.Secondary.Path != null)) return;
            double dt = now - _lastTime;
            double firstRate = _lastTime < _config.Spawn.Delay ? 0 : rate * (1 - _config.SecondaryFraction) * _primaryGain;
            double secondRate = _lastTime < _config.Secondary.Delay ? 0 : rate * _config.SecondaryFraction * _secondaryGain;
            double a = _emissions, b = _secondaryEmissions;
            _emissions += firstRate * dt;
            _secondaryEmissions += secondRate * dt;
            long lastA = (long)_emissions, lastB = (long)_secondaryEmissions;
            int limit = WallpaperScene.ParticleBirthLimit(_pool.Length);
            long nextA = Math.Max((long)a, lastA - limit) + 1;
            long nextB = Math.Max((long)b, lastB - limit) + 1;
            // Merge births chronologically so a full shared pool rejects
            // particles at their actual birth time regardless of frame rate.
            while (limit-- > 0 && (nextA <= lastA || nextB <= lastB))
            {
                double ta = nextA <= lastA ? (nextA - a) / firstRate : double.PositiveInfinity;
                double tb = nextB <= lastB ? (nextB - b) / secondRate : double.PositiveInfinity;
                bool secondary = tb < ta;
                double birth = Math.Min(now, _lastTime + Math.Min(ta, tb));
                long sequence = secondary ? 2 * nextB++ - 1 : 2 * (nextA++ - 1);
                if (!_pathAvailable && (secondary ? _config.Secondary : _config.Spawn).Path != null) continue;
                while (_deaths!.TryPeek(out _, out double death) && death <= birth) _deaths.Dequeue();
                if (_deaths.Count == _pool.Length) continue;
                if (_active >= _pool.Length) break;
                var sprite = Create(sequence, birth, secondary);
                if (WorldSpace) PlaceInWorld(ref sprite, secondary);
                _deaths.Enqueue(0, sprite.Death);
                if (now < sprite.Death) _pool[_active++] = sprite;
                else Expire(ref sprite, cursor);
            }
        }

        private void Emit(double now, double first, double rate, Vector3 cursor)
        {
            // Crossing zero at the end of a tick does not retroactively
            // create particles or consume active duration.
            if (_lastTime < _config.Spawn.Delay) return;
            if (_streamStart < 0) _streamStart = _lastTime;
            bool timed = _config.Spawn.Delay > 0 || _config.Spawn.Path != null;
            if (_config.Duration > 0)
            {
                if (_lastTime - _streamStart >= _config.Duration) return;
                if (!timed) now = Math.Min(now, _config.Duration);
            }
            // A full pool consumes active time, but not a pending burst or
            // the rate accumulator. Expired entries can occupy the queue
            // until the next accepted birth, including during the delay.
            bool integrate = _dynamicRate || timed && _deaths != null;
            if (timed && _deaths != null)
            {
                while (_deaths.TryPeek(out _, out double death) && death <= _lastTime) _deaths.Dequeue();
                if (_deaths.Count == _config.Count) return;
            }
            bool initial = _burstPending;
            _burstPending = false;
            bool skip = !_pathAvailable && _config.Spawn.Path != null;
            if (!skip && initial && _config.Burst != 0 && _playback.State == 1)
            {
                // emitParticles can fill the pool at simulation time zero while
                // the clock is frozen. Those births still count at t=0 even
                // when their lifetimes end before the first positive tick.
                int capacity = _config.Count - (_deaths?.Count ?? _active);
                for (int i = 0; i < Math.Min(_config.Burst, capacity); i++)
                {
                    var particle = Create(i, _lastTime);
                    if (WorldSpace) PlaceInWorld(ref particle);
                    _deaths?.Enqueue(0, particle.Death);
                    if (now < particle.Death) Store(particle);
                    else Expire(ref particle, cursor);
                }
            }
            // Integrate rate over this interval only. Changes, including a zero rate, must
            // neither move live particles' birth times nor discard a fractional emission.
            double previous = _emissions;
            _emissions = integrate ? previous + (now - _lastTime) * rate : (now - _streamStart) * rate;
            long newest = (long)Math.Floor(_emissions);
            long due = Math.Max((long)Math.Floor(previous), _resumeRateAfter);
            // The initial burst is debited against future rate slots after
            // evaluating the first active frame, even if the path was absent.
            if (initial && timed && _config.Burst != 0 && _playback.State == 1)
                _resumeRateAfter = newest + _config.Burst;
            if (skip || newest <= due) return;
            long oldest = Math.Max(due, newest - WallpaperScene.ParticleBirthLimit(_config.DrawCount));
            if (_deaths == null)
            {
                if (_expired == null)
                    oldest = Math.Max(oldest, (long)Math.Floor(Math.Max(0, first - _streamStart) * rate));
                // Count virtual births skipped by fast pre-roll, but never
                // advance the sequence when the path was absent.
                if (_config.Spawn.Path != null) _primaryPathSequence += oldest - due;
            }
            // Bit 1 limits the continuous stream only. The startup burst above
            // remains intact, and a slow emitter may skip a frame entirely.
            if (_config.LimitOnePerFrame) oldest = Math.Max(oldest, newest - 1);
            for (long emission = oldest; emission < newest; emission++)
            {
                double birth = integrate
                    ? _lastTime + (emission + 1 - previous) / rate
                    : _streamStart + (emission + 1) / rate;
                long sequence = _config.LimitOnePerFrame ? _lastBirth++ + _config.Burst :
                    emission + (initial || _resumeRateAfter == 0 ? _config.Burst : 0);
                // Test the cap at the time of birth, not at the end of the current frame.
                // An expired particle can still have prevented a birth between two render calls.
                if (_deaths != null)
                {
                    while (_deaths.TryPeek(out _, out double death) && death <= birth) _deaths.Dequeue();
                    if (_deaths.Count == _config.Count) continue;
                }
                if (_active >= _config.Count) break;
                var sprite = Create(sequence, birth);
                if (_config.Rope != null) PrepareRope(ref sprite, sequence, cursor);
                if (WorldSpace) PlaceInWorld(ref sprite);
                _deaths?.Enqueue(0, sprite.Death);
                if (now < sprite.Death) Store(sprite);
                else Expire(ref sprite, cursor);
            }
        }

        private void Integrate(ref Sprite sprite, double from, double to, Vector3 cursor)
        {
            var p = _config;
            if (p.Motion.Length == 0 || from >= to) return;
            // Bound the cost of pre-roll and discontinuities, even with negative drag.
            double delta = to - from;
            // Path operators act once per live tick, in declaration order.
            // Replay only pre-roll and large discontinuities in bounded slices.
            bool pathTick = (p.PathMotion != null || p.PathForces.Length != 0) && _lastTime >= p.StartTime && delta <= 1;
            bool split = pathTick && _pathHalfSteps && _maxSteps >= 2;
            int steps = split ? 2 : _constantMotion || pathTick ? 1 :
                Math.Clamp((int)Math.Ceiling(delta * 60 - 1e-7), 1, _maxSteps);
            double interval = delta / steps;
            float dt = (float)interval;
            if (sprite.Path.RestoreVelocity)
            {
                sprite.Velocity = sprite.Path.PhysicalVelocity;
                sprite.Path.RestoreVelocity = false;
            }
            for (int i = 0; i < steps; i++)
            {
                double time = from + (i + 1) * interval;
                float life = (float)((time - sprite.Birth) / sprite.Life);
                Vector3 additiveVelocity = default;
                foreach (ref readonly var command in p.Motion.AsSpan())
                {
                    float weight = command.Blend?.Weight(life) ?? 1;
                    if (weight <= 0) continue;
                    float step = dt * weight;
                    switch (command.Kind)
                    {
                        case ParticleMotionKind.Movement:
                            Move(ref sprite, step);
                            break;
                        case ParticleMotionKind.Path:
                            MoveAlongPath(ref sprite, interval * weight, i == steps - 1, split && i == 0,
                                time - interval, out additiveVelocity);
                            break;
                        case ParticleMotionKind.PathForce:
                            ApplyPathForce(ref sprite, p.PathForces[command.Index], step);
                            break;
                        case ParticleMotionKind.Angular:
                            Rotate(ref sprite, step);
                            break;
                        case ParticleMotionKind.Vortex:
                            if (_vortex is { } vortex) ApplyVortex(ref sprite, vortex, step);
                            break;
                        case ParticleMotionKind.Turbulence:
                            ref readonly var field = ref p.Turbulence[command.Index];
                            var point = (sprite.Position + new Vector3((float)time * field.TimeScale +
                                Range(field.Phase, sprite.Random))) * field.Scale;
                            sprite.Velocity += ParticleNoise.Field(point, field.Mask) *
                                (Range(field.Speed, sprite.Random) * _turbulenceGain[command.Index] * step);
                            break;
                        case ParticleMotionKind.Attraction:
                            ref readonly var attraction = ref p.Attractions[command.Index];
                            var direction = _attractionCenters[command.Index] - sprite.Position;
                            float distance = direction.Length();
                            if (distance > 0 && distance < attraction.Threshold)
                            {
                                float amount = (1 - distance / attraction.Threshold) * attraction.Scale * step;
                                sprite.Velocity += direction * (Math.Min(distance, amount) / distance);
                            }
                            break;
                        case ParticleMotionKind.CapVelocity:
                            float speed = sprite.Velocity.Length();
                            if (speed > command.MaxSpeed)
                                sprite.Velocity *= 1 - weight + weight * (command.MaxSpeed / speed);
                            break;
                    }
                }
                // Limits and forces consume physical velocity, including those
                // after the additive path. Only external readers see both.
                if (i == steps - 1 && additiveVelocity != default)
                {
                    sprite.Path.PhysicalVelocity = sprite.Velocity;
                    sprite.Path.RestoreVelocity = !sprite.Path.Released;
                    sprite.Velocity += additiveVelocity;
                }
                if (_livePathDeath && sprite.Death <= time) break;
            }
        }

        // Negative drag amplifies speed exponentially. Saturate well above the
        // authored ranges, before length, trail and noise calculations overflow.
        private const float MotionLimit = 1e12f;

        private void Move(ref Sprite sprite, float step)
        {
            var p = _config;
            if (_gravity != default && (!p.GravityOnlyWhenMoving || sprite.Velocity.LengthSquared() > 1e-12f))
            {
                float duration = step;
                if (p.GravitySpeedLimit > 0)
                {
                    // Limit only gravity's contribution. Never brake a faster
                    // birth velocity or remove motion on the perpendicular axes.
                    float available = p.GravitySpeedLimit - Vector3.Dot(sprite.Velocity, _gravityProjection);
                    if (available <= 0) duration = 0;
                    else if (_gravityMagnitude * step > available) duration = available / _gravityMagnitude;
                }
                sprite.Velocity += _gravity * duration;
            }
            sprite.Position += sprite.Velocity * step;
            sprite.Velocity *= 1 - Math.Min(.99999988f, p.Drag * step);
            if (p.Drag < 0)
                sprite.Velocity = Vector3.Clamp(sprite.Velocity, new(-MotionLimit), new(MotionLimit));
        }

        private void Rotate(ref Sprite sprite, float step)
        {
            var p = _config;
            float retention = 1 - Math.Min(.99999988f, p.AngularDrag * step);
            sprite.Spin += p.AngularForce * step;
            sprite.Rotation += sprite.Spin * step;
            sprite.Spin *= retention;
            sprite.TiltSpeed += p.TiltForce * step;
            sprite.Tilt += sprite.TiltSpeed * step;
            sprite.TiltSpeed *= retention;
            if (p.AngularDrag < 0)
            {
                sprite.Spin = Math.Clamp(sprite.Spin, -MotionLimit, MotionLimit);
                sprite.TiltSpeed = Vector2.Clamp(sprite.TiltSpeed, new(-MotionLimit), new(MotionLimit));
            }
        }

        private static float Progress(float start, float end, float t) =>
            end > start ? Math.Clamp((t - start) / (end - start), 0, 1) : t < start ? 0 : 1;

        private static float Curve(in ParticleCurve curve, float life)
        {
            float value = curve.StartValue + (curve.EndValue - curve.StartValue) *
                Progress(curve.StartTime, curve.EndTime, life);
            return curve.Blend is { } blend ? float.Lerp(1, value, blend.Weight(life)) : value;
        }

        private static float Oscillate(in ParticleOscillation wave, float age, float life, float random)
        {
            float t = (age + Range(wave.Phase, random)) * Range(wave.Frequency, random);
            float value = Range(wave.Scale, random * (.5f + .5f * MathF.Sin(t)));
            return wave.Blend is { } blend ? float.Lerp(1, value, blend.Weight(life)) : value;
        }

        private double SpriteAlpha(in Sprite sprite, float age, float life, double opacity)
        {
            var p = _config;
            double fade = life < p.FadeIn ? life / p.FadeIn : life > p.FadeOut ? (1 - life) / (1 - p.FadeOut) : 1;
            if (p.FadeBlend is { } blend) fade = double.Lerp(1, fade, blend.Weight(life));
            double alpha = sprite.Alpha * fade * opacity;
            if (p.AlphaChange is { } curve) alpha *= Curve(curve, life);
            if (p.OscillateAlpha is { } pulse) alpha *= Oscillate(pulse, age, life, sprite.Random);
            return alpha;
        }

        private double SpriteSize(in Sprite sprite, float age, float life)
        {
            var p = _config;
            double size = sprite.Width;
            if (p.SizeChange is { } a) size *= Curve(a, life);
            if (p.SecondSizeChange is { } b) size *= Curve(b, life);
            if (p.OscillateSize is { } swell) size *= Oscillate(swell, age, life, sprite.Random);
            return size;
        }

        private Vector3 SpriteColor(in Sprite sprite, float life)
        {
            if (_config.ColorChange is not { } tint) return sprite.Color;
            var value = Vector3.Lerp(tint.StartValue, tint.EndValue, Progress(tint.StartTime, tint.EndTime, life));
            if (tint.Blend is { } blend) value = Vector3.Lerp(Vector3.One, value, blend.Weight(life));
            return sprite.Color * value;
        }

        private Vector3 SpritePosition(in Sprite sprite, double age, float life, int index)
        {
            if (_config.OscillatePosition is not { } wave ||
                wave.OnlyWhenMoving && sprite.Velocity.LengthSquared() <= 1e-12f) return sprite.Position;
            float weight = wave.Blend?.Weight(life) ?? 1;
            if (weight <= 0) return sprite.Position;
            Vector2 initial = _stationary == null ? PositionWave(wave, 0, sprite.Random) : _stationary[index].InitialWave;
            var delta = PositionWave(wave, age, sprite.Random) - initial;
            return sprite.Position + new Vector3(delta, delta.X) * wave.Mask * (Range(wave.Scale, sprite.Random) * weight);
        }

        // X and Z share one phase. The Y time offset is randomized before
        // frequency scaling. Evaluate directly from age to avoid drift or a
        // replay loop after a pause, even at high frequencies and long lives.
        private static Vector2 PositionWave(in ParticleOscillation wave, double age, float random)
        {
            double t = age + Range(wave.Phase, random);
            double frequency = Range(wave.Frequency, random);
            return new((float)Math.Sin(t * frequency), (float)Math.Sin((t + Math.Tau * random) * frequency));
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
            double x, double y, double sin, double cos, double opacity, ref double budget,
            in WallpaperParticleControls controls, ReadOnlySpan<float> bands = default,
            WallpaperScriptPlayer? player = null, double? sceneTime = null, bool pathHalfSteps = false)
        {
            var p = _config;
            FillSkips = 0;
            _controls = controls;
            // Playback rate advances the entire simulation. Emission count
            // integrates over that clock, and changing either never rewinds it.
            // A new epoch explicitly resets both clocks in Restart.
            elapsed = Math.Max(elapsed, _elapsed);
            double seconds = _parent?._lastTime ??
                (controls.Rate == 1 && _lastTime == _elapsed + p.StartTime
                    ? elapsed + p.StartTime
                    : (_elapsed == 0 ? p.StartTime : _lastTime) + Math.Max(0, elapsed - _elapsed) * controls.Rate);
            _elapsed = elapsed;
            BindSpace(layer, x, y, sin, cos);
            _pathHalfSteps = pathHalfSteps;
            _pathAvailable = p.Path is { } path && BindPath(path, player, sceneTime ?? elapsed);
            _primaryGain = p.Spawn.Audio.Gain(bands);
            _secondaryGain = p.Secondary.Audio.Gain(bands);
            if (p.TurbulentVelocity is { } wind) _windGain = wind.Audio.Gain(bands);
            for (int j = 0; j < p.Turbulence.Length; j++) _turbulenceGain[j] = p.Turbulence[j].Audio.Gain(bands);
            if (p.Vortex is { Audio.Enabled: true } vortex) _vortexGain = vortex.Audio.Gain(bands);
            if (_parent == null) BindForces(cursor);
            Advance(seconds, cursor, controls.Count);
            if (_config.Rope != null)
                return WriteRope(buffer, seconds, clipX, clipY, opacity, ref budget);
            double aspect = (double)(layer.Atlas?.Height ?? layer.PixelHeight) / (layer.Atlas?.Width ?? layer.PixelWidth);
            // Both renderers see the same pool and animation clock. Compact
            // visible instances in renderer order into a single draw.
            bool trail = p.HasTrail && (!p.SpriteAndTrail || p.TrailFirst);
            int first = WriteSprites(buffer + First, layer, seconds, aspect, trail, clipX, clipY, opacity, ref budget);
            if (!p.SpriteAndTrail) return first;
            return first + WriteSprites(buffer + First + first, layer, seconds, aspect, !trail,
                clipX, clipY, opacity, ref budget);
        }

        private int WriteSprites(ParticleInstance* buffer, in Layer layer, double seconds,
            double aspect, bool trail, double clipX, double clipY, double opacity, ref double budget)
        {
            var p = _config;
            int visible = 0;
            int boundGroup = -1;
            double reserveForLater = Math.Max(0, budget - p.ReservedArea);
            double supplemental = p.ExtraArea;
            // Keep the original decisions in their own accounts. An extra
            // visible sprite must never displace a later instance or trail.
            bool final = FinalInOrder && !p.SpriteAndTrail && _active <= p.DrawCount;
            double reclaimed = 0;
            Sprite point = default;
            point.Life = p.Lifetime.Y;
            for (int i = 0; i < _active && visible < p.DrawCount; i++)
            {
                if (_stationary != null)
                {
                    ref readonly var sample = ref _stationary[i];
                    point.Position = sample.Position;
                    point.Color = sample.Color;
                    point.Tilt = sample.Tilt;
                    point.Width = sample.Width;
                    point.Alpha = sample.Alpha;
                    point.Rotation = sample.Rotation;
                    point.Random = sample.Random;
                }
                else if (_compact != null) point = _compact[i].Expand();
                ref readonly var sprite = ref (_pool.Length != 0 ? ref _pool[i] : ref point);
                float age = (float)(seconds - sprite.Birth);
                float fraction = age / sprite.Life;
                double alpha = SpriteAlpha(sprite, age, fraction, opacity);
                if (alpha <= 0) continue;
                double size = SpriteSize(sprite, age, fraction);
                if (size <= 0) continue;
                if (_groups != null && sprite.Group != boundGroup)
                {
                    boundGroup = sprite.Group;
                    BindModel(ChildModel(_groups[boundGroup]));
                }
                Vector3 position = SpritePosition(sprite, seconds - sprite.Birth, fraction, i);
                // Preserve the original visible prefix even if the camera or a
                // script enlarged it. Additional draws cannot spend later layers'
                // fill allowance. Offscreen points never consume that prefix.
                double reserve = p.ReservedCount > 0 && visible >= p.ReservedCount ? reserveForLater : 0;
                bool extra = p.InsertedChild || p.BaseDrawCount > 0 && visible >= p.BaseDrawCount;
                ref double available = ref (extra ? ref supplemental : ref budget);
                double spare = 0;
                if (final && extra) spare = budget;
                else if (final && p.BaseDrawCount == 0) spare = Math.Min(reserve, budget);
                if (!ProjectSprite(sprite, position, size, aspect, trail, clipX, -clipY,
                    out var instance, ref available, extra ? 0 : reserve, spare, ref reclaimed)) continue;
                Vector3 color = SpriteColor(sprite, fraction);
                if (p.Palette is { } palette)
                {
                    color = Vector3.Lerp(palette.First, palette.Second, Math.Clamp(color.X, 0, 1));
                    alpha *= .5;
                    // Only the refraction shader needs the usual tangent frame.
                    // Distance sprites use this pair for the red-channel edges.
                    float depth = palette.WorldDepth ? instance.Projection.Z / 250 : position.Z;
                    float t = Math.Clamp(.5f + .5f * depth, 0, 1);
                    float curve = t * t * (3 - 2 * t);
                    float radius = palette.WorldDepth ? .5f * curve * curve * curve : .4f * curve;
                    instance.Tangents = new((palette.WorldDepth ? .5f : .4f) - radius, .5f + radius, 0, 0);
                }
                Frames(layer.Atlas, age, fraction, sprite.Random, out var current, out var next, out float blend);
                // Single stores only: mapped upload memory may be write-combined.
                instance.X.W = (float)alpha;
                instance.Y.W = blend;
                instance.Color = new(color * _instanceColor, (float)p.Map);
                instance.Current = current;
                instance.Next = next;
                buffer[visible++] = instance;
            }
            budget -= reclaimed;
            return visible;
        }
    }
}
