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
    // Matches SkinVS. Offsets are in structured elements for both indexed
    // triangles and authored four-corner image strips.
    private readonly record struct SkinCorner(Vector4 PositionUv, float Opacity);
    private SkinCorner* _corners;
    internal int RejectedSkinFrames { get; private set; }
    internal int OmittedSkinFilters { get; private set; }
    internal long AdditionalSkinSamples { get; private set; }

    private sealed class SkinDraw
    {
        internal readonly WallpaperSkin Source;
        internal readonly int Offset;
        internal int CornerCount { get; private set; }
        private readonly Matrix3x2[] _inverseBind, _deform;
        private readonly Matrix4x4[] _pose;
        private readonly SkinCorner[] _vertices;
        private readonly bool _cullBack;
        private readonly float[]? _boneOpacity;

        internal SkinDraw(WallpaperSkin source, int offset, bool cullBack)
        {
            _cullBack = cullBack;
            Source = source;
            Offset = offset;
            var bones = source.Rig.Bones;
            _pose = new Matrix4x4[bones.Length];
            _inverseBind = new Matrix3x2[bones.Length];
            _deform = new Matrix3x2[bones.Length];
            _vertices = new SkinCorner[source.Rig.Mesh!.Vertices.Length];
            if (Array.Exists(source.Rig.Clips, static clip => clip.BoneOpacity != null))
                _boneOpacity = new float[bones.Length];
            for (int i = 0; i < bones.Length; i++)
                if (!Matrix3x2.Invert(bones[i].Model, out _inverseBind[i]))
                    throw new InvalidDataException("Invalid puppet bind transform.");
        }

        internal bool Write(WallpaperScriptPlayer? scripts, double seconds, SkinCorner* destination,
            Vector4 rowX, Vector4 rowY, Vector4 rowW, int width, int height, double budget, out double projected)
        {
            projected = 0;
            CornerCount = 0;
            var skin = Source;
            var mesh = skin.Rig.Mesh!;
            for (int i = 0; i < _pose.Length; i++)
            {
                skin.SampleBone(i, scripts, seconds, _pose, out float opacity);
                if (_boneOpacity != null) _boneOpacity[i] = opacity;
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
                float opacity = 1;
                if (_boneOpacity is { } alpha)
                {
                    var values = new Vector4(alpha[source.Bone0], alpha[source.Bone1],
                        alpha[source.Bone2], alpha[source.Bone3]);
                    opacity = Math.Clamp(Vector4.Dot(w, values), 0, 1);
                }
                _vertices[i] = new(new(t.X, t.Y, source.UV.X, source.UV.Y), opacity);
            }
            // Bound malformed overdraw. A valid mesh usually covers a fraction
            // of the source rectangle. Sum absolute areas to include folded faces.
            double determinant = Math.Abs((double)rowX.X * rowY.Y - (double)rowX.Y * rowY.X) * .25 * width * height;
            double dx = Math.Abs(rowX.X) * width + Math.Abs(rowY.X) * height;
            double dy = Math.Abs(rowX.Y) * width + Math.Abs(rowY.Y) * height;
            var choices = skin.Rig.Islands?.TriangleChoices;
            double facing = _cullBack ? WallpaperImageFacing.Determinant(rowX, rowY, rowW) : 0;
            int selected = choices != null ? skin.SampleAppearance(scripts, seconds) : -1;
            int written = 0;
            for (int i = 0; i < mesh.Indices.Length; i += 3)
            {
                if (choices != null)
                {
                    int choice = choices[i / 3];
                    if (choice >= 0 && choice != selected) continue;
                }
                ref readonly var first = ref _vertices[mesh.Indices[i]];
                ref readonly var second = ref _vertices[mesh.Indices[i + 1]];
                ref readonly var third = ref _vertices[mesh.Indices[i + 2]];
                Vector4 a = first.PositionUv, b = second.PositionUv, c = third.PositionUv;
                // Bind positions are Y-up. Their conversion to UV space above
                // reverses the winding relative to the ordinary image strip.
                if (_cullBack && facing * ((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X)) <= 0)
                    continue;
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
                destination[written] = first;
                destination[written + 1] = second;
                destination[written + 2] = third;
                written += 3;
            }
            CornerCount = written;
            return true;

            Vector2 Project(Vector4 vertex)
            {
                var p = new Vector4(vertex.X, vertex.Y, 1, 0);
                float w = Vector4.Dot(rowW, p);
                return w > 0 ? new Vector2(Vector4.Dot(rowX, p), Vector4.Dot(rowY, p)) / w : new(float.NaN);
            }
        }
    }

    private SkinDraw PrepareSkin(WallpaperSkin skin, bool cullBack)
    {
        int first = _cornerCount;
        _cornerCount += skin.Rig.Mesh!.Indices.Length;
        if (_cornerCount > 131072) throw new InvalidDataException("Puppet corner budget exceeded.");
        return new(skin, first, cullBack);
    }

    private void AllocateSkinBuffer(ID3D12Device device)
    {
        if (_cornerCount == 0) return;
        _skinPipeline = CreatePipeline(device, Pipeline.Skin);
        _skinBuffer = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer((ulong)(_cornerCount * sizeof(SkinCorner))), ResourceStates.GenericRead);
        _corners = _skinBuffer.Map<SkinCorner>(0);
    }

    private bool PrepareSkinFrame(SkinDraw skin, ProjectedFilter? filter, Vector4 rowX, Vector4 rowY, Vector4 rowW,
        int width, int height, ref Pass[] passes, ref long frameReads, out bool recovered, out long coverage)
    {
        recovered = false;
        coverage = 0;
        // Check before the first command of the layer, including history writes.
        // A folded mesh can shade the same pixel many times. The viewport
        // reservation already pays for part of its weighted terminal cost.
        if (!skin.Write(_scripts, _seconds, _corners + skin.Offset, rowX, rowY, rowW,
            width, height, _skinPixelBudget, out var pixels))
        {
            RejectedSkinFrames++;
            return false;
        }
        coverage = (long)Math.Ceiling(pixels);
        if (passes.Length == 0 || filter is { NativeReplacement: true, OverBudget: true })
        {
            // A missing terminal has no reservation. Charge its entire
            // deformed mesh in the active viewport (which may be a smaller
            // group canvas), including every overlapping face. Do not clamp
            // this sum to one screen or the undeformed image bounds.
            recovered = _projectionLimit > 0 && filter is { OverBudget: true, Reserved: 0 } &&
                TryAdjustProjection(filter, coverage, ref frameReads);
            if (!recovered && passes.Length == 0) return false;
        }
        else if (filter is { NativeReplacement: true })
        {
            // Use the native effect on the same mesh if the enlarged
            // silhouette would consume a later draw's reservation.
            if (!TryAdjustProjection(filter, coverage, ref frameReads))
            {
                passes = filter.Fallback;
                OmittedSkinFilters++;
            }
        }
        else if (filter is { OverBudget: false })
        {
            double extra = Math.Max(0, Math.Ceiling(pixels * filter.Samples) - filter.Reserved);
            if (extra <= TerminalSampleLimit - TerminalFilters.ProjectedPixels - AdditionalSkinSamples - _lightingSamples - TextFilterSamples)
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
        commands.SetGraphicsRootShaderResourceView(root, _skinBuffer!.GPUVirtualAddress + (ulong)(skin.Offset * sizeof(SkinCorner)));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.DrawInstanced((uint)skin.CornerCount, 1, 0, 0);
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
