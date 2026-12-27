using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed record WallpaperText(WallpaperScript? Script, WallpaperScript.Value Initial,
    float AlignX, float AlignY, float CellWidth, float CellHeight, WallpaperScript? SizeScript, float PointSize,
    double AdvanceWidth, WallpaperScript? WidthScript, WallpaperTextLimits Limits)
{
    internal const int Columns = 16, AsciiRows = 6, Rows = AsciiRows + 64;
    internal const int Capacity = (Rows - AsciiRows) * Columns / 2;

    // Uniform alpha commutes with glyph coverage. A mask or a filter would
    // need a separate rasterized text surface and its own texture coordinates.
    internal WallpaperOpacity? Opacity { get; init; }

    internal double OpacityFactor(WallpaperScriptPlayer? player, double seconds)
    {
        if (Opacity is not { } opacity) return 1;
        if (opacity.Visibility is { } visible &&
            !(visible.Index < 0 || player == null ? visible.Initial : player[visible]).Truth)
            return 1;
        if (opacity.Script is { } script)
            return Math.Clamp(script.Index < 0 || player == null ? script.Initial.X : player[script].X, 0, 1);
        return opacity.Track?.Sample(seconds) ?? opacity.Alpha;
    }

    internal WallpaperTextFlow Resolve(WallpaperScriptPlayer? player)
    {
        var value = Script is { Index: >= 0 } text && player != null ? player[text] : Initial;
        double scale = SizeScript is { Index: >= 0 } size && player != null
            ? Math.Clamp(player[size].X, 1, 512) / PointSize : 1;
        var limits = Limits;
        if (WidthScript is { Index: >= 0 } width && player != null)
            limits = limits with { Width = (float)Math.Clamp(player[width].X, 0, 32768) };
        return new(value, AlignX, AlignY, scale, AdvanceWidth * scale, limits);
    }

    internal static Vector4 Frame(char character, bool expanded)
    {
        int cell = character - ' ';
        int rows = expanded ? Rows : AsciiRows;
        return new((float)(cell % Columns) / Columns, (float)(cell / Columns) / rows, 1f / Columns, 1f / rows);
    }

    internal static Vector4 WideFrame(int slot) =>
        new((float)(2 * slot % Columns) / Columns, (float)(AsciiRows + 2 * slot / Columns) / Rows, 2f / Columns, 1f / Rows);

    // Preserve the existing monospace advance for clocks. One wide cluster
    // occupies two cells, regardless of how many UTF-16 code units encode it.
    internal static int Advance(ReadOnlySpan<char> cluster)
    {
        char c = cluster[0];
        if (c == '\t') return 4;
        if (c is '\r' or '\n') return 0;
        return c is >= '\u1100' and <= '\u115f' or >= '\u2e80' and <= '\ua4cf'
            or >= '\uac00' and <= '\ufaff' or >= '\ufe10' and <= '\ufe6f'
            or >= '\uff01' and <= '\uff60' or >= '\uffe0' and <= '\uffe6' ||
            cluster.Contains('\ufe0f') ? 2 : 1;
    }

    internal static Vector2 Measure(ReadOnlySpan<char> text)
    {
        int columns = 1, lines = 1, column = 0;
        while (!text.IsEmpty)
        {
            int n = StringInfo.GetNextTextElementLength(text);
            if (text[0] is '\n' or '\r')
            {
                lines++;
                column = 0;
            }
            else
            {
                column += Advance(text[..n]);
                columns = Math.Max(columns, column);
            }
            text = text[n..];
        }
        return new(columns, lines);
    }
}

internal sealed partial record WallpaperScene
{
    // Known-ASCII local clocks and unbound ASCII labels keep the original
    // compact atlas. External scripts can change language at any time.
    internal bool NeedsWideGlyphs
    {
        get
        {
            bool external = Scripts is [{ Package: not null }, ..];
            if (external && Scripts[0].Topology?.HasText == true) return true;
            foreach (var layer in Layers)
            {
                if (layer.Text is not { } text) continue;
                if (external && text.Script is { Index: >= 0 }) return true;
                for (int i = 0; i < text.Initial.TextLength; i++)
                    if (text.Initial.Character(i) > '~') return true;
            }
            return false;
        }
    }

    private sealed partial class Loader
    {
        private WallpaperPixels? _glyphs;
        private bool _glyphsUnavailable;
        private int _textLayers;
        private float _cellWidth, _cellHeight;

