using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed record WallpaperText(WallpaperScript Script, float AlignX, float AlignY,
    float CellWidth, float CellHeight)
{
    internal const int Columns = 16, Rows = 6;

    internal static Vector4 Frame(char character)
    {
        int cell = character - ' ';
        return new((float)(cell % Columns) / Columns, (float)(cell / Columns) / Rows, 1f / Columns, 1f / Rows);
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private WallpaperPixels? _glyphs;
        private bool _glyphsUnavailable;
        private int _textLayers;
        private float _cellWidth, _cellHeight;

        private WallpaperLayer? ReadTextLayer(JsonElement item, double canvasHeight)
        {
            if (_glyphsUnavailable) return null;
            if (_textLayers >= 8 || _glyphs == null && _remainingPixels < WallpaperGlyphs.PixelCount / 4)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            var property = Field(item, "text");
            _scriptOwner = item;
            var script = Bind(property, WallpaperField.Text);
            if (script == null)
            {
                _limitations |= WallpaperSceneLimitations.UnsupportedObject;
                return null;
            }
            var bindings = BindLayer(item, false);
            Pose pose = ReadPose(item, out _, dynamicVisibility: Array.Exists(bindings, static b => b.Field == WallpaperField.Visible));
            if (!pose.Visible || pose.ScaleX == 0 || pose.ScaleY == 0) return null;
            // The saved preview gives layout dimensions in scene coordinates. Preserve the
            // advance per character, so enabling seconds grows the line around its anchor.
            var size = Vector(item, "size");
            int columns = 1, lines = 1, column = 0;
            for (int i = 0; i < script.Initial.TextLength; i++)
            {
                if (script.Initial.Character(i) == '\n')
                {
                    lines++;
                    column = 0;
                }
                else columns = Math.Max(columns, ++column);
            }
            double w = size.X / columns * pose.ScaleX;
            double h = size.Y / lines * pose.ScaleY;
            if (!(Math.Abs(w) is > 0 and <= 8192 && Math.Abs(h) is > 0 and <= 16384))
                throw new NotSupportedException();
            var color = Vector(item, "color", 1);
            float brightness = (float)Math.Clamp(Number(Field(item, "brightness"), 1), 0, 100);
            float alignX = Text(item, "horizontalalign") switch { "left" => 0, "right" => 1, _ => .5f };
            float alignY = Text(item, "verticalalign") switch { "top" => .5f, "bottom" => -.5f, _ => 0 };
            if (_glyphs == null)
            {
                _glyphsUnavailable = true;
                var glyphs = WallpaperGlyphs.Create(out _cellWidth, out _cellHeight);
                if (!ReserveTexture(glyphs)) return null;
                _glyphs = glyphs;
                _glyphsUnavailable = false;
            }
            // No package fonts, rich layout or effect stacks are loaded for text layers.
            _limitations |= WallpaperSceneLimitations.Font;
            if (Field(item, "effects") is { ValueKind: JsonValueKind.Array } fx && fx.GetArrayLength() != 0)
                _limitations |= WallpaperSceneLimitations.Effect;
            _textLayers++;
            return new(_glyphs, pose.X, canvasHeight - pose.Y, w, h, -pose.Angle * 180 / Math.PI,
                Math.Clamp(Number(Field(item, "alpha"), 1), 0, 1))
            {
                Text = new(script, alignX, alignY, _cellWidth, _cellHeight),
                Scripts = [.. bindings, script],
                Brightness = brightness,
                Tint = new Vector3((float)color.X, (float)color.Y, (float)color.Z) * brightness,
                SourceId = WallpaperScriptLayers.Id(item),
                ParallaxDepth = _parallax != null ? ReadDepth(item) : Vector2.Zero
            };
        }
    }
}

// Isolated in-memory grayscale rasterization on the loader. Windows receives only a
// fixed system face and the fixed printable ASCII table, never a project path or text.
internal static unsafe partial class WallpaperGlyphs
{
    private const string Gdi = "gdi32.dll";
    private const int CellWidth = 64, CellHeight = 96;
    private const int Width = CellWidth * WallpaperText.Columns, Height = CellHeight * WallpaperText.Rows;
    internal const int PixelCount = Width * Height;

