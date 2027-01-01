using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// The worker exposes strings to SceneScript and publishes only the index.
// Match the ITextLayer.ANCHOR_* order in Host.js, including the zero default.
internal readonly record struct WallpaperTextAnchor(int Index)
{
    private static readonly (string Name, Vector2 Direction)[] Anchors =
    [
        ("none", default), ("center", default), ("top", new(0, 1)), ("topright", new(-1, 1)),
        ("right", new(-1, 0)), ("bottomright", new(-1, -1)), ("bottom", new(0, -1)),
        ("bottomleft", new(1, -1)), ("left", new(1, 0)), ("topleft", new(1, 1))
    ];

    internal static int Count => Anchors.Length;
    internal string Name => Anchors[Index].Name;
    internal Vector2 Offset(Vector2 crop) => Anchors[Index].Direction * crop;

    internal static WallpaperTextAnchor Parse(string? name)
    {
        for (int i = 1; i < Anchors.Length; i++)
            if (Anchors[i].Name == name) return new(i);
        return default;
    }

    // Scene units, positive down as in the compositor's parallax shift.
    // Cross products leave the uncropped axis exactly zero at every resolution.
    internal static Vector2 Crop(int width, int height, int viewWidth, int viewHeight)
    {
        if (viewWidth <= 0 || viewHeight <= 0) return default;
        double delta = (double)width * viewHeight - (double)height * viewWidth;
        return delta > 0 ? new((float)(.5 * delta / viewHeight), 0) : new(0, (float)(-.5 * delta / viewWidth));
    }
}