        private WallpaperLayer? ReadTextLayer(WallpaperObjectIr node, double canvasHeight)
        {
            var item = node.Instance;
            if (_glyphsUnavailable) return null;
            if (_textLayers >= 64 || _glyphs == null && _remainingPixels < WallpaperGlyphs.PixelCount / 4)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            var property = Field(item, "text");
            bool scripted = Field(property, "script").ValueKind == JsonValueKind.String;
            if (_pendingLayers != null && !scripted)
            {
                _pendingLayers.Add(node);
                return null;
            }
            _scriptOwner = item;
            var initial = WallpaperScript.InitialFor(property, WallpaperField.Text);
            if (!initial.Valid)
            {
                Report(node, WallpaperSceneLimitations.Font, "Invalid or oversized text preview.", skipped: !scripted);
                if (!scripted) return null;
            }
            var script = Bind(property, WallpaperField.Text, supplied: initial.Valid ? null : WallpaperScript.Value.Text(""));
            initial = script?.Initial ?? initial;
            if (!initial.Valid) return null;
            // Text requiring an external runtime may not initialize. It must
            // not consume the glyph or layer slots needed by local programs.
            if (script is { Cost: 0 } && _pendingLayers != null)
            {
                _pendingLayers.Add(node);
                return null;
            }
            var bindings = BindLayer(item, false);
            var pose = ReadPose(item, out _, dynamicVisibility: Array.Exists(bindings, static b => b.Field == WallpaperField.Visible));
            if (!AdmitPose(node, pose)) return null;
            // The saved preview gives layout dimensions in scene coordinates. Preserve the
            // advance per character, so enabling seconds grows the line around its anchor.
            var size = Vector(item, "size");
            Span<char> sample = stackalloc char[initial.TextLength];
            initial.CopyCharacters(sample);
            Vector2 units = WallpaperText.Measure(sample);
            if (GlyphAtlas() is not { } glyphs) return null;
            var pointSize = Field(item, "pointsize");
            float points = (float)Math.Clamp(Number(pointSize, 32), 1, 512);
            var fallback = WallpaperGlyphs.AdvancePerPoint(new(_cellWidth, _cellHeight)) * points;
            double advance = size.X > 0 && !sample.IsEmpty ? size.X / units.X : fallback.X;
            double lineHeight = size.Y > 0 && !sample.IsEmpty ? size.Y / units.Y : fallback.Y;
            double w = advance * pose.ScaleX;
            double h = lineHeight * pose.ScaleY;
            if (!(Math.Abs(w == 0 ? advance : w) is > 0 and <= 8192 &&
                Math.Abs(h == 0 ? lineHeight : h) is > 0 and <= 16384))
                throw new NotSupportedException();
            var color = Vector(item, "color", 1);
            float brightness = (float)Math.Clamp(Number(Field(item, "brightness"), 1), 0, 100);
            float alignX = Text(item, "horizontalalign") switch { "left" => 0, "right" => 1, _ => .5f };
            float alignY = Text(item, "verticalalign") switch { "top" => .5f, "bottom" => -.5f, _ => 0 };
            var sizeScript = _writesPointSize || Field(pointSize, "script").ValueKind == JsonValueKind.String
                ? Bind(pointSize, WallpaperField.Material, name: "pointsize", supplied: new(points)) : null;
            var widthField = Field(item, "maxwidth");
            bool limitWidth = Enabled(item, "limitwidth");
            float widthLimit = limitWidth ? (float)Math.Clamp(Number(widthField), 0, 32768) : 0;
            var widthScript = limitWidth && (_writesMaxWidth || Field(widthField, "script").ValueKind == JsonValueKind.String)
                ? Bind(widthField, WallpaperField.Material, name: "maxwidth", supplied: new(widthLimit)) : null;
            if (script != null) bindings = [.. bindings, script];
            if (sizeScript != null) bindings = [.. bindings, sizeScript];
            if (widthScript != null) bindings = [.. bindings, widthScript];
            int rowLimit = Enabled(item, "limitrows") ? (int)Math.Clamp(Number(Field(item, "maxrows"), 16), 1, 256) : 256;
            // No package fonts or rich layout are loaded for text layers.
            _limitations |= WallpaperSceneLimitations.Font;
            var opacity = ReadTextOpacity(node);
            if (opacity == null && Field(item, "effects") is { ValueKind: JsonValueKind.Array } fx && fx.GetArrayLength() != 0)
                _limitations |= WallpaperSceneLimitations.Effect;
            var alpha = Field(item, "alpha");
            double baseline = Math.Clamp(Number(alpha, 1), 0, 1);
            _textLayers++;
            return new(glyphs, pose.X, canvasHeight - pose.Y, w, h, -pose.Angle * 180 / Math.PI, baseline)
            {
                OpacityAnimation = ReadAnimation(alpha, "c0", baseline, 1, 0, opacity: true),
                Text = new(script, initial, alignX, alignY, _cellWidth, _cellHeight, sizeScript, points,
                    advance, widthScript, new(widthLimit, rowLimit, Enabled(item, "limituseellipsis"))) { Opacity = opacity },
                Shear = pose.Shear,
                Plane = new(Enabled(item, "perspective") ? _particleFocalScale : 0, pose.Z),
                LocalSize = (advance, lineHeight),
                ParallaxOrigin = pose.Reference(canvasHeight, false),
                Scripts = bindings,
                Brightness = brightness,
                Tint = new Vector3((float)color.X, (float)color.Y, (float)color.Z) * brightness,
                SourceId = WallpaperScriptLayers.Id(item),
                SourceIndex = node.Index,
                ParallaxDepth = _parallax != null ? ReadDepth(item) : Vector2.Zero
            };
        }

