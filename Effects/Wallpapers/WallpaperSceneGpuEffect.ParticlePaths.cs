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
            internal Vector3 PhysicalVelocity;
            internal bool Released, RestoreVelocity;
        }

        private Matrix4x4 _pathToLocal, _localToPath, _pathToSimulation;
        private long _primaryPathSequence, _secondaryPathSequence;
        private readonly WallpaperParticlePath.Index? _forceIndex;
        private readonly int _maxSteps = 240;

        private bool BindPath(WallpaperParticlePath path)
        {
            // Create always works in emitter space. Integrate runs after
            // PlaceInWorld and uses the same basis as gravity and the vortex.
            var world = path.World;
            if (!_worldCamera) world.Translation -= _canvasCenter;
            if (!Matrix4x4.Invert(_model, out var inverse)) return false;
            _pathToLocal = world * inverse;
            _pathToSimulation = WorldSpace ? world : _pathToLocal;
            _forceIndex?.Refit(_pathToSimulation);
            return Matrix4x4.Invert(_pathToLocal, out _localToPath);
        }

        private void ApplyPathForce(ref Sprite sprite, in ParticlePathForce force, float step)
        {
            if (_forceIndex == null || !Finite(sprite.Position) || !Finite(sprite.Velocity)) return;
            double progress = _forceIndex.Nearest(sprite.Position, force.Range);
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

        private double SpawnAlongPath(ParticlePathSpawn spawn, long birthSequence, bool secondary, ref uint random,
            out Vector3 position, out Vector3 direction)
        {
            var path = _config.Path!;
            double t;
            if (spawn.Count == 0) t = Math.Pow(Unit(ref random), spawn.Exponent);
            else if (spawn.Count == 1) t = 0;
            else
            {
                // The unbounded constant stream skips expired births on long
                // pre-roll. Its original sequence still includes those slots.
                long sequence = _deaths == null ? birthSequence :
                    secondary ? _secondaryPathSequence++ : _primaryPathSequence++;
                bool entireLoop = path.Closed && Math.Abs(spawn.Range.Y - spawn.Range.X) == 1 && !spawn.Mirror;
                int intervals = entireLoop ? spawn.Count : spawn.Count - 1;
                int period = spawn.Mirror ? 2 * intervals : spawn.Count;
                int index = (int)(sequence % period);
                if (index > intervals) index = period - index;
                t = (double)index / intervals;
            }
            double progress = double.Lerp(spawn.Range.X, spawn.Range.Y, t);
            position = Vector3.Transform(path.Sample(progress, out var tangent), _pathToLocal);
            var side = UnitOr(Vector3.Cross(Vector3.UnitZ, tangent), Vector3.UnitY);
            var depth = Vector3.Cross(tangent, side);
            var axis = tangent * spawn.Direction.X + side * spawn.Direction.Y + depth * spawn.Direction.Z;
            var local = Vector3.TransformNormal(axis, _pathToLocal);
            float magnitude = Vector3.TransformNormal(axis, _pathToSimulation).Length();
            direction = magnitude > 1e-7f ? local / magnitude : default;
            return progress;
        }

        private void StartPath(ref Sprite sprite, ParticlePathMotion motion, double? progress, ref uint random)
        {
            if (_config.Path is not { } path) return;
            double span = (double)motion.Range.Y - motion.Range.X;
            if (span == 0) return;
            double nearest = progress ?? path.Nearest(Vector3.Transform(sprite.Position, _localToPath));
            double phase = Math.Clamp((nearest - motion.Range.X) / span, 0, 1);
            float speed = Range(motion.Speed, Unit(ref random));
            // One phase unit spans the selected interval. Percent speed is
            // measured against the entire path, even for a narrow interval.
            double rate = motion.Travel switch
            {
                ParticlePathTravel.Distance => speed / (path.Length * Math.Abs(span)),
                ParticlePathTravel.Percent => speed / (100 * Math.Abs(span)),
                _ when path.Closed || motion.EndBehavior is ParticlePathEnd.Repeat or ParticlePathEnd.Mirror =>
                    motion.Laps / Math.Max(.001, sprite.Life),
                _ => (1 - phase) / Math.Max(.001, sprite.Life)
            };
            sprite.Path.Phase = phase;
            sprite.Path.Rate = rate;
            if (motion.EndBehavior == ParticlePathEnd.Delete && rate != 0)
            {
                // Publish the true deadline to the same queue as natural deaths.
                // Life still drives alpha, size and atlas time before deletion.
                double duration = rate > 0 ? (1 - phase) / rate : -phase / rate;
                sprite.Death = Math.Min(sprite.Death, sprite.Birth + duration);
            }
        }

        private void MoveAlongPath(ref Sprite sprite, double step, bool lastStep, out Vector3 additiveVelocity)
        {
            additiveVelocity = default;
            var motion = _config.PathMotion!;
            ref var state = ref sprite.Path;
            if (state.Released || motion.Additive) Move(ref sprite, (float)step);
            if (state.Released) return;
            if (_config.Path is not { } path)
            {
                if (!motion.Additive) sprite.Velocity = default;
                return;
            }

            double previous = state.Phase;
            double phase = previous + state.Rate * step;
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
            var before = path.Sample(motion.Range.X + previous * span, out _);
            var displacement = Vector3.TransformNormal(point - before, _pathToSimulation);
            bool useTangent = finished && (motion.EndBehavior == ParticlePathEnd.Release ||
                motion.EndBehavior == ParticlePathEnd.Repeat && (!path.Closed || Math.Abs(span) != 1));
            double speed = Math.Clamp(state.Rate * span * path.Length, -MotionLimit, MotionLimit);
            var velocity = useTangent ? Vector3.TransformNormal(tangent, _pathToSimulation) * (float)speed :
                step > 1e-12 ? displacement / (float)step : default;
            if (motion.Additive)
            {
                sprite.Position += displacement;
                additiveVelocity = velocity;
            }
            else
            {
                sprite.Position = Vector3.Transform(point, _pathToSimulation);
                sprite.Velocity = velocity;
            }
        }
    }
}