    internal static WallpaperPixels Create(out float cellWidth, out float cellHeight)
    {
        nint dc = CreateCompatibleDC(0);
        if (dc == 0) throw new NotSupportedException();
        nint dib = 0, font = 0, oldBitmap = 0, oldFont = 0;
        try
        {
            // BITMAPINFOHEADER, top-down 32-bit BI_RGB.
            int* header = stackalloc int[10] { 40, Width, -Height, (32 << 16) | 1, 0, 0, 0, 0, 0, 0 };
            byte* bits;
            dib = CreateDIBSection(dc, header, 0, &bits, 0, 0);
            if (dib == 0 || bits == null) throw new NotSupportedException();
            oldBitmap = SelectObject(dc, dib);
            fixed (char* name = "Consolas")
                font = CreateFontW(-72, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 4, 0, name);
            if (font == 0 || oldBitmap == 0) throw new NotSupportedException();
            oldFont = SelectObject(dc, font);
            if (oldFont == 0 || SetBkMode(dc, 1) == 0 || SetTextColor(dc, 0xffffff) == uint.MaxValue)
                throw new NotSupportedException();
            int* bounds = stackalloc int[2];
            char digit = '0';
            if (GetTextExtentPoint32W(dc, &digit, 1, bounds) == 0 ||
                bounds[0] is < 1 or > CellWidth - 4 || bounds[1] is < 1 or > CellHeight - 4)
                throw new NotSupportedException();
            cellWidth = (float)CellWidth / bounds[0];
            cellHeight = (float)CellHeight / bounds[1];
            var image = new Span<byte>(bits, Width * Height * 4);
            image.Clear();
            for (int i = 1; i <= '~' - ' '; i++)
            {
                char glyph = (char)(' ' + i);
                int x = i % WallpaperText.Columns * CellWidth + (CellWidth - bounds[0]) / 2;
                int y = i / WallpaperText.Columns * CellHeight + (CellHeight - bounds[1]) / 2;
                if (TextOutW(dc, x, y, &glyph, 1) == 0) throw new NotSupportedException();
            }
            if (GdiFlush() == 0) throw new NotSupportedException();
            var coverage = GC.AllocateUninitializedArray<byte>(PixelCount);
            for (int i = 0; i < coverage.Length; i++) coverage[i] = image[4 * i];
            return new(Width, Height, coverage, false) { Channels = 1, GlyphCoverage = true };
        }
        finally
        {
            if (oldFont != 0) SelectObject(dc, oldFont);
            if (oldBitmap != 0) SelectObject(dc, oldBitmap);
            DeleteDC(dc);
            if (font != 0) DeleteObject(font);
            if (dib != 0) DeleteObject(dib);
        }
    }

    [LibraryImport(Gdi)] private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport(Gdi)] private static partial nint CreateDIBSection(nint dc, int* info, uint usage, byte** bits, nint section, uint offset);
    [LibraryImport(Gdi)] private static partial nint CreateFontW(int h, int w, int angle, int orientation, int weight,
        uint italic, uint underline, uint strike, uint charset, uint precision, uint clip, uint quality, uint pitch, char* name);
    [LibraryImport(Gdi)] private static partial nint SelectObject(nint dc, nint obj);
    [LibraryImport(Gdi)] private static partial int SetBkMode(nint dc, int mode);
    [LibraryImport(Gdi)] private static partial uint SetTextColor(nint dc, uint color);
    [LibraryImport(Gdi)] private static partial int GetTextExtentPoint32W(nint dc, char* text, int n, int* size);
    [LibraryImport(Gdi)] private static partial int TextOutW(nint dc, int x, int y, char* text, int n);
    [LibraryImport(Gdi)] private static partial int GdiFlush();
    [LibraryImport(Gdi)] private static partial int DeleteObject(nint obj);
    [LibraryImport(Gdi)] private static partial int DeleteDC(nint dc);
}
