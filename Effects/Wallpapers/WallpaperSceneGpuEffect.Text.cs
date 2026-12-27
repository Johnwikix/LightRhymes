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
    internal int TextBudgetSkips { get; private set; }
    internal int GlyphUploads => _glyphCache?.Uploads ?? 0;
    internal bool GlyphFallback => _glyphCache?.Fallback ?? false;
    private int _remainingGlyphs;
    private float _remainingTextArea;

    private sealed class GlyphCache(int imageSlot) : IDisposable
    {
        private const int Count = WallpaperText.Capacity;
        private const int Width = WallpaperGlyphs.WideWidth, Height = WallpaperGlyphs.WideHeight;
        private const int Pitch = WallpaperGlyphs.UploadPitch, Bytes = Height * Pitch, Batch = WallpaperGlyphs.BatchSize;
        private readonly Dictionary<WallpaperGlyphs.Key, int> _map = new(Count);
        private readonly WallpaperGlyphs.Key[] _keys = new WallpaperGlyphs.Key[Count];
        private readonly bool[] _ready = new bool[Count];
        private readonly uint[] _lastSeen = new uint[Count];
        private WallpaperGlyphs.Rasterizer? _fonts;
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
            ID3D12Resource texture = images[imageSlot].Texture;
            // As for streamed textures, BeginCommands has waited for the last
            // submission. Every copy in this batch gets a distinct footprint.
            bool copying = false;
            for (int i = 0; i < Batch; i++)
            {
                int offset = i * Bytes;
                if (!_fonts!.TryCopy(new Span<byte>(_mapped + offset, Bytes), Pitch, out int slot)) break;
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
                uint y = (uint)((WallpaperText.AsciiRows + slot / (WallpaperText.Columns / 2)) * Height);
                commands.CopyTextureRegion(new TextureCopyLocation(texture, 0), x, y, 0,
                    new TextureCopyLocation(_upload!, layout), null);
                _ready[slot] = true;
                _lastSeen[slot] = _frame;
                Uploads++;
            }
            if (copying)
                commands.ResourceBarrierTransition(texture, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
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
            // Never evict a pending, just uploaded or recently referenced tile.
            // Bounded search makes cache pressure independent of the string.
            for (int attempt = 0; attempt < 16; attempt++)
            {
                int slot = _next;
                _next = (_next + 1) % Count;
                bool used = _keys[slot].A != 0;
                if (used && (!_ready[slot] || _frame - _lastSeen[slot] <= 2)) continue;
                if (!_fonts.Request(key, slot)) return -1;
                if (used) _map.Remove(_keys[slot]);
                _map.Add(key, slot);
                _keys[slot] = key;
                _lastSeen[slot] = _frame;
                _ready[slot] = false;
                return -1;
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

    private void DrawText(ID3D12GraphicsCommandList commands, in WallpaperTextFlow flow,
        Vector2 cell, Vector4* constants)
    {
        if (flow.Value.TextLength == 0) return;
        Span<char> text = stackalloc char[flow.Value.TextLength];
        flow.Value.CopyCharacters(text);
        Span<WallpaperTextFlow.Element> elements = stackalloc WallpaperTextFlow.Element[text.Length + 3];
        Span<WallpaperTextFlow.Line> lines = stackalloc WallpaperTextFlow.Line[text.Length + 1];
        int lineCount = flow.Arrange(text, elements, lines, out _);
        Vector4 x = constants[0], y = constants[1], z = constants[8], w = constants[9];
        float area = Math.Abs(x.X * y.Y - x.Y * y.X) * cell.X * cell.Y * .25f;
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
                bool wide = ch > '~' || element.Length > 1;
                float cost = Math.Min(1, area * (wide ? 2 : 1));
                if (w != Vector4.UnitZ)
                {
                    float span = wide ? cell.X * 2 : cell.X;
                    var glyph = new WallpaperProjectedQuad(Cell(x, span, cell.Y, dx, dy), Cell(y, span, cell.Y, dx, dy),
                        Cell(z, span, cell.Y, dx, dy), Cell(w, span, cell.Y, dx, dy));
                    cost = (float)(glyph.PixelBound(_size.Width, _size.Height) / ((double)_size.Width * _size.Height));
                }
                if (_remainingGlyphs <= 0 || cost > _remainingTextArea)
                {
                    TextBudgetSkips++;
                    return;
                }
                _remainingGlyphs--;
                _remainingTextArea -= cost;
                int slot = wide && _glyphCache != null ? _glyphCache.Resolve(text.Slice(element.Start, element.Length)) : -1;
                float extent = slot < 0 ? cell.X : cell.X * 2;
                constants[0] = Cell(x, extent, cell.Y, dx, dy);
                constants[1] = Cell(y, extent, cell.Y, dx, dy);
                constants[8] = Cell(z, extent, cell.Y, dx, dy);
                constants[9] = Cell(w, extent, cell.Y, dx, dy);
                constants[7] = slot < 0 ? WallpaperText.Frame(wide ? '?' : ch, _glyphCache != null) : WallpaperText.WideFrame(slot);
                commands.SetGraphicsRoot32BitConstants(0, ConstantCount, constants, 0);
                commands.DrawInstanced(4, 1, 0, 0);
            }
        }

        static Vector4 Cell(Vector4 row, float width, float height, float dx, float dy) =>
            new(row.X * width, row.Y * height, row.Z + dx * row.X + dy * row.Y, row.W);
    }
}
