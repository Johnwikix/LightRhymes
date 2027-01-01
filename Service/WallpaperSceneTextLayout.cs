using System;
using System.Globalization;
using System.Numerics;

namespace WinExSpectrumTest.Service;

// Width is in unscaled scene units. Scaling a layer stretches the line as a
// whole, but changing point size changes how many glyphs fit on that line.
internal readonly record struct WallpaperTextLimits(float Width, int Rows, bool Ellipsis, bool Justify = false);

internal readonly record struct WallpaperTextFlow(WallpaperScript.Value Value, float AlignX, float AlignY,
    double Scale, double Advance, WallpaperTextLimits Limits, WallpaperFont? Font = null,
    WallpaperGlyphs.LiveRuns? Live = null)
{
    internal readonly record struct Element(int Start, int Length, float Advance, int Tile = 0, byte Level = 0);
    internal readonly record struct Line(int End, float Width);

    internal float Left(float columns) => -columns * AlignX;
    internal float Top(int lines) => lines * (AlignY - .5f);

    internal WallpaperFont.Glyph Lookup(ReadOnlySpan<char> cluster, int tile) =>
        tile <= WallpaperGlyphs.LiveRuns.FirstTile && Live != null ? Live.Lookup(tile, Font) :
        Font?.Lookup(cluster, tile) ?? default;

    private float MeasureAdvance(ReadOnlySpan<char> cluster, int tile) =>
        tile <= WallpaperGlyphs.LiveRuns.FirstTile && Live != null ? Live.Lookup(tile, Font).Advance :
        WallpaperText.MeasureAdvance(cluster, Font, tile);

    // Stack buffers use the bounded immutable label or live slot length,
    // including a trailing blank row and up to three ellipsis stops.
    internal int Arrange(ReadOnlySpan<char> text, Span<Element> elements, Span<Line> lines, out float widest)
    {
        double width = Limits.Width;
        int rows = Limits.Rows > 0 ? Limits.Rows : lines.Length;
        float column = 0;
        int line = 0, count = 0;
        scoped ReadOnlySpan<WallpaperFont.Cluster> plan = Font == null ? default : Font.Plan(text);
        // A saved script literal can have a bidi plan even though its
        // declared face and the preloaded alternates lack a whole script.
        bool unicode = text.ContainsAnyInRange('\u0080', '\uffff');
        if (text.Length <= WallpaperScript.Value.LabelLimit && unicode &&
            (plan.IsEmpty || Live != null && NeedsLiveGlyphs(text, plan)))
        {
            Span<WallpaperFont.Cluster> live = stackalloc WallpaperFont.Cluster[text.Length];
            WallpaperTextDirection.Resolve(text, live, Font, Live, plan);
            plan = live;
        }
        else if (!unicode && plan.IsEmpty && Font?.HasLatinWords == true &&
            text.Length <= WallpaperScript.Value.LabelLimit &&
            (text.ContainsAnyInRange('a', 'z') || text.ContainsAnyInRange('A', 'Z')))
        {
            Span<WallpaperFont.Cluster> latin = stackalloc WallpaperFont.Cluster[text.Length];
            latin.Clear();
            Font.MatchWords(text, latin);
            plan = latin;
        }
        byte paragraph = 0;
        widest = 0;
        for (int i = 0; i < text.Length;)
        {
            var cluster = plan.IsEmpty ? default : plan[i];
            int n = cluster.Length > 0 ? cluster.Length : StringInfo.GetNextTextElementLength(text[i..]);
            if (text[i] is not ('\r' or '\n')) paragraph = cluster.Paragraph;
            if (text[i] > '~' && WallpaperFont.Invisible(text.Slice(i, n)))
            {
                i += n;
                continue;
            }
            float advance = MeasureAdvance(text.Slice(i, n), cluster.Tile);
            bool limited = width > 0 && column > 0;
            // Keep a Latin word together across a wrap. Long unbroken runs
            // and scripts without spaces still split at grapheme boundaries.
            bool gap = limited && (Font != null || Limits.Justify) && text[i] is (' ' or '\t');
            if (advance == 0 || limited && (column + advance) * Advance > width ||
                gap && line + 1 < rows && WrapWord(text, plan, i + n, column + advance, width))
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
                        for (int j = 0; j < dots; j++) elements[count++] = new(-1, 0, stop, Level: paragraph);
                        column += dots * stop;
                    }
                    break;
                }
                var row = elements[(line == 0 ? 0 : lines[line - 1].End)..count];
                if (!plan.IsEmpty) Reorder(text, row, paragraph);
                if (Limits.Justify && advance > 0)
                    column = Justify(text, row, column, (float)(width / Advance));
                lines[line++] = new(count, column);
                widest = Math.Max(widest, column);
                column = 0;
                if (gap) advance = 0;
            }
            if (advance != 0)
            {
                elements[count++] = new(i, n, advance, cluster.Tile, cluster.Level);
                column += advance;
            }
            i += n;
        }
        if (!plan.IsEmpty)
            Reorder(text, elements[(line == 0 ? 0 : lines[line - 1].End)..count], paragraph);
        lines[line++] = new(count, column);
        widest = Math.Max(widest, column);
        return line;
    }

    // Stretch only the spaces between words on soft-wrapped lines. Glyph
    // centers stay relative to their original advances, including in RTL
    // runs. Drawing, effect bounds and pointer projection share this row.
    private static float Justify(ReadOnlySpan<char> text, Span<Element> row, float current, float target)
    {
        if (!(target > current && float.IsFinite(target))) return current;
        while (!row.IsEmpty && char.IsWhiteSpace(text[row[0].Start])) row = row[1..];
        while (!row.IsEmpty && char.IsWhiteSpace(text[row[^1].Start])) row = row[..^1];
        int spaces = 0;
        foreach (var item in row)
            if (text[item.Start] == ' ') spaces++;
        if (spaces == 0) return current;
        float extra = (target - current) / spaces;
        foreach (ref var item in row)
            if (text[item.Start] == ' ') item = item with { Advance = item.Advance + extra };
        return target;
    }

    private bool NeedsLiveGlyphs(ReadOnlySpan<char> text, ReadOnlySpan<WallpaperFont.Cluster> plan)
    {
        for (int i = 0; i < plan.Length; i += plan[i].Length)
        {
            var cluster = plan[i];
            if (cluster.Tile < 0 && Font!.Lookup(text.Slice(i, cluster.Length)).Advance == 0) return true;
        }
        return false;
    }

    // Unicode bidi rules L1 and L2 apply to each *wrapped* line. Keep logical
    // indices for glyph lookup and leave every shaped cluster intact.
    private static void Reorder(ReadOnlySpan<char> text, Span<Element> line, byte paragraph)
    {
        int highest = 0, lowestOdd = int.MaxValue;
        bool trailing = true;
        for (int i = line.Length - 1; i >= 0; i--)
        {
            ref var item = ref line[i];
            bool tab = item.Start >= 0 && text[item.Start] == '\t';
            if (tab || trailing && item.Start >= 0 && char.IsWhiteSpace(text[item.Start]))
                item = item with { Level = paragraph };
            else trailing = false;
            if (tab) trailing = true;
            highest = Math.Max(highest, item.Level);
            if ((item.Level & 1) != 0) lowestOdd = Math.Min(lowestOdd, item.Level);
        }
        for (int level = highest; level >= lowestOdd; level--)
        {
            for (int i = 0; i < line.Length;)
            {
                if (line[i].Level < level) { i++; continue; }
                int start = i++;
                while (i < line.Length && line[i].Level >= level) i++;
                line[start..i].Reverse();
            }
        }
    }

    private bool WrapWord(ReadOnlySpan<char> text, ReadOnlySpan<WallpaperFont.Cluster> plan,
        int start, float column, double width)
    {
        float word = 0;
        while (start < text.Length && text[start] is not (' ' or '\t' or '\r' or '\n'))
        {
            var cluster = plan.IsEmpty ? default : plan[start];
            int n = cluster.Length > 0 ? cluster.Length : StringInfo.GetNextTextElementLength(text[start..]);
            var value = text.Slice(start, n);
            if (text[start] <= '~' || !WallpaperFont.Invisible(value))
                word += MeasureAdvance(value, cluster.Tile);
            if (word * Advance > width) return false;
            start += n;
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