internal sealed record WallpaperText(WallpaperScript? Script, WallpaperScript.Value Initial,
    float AlignX, float AlignY, float CellWidth, float CellHeight, WallpaperScript? SizeScript, float PointSize,
    double AdvanceWidth, WallpaperScript? WidthScript, WallpaperTextLimits Limits)
{
    internal const int Columns = 16, AsciiRows = 6, Rows = AsciiRows + 64;
    internal const int Capacity = (Rows - AsciiRows) * Columns / 2;

    // Uniform alpha commutes with glyph coverage. A mask or a filter would
    // need a separate rasterized text surface and its own texture coordinates.
    internal WallpaperOpacity? Opacity { get; init; }
    internal WallpaperQuadRotation? FoldedRotation { get; init; }
    internal WallpaperScript? RotationVisibility { get; init; }
    internal WallpaperFont? Font { get; init; }
    internal WallpaperTextAnchor ScreenAnchor { get; init; }
    internal WallpaperScript? AnchorScript { get; init; }

    internal Vector2 ScreenOffset(WallpaperScriptPlayer? player, Vector2 crop)
    {
        if (crop == default) return default;
        if (AnchorScript is not { Index: >= 0 } binding || player == null) return ScreenAnchor.Offset(crop);
        double value = player[binding].X;
        return value >= 0 && value < WallpaperTextAnchor.Count && value == (int)value
            ? new WallpaperTextAnchor((int)value).Offset(crop) : default;
    }

    // Optional physical capacity. SourceWidth/Height remain the authored
    // effect resolution for pixel radii, offsets and transparent padding.
    internal (int Width, int Height)? RasterSize { get; init; }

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
        return new(value, AlignX, AlignY, scale, AdvanceWidth * scale, limits, Font,
            Script == null ? null : player?.LiveText);
    }

    internal static Vector4 Frame(char character, int rows)
    {
        int cell = character - ' ';
        return new((float)(cell % Columns) / Columns, (float)(cell / Columns) / rows, 1f / Columns, 1f / rows);
    }

    internal static Vector4 WideFrame(int slot, int rows) =>
        new((float)(2 * slot % Columns) / Columns, (float)(rows - Rows + AsciiRows + 2 * slot / Columns) / rows,
            2f / Columns, 1f / rows);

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

    internal static float MeasureAdvance(ReadOnlySpan<char> cluster, WallpaperFont? font, int tile = 0)
    {
        if (font != null)
        {
            float width = font.Lookup(cluster, tile).Advance;
            if (width > 0) return width;
        }
        return Advance(cluster);
    }

    internal static Vector2 Measure(ReadOnlySpan<char> text, WallpaperFont? font = null)
    {
        float columns = 0, column = 0;
        int lines = 1;
        ReadOnlySpan<WallpaperFont.Cluster> plan = font == null ? default : font.Plan(text);
        while (!text.IsEmpty)
        {
            var cluster = plan.IsEmpty ? default : plan[0];
            int n = cluster.Length > 0 ? cluster.Length : StringInfo.GetNextTextElementLength(text);
            if (text[0] is '\n' or '\r')
            {
                lines++;
                column = 0;
            }
            else if (text[0] <= '~' || !WallpaperFont.Invisible(text[..n]))
            {
                column += MeasureAdvance(text[..n], font, cluster.Tile);
                columns = Math.Max(columns, column);
            }
            if (!plan.IsEmpty) plan = plan[n..];
            text = text[n..];
        }
        return new(columns > 0 ? columns : 1, lines);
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
        private int _remainingTextLayout = GlyphLimit;
        private List<WallpaperObjectIr>? _extraLabels;
        private bool _admittingLabels;
        private float _cellWidth, _cellHeight;

        private static int TextLayoutCost(in WallpaperScript.Value value) =>
            Math.Max(WallpaperText.Columns, value.TextLength);

        private static bool ScriptedLabel(JsonElement item)
        {
            foreach (var field in item.EnumerateObject())
                if (Field(field.Value, "script").ValueKind == JsonValueKind.String) return true;
            return false;
        }

        private WallpaperLayer? ReadTextLayer(WallpaperObjectIr node, double canvasHeight)
        {
            var item = node.Instance;
            if (_glyphsUnavailable) return null;
            if (_textLayers >= 64 && !_admittingLabels)
            {
                // Preserve the original priority tier, including hidden labels
                // which can become visible on the first script callback.
                (_extraLabels ??= []).Add(node);
                return null;
            }
            if (_remainingSources == 0 && (_glyphs == null || !_sharedSprites.Contains(_glyphs)) ||
                _glyphs == null && _remainingPixels < WallpaperGlyphs.PixelCount / 4)
            {
                Report(node, WallpaperSceneLimitations.Budget, "Glyph atlas exceeds texture budget.", skipped: true);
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
            if (!initial.Valid && !scripted && WallpaperScript.TextPreview(Value(property)) is { } label)
                initial = WallpaperScript.Value.Label(label);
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
            // Even an empty live label requires a layout and may wake up later.
            // Keep the original 128 logical slots for long or initially hidden
            // previews. Beyond that use only leftover layout work, charging at
            // least one row per label (256 max). Live coverage is checked at draw.
            if (_textLayers >= SourceLimit && TextLayoutCost(initial) > _remainingTextLayout)
            {
                Report(node, WallpaperSceneLimitations.Budget, "Text layout budget exceeded.", skipped: true);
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
            if (GlyphAtlas() is not { } glyphs) return null;
            var font = _fonts.GetValueOrDefault(WallpaperScript.TextPreview(Value(Field(item, "font"))) ?? "");
            Vector2 units = WallpaperText.Measure(sample, font);
            var cell = font?.Cell ?? new(_cellWidth, _cellHeight);
            var pointSize = Field(item, "pointsize");
            float points = (float)Math.Clamp(Number(pointSize, 32), 1, 512);
            var fallback = (font?.StepPerPoint ?? WallpaperGlyphs.AdvancePerPoint(cell)) * points;
            var widthField = Field(item, "maxwidth");
            bool limitWidth = Enabled(item, "limitwidth");
            float widthLimit = limitWidth ? (float)Math.Clamp(Number(widthField), 0, 32768) : 0;
            int rowLimit = Enabled(item, "limitrows") ? (int)Math.Clamp(Number(Field(item, "maxrows"), 16), 1, 256) : 256;
            var limits = new WallpaperTextLimits(widthLimit, rowLimit, Enabled(item, "limituseellipsis"),
                Enabled(item, "blockalign"));
            double advance = size.X > 0 && !sample.IsEmpty ? size.X / units.X : fallback.X;
            if (font != null && (widthLimit > 0 && units.X * fallback.X > widthLimit || units.Y > rowLimit))
            {
                // The saved box already contains the wrapped preview. Fitting
                // the unbroken string to its width would collapse all rows.
                advance = fallback.X;
                var flow = new WallpaperTextFlow(initial, 0, 0, 1, advance, limits, font);
                Span<WallpaperTextFlow.Element> elements = stackalloc WallpaperTextFlow.Element[sample.Length + 3];
                Span<WallpaperTextFlow.Line> lines = stackalloc WallpaperTextFlow.Line[sample.Length + 1];
                units.Y = flow.Arrange(sample, elements, lines, out _);
            }
            double lineHeight = size.Y > 0 && !sample.IsEmpty ? size.Y / units.Y : fallback.Y;
            double w = advance * pose.ScaleX;
            double h = lineHeight * pose.ScaleY;
            if (!(Math.Abs(w == 0 ? advance : w) is > 0 and <= 8192 &&
                Math.Abs(h == 0 ? lineHeight : h) is > 0 and <= 16384))
                throw new NotSupportedException();
            var color = LayerVector(item, WallpaperField.Color, 1);
            float brightness = (float)Math.Clamp(Number(Field(item, "brightness"), 1), 0, 100);
            float alignX = Text(item, "horizontalalign") switch { "left" => 0, "right" => 1, _ => .5f };
            float alignY = Text(item, "verticalalign") switch { "top" => .5f, "bottom" => -.5f, _ => 0 };
            var sizeScript = _writesPointSize || Field(pointSize, "script").ValueKind == JsonValueKind.String
                ? Bind(pointSize, WallpaperField.Material, name: "pointsize", supplied: new(points)) : null;
            var widthScript = limitWidth && (_writesMaxWidth || Field(widthField, "script").ValueKind == JsonValueKind.String)
                ? Bind(widthField, WallpaperField.Material, name: "maxwidth", supplied: new(widthLimit)) : null;
            var anchorField = Field(item, "anchor");
            var anchor = WallpaperTextAnchor.Parse(WallpaperScript.TextPreview(Value(anchorField)));
            var anchorScript = _writesTextAnchor || Field(anchorField, "script").ValueKind == JsonValueKind.String
                ? Bind(anchorField, WallpaperField.Material, name: "anchor", supplied: new(anchor.Index)) : null;
            if (script != null) bindings = [.. bindings, script];
            if (sizeScript != null) bindings = [.. bindings, sizeScript];
            if (widthScript != null) bindings = [.. bindings, widthScript];
            if (anchorScript != null) bindings = [.. bindings, anchorScript];
            if (font == null)
                Report(node, WallpaperSceneLimitations.Font, "Font unavailable. Using system glyphs.");
            else if (!font.Covers(sample))
                Report(node, WallpaperSceneLimitations.Font, "Preview contains glyphs outside the loaded font.");
            // Validate known script fragments here. Actual runtime strings
            // (including media metadata) report missing or substituted glyphs
            // from DrawText after the corresponding frame completes.
            else if (sample.ContainsAnyInRange('\u0080', '\uffff') && font.Plan(sample).IsEmpty ||
                script != null && IncompleteTextHints(property, font))
                Report(node, WallpaperSceneLimitations.Font, "Incomplete font coverage or shaping plan.");
            if (Enabled(item, "opaquebackground"))
                _limitations |= WallpaperSceneLimitations.Font;
            var opacity = ReadTextOpacity(node);
            var alpha = Field(item, "alpha");
            double baseline = LayerAlpha(alpha);
            return new(glyphs, pose.X, canvasHeight - pose.Y, w, h, -pose.Angle * 180 / Math.PI, baseline)
            {
                OpacityAnimation = ReadAnimation(alpha, "c0", baseline, 1, 0, opacity: true),
                Text = new(script, initial, alignX, alignY, cell.X, cell.Y, sizeScript, points,
                    advance, widthScript, limits)
                    { Opacity = opacity, Font = font, ScreenAnchor = anchor, AnchorScript = anchorScript },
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

        private bool IncompleteTextHints(JsonElement property, WallpaperFont font)
        {
            if (Field(property, "script") is not { ValueKind: JsonValueKind.String } source) return false;
            if (!_hints.TryGetValue(source.GetString()!, out var hints)) return true;
            if (hints.LiteralText != null)
                foreach (var label in hints.LiteralText)
                    if (font.Plan(label).IsEmpty || !font.Covers(label)) return true;
            if (hints.LatinText != null)
                foreach (var label in hints.LatinText)
                    if (font.Plan(label).IsEmpty || !font.Covers(label)) return true;
            return false;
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
            var glyphs = PrepareFonts(WallpaperGlyphs.Create(out _cellWidth, out _cellHeight));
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
    internal const int PixelCount = Width * Height;

    // GDI was asked for an em of 72 pixels. Scene point sizes use 96 scene units per inch.
    internal static Vector2 AtlasAdvance(Vector2 cell) => new(CellWidth / cell.X, CellHeight / cell.Y);
    internal static Vector2 AdvancePerPoint(Vector2 cell) => AtlasAdvance(cell) * (96f / (72 * 72));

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