        private WallpaperOpacity? ReadTextOpacity(WallpaperObjectIr node)
        {
            if (node.Effects is not [var effect] ||
                Field(node.Instance, "effects") is not { ValueKind: JsonValueKind.Array } fx ||
                fx.GetArrayLength() != 1) return null;
            bool visible = Value(Field(effect.Instance, "visible")).ValueKind != JsonValueKind.False;
            bool toggle = Switchable(effect);
            if (!visible && !toggle) return null;
            try
            {
                effect = ResolvePrograms(effect);
                if (effect.Graph is not { CanLower: true, History: null, Feedback.Length: 0,
                        Steps: [{ Shader: "effects/opacity" } step] } ||
                    step.DeclaredShader == null && InspectShader(step) != ShaderCompatibility.Installed ||
                    UserTexture(step) != null || !NativeTimeline(step.Material, step.Shader) ||
                    !NativeTimeline(step.Override, step.Shader)) return null;
                var mask = new EffectInputs(step).Texture(1);
                if (mask != null && (!mask.Equals("util/white", StringComparison.OrdinalIgnoreCase) ||
                    WhiteOverride() != null)) return null;
                int operation = -1;
                if (ReadPass(effect, ref operation, nativeOnly: true) is not WallpaperOpacity { Mask: null } opacity)
                    return null;
                if (!toggle) return opacity;
                var gate = BindEffectVisibility(effect, visible);
                return gate == null && !visible ? null : opacity with { Visibility = gate };
            }
            catch (Exception error) when (IsDeclarationError(error))
            {
                Report(effect, FailureKind(error), "Invalid text opacity declaration.");
                return null;
            }
        }

        private WallpaperPixels? GlyphAtlas()
        {
            if (_glyphs != null || _glyphsUnavailable) return _glyphs;
            _glyphsUnavailable = true;
            if (_remainingPixels < WallpaperGlyphs.PixelCount / 4)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            var glyphs = WallpaperGlyphs.Create(out _cellWidth, out _cellHeight);
            if (!ReserveTexture(glyphs)) return null;
            _glyphsUnavailable = false;
            return _glyphs = glyphs;
        }
    }
}

// Build the fixed printable ASCII prefix on the loader. Additional clusters
// use the same GDI primitives on the separate rasterizer, never a project font.
internal static unsafe partial class WallpaperGlyphs
{
    private const string Gdi = "gdi32.dll";
    private const int CellWidth = 64, CellHeight = 96;
    private const int Width = CellWidth * WallpaperText.Columns, Height = CellHeight * WallpaperText.AsciiRows;
    internal const int ExpandedHeight = CellHeight * WallpaperText.Rows;
    internal const int PixelCount = Width * Height;

    // GDI was asked for an em of 72 pixels. Scene point sizes use 96 scene units per inch.
    internal static Vector2 AdvancePerPoint(Vector2 cell) =>
        new Vector2(CellWidth / cell.X, CellHeight / cell.Y) * (96f / (72 * 72));

    internal static WallpaperPixels Create(out float cellWidth, out float cellHeight)
    {
        nint dc = CreateCompatibleDC(0);
        if (dc == 0) throw new NotSupportedException();
        nint dib = 0, font = 0, oldBitmap = 0, oldFont = 0;
        try
        {
            // BITMAPINFOHEADER, top-down 32-bit BI_RGB.
            const int asciiHeight = CellHeight * WallpaperText.AsciiRows;
            int* header = stackalloc int[10] { 40, Width, -asciiHeight, (32 << 16) | 1, 0, 0, 0, 0, 0, 0 };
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
            var image = new Span<byte>(bits, Width * asciiHeight * 4);
            image.Clear();
            for (int i = 1; i <= '~' - ' '; i++)
            {
                char glyph = (char)(' ' + i);
                int x = i % WallpaperText.Columns * CellWidth + (CellWidth - bounds[0]) / 2;
                int y = i / WallpaperText.Columns * CellHeight + (CellHeight - bounds[1]) / 2;
                if (TextOutW(dc, x, y, &glyph, 1) == 0) throw new NotSupportedException();
            }
            if (GdiFlush() == 0) throw new NotSupportedException();
            var coverage = new byte[PixelCount];
            for (int i = 0; i < Width * asciiHeight; i++) coverage[i] = image[4 * i];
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
