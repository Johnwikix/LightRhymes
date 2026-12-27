using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed partial class MeshRenderer
    {
        private enum Admission { Visible, Outside, OverBudget }

        private struct Coverage
        {
            internal Matrix4x4 Transform;
            internal int Width, Height;
            internal double Pixels;
        }

        // Upload the full vertex stream once. The CPU only retains positions and
        // indices to bound untrusted triangle overdraw after camera projection.
        private sealed class Geometry
        {
            private readonly int _vertexOffset, _indexOffset;
            private readonly Vector3[] _positions;
            private readonly uint[] _indices;
            private readonly Vector4[] _clip;
            private readonly uint[] _generation;
            private uint _current;
            private Matrix4x4 _last;
            internal VertexBufferView Vertices;
            internal IndexBufferView Indices;

            internal Geometry(WallpaperGeometry source, ref int bytes)
            {
                _vertexOffset = bytes;
                _indexOffset = bytes + source.Vertices.Length * sizeof(WallpaperMeshVertex);
                bytes = (_indexOffset + source.Indices.Length * sizeof(uint) + 15) & ~15;
                _indices = source.Indices;
                _positions = new Vector3[source.Vertices.Length];
                _clip = new Vector4[_positions.Length];
                _generation = new uint[_positions.Length];
                for (int i = 0; i < _positions.Length; i++) _positions[i] = source.Vertices[i].Position;
                foreach (var index in _indices)
                    if (index >= _positions.Length) throw new InvalidDataException("Model index outside vertex buffer.");
            }

            internal void Bind(WallpaperGeometry source, byte* staging, ulong address)
            {
                int vertices = _indexOffset - _vertexOffset;
                int indices = _indices.Length * sizeof(uint);
                MemoryMarshal.AsBytes(source.Vertices.AsSpan()).CopyTo(new Span<byte>(staging + _vertexOffset, vertices));
                MemoryMarshal.AsBytes(_indices.AsSpan()).CopyTo(new Span<byte>(staging + _indexOffset, indices));
                Vertices = new(address + (ulong)_vertexOffset, (uint)vertices, (uint)sizeof(WallpaperMeshVertex));
                Indices = new(address + (ulong)_indexOffset, (uint)indices, Format.R32_UInt);
            }

            internal Vector3 Center(int offset, int count)
            {
                if (offset < 0 || count < 3 || count % 3 != 0 || offset > _indices.Length - count)
                    throw new InvalidDataException("Invalid submesh range.");
                var lo = _positions[_indices[offset]];
                var hi = lo;
                foreach (uint index in _indices.AsSpan(offset + 1, count - 1))
                {
                    lo = Vector3.Min(lo, _positions[index]);
                    hi = Vector3.Max(hi, _positions[index]);
                }
                return (lo + hi) * .5f;
            }

            private Vector4 Clip(uint index, in Matrix4x4 matrix)
            {
                if (_generation[index] != _current)
                {
                    _generation[index] = _current;
                    _clip[index] = Vector4.Transform(_positions[index], matrix);
                }
                return _clip[index];
            }

            internal Admission Admit(int offset, int count, in Matrix4x4 matrix, int width, int height,
                ref Coverage cache, ref double remaining)
            {
                if (cache.Width == width && cache.Height == height && cache.Transform == matrix)
                    return Charge(cache.Pixels, ref remaining);
                // Instances can reference a tiny slice of a very large geometry.
                // Transform only the indexed positions, once per distinct matrix.
                if (_last != matrix)
                {
                    if (unchecked(++_current) == 0)
                    {
                        Array.Clear(_generation);
                        _current = 1;
                    }
                    _last = matrix;
                }

                // Trivial homogeneous rejection, then a conservative area with
                // one-pixel edge allowance. Clip the near and screen planes
                // before projecting straddlers, matching the programmable path.
                double cost = 0;
                var half = new Vector2(width * .5f, height * .5f);
                for (int i = offset; i < offset + count; i += 3)
                {
                    var a = Clip(_indices[i], matrix);
                    var b = Clip(_indices[i + 1], matrix);
                    var c = Clip(_indices[i + 2], matrix);
                    if (a.X < -a.W && b.X < -b.W && c.X < -c.W ||
                        a.X > a.W && b.X > b.W && c.X > c.W ||
                        a.Y < -a.W && b.Y < -b.W && c.Y < -c.W ||
                        a.Y > a.W && b.Y > b.W && c.Y > c.W ||
                        a.Z < 0 && b.Z < 0 && c.Z < 0 ||
                        a.Z > a.W && b.Z > b.W && c.Z > c.W) continue;
                    double pixels = Inside(a) && Inside(b) && Inside(c) ? Area(a, b, c, half) :
                        ClippedArea(a, b, c, half);
                    cost += Math.Min((double)width * height, pixels);
                    if (!(cost <= MaxMeshPixels)) break;
                }
                cache = new() { Transform = matrix, Width = width, Height = height, Pixels = cost };
                return Charge(cost, ref remaining);
            }

            internal static Admission Charge(double cost, ref double remaining)
            {
                if (!(cost <= remaining)) return Admission.OverBudget;
                if (cost == 0) return Admission.Outside;
                remaining -= cost;
                return Admission.Visible;
            }

            private static double Area(Vector4 a, Vector4 b, Vector4 c, Vector2 half)
            {
                Vector2 start = new Vector2(a.X, a.Y) / a.W;
                var u = (new Vector2(b.X, b.Y) / b.W - start) * half;
                var v = (new Vector2(c.X, c.Y) / c.W - start) * half;
                return .5 * Math.Abs((double)u.X * v.Y - (double)u.Y * v.X) +
                    Math.Abs(u.X) + Math.Abs(v.X) + Math.Abs(u.Y) + Math.Abs(v.Y) + 2;
            }

            private static bool Inside(Vector4 p) =>
                p.Z >= 0 && MathF.Abs(p.X) <= p.W && MathF.Abs(p.Y) <= p.W;

            private static double ClippedArea(Vector4 a, Vector4 b, Vector4 c, Vector2 half)
            {
                Span<Vector4> source = stackalloc Vector4[8];
                Span<Vector4> target = stackalloc Vector4[8];
                source[0] = a;
                source[1] = b;
                source[2] = c;
                int count = 3;
                for (int plane = 0; plane < 5; plane++)
                {
                    int next = 0;
                    var previous = source[count - 1];
                    var distance = Distance(previous, plane);
                    foreach (var point in source[..count])
                    {
                        float current = Distance(point, plane);
                        if ((distance < 0) != (current < 0))
                        {
                            if (next == target.Length) return double.PositiveInfinity;
                            target[next++] = Vector4.Lerp(previous, point, distance / (distance - current));
                        }
                        if (current >= 0)
                        {
                            if (next == target.Length) return double.PositiveInfinity;
                            target[next++] = point;
                        }
                        previous = point;
                        distance = current;
                    }
                    if (next < 3) return 0;
                    var swap = source;
                    source = target;
                    target = swap;
                    count = next;
                }
                double pixels = 0;
                for (int i = 2; i < count; i++)
                    pixels += Area(source[0], source[i - 1], source[i], half);
                return pixels;

                static float Distance(Vector4 point, int plane) => plane switch
                {
                    0 => point.Z,
                    1 => point.W + point.X,
                    2 => point.W - point.X,
                    3 => point.W + point.Y,
                    _ => point.W - point.Y
                };
            }
        }
    }
}
