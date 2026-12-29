using System;
using System.Globalization;
using System.Numerics;

namespace WinExSpectrumTest.Service;

// Width is in unscaled scene units. Scaling a layer stretches the line as a
// whole, but changing point size changes how many glyphs fit on that line.
internal readonly record struct WallpaperTextLimits(float Width, int Rows, bool Ellipsis);

internal readonly record struct WallpaperTextFlow(WallpaperScript.Value Value, float AlignX, float AlignY,
    double Scale, double Advance, WallpaperTextLimits Limits, WallpaperFont? Font = null)
{
    internal readonly record struct Element(int Start, int Length, float Advance);
    internal readonly record struct Line(int End, float Width);

    internal float Left(float columns) => -columns * AlignX;
    internal float Top(int lines) => lines * (AlignY - .5f);

    // Stack buffers use the bounded immutable label or live slot length,
    // including a trailing blank row and up to three ellipsis stops.
    internal int Arrange(ReadOnlySpan<char> text, Span<Element> elements, Span<Line> lines, out float widest)
    {
        double width = Limits.Width;
        int rows = Limits.Rows > 0 ? Limits.Rows : lines.Length;
        float column = 0;
        int line = 0, count = 0;
        widest = 0;
        for (int i = 0; i < text.Length;)
        {
            int n = StringInfo.GetNextTextElementLength(text[i..]);
            float advance = WallpaperText.MeasureAdvance(text.Slice(i, n), Font);
            bool limited = width > 0 && column > 0;
            // Keep a Latin word together across a wrap. Long unbroken runs
            // and scripts without spaces still split at grapheme boundaries.
            bool gap = limited && Font != null && text[i] is (' ' or '\t');
            if (advance == 0 || limited && (column + advance) * Advance > width ||
                gap && line + 1 < rows && WrapWord(text[(i + n)..], column + advance, width))
            {
                if (line + 1 == rows)
                {
                    if (Limits.Ellipsis)
                    {
                        float stop = WallpaperText.MeasureAdvance(".", Font);
                        int dots = width > 0 ? (int)Math.Clamp(width / (Advance * stop), 1, 3) : 3;
                        int start = line == 0 ? 0 : lines[line - 1].End;
                        while (width > 0 && count > start && (column + dots * stop) * Advance > width)
                            column = Math.Max(0, column - elements[--count].Advance);
                        for (int j = 0; j < dots; j++) elements[count++] = new(-1, 0, stop);
                        column += dots * stop;
                    }
                    break;
                }
                lines[line++] = new(count, column);
                widest = Math.Max(widest, column);
                column = 0;
                if (gap) advance = 0;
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

    private bool WrapWord(ReadOnlySpan<char> tail, float column, double width)
    {
        float word = 0;
        while (!tail.IsEmpty && tail[0] is not (' ' or '\t' or '\r' or '\n'))
        {
            int n = StringInfo.GetNextTextElementLength(tail);
            word += WallpaperText.MeasureAdvance(tail[..n], Font);
            if (word * Advance > width) return false;
            tail = tail[n..];
        }
        return (column + word) * Advance > width;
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
        int count = Arrange(text, elements, lines, out float widest);
        double row = y / Scale - Top(count);
        if (!(row >= 0 && row <= count)) return false;
        float columns = lines[Math.Min(count - 1, (int)row)].Width;
        double column = x / Scale;
        double local = column - Left(columns);
        if (columns == 0 || !(local >= 0 && local <= columns)) return false;
        uv = new((float)((column - Left(widest)) / widest), (float)(row / count));
        return true;
    }
}
