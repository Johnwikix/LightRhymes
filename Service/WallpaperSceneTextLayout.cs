using System;
using System.Globalization;
using System.Numerics;

namespace WinExSpectrumTest.Service;

// Width is in unscaled scene units. Scaling a layer stretches the line as a
// whole, but changing point size changes how many glyphs fit on that line.
internal readonly record struct WallpaperTextLimits(float Width, int Rows, bool Ellipsis);

internal readonly record struct WallpaperTextFlow(WallpaperScript.Value Value, float AlignX, float AlignY,
    double Scale, double Advance, WallpaperTextLimits Limits)
{
    internal readonly record struct Element(int Start, int Length, int Advance);
    internal readonly record struct Line(int End, int Width);

    internal float Left(int columns) => -columns * AlignX;
    internal float Top(int lines) => lines * (AlignY - .5f);

    // Both consumers size their stack buffers from the validated protocol
    // limit, including a trailing blank row and up to three ellipsis stops.
    internal int Arrange(ReadOnlySpan<char> text, Span<Element> elements, Span<Line> lines, out int widest)
    {
        double width = Limits.Width;
        int rows = Limits.Rows > 0 ? Limits.Rows : lines.Length;
        int column = 0, line = 0, count = 0;
        widest = 0;
        for (int i = 0; i < text.Length;)
        {
            int n = StringInfo.GetNextTextElementLength(text[i..]);
            int advance = WallpaperText.Advance(text.Slice(i, n));
            if (advance == 0 || width > 0 && column > 0 && (column + advance) * Advance > width)
            {
                if (line + 1 == rows)
                {
                    if (Limits.Ellipsis)
                    {
                        int dots = width > 0 ? (int)Math.Clamp(width / Advance, 1, 3) : 3;
                        while (width > 0 && column > 0 && (column + dots) * Advance > width)
                            column -= elements[--count].Advance;
                        for (int j = 0; j < dots; j++) elements[count++] = new(-1, 0, 1);
                        column += dots;
                    }
                    break;
                }
                lines[line++] = new(count, column);
                widest = Math.Max(widest, column);
                column = 0;
            }
            if (advance != 0)
            {
                elements[count++] = new(i, n, advance);
                column += advance;
            }
            i += n;
        }
        lines[line++] = new(count, column);
        widest = Math.Max(widest, column);
        return line;
    }

    // Inverse-projected coordinates are relative to the text anchor. Preserve
    // the continuous UV of the full block but exclude gaps beyond a short row.
    internal bool TryProject(double x, double y, out Vector2 uv)
    {
        uv = default;
        if (Value.TextLength == 0 || !(Scale > 0 && Advance > 0)) return false;
        Span<char> text = stackalloc char[Value.TextLength];
        Value.CopyCharacters(text);
        Span<Element> elements = stackalloc Element[text.Length + 3];
        Span<Line> lines = stackalloc Line[text.Length + 1];
        int count = Arrange(text, elements, lines, out int widest);
        double row = y / Scale - Top(count);
        if (!(row >= 0 && row <= count)) return false;
        int columns = lines[Math.Min(count - 1, (int)row)].Width;
        double column = x / Scale;
        double local = column - Left(columns);
        if (columns == 0 || !(local >= 0 && local <= columns)) return false;
        uv = new((float)((column - Left(widest)) / widest), (float)(row / count));
        return true;
    }
}
