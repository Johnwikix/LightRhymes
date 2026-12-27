using System;
using System.Collections.Generic;
using System.Numerics;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed partial class ParticleEmitter
    {
        private struct Group
        {
            internal long Owner;
            internal int Count;
            internal double Start, Stop, Emitted;
            internal Vector3 Previous, Position;
            internal bool Allocated, New;
        }

        private ParticleEmitter? _parent;
        private Group[]? _groups;
        private int[]? _free;
        private int _freeCount;
        private Dictionary<long, int>? _owners;
        private Sprite[]? _expired;
        private int _expiredCount;
        private bool _trackDeath;
        private double _eventWindow;

        // Flattened layers always visit their parent first. No callbacks or retained
        // renderer references escape the lifetime of this scene.
        internal void SetParent(ParticleEmitter parent)
        {
            _parent = parent;
            // Retain at most one turnover plus the previous pool. A source can be
            // born and die between two ticks and still leave a visible burst.
            parent._expired ??= new Sprite[2 * parent._pool.Length];
            parent._trackDeath |= _config.Trigger == ParticleTrigger.Death;
            parent._eventWindow = Math.Max(parent._eventWindow, _config.Lifetime.Y);
            int groups = Math.Min(_config.MaxGroups, _pool.Length);
            _groups = new Group[groups];
            // Resolve the long comparer here so its first use cannot allocate
            // inside a later frame when the first child group is looked up.
            _owners = new(groups, EqualityComparer<long>.Default);
            _free = new int[groups];
            for (int i = 0; i < groups; i++) _free[i] = groups - i - 1;
            _freeCount = groups;
        }

        private void Expire(ref Sprite sprite, double now, Vector3 cursor)
        {
            if (_expired == null || _expiredCount == _expired.Length) return;
            double death = sprite.Birth + sprite.Life;
            if (death <= now - _eventWindow) return;
            if (_trackDeath) Integrate(ref sprite, Math.Max(sprite.Birth, _lastTime), death, cursor);
            _expired[_expiredCount++] = sprite;
        }

        private Vector3 LocalAnchor(Vector3 point)
        {
            var parent = _parent!;
            if (WorldSpace)
            {
                if (!parent.WorldSpace) point = Vector3.Transform(point, parent._model);
                return point + (_model.Translation - parent._model.Translation);
            }
            if (parent.WorldSpace)
                return Vector3.TransformNormal(point - parent._model.Translation, _inverse);
            var scale = _config.ParentScale;
            return new(point.X / scale.X, point.Y / scale.Y, scale.Z == 0 ? 0 : point.Z / scale.Z);
        }

        private void EmitChildren(double now, double rate)
        {
            var parent = _parent!;
            if (parent._lastTime != now) return;
            var groups = _groups!;
            var owners = _owners!;
            bool follow = _config.Trigger == ParticleTrigger.Follow;
            bool onDeath = _config.Trigger == ParticleTrigger.Death;
            bool local = follow && (_config.Flags & 1) == 0;
            for (int i = 0; i < groups.Length; i++)
            {
                ref var group = ref groups[i];
                if (!group.Allocated) continue;
                if (group.Count == 0 && group.Stop <= now)
                {
                    owners.Remove(group.Owner);
                    _free![_freeCount++] = i;
                    group = default;
                }
                else group.Previous = group.Position;
            }

            int active = onDeath ? 0 : parent._active;
            for (int i = 0; i < active + parent._expiredCount; i++)
            {
                ref readonly var sprite = ref (i < active ? ref parent._pool[i] : ref parent._expired![i - active]);
                if (follow && owners.TryGetValue(sprite.Sequence, out int slot))
                {
                    groups[slot].Position = LocalAnchor(sprite.Position);
                    continue;
                }
                double time = onDeath ? sprite.Birth + sprite.Life : sprite.Birth;
                if (!(time > _lastTime && time <= now) || _freeCount == 0) continue;
                uint state = unchecked(_seed ^ (uint)sprite.Sequence * 2654435761u);
                if (Unit(ref state) >= _config.Probability) continue;
                int index = _free![--_freeCount];
                owners.Add(sprite.Sequence, index);
                var start = LocalAnchor(onDeath ? sprite.Position : sprite.SpawnPosition);
                // Only follow emitters stop when their source dies. A positive rate
                // with no duration keeps a stationary source until the scene ends.
                double begin = time - _config.EventWarmup;
                double stop = _config.Duration > 0 ? begin + _config.Duration :
                    _config.Rate > 0 ? double.PositiveInfinity : time;
                if (follow) stop = _config.Rate > 0 ? Math.Min(stop, time + sprite.Life) : time + sprite.Life;
                groups[index] = new()
                {
                    Allocated = true, New = true, Owner = sprite.Sequence, Start = begin,
                    Stop = stop,
                    Previous = start, Position = follow ? LocalAnchor(sprite.Position) : start
                };
            }

            // World-space children leave a trail. Local children move together with the source.
            if (local)
            {
                for (int i = 0; i < _active; i++)
                {
                    ref var sprite = ref _pool[i];
                    ref var group = ref groups[sprite.Group];
                    sprite.Position += group.Position - group.Previous;
                }
            }
            int remaining = WallpaperScene.ParticleBirthLimit(_pool.Length);
            for (int i = 0; i < groups.Length; i++)
            {
                ref var group = ref groups[i];
                if (!group.Allocated) continue;
                int burst = group.New ? _config.Burst : 0;
                double from = group.New ? group.Start : Math.Max(_lastTime, group.Start);
                group.New = false;
                double to = Math.Min(now, group.Stop);
                double previous = group.Emitted;
                if (to > from) group.Emitted += (to - from) * rate;
                long first = (long)Math.Floor(previous);
                long last = (long)Math.Floor(group.Emitted);
                // Discard excess attempts instead of building a deferred backlog.
                int available = Math.Min(_pool.Length - _active, _config.PerGroup - group.Count);
                int births = (int)Math.Min(Math.Min(available, remaining), burst + last - first);
                remaining -= births;
                for (int j = 0; j < births; j++)
                {
                    double birth = j < burst ? group.Start :
                        from + (last - (births - j - 1) - previous) / rate;
                    var child = Create(_lastBirth++, birth);
                    if (now - birth >= child.Life) continue;
                    float t = local || to <= from ? 1 : (float)Math.Clamp((birth - from) / (to - from), 0, 1);
                    if (WorldSpace)
                    {
                        child.Position = Vector3.TransformNormal(child.Position, _model);
                        child.Velocity = Vector3.TransformNormal(child.Velocity, _model);
                    }
                    child.Position += Vector3.Lerp(group.Previous, group.Position, t);
                    child.Group = i;
                    group.Count++;
                    _pool[_active++] = child;
                }
            }
        }
    }
}
