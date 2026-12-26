using System;
using System.Numerics;
using Vortice.Direct3D12;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    // Keep only emitter parameters and a bounded pool. The atlas is owned by the shared image loader.
    private sealed class FogEmitter(WallpaperFog fog, int index)
    {
        private readonly record struct Sprite(double Birth, double Life, double X, double Y, double Speed,
            double Width, double Alpha, double Sin, double Cos);

        private readonly Sprite[] _pool = new Sprite[Math.Min(fog.Count, (int)Math.Ceiling(fog.Lifetime.Y * fog.Rate))];
        private readonly double _rate = fog.Rate, _start = fog.StartTime;
        private readonly Vector2 _radius = fog.Radius, _lifetime = fog.Lifetime, _size = fog.Size;
        private readonly Vector2 _rotation = fog.Rotation, _speed = fog.Speed, _alpha = fog.Alpha;
        private readonly double _fadeIn = fog.FadeIn, _fadeOut = fog.FadeOut;
        private readonly uint _seed = (uint)(index + 1) * 2654435761u;
        private long _lastBirth;

        private static double Unit(ref uint state)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return state / 4294967296.0;
        }

        private static double Sample(Vector2 range, ref uint state) => range.X + (range.Y - range.X) * Unit(ref state);

        private void Emit(double seconds)
        {
            long newest = (long)Math.Floor(seconds * _rate);
            // On long frame gaps only visit births within the longest possible surviving lifetime.
            long oldest = Math.Max(_lastBirth, (long)Math.Floor((seconds - _lifetime.Y) * _rate));
            for (long i = oldest; i < newest; i++)
            {
                double birth = (i + 1) / _rate;
                for (int slot = 0; slot < _pool.Length; slot++)
                {
                    ref Sprite sprite = ref _pool[slot];
                    if (sprite.Birth + sprite.Life > birth) continue;
                    // Derive samples from the birth number. The original random seed is not stored in a project.
                    uint state = _seed + (uint)i * 747796405u;
                    double life = Sample(_lifetime, ref state);
                    // Uniform sphere volume, projected onto the two declared emitter axes.
                    double azimuth = Unit(ref state) * Math.Tau;
                    double axis = Unit(ref state) * 2 - 1;
                    double radius = Math.Cbrt(Unit(ref state));
                    double x = radius * axis * _radius.X;
                    double y = -radius * Math.Sqrt(1 - axis * axis) * Math.Cos(azimuth) * _radius.Y;
                    var (sin, cos) = Math.SinCos(Sample(_rotation, ref state));
                    sprite = new(birth, life, x, y,
                        Sample(_speed, ref state), Sample(_size, ref state), Sample(_alpha, ref state), sin, cos);
                    break;
                }
            }
            _lastBirth = newest;
        }

        internal void Draw(ID3D12GraphicsCommandList commands, Vector4* constants, in Layer layer,
            double elapsed, double clipX, double clipY, double x, double y, double sin, double cos, double opacity)
        {
            double seconds = elapsed + _start;
            Emit(seconds);
            var atlas = layer.Atlas!;
            double aspect = (double)atlas.Height / atlas.Width;
            // Local rotation precedes the emitter's nonuniform scale and scene rotation.
            double xx = cos * layer.Width, xy = -sin * layer.Height;
            double yx = sin * layer.Width, yy = cos * layer.Height;
            constants[2] = layer.Tint;
            constants[4] = constants[5] = constants[6] = Vector4.Zero;
            foreach (ref readonly var sprite in _pool.AsSpan())
            {
                double age = seconds - sprite.Birth;
                if (age < 0 || age >= sprite.Life) continue;
                double fraction = age / sprite.Life;
                double fade = _fadeIn > 0 ? Math.Min(1, fraction / _fadeIn) : 1;
                if (_fadeOut > 0) fade = Math.Min(fade, (1 - fraction) / _fadeOut);
                if (fade <= 0) continue;
                double dx = sprite.X + age * sprite.Speed, dy = sprite.Y;
                double cx = (x + xx * dx + xy * dy) * clipX, cy = (y + yx * dx + yy * dy) * clipY;
                double ax = (xx * sprite.Cos + xy * sprite.Sin) * clipX * sprite.Width;
                double ay = (yx * sprite.Cos + yy * sprite.Sin) * clipY * sprite.Width;
                double bx = (xy * sprite.Cos - xx * sprite.Sin) * clipX * sprite.Width * aspect;
                double by = (yy * sprite.Cos - yx * sprite.Sin) * clipY * sprite.Width * aspect;
                if (Math.Abs(cx) > 1 + .5 * (Math.Abs(ax) + Math.Abs(bx)) ||
                    Math.Abs(cy) > 1 + .5 * (Math.Abs(ay) + Math.Abs(by))) continue;
                atlas.FramePairAt(fraction, out constants[7], out constants[3], out float blend);
                constants[0] = new((float)ax, (float)bx, (float)cx, (float)(sprite.Alpha * fade * opacity));
                constants[1] = new((float)ay, (float)by, (float)cy, blend);
                commands.SetGraphicsRoot32BitConstants(0, ConstantCount, constants, 0);
                commands.DrawInstanced(4, 1, 0, 0);
            }
        }
    }
}
