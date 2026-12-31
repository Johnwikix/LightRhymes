using System;
using System.Collections.Generic;
using System.Numerics;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private GlyphCache? _glyphCache;
    private Vector4 _glyphTexel;
    private int _glyphRows;
    private bool _missingFaceGlyph;
    internal int TextBudgetSkips { get; private set; }
    internal int TextEffectFallbacks { get; private set; }
    internal long TextFilterSamples { get; private set; }
    internal long TextLocalSamples { get; private set; }
    private int _textLocalLimit;
    internal int TextEffectBudgetSkips { get; private set; }
    internal int GlyphUploads => _glyphCache?.Uploads ?? 0;
    internal bool GlyphFallback => _missingFaceGlyph || _glyphCache?.Fallback == true;
    // Per-frame counts distinguish a packed fallback face from characters
    // requiring the system atlas. GlyphFallback retains its lifetime meaning.
    internal int GlyphSubstitutions { get; private set; }
    internal int MissingGlyphs { get; private set; }
    private int _remainingGlyphs;
    private float _remainingTextArea;

    private Vector2 TextCrop => _fit || _sceneCamera.IsPerspective ? default :
        WallpaperTextAnchor.Crop(_width, _height, _size.Width, _size.Height);

    // A composition stores children in its own coordinates. Undo the parent's
    // basis so its final transform preserves the screen edge's direction.
    private Vector2 LocalTextOffset(WallpaperCanvas canvas, Vector2 offset)
    {
        var pose = _layers[canvas.Parent].Layout!.Pose.Evaluate(_scripts, _seconds);
        var world = pose.World;
        var basis = new Matrix3x2(world.M11, -world.M12, -world.M21, world.M22, 0, 0);
        if (!Matrix3x2.Invert(basis, out var inverse)) return default;
        var local = Vector2.TransformNormal(offset, inverse);
        return float.IsFinite(local.LengthSquared()) ? local : default;
    }

    private sealed class GlyphCache(int imageSlot, int prefixHeight) : IDisposable
    {
        private const int Count = WallpaperText.Capacity;
        private const int Width = WallpaperGlyphs.WideWidth, Height = WallpaperGlyphs.WideHeight;
        private const int Pitch = WallpaperGlyphs.UploadPitch, Bytes = Height * Pitch, Batch = WallpaperGlyphs.BatchSize;
        private readonly Dictionary<WallpaperGlyphs.Key, int> _map = new(Count);
        private readonly WallpaperGlyphs.Key[] _keys = new WallpaperGlyphs.Key[Count];
        private readonly bool[] _ready = new bool[Count];
        private readonly uint[] _lastSeen = new uint[Count];
        private WallpaperGlyphs.Rasterizer? _fonts;
        internal WallpaperGlyphs.LiveRuns Runs => _fonts!.Runs;
        private ID3D12Resource? _upload;
        private byte* _mapped;
        private int _next;
        private uint _frame;
        internal int Uploads { get; private set; }
        internal bool Fallback { get; private set; }

        internal void Initialize(ID3D12Device device)
        {
            _upload = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
                ResourceDescription.Buffer(Batch * Bytes), ResourceStates.GenericRead);
            _mapped = _upload.Map<byte>(0);
            _fonts = new();
        }

        internal void Begin(ID3D12GraphicsCommandList commands, Image[] images)
        {
            _frame++;
            Runs.Begin(_frame);
            ID3D12Resource texture = images[imageSlot].Texture;
            // As for streamed textures, BeginCommands has waited for the last
            // submission. Every copy in this batch gets a distinct footprint.
            bool copying = false;
            for (int i = 0; i < Batch; i++)
            {
                int offset = i * Bytes;
                var staging = new Span<byte>(_mapped + offset, Bytes);
                if (!TryStage(staging, (i & 1) != 0, out int slot)) break;
                if (!copying)
                {
                    commands.ResourceBarrierTransition(texture, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
                    copying = true;
                }
                PlacedSubresourceFootPrint layout = new()
                {
                    Offset = (ulong)offset, Footprint = new(Format.R8_UNorm, Width, Height, 1, Pitch)
                };
                uint x = (uint)(slot % (WallpaperText.Columns / 2) * Width);
                uint y = (uint)(prefixHeight + slot / (WallpaperText.Columns / 2) * Height);
                commands.CopyTextureRegion(new TextureCopyLocation(texture, 0), x, y, 0,
                    new TextureCopyLocation(_upload!, layout), null);
                _ready[slot] = true;
                _lastSeen[slot] = _frame;
                Uploads++;
            }
            if (copying)
                commands.ResourceBarrierTransition(texture, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
        }

        private bool TryStage(Span<byte> staging, bool preferScalar, out int slot)
        {
            // Alternate when both queues are busy. Reserve a whole atlas
            // search only for the bounded number of actual uploads.
            if (preferScalar && _fonts!.TryCopy(staging, Pitch, out slot)) return true;
            if (Runs.HasUpload())
            {
                slot = Claim(Count);
                if (slot >= 0)
                {
                    Runs.Upload(staging, Pitch, slot, prefixHeight);
                    return true;
                }
                Runs.Reject();
            }
            return _fonts!.TryCopy(staging, Pitch, out slot);
        }

        internal int Resolve(ReadOnlySpan<char> cluster)
        {
            if (cluster.Length > WallpaperGlyphs.MaxCluster || _fonts!.Failed)
            {
                Fallback = true;
                return -1;
            }
            var key = WallpaperGlyphs.Key.Create(cluster);
            if (_map.TryGetValue(key, out int existing))
            {
                _lastSeen[existing] = _frame;
                return _ready[existing] ? existing : -1;
            }
            if (!_fonts.CanRequest) return -1;
            int slot = Claim(16);
            if (slot < 0 || !_fonts.Request(key, slot)) return -1;
            _map.Add(key, slot);
            _keys[slot] = key;
            _lastSeen[slot] = _frame;
            _ready[slot] = false;
            return -1;
        }

        private int Claim(int attempts)
        {
            // Never evict a pending, just uploaded or recently referenced tile.
            // Bounded search makes cache pressure independent of the string.
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                int slot = _next;
                _next = (_next + 1) % Count;
                bool used = _keys[slot].A != 0;
                if (used && (!_ready[slot] || _frame - _lastSeen[slot] <= 2)) continue;
                if (!Runs.TryEvict(slot)) continue;
                if (used)
                {
                    _map.Remove(_keys[slot]);
                    _keys[slot] = default;
                }
                return slot;
            }
            Fallback = true;
            return -1;
        }

        public void Dispose()
        {
            _fonts?.Dispose();
            _fonts = null;
            if (_mapped != null) _upload!.Unmap(0);
            _mapped = null;
            GpuGraphics.DisposeResource(_upload);
            _upload = null;
        }
    }

    private bool TryProjectText(Pass[] passes, ProjectedFilter filter, in WallpaperTextFlow flow,
        WallpaperText text, in WallpaperProjectedQuad glyphs, out WallpaperTextBlock block,
        out WallpaperProjectedQuad projection, out WallpaperProjectedQuad original, bool measureOnly = false)
    {
        block = default;
        projection = original = default;
        if (!measureOnly && filter.TextRotation != null) _scripts?.SetTextInverse(text, Matrix3x2.Identity);
        // A disabled chain can use the exact original atlas path, including
        // subpixel positions. No extra round trip through UNORM storage.
        int i = 1;
        while (i < passes.Length && passes[i].Gate is { } gate && gate.Hidden(_scripts))
            i += gate.Length;
        bool rotate = filter.TextRotation != null && (text.FoldedRotation != null
            ? text.RotationVisibility is not { } visible ||
                (_scripts?.HasResult(visible) == true ? _scripts[visible] : visible.Initial).Truth
            : filter.Terminal?.Hidden(_scripts) != true);
        if (i == passes.Length && !rotate) return false;
        var target = passes[0].Output!.Value.Spec;
        var bounds = filter.InitialText;
        var cell = new Vector2(text.CellWidth, text.CellHeight);
        if (text.Script != null || text.SizeScript != null || text.WidthScript != null)
            bounds = WallpaperTextBlock.Measure(flow, cell);
        // Even a constant string can grow on screen. Require at least the
        // lesser of the visible pixel density and the atlas density per axis.
        var logical = filter.LogicalTextSize;
        var interior = logical - new Vector2(2);
        // Keep a transparent logical texel on all sides for clamp addressing. The
        // inverse transforms cancel exactly at the original text anchor.
        var region = bounds with
        {
            Width = bounds.Width * logical.X / (logical.X - 2),
            Height = bounds.Height * logical.Y / (logical.Y - 2)
        };
        original = new(Expand(glyphs.X), Expand(glyphs.Y), Expand(glyphs.Z), Expand(glyphs.W));
        var projected = glyphs;
        Matrix3x2 inverse = Matrix3x2.Identity;
        if (rotate && filter.TextRotation is { } rotation)
        {
            // Vertex positions are in centered Y-up pixels. Conjugate the
            // rotation into the Y-down text layout before applying the MVP.
            var units = new Vector2(region.Width, -region.Height) / logical;
            var pivot = new Vector2(region.X, region.Y) + rotation.Pivot * units;
            float angle = (float)(_seconds % (5 * 86400)) * rotation.Speed;
            var transform = Matrix3x2.CreateTranslation(-pivot) * Matrix3x2.CreateScale(Vector2.One / units)
                * Matrix3x2.CreateRotation(angle) * Matrix3x2.CreateScale(units) * Matrix3x2.CreateTranslation(pivot);
            projected = new(Transform(glyphs.X), Transform(glyphs.Y), Transform(glyphs.Z), Transform(glyphs.W));
            transform.Translation *= (float)flow.Scale;
            if (!projected.Valid || !Matrix3x2.Invert(transform, out inverse)) return false;

            Vector4 Transform(Vector4 row) => new(
                row.X * transform.M11 + row.Y * transform.M12,
                row.X * transform.M21 + row.Y * transform.M22,
                row.Z + row.X * transform.M31 + row.Y * transform.M32, row.W);
        }
        if (text.RasterSize != null)
            interior *= new Vector2(target.Width, target.Height) / logical;
        var atlas = bounds.AtlasSize(cell);
        if (interior.X < atlas.X || interior.Y < atlas.Y)
        {
            Vector2 scale = new(.5f * _size.Width, .5f * _size.Height);
            var dx = new Vector2(projected.X.X, projected.Y.X);
            var dy = new Vector2(projected.X.Y, projected.Y.Y);
            if (projected.W != Vector4.UnitZ)
            {
                // d(X/W) = (dX - ndcX * dW) / W. On visible pixels |ndc| <= 1.
                // Use the closest corner, clipped to the near plane.
                var w = projected.W;
                float closest = w.Z + w.X * bounds.X + w.Y * bounds.Y -
                    .5f * (MathF.Abs(w.X) * bounds.Width + MathF.Abs(w.Y) * bounds.Height);
                float distance = MathF.Max(projected.Z.W, closest);
                if (!(distance > 0))
                {
                    if (!measureOnly) TextEffectBudgetSkips++;
                    return false;
                }
                dx = (Vector2.Abs(dx) + new Vector2(MathF.Abs(w.X))) / distance;
                dy = (Vector2.Abs(dy) + new Vector2(MathF.Abs(w.Y))) / distance;
            }
            if (interior.X < MathF.Min(atlas.X, bounds.Width * (dx * scale).Length()) ||
                interior.Y < MathF.Min(atlas.Y, bounds.Height * (dy * scale).Length()))
            {
                if (!measureOnly) TextEffectBudgetSkips++;
                return false;
            }
        }
        projection = rotate ? new(Expand(projected.X), Expand(projected.Y), Expand(projected.Z), Expand(projected.W)) : original;
        if (measureOnly) return true;
        long samples = (long)projection.PixelBound(_size.Width, _size.Height) * filter.Samples;
        if (TerminalFilters.ChargeTextLocally ||
            samples > TerminalSampleLimit - TerminalFilters.ProjectedPixels - AdditionalSkinSamples -
            _lightingSamples - TextFilterSamples)
        {
            // Keep all existing terminal reservations intact. Charge every
            // projected read (including the original and optional mask) to
            // BOTH spare local limits, never just the overrun. There are no
            // new draws, textures, shader variants or resampling steps.
            if (!filter.PreciseTextBlur || samples > _textLocalLimit - TextLocalSamples)
            {
                TextEffectBudgetSkips++;
                return false;
            }
            TextLocalSamples += samples;
        }
        else TextFilterSamples += samples;
        if (filter.TextRotation != null) _scripts?.SetTextInverse(text, inverse);
        block = region;
        return true;

        Vector4 Expand(Vector4 row) => new(row.X * region.Width, row.Y * region.Height,
            row.Z + row.X * region.X + row.Y * region.Y, row.W);
    }

    private void DrawText(ID3D12GraphicsCommandList commands, in WallpaperTextFlow flow,
        Vector2 cell, Vector4* constants, in WallpaperProjectedQuad projection)
    {
        if (flow.Value.TextLength == 0) return;
        Span<char> text = stackalloc char[flow.Value.TextLength];
        flow.Value.CopyCharacters(text);
        Span<WallpaperTextFlow.Element> elements = stackalloc WallpaperTextFlow.Element[text.Length + 3];
        Span<WallpaperTextFlow.Line> lines = stackalloc WallpaperTextFlow.Line[text.Length + 1];
        int lineCount = flow.Arrange(text, elements, lines, out _);
        Vector4 x = constants[0], y = constants[1], z = constants[8], w = constants[9];
        // The shared glyph budget always measures the on-screen cells, even
        // while the actual draw writes an unprojected local texture.
        var (px, py, pz, pw) = projection;
        float area = Math.Abs(px.X * py.Y - px.Y * py.X) * .25f;
        int start = 0;
        for (int line = 0; line < lineCount; line++)
        {
            float dy = line + .5f + flow.Top(lineCount);
            float left = flow.Left(lines[line].Width);
            for (; start < lines[line].End; start++)
            {
                var element = elements[start];
                float dx = left + element.Advance * .5f;
                left += element.Advance;
                char ch = element.Start < 0 ? '.' : text[element.Start];
                if (ch is ' ' or '\t' or '\u3000') continue;
                var cluster = element.Start < 0 ? ".".AsSpan() : text.Slice(element.Start, element.Length);
                var face = flow.Lookup(cluster, element.Tile);
                bool packed = face.Advance > 0;
                if ((!packed || face.Substitute) && flow.Font != null)
                {
                    _missingFaceGlyph = true;
                    if (packed) GlyphSubstitutions++;
                    else MissingGlyphs++;
                }
                if (packed && face.Size == default || ch == '\u2800' && (!packed || face.Substitute)) continue;
                bool wide = !packed && (ch > '~' || element.Length > 1);
                float span = packed ? face.Size.X : wide ? 2 * cell.X : cell.X;
                float height = packed ? face.Size.Y : cell.Y;
                dx += face.Offset.X;
                float centerY = dy + face.Offset.Y;
                float cost = Math.Min(1, area * span * height);
                if (pw != Vector4.UnitZ)
                {
                    var glyph = new WallpaperProjectedQuad(Cell(px, span, height, dx, centerY), Cell(py, span, height, dx, centerY),
                        Cell(pz, span, height, dx, centerY), Cell(pw, span, height, dx, centerY));
                    cost = (float)(glyph.PixelBound(_size.Width, _size.Height) / ((double)_size.Width * _size.Height));
                }
                if (_remainingGlyphs <= 0 || cost > _remainingTextArea)
                {
                    TextBudgetSkips++;
                    return;
                }
                _remainingGlyphs--;
                _remainingTextArea -= cost;
                int slot = wide && _glyphCache != null && element.Tile != WallpaperGlyphs.LiveRuns.PendingTile
                    ? _glyphCache.Resolve(cluster) : -1;
                if (wide && slot < 0) span = cell.X;
                constants[0] = Cell(x, span, height, dx, centerY);
                constants[1] = Cell(y, span, height, dx, centerY);
                constants[8] = Cell(z, span, height, dx, centerY);
                constants[9] = Cell(w, span, height, dx, centerY);
                constants[7] = packed ? face.Pixels * _glyphTexel : slot < 0
                    ? WallpaperText.Frame(wide ? '?' : ch, _glyphRows) : WallpaperText.WideFrame(slot, _glyphRows);
                commands.SetGraphicsRoot32BitConstants(0, ConstantCount, constants, 0);
                commands.DrawInstanced(4, 1, 0, 0);
            }
        }

        static Vector4 Cell(Vector4 row, float width, float height, float dx, float dy) =>
            new(row.X * width, row.Y * height, row.Z + dx * row.X + dy * row.Y, row.W);
    }
}
