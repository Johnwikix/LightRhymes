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
            internal long Sequence;
            internal Matrix4x4 Transform;
            internal int Count, Head, Burst;
            internal double Delay, Duration, Emitted;
            internal bool Allocated, New, Attached, Stopped;
        }

        private ParticleEmitter? _parent;
        private Group[]? _groups;
        private int[]? _groupNext;
        private int[]? _free;
        private int _freeCount;
        private Dictionary<long, int>? _owners;
        private Sprite[]? _expired;
        private int _expiredCount;
        private bool _trackDeath;

        // Flattened layers always visit their parent first. No callbacks or retained
        // renderer references escape the lifetime of this scene.
        internal void SetParent(ParticleEmitter parent)
        {
            _parent = parent;
            // Retain at most one turnover plus the previous pool. A source can be
            // born and die between two ticks and still leave a visible burst.
            parent._expired ??= new Sprite[2 * parent._pool.Length];
            parent._trackDeath |= _config.Trigger == ParticleTrigger.Death;
            int groups = Math.Min(_config.MaxGroups, _pool.Length);
            _groups = new Group[groups];
            _groupNext = new int[_pool.Length];
            // Resolve the long comparer here so its first use cannot allocate
            // inside a later frame when the first child group is looked up.
            _owners = new(groups, EqualityComparer<long>.Default);
            _free = new int[groups];
            for (int i = 0; i < groups; i++) _free[i] = groups - i - 1;
            _freeCount = groups;
        }

        private void Expire(ref Sprite sprite, Vector3 cursor)
        {
            if (_expired == null || _expiredCount == _expired.Length) return;
            double death = sprite.Death;
            // A child can have a long delay and a very short lifetime. Its
            // first tick still needs every death from this parent step.
            if (death <= _lastTime) return;
            if (_trackDeath) Integrate(ref sprite, Math.Max(sprite.Birth, _lastTime), death, cursor);
            _expired[_expiredCount++] = sprite;
        }

        private Matrix4x4 ChildModel(in Group group) =>
            WorldSpace ? group.Transform : group.Transform * _parent!._model;

        private bool Anchor(Vector3 point, out Matrix4x4 transform)
        {
            // Source position is in its own simulation space. Store the link
            // relative to the parent for local children, in world for trails.
            var parent = _parent!;
            transform = _config.EventTransform * Matrix4x4.CreateTranslation(point);
            if (parent.WorldSpace == WorldSpace) return true;
            if (WorldSpace) transform *= parent._model;
            else
            {
                if (!Matrix4x4.Invert(parent._model, out var inverse)) return false;
                transform *= inverse;
            }
            return true;
        }

        private void AdvanceChildren(double now, double rate, Vector3 cursor)
        {
            var parent = _parent!;
            if (parent._lastTime != now) return;
            var groups = _groups!;
            var owners = _owners!;
            bool follow = _config.Trigger == ParticleTrigger.Follow;
            bool onDeath = _config.Trigger == ParticleTrigger.Death;
            for (int i = 0; i < groups.Length; i++)
            {
                ref var group = ref groups[i];
                if (!group.Allocated) continue;
                if (group.Count == 0 && group.Stopped)
                {
                    owners.Remove(group.Owner);
                    _free![_freeCount++] = i;
                    group = default;
                }
                group.Head = -1;
                group.Attached = false;
            }

            // Link the shared pool by instance for simulation. Keep the actual
            // array in birth order for translucent draws, including after reuse.
            for (int i = _active - 1; i >= 0; i--)
            {
                ref var group = ref groups[_pool[i].Group];
                _groupNext![i] = group.Head;
                group.Head = i;
            }

            int active = onDeath ? 0 : parent._active;
            int events = active + (follow ? 0 : parent._expiredCount);
            for (int i = 0; i < events; i++)
            {
                ref readonly var sprite = ref (i < active ? ref parent._pool[i] : ref parent._expired![i - active]);
                if (owners.TryGetValue(sprite.Sequence, out int slot))
                {
                    if (follow)
                    {
                        groups[slot].Attached = true;
                        if (Anchor(sprite.Position, out var updated)) groups[slot].Transform = updated;
                    }
                    continue;
                }
                // A burst at simulation time zero is a real spawn. An older
                // particle must not restart its group when the slot is recycled.
                if ((onDeath ? sprite.Death <= _lastTime : sprite.CreatedAt < _lastTime) || _freeCount == 0)
                    continue;
                uint state = unchecked(_seed ^ (uint)sprite.Sequence * 2654435761u);
                if (Unit(ref state) >= _config.Probability) continue;
                if (!Anchor(onDeath || follow ? sprite.Position : sprite.SpawnPosition, out var transform)) continue;
                int index = _free![--_freeCount];
                owners.Add(sprite.Sequence, index);
                groups[index] = new()
                {
                    Allocated = true, New = true, Attached = true, Owner = sprite.Sequence,
                    Head = -1, Transform = transform, Delay = _config.Spawn.Delay,
                    Duration = _config.Duration, Burst = _config.Burst
                };
            }

            bool hasSource = _pathAvailable;
            int remaining = WallpaperScene.ParticleBirthLimit(_pool.Length);
            for (int i = 0; i < groups.Length; i++)
            {
                ref var group = ref groups[i];
                if (!group.Allocated) continue;
                if (follow && !group.Attached) group.Stopped = true;
                if (group.Stopped && group.Count == 0) continue;
                BindModel(ChildModel(group));
                BindForces(cursor);
                _pathAvailable = hasSource && BindPathSpace(_config.Path!);
                _primaryPathSequence = group.Sequence;
                if (group.New && _config.EventWarmup > 0)
                    WarmChild(ref group, i, rate, cursor, ref remaining);
                group.New = false;
                TickChild(ref group, i, _lastTime, now, rate, cursor, ref remaining);
                group.Sequence = _primaryPathSequence;
            }
            // Path deletion and a short lifetime can expire a birth on its
            // first step. Reclaim it before projecting the surviving sprites.
            int retained = 0;
            for (int i = 0; i < _active; i++)
            {
                if (_pool[i].Death <= now) continue;
                if (retained != i) _pool[retained] = _pool[i];
                retained++;
            }
            _active = retained;
        }

        private void WarmChild(ref Group group, int index, double rate, Vector3 cursor, ref int remaining)
        {
            // Warm-up is local to a new instance. Round up to complete native
            // ticks. Long pre-roll is grouped to respect the force query limit.
            double duration = _config.EventWarmup;
            int steps = Math.Min(_maxSteps, _config.WarmupTicks);
            double dt = duration / steps;
            int first = _active;
            for (int j = 0; j < steps; j++)
            {
                double start = _lastTime - duration + j * dt;
                double end = j + 1 == steps ? _lastTime : start + dt;
                TickChild(ref group, index, start, end, rate, cursor, ref remaining);
                if (group.Count == _active - first) continue;
                // Only this group's newly appended tail can change here.
                int next = first;
                group.Head = -1;
                for (int i = first; i < _active; i++)
                {
                    if (_pool[i].Death <= end) continue;
                    if (i != next) _pool[next] = _pool[i];
                    _groupNext![next] = group.Head;
                    group.Head = next++;
                }
                _active = next;
            }
        }

        private void TickChild(ref Group group, int index, double from, double now, double rate,
            Vector3 cursor, ref int remaining)
        {
            double dt = now - from;
            if (group.Delay > 0) group.Delay -= dt;
            else if (!group.Stopped)
            {
                int capacity = Math.Min(_pool.Length - _active, _config.PerGroup - group.Count);
                if (capacity > 0)
                {
                    group.Emitted += rate * dt;
                    double whole = Math.Floor(Math.Max(0, group.Emitted));
                    double requested = whole + group.Burst;
                    group.Emitted -= requested;
                    group.Burst = 0;
                    if (_config.Rate == 0) group.Stopped = true;
                    int births = !_pathAvailable && _config.Spawn.Path != null ? 0 :
                        (int)Math.Min(requested, Math.Min(capacity, remaining));
                    remaining -= births;
                    for (int j = 0; j < births; j++)
                    {
                        var child = Create(_lastBirth++, from);
                        if (WorldSpace) PlaceInWorld(ref child);
                        child.Group = index;
                        _groupNext![_active] = group.Head;
                        group.Head = _active;
                        _pool[_active++] = child;
                        group.Count++;
                    }
                }
                if (group.Duration > 0)
                {
                    group.Duration -= dt;
                    if (group.Duration <= 0) group.Stopped = true;
                }
            }
            for (int i = group.Head; i >= 0; i = _groupNext![i])
            {
                ref var sprite = ref _pool[i];
                if (sprite.Death > now) Integrate(ref sprite, Math.Max(from, sprite.Birth), now, cursor);
                if (sprite.Death <= now) group.Count--;
            }
        }
    }
}
