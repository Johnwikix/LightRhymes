using System;
using System.IO;
using System.Numerics;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

// The draw order and every local effect remain unchanged. Only the final draw
// samples the image or last local target through the deformed texture coordinates.
internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private ID3D12Resource? _skinBuffer;
    private ID3D12PipelineState? _skinPipeline;
    private int _cornerCount;
    private double _skinPixelBudget;
    private Vector4* _corners;
    internal int RejectedSkinFrames { get; private set; }
    internal int OmittedSkinFilters { get; private set; }
    internal long AdditionalSkinSamples { get; private set; }

    private sealed class SkinDraw
    {
        internal readonly WallpaperSkin Source;
        internal readonly int Offset;
        private readonly Matrix3x2[] _inverseBind, _deform;
        private readonly Matrix4x4[] _pose;
        private readonly Vector4[] _vertices;

        internal SkinDraw(WallpaperSkin source, int offset)
        {
            Source = source;
            Offset = offset;
            var bones = source.Rig.Bones;
            _pose = new Matrix4x4[bones.Length];
            _inverseBind = new Matrix3x2[bones.Length];
            _deform = new Matrix3x2[bones.Length];
            _vertices = new Vector4[source.Rig.Mesh!.Vertices.Length];
            for (int i = 0; i < bones.Length; i++)
                if (!Matrix3x2.Invert(bones[i].Model, out _inverseBind[i]))
                    throw new InvalidDataException("Invalid puppet bind transform.");
        }

        internal bool Write(WallpaperScriptPlayer? scripts, double seconds, Vector4* destination,
            Vector4 rowX, Vector4 rowY, Vector4 rowW, int width, int height, double budget, out double projected)
        {
            projected = 0;
            var skin = Source;
            var mesh = skin.Rig.Mesh!;
            for (int i = 0; i < _pose.Length; i++)
            {
                skin.SampleBone(i, scripts, seconds, _pose);
                _deform[i] = _inverseBind[i] * WallpaperSkin.Project(_pose[i]);
            }
            Vector2 normalized = new(1f / skin.Width, -1f / skin.Height);
            for (int i = 0; i < _vertices.Length; i++)
            {
                ref readonly var source = ref mesh.Vertices[i];
                var p = source.Position;
                var w = source.Weights;
                var t = Vector2.Transform(p, _deform[source.Bone0]) * w.X;
                if (w.Y > 0) t += Vector2.Transform(p, _deform[source.Bone1]) * w.Y;
                if (w.Z > 0) t += Vector2.Transform(p, _deform[source.Bone2]) * w.Z;
                if (w.W > 0) t += Vector2.Transform(p, _deform[source.Bone3]) * w.W;
                t *= normalized;
                if (!(Math.Abs(t.X) <= 8 && Math.Abs(t.Y) <= 8)) return false;
                _vertices[i] = new(t.X, t.Y, source.UV.X, source.UV.Y);
            }
            // Bound malformed overdraw. A valid mesh usually covers a fraction
            // of the source rectangle. Sum absolute areas to include folded faces.
            double determinant = Math.Abs((double)rowX.X * rowY.Y - (double)rowX.Y * rowY.X) * .25 * width * height;
            double dx = Math.Abs(rowX.X) * width + Math.Abs(rowY.X) * height;
            double dy = Math.Abs(rowX.Y) * width + Math.Abs(rowY.Y) * height;
            for (int i = 0; i < mesh.Indices.Length; i += 3)
            {
                Vector4 a = _vertices[mesh.Indices[i]];
                Vector4 b = _vertices[mesh.Indices[i + 1]];
                Vector4 c = _vertices[mesh.Indices[i + 2]];
                if (rowW != Vector4.UnitZ)
                {
                    Vector2 p = Project(a), q = Project(b), r = Project(c);
                    if (float.IsFinite(p.X + q.X + r.X + p.Y + q.Y + r.Y))
                    {
                        var span = Vector2.Max(p, Vector2.Max(q, r)) - Vector2.Min(p, Vector2.Min(q, r));
                        projected += Math.Min(width, span.X * .5 * width + 2) * Math.Min(height, span.Y * .5 * height + 2);
                    }
                    else projected += (double)width * height;
                }
                else
                {
                    float twiceArea = Math.Abs((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X));
                    // Include an edge allowance for pixel rounding. A normalized area
                    // limit alone would miss a tiny triangle magnified many times.
                    projected += .5 * twiceArea * determinant + 2 +
                        dx * (Math.Abs(b.X - a.X) + Math.Abs(c.X - a.X)) +
                        dy * (Math.Abs(b.Y - a.Y) + Math.Abs(c.Y - a.Y));
                }
                if (!(projected <= budget)) return false;
                destination[i] = a;
                destination[i + 1] = b;
                destination[i + 2] = c;
            }
            return true;

            Vector2 Project(Vector4 vertex)
            {
                var p = new Vector4(vertex.X, vertex.Y, 1, 0);
                float w = Vector4.Dot(rowW, p);
                return w > 0 ? new Vector2(Vector4.Dot(rowX, p), Vector4.Dot(rowY, p)) / w : new(float.NaN);
            }
        }
    }

    private SkinDraw PrepareSkin(WallpaperSkin skin)
    {
        int first = _cornerCount;
        _cornerCount += skin.Rig.Mesh!.Indices.Length;
        if (_cornerCount > 131072) throw new InvalidDataException("Puppet corner budget exceeded.");
        return new(skin, first);
    }

    private void AllocateSkinBuffer(ID3D12Device device)
    {
        if (_cornerCount == 0) return;
        _skinPipeline = CreatePipeline(device, Pipeline.Skin);
        _skinBuffer = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer((ulong)(_cornerCount * sizeof(Vector4))), ResourceStates.GenericRead);
        _corners = _skinBuffer.Map<Vector4>(0);
    }

    private bool PrepareSkinFrame(SkinDraw skin, ProjectedFilter? filter, Vector4 rowX, Vector4 rowY, Vector4 rowW,
        ref Pass[] passes)
    {
        // Check before the first command of the layer, including history writes.
        // A folded mesh can shade the same pixel many times. The viewport
        // reservation already pays for part of its weighted terminal cost.
        if (!skin.Write(_scripts, _seconds, _corners + skin.Offset, rowX, rowY, rowW,
            _size.Width, _size.Height, _skinPixelBudget, out var pixels))
        {
            RejectedSkinFrames++;
            return false;
        }
        if (filter is { OverBudget: false })
        {
            double extra = Math.Max(0, Math.Ceiling(pixels * filter.Samples) - filter.Reserved);
            if (extra <= TerminalSampleLimit - TerminalFilters.ProjectedPixels - AdditionalSkinSamples - _lightingSamples)
                AdditionalSkinSamples += (long)extra;
            else if (filter.Fallback.Length > 0)
            {
                passes = filter.Fallback;
                OmittedSkinFilters++;
            }
            else
            {
                RejectedSkinFrames++;
                return false;
            }
        }
        _skinPixelBudget -= pixels;
        return true;
    }

    private void DrawSkin(ID3D12GraphicsCommandList commands, SkinDraw skin, uint root)
    {
        // BeginCommands has retired the previous frame. A static layer owns one
        // exclusive slice and may submit exactly one final draw in this frame.
        commands.SetGraphicsRootShaderResourceView(root, _skinBuffer!.GPUVirtualAddress + (ulong)(skin.Offset * sizeof(Vector4)));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.DrawInstanced((uint)skin.Source.Rig.Mesh!.Indices.Length, 1, 0, 0);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
    }

    private void DisposeSkin()
    {
        if (_corners != null)
        {
            _skinBuffer!.Unmap(0);
            _corners = null;
        }
        GpuGraphics.DisposeResource(_skinBuffer);
        GpuGraphics.DisposeResource(_skinPipeline);
    }
}
