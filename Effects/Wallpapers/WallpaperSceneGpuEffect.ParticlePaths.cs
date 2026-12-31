using System;
using System.Numerics;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed partial class ParticleEmitter
    {
        private struct PathState
        {
            internal double Phase, Rate;
            internal Vector3 Previous, PhysicalVelocity;
            internal bool Initialized, Released, RestoreVelocity;
        }

        private Matrix4x4 _pathToSimulation;
        private Matrix4x4 _pathWorld;
        private bool _pathAvailable, _pathHalfSteps;
        private readonly bool _livePathDeath;
        private long _primaryPathSequence, _secondaryPathSequence;
        private readonly WallpaperParticlePath.Index? _pathIndex;
        private int _maxSteps = 240;

        private bool BindPath(WallpaperParticlePath path, WallpaperScriptPlayer? player, double seconds)
        {
            // A world-space path remains usable even if the emitter is
            // flattened. Only local simulation needs the inverse emitter.
            if (!path.Update(player, seconds)) return false;
            _pathWorld = path.Pose?.Evaluate(player, seconds).World ?? path.World;
            if (!_worldCamera) _pathWorld.Translation -= _canvasCenter;
            return _parent != null || BindPathSpace(path);
        }

        private bool BindPathSpace(WallpaperParticlePath path)
        {
            if (WorldSpace) _pathToSimulation = _pathWorld;
            else if (Matrix4x4.Invert(_model, out var inverse)) _pathToSimulation = _pathWorld * inverse;
            else return false;
            if (!Valid(_pathToSimulation)) return false;
            _pathIndex?.Refit(_pathToSimulation);
            if (_config.PathForces.Length > 0)
                _maxSteps = Math.Clamp(WallpaperParticlePath.ForceBudget /
                    (path.SegmentCount * _config.PathForces.Length), 1, 240);
            return true;

            // Both transforms are affine. Bound the composed basis before
            // multiplying by million-unit control points or squaring distances.
            static bool Valid(in Matrix4x4 m) =>
                Math.Abs(m.M11) <= MotionLimit && Math.Abs(m.M12) <= MotionLimit && Math.Abs(m.M13) <= MotionLimit &&
                Math.Abs(m.M21) <= MotionLimit && Math.Abs(m.M22) <= MotionLimit && Math.Abs(m.M23) <= MotionLimit &&
                Math.Abs(m.M31) <= MotionLimit && Math.Abs(m.M32) <= MotionLimit && Math.Abs(m.M33) <= MotionLimit &&
                Math.Abs(m.M41) <= MotionLimit && Math.Abs(m.M42) <= MotionLimit && Math.Abs(m.M43) <= MotionLimit;
        }

        private void ApplyPathForce(ref Sprite sprite, in ParticlePathForce force, float step)
        {
            if (!_pathAvailable || _pathIndex == null || !Finite(sprite.Position) || !Finite(sprite.Velocity)) return;
            double progress = _pathIndex.Nearest(sprite.Position, force.Range);
            var point = _config.Path!.Sample(progress, out var tangent);
            var delta = Vector3.Transform(point, _pathToSimulation) - sprite.Position;
            if (force.Radius > 0)
            {
                float distance = delta.Length();
                if (distance >= force.Radius) return;
                step *= 1 - distance / force.Radius;
            }
            var direction = UnitOr(Vector3.TransformNormal(tangent, _pathToSimulation), Vector3.Zero);
            if (force.Range.X > force.Range.Y) direction = -direction;
            var acceleration = direction * force.Strength + delta * force.Attraction - sprite.Velocity * force.Damping;
            var velocity = sprite.Velocity + acceleration * step;
            if (Finite(velocity)) sprite.Velocity = velocity;

            static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
        }

        private double SpawnAlongPath(ParticlePathSpawn spawn, bool secondary, ref uint random,
            out Vector3 position, out Vector3 direction)
        {
            var path = _config.Path!;
            double t;
            if (spawn.Count == 0) t = Math.Pow(Unit(ref random), spawn.Exponent);
            else if (spawn.Count == 1) t = 0;
            else
            {
                long sequence = secondary ? _secondaryPathSequence++ : _primaryPathSequence++;
                bool entireLoop = path.Closed && Math.Abs(spawn.Range.Y - spawn.Range.X) == 1 && !spawn.Mirror;
                int intervals = entireLoop ? spawn.Count : spawn.Count - 1;
                int period = spawn.Mirror ? 2 * intervals : spawn.Count;
                int index = (int)(sequence % period);
                if (index > intervals) index = period - index;
                t = (double)index / intervals;
            }
            double progress = double.Lerp(spawn.Range.X, spawn.Range.Y, t);
            position = Vector3.Transform(path.Sample(progress, out var tangent), _pathToSimulation);
            var side = UnitOr(Vector3.Cross(Vector3.UnitZ, tangent), Vector3.UnitY);
            var depth = Vector3.Cross(tangent, side);
            var axis = tangent * spawn.Direction.X + side * spawn.Direction.Y + depth * spawn.Direction.Z;
            direction = UnitOr(Vector3.TransformNormal(axis, _pathToSimulation), Vector3.Zero);
            return progress;
        }

        private void StartPath(ref Sprite sprite, ParticlePathMotion motion, double? progress, ref uint random)
        {
            // Until the first valid sample these fields hold the birth anchor,
            // authored progress (or -1 for projection) and one random speed.
            sprite.Path.Previous = WorldSpace && progress == null
                ? Vector3.Transform(sprite.Position, _model) : sprite.Position;
            sprite.Path.Phase = progress ?? -1;
            sprite.Path.Rate = Range(motion.Speed, Unit(ref random));
            if (_pathAvailable) InitializePath(ref sprite, motion, sprite.Birth);
        }

        private void InitializePath(ref Sprite sprite, ParticlePathMotion motion, double now)
        {
            var path = _config.Path!;
            double span = (double)motion.Range.Y - motion.Range.X;
            ref var state = ref sprite.Path;
            double nearest = state.Phase >= 0 ? state.Phase : _pathIndex!.Nearest(state.Previous, motion.Range);
            double phase = span == 0 ? 0 : Math.Clamp((nearest - motion.Range.X) / span, 0, 1);
            double speed = state.Rate;
            double lifetime = Math.Max(.001, sprite.Birth + sprite.Life - now);
            // One phase unit spans the selected interval. Percent speed is
            // measured against the entire path, even for a narrow interval.
            double rate = span == 0 ? 0 : motion.Travel switch
            {
                ParticlePathTravel.Distance => speed / Math.Abs(span),
                ParticlePathTravel.Percent => speed / (100 * Math.Abs(span)),
                _ when path.Closed || motion.EndBehavior is ParticlePathEnd.Repeat or ParticlePathEnd.Mirror =>
                    motion.Laps / lifetime,
                _ => (1 - phase) / lifetime
            };
            state.Previous = Vector3.Transform(path.Sample(motion.Range.X + phase * span, out _), _pathToSimulation);
            state.Phase = phase;
            state.Rate = rate;
            state.Initialized = true;
            if (!_livePathDeath && motion.EndBehavior == ParticlePathEnd.Delete && rate != 0)
            {
                // Publish the true deadline to the same queue as natural deaths.
                // Life still drives alpha, size and atlas time before deletion.
                double duration = rate > 0 ? (1 - phase) / rate : -phase / rate;
                if (motion.Travel == ParticlePathTravel.Distance) duration *= path.Length;
                sprite.Death = Math.Min(sprite.Death, now + duration);
            }
        }

        private void MoveAlongPath(ref Sprite sprite, double step, bool lastStep, bool firstHalf,
            double now, out Vector3 additiveVelocity)
        {
            additiveVelocity = default;
            var motion = _config.PathMotion!;
            ref var state = ref sprite.Path;
            if (state.Released || motion.Additive) Move(ref sprite, (float)step);
            if (state.Released) return;
            if (!_pathAvailable || _config.Path is not { } path)
            {
                if (!motion.Additive) sprite.Velocity = default;
                return;
            }

            if (!state.Initialized) InitializePath(ref sprite, motion, now);
            double previous = state.Phase;
            double divisor = motion.Travel == ParticlePathTravel.Distance ? path.Length : 1;
            double phase = previous + state.Rate * step / divisor;
            bool finished = phase >= 1 && state.Rate > 0 || phase <= 0 && state.Rate < 0;
            if (finished)
            {
                switch (motion.EndBehavior)
                {
                    case ParticlePathEnd.Repeat:
                        phase -= Math.Floor(phase);
                        break;
                    case ParticlePathEnd.Mirror:
                        phase -= 2 * Math.Floor(phase * .5);
                        if (phase > 1 || phase == 1 && state.Rate > 0 || phase == 0 && state.Rate < 0)
                        {
                            if (phase > 1) phase = 2 - phase;
                            state.Rate = -state.Rate;
                        }
                        break;
                    default:
                        phase = Math.Clamp(phase, 0, 1);
                        if (_livePathDeath)
                            sprite.Death = Math.Min(sprite.Death, now + (phase - previous) * divisor / state.Rate);
                        if (motion.EndBehavior == ParticlePathEnd.Release)
                        {
                            // The crossing frame stops at the endpoint. Start
                            // free flight with the tangent on the next frame.
                            state.Released = lastStep;
                        }
                        else state.Rate = 0;
                        break;
                }
            }
            state.Phase = phase;
            double span = (double)motion.Range.Y - motion.Range.X;
            var point = path.Sample(motion.Range.X + phase * span, out var tangent);
            var current = Vector3.Transform(point, _pathToSimulation);
            bool useTangent = finished && (motion.EndBehavior == ParticlePathEnd.Release ||
                motion.EndBehavior == ParticlePathEnd.Repeat && (!path.Closed || Math.Abs(span) != 1));
            Vector3 sourceDelta = default;
            if (firstHalf || useTangent)
            {
                var before = path.Sample(motion.Range.X + previous * span, out _);
                sourceDelta = Vector3.Transform(before, _pathToSimulation) - state.Previous;
                if (firstHalf)
                {
                    sourceDelta *= .5f;
                    current -= sourceDelta;
                }
            }
            // A point belongs to the simulation space of its own tick.
            // Transforming the local difference loses deformation and motion
            // of either the path or its parent relative to the emitter.
            var displacement = current - state.Previous;
            state.Previous = current;
            var velocity = step > 1e-12 ? (useTangent ? sourceDelta : displacement) / (float)step : default;
            if (useTangent)
            {
                double speed = Math.Clamp(state.Rate * span * path.Length / divisor, -MotionLimit, MotionLimit);
                velocity += Vector3.TransformNormal(tangent, _pathToSimulation) * (float)speed;
            }
            if (motion.Additive)
            {
                sprite.Position += displacement;
                additiveVelocity = velocity;
            }
            else
            {
                sprite.Position = current;
                sprite.Velocity = velocity;
            }
        }
    }
}
