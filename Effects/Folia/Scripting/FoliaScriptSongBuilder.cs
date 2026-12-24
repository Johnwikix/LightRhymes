using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace WinExSpectrumTest.Effects.Folia.Scripting;

/// <summary>Builds a single unmanaged arena snapshot of song/atlas/palette/parameter data for QuickJS.</summary>
internal sealed unsafe class FoliaScriptSongArena : IDisposable
{
    private nint _buffer;
    internal FoliaScriptSongData Data;
    internal string[] GlyphTexts { get; }
    internal FoliaTextAtlas Atlas { get; }

    private FoliaScriptSongArena(nint buffer, FoliaScriptSongData data, string[] glyphTexts, FoliaTextAtlas atlas)
    {
        _buffer = buffer;
        Data = data;
        GlyphTexts = glyphTexts;
        Atlas = atlas;
    }

    internal static FoliaScriptSongArena Build(
        FoliaSong song,
        FoliaTextAtlas atlas,
        float widthDip,
        float heightDip,
        float fontScale,
        float bottomInsetDip,
        ReadOnlySpan<Vector4> palette,
        ReadOnlySpan<Vector4> parameters)
    {
        // Pre-pass: gather total counts and UTF-16 pool length.
        int textLength = song.Title.Length + song.Artist.Length;
        int lineCount = atlas.Lines.Length;
        int wordCount = 0;
        int glyphCount = 0;
        int graphemeCount = 0;

        var metricIndexByGlyph = new Dictionary<FoliaGlyph, uint>(atlas.CharacterGlyphs.Count * 2 + 1);
        var metrics = new List<FoliaScriptMetric>(atlas.CharacterGlyphs.Count * 2 + 1);

        uint AddOrGetMetric(in FoliaGlyph g)
        {
            if (metricIndexByGlyph.TryGetValue(g, out uint existing)) return existing;
            uint idx = (uint)metrics.Count;
            metricIndexByGlyph[g] = idx;
            metrics.Add(new FoliaScriptMetric
            {
                U = g.U, V = g.V, Uw = g.Uw, Vh = g.Vh,
                Width = g.Width, Height = g.Height, Advance = g.Advance, BearingX = g.BearingX,
                BearingY = g.BearingY, CanvasCenterY = g.CanvasCenterY,
                LineHeight = g.LineHeight, AlphabeticBaseline = g.AlphabeticBaseline,
                Page = (uint)Math.Max(0, g.Page),
                Flags = 0,
                PlanAdvance = FoliaPlanNumber.FromSingle(g.Advance)
            });
            return idx;
        }

        // First collect all lines/words/glyphs/graphemes metadata.
        var lineTexts = new List<(string Text, int Offset, int Length)>(lineCount * 2 + 2);
        var graphemeTextList = new List<FoliaScriptGrapheme>();
        var lineGraphemeRanges = new FoliaRange[lineCount];
        var wordTemp = new List<FoliaScriptWord>();
        var glyphTemp = new List<FoliaScriptGlyph>();
        var glyphTexts = new List<string>();
        var lineTemp = new FoliaScriptLine[lineCount];

        uint PushString(string value)
        {
            uint offset = (uint)textLength;
            textLength += value.Length;
            lineTexts.Add((value, (int)offset, value.Length));
            return offset;
        }

        uint titleOffset = PushString(song.Title);
        uint artistOffset = PushString(song.Artist);

        for (int li = 0; li < lineCount; li++)
        {
            var preparedLine = atlas.Lines[li];
            var srcLine = preparedLine.Source;
            uint lineTextOff = PushString(srcLine.Text);
            uint lineTransOff = PushString(srcLine.Translation);

            uint wordFirst = (uint)wordTemp.Count;
            uint glyphFirst = (uint)glyphTemp.Count;

            // Enumerate per-word text elements matching FoliaTextAtlas indexing.
            var wordGlyphStarts = new uint[srcLine.Words.Length];
            var wordGlyphCounts = new uint[srcLine.Words.Length];
            int glyphCursor = 0;

            for (int wi = 0; wi < srcLine.Words.Length; wi++)
            {
                var w = srcLine.Words[wi];
                wordGlyphStarts[wi] = (uint)glyphTemp.Count;
                var enumerator = StringInfo.GetTextElementEnumerator(w.Text);
                while (enumerator.MoveNext())
                {
                    string element = enumerator.GetTextElement();
                    if (!atlas.CharacterGlyphs.ContainsKey(element))
                        continue;
                    if (glyphCursor >= preparedLine.Glyphs.Length)
                        break;

                    ref readonly var pg = ref preparedLine.Glyphs[glyphCursor];
                    uint normalIdx = AddOrGetMetric(pg.Glyph);
                    uint italicIdx = normalIdx;
                    bool hasRealItalic = false;
                    if (glyphCursor < preparedLine.ItalicGlyphs.Length)
                    {
                        var itGlyph = preparedLine.ItalicGlyphs[glyphCursor];
                        italicIdx = AddOrGetMetric(itGlyph);
                        hasRealItalic = itGlyph != pg.Glyph;
                    }

                    uint elemOff = PushString(element);
                    uint gFlags = 0;
                    if (pg.ActiveColor.HasValue) gFlags |= FoliaScriptConstants.GlyphHasActiveColor;
                    if (hasRealItalic) gFlags |= FoliaScriptConstants.GlyphHasRealItalic;
                    var ac = pg.ActiveColor.GetValueOrDefault();

                    glyphTemp.Add(new FoliaScriptGlyph
                    {
                        Start = pg.Start,
                        End = pg.End,
                        NormalMetric = normalIdx,
                        ItalicMetric = italicIdx,
                        WordIndex = wordFirst + (uint)wi,
                        IndexInLine = (uint)pg.Index,
                        Text = new(elemOff, (uint)element.Length),
                        Offset = pg.Offset,
                        ActiveR = ac.X,
                        ActiveG = ac.Y,
                        ActiveB = ac.Z,
                        Flags = gFlags
                    });
                    glyphTexts.Add(element);
                    glyphCursor++;
                }
                wordGlyphCounts[wi] = (uint)glyphTemp.Count - wordGlyphStarts[wi];

                uint wordTextOff = PushString(w.Text);
                wordTemp.Add(new FoliaScriptWord
                {
                    Start = w.Start,
                    End = w.End,
                    Text = new(wordTextOff, (uint)w.Text.Length),
                    Glyphs = new(wordGlyphStarts[wi], wordGlyphCounts[wi])
                });
            }

            uint glyphCountInLine = (uint)glyphTemp.Count - glyphFirst;
            uint transGlyphFirst = (uint)glyphTemp.Count;
            for (int ti = 0; ti < preparedLine.Translation.Length; ti++)
            {
                ref readonly var tg = ref preparedLine.Translation[ti];
                uint normalIdx = AddOrGetMetric(tg.Glyph);
                glyphTemp.Add(new FoliaScriptGlyph
                {
                    Start = tg.Start,
                    End = tg.End,
                    NormalMetric = normalIdx,
                    ItalicMetric = normalIdx,
                    WordIndex = FoliaScriptConstants.InvalidIndex,
                    IndexInLine = (uint)tg.Index,
                    Text = default,
                    Offset = tg.Offset,
                    Flags = FoliaScriptConstants.GlyphTranslation
                });
                glyphTexts.Add("");
            }
            uint transGlyphCount = (uint)glyphTemp.Count - transGlyphFirst;

            // Whole-line grapheme index table (separate from per-word glyph indexing).
            uint graphFirst = (uint)graphemeTextList.Count;
            int[] offsets = StringInfo.ParseCombiningCharacters(srcLine.Text);
            for (int gi = 0; gi < offsets.Length; gi++)
            {
                int start = offsets[gi];
                int end = gi + 1 < offsets.Length ? offsets[gi + 1] : srcLine.Text.Length;
                string seg = srcLine.Text.Substring(start, end - start);
                uint metricIdx = atlas.CharacterGlyphs.TryGetValue(seg, out var mg)
                    ? AddOrGetMetric(mg)
                    : FoliaScriptConstants.InvalidIndex;
                graphemeTextList.Add(new FoliaScriptGrapheme
                {
                    Utf16Start = (uint)start,
                    Utf16Length = (uint)(end - start),
                    NormalMetric = metricIdx,
                    Flags = 0
                });
            }
            lineGraphemeRanges[li] = new(graphFirst, (uint)graphemeTextList.Count - graphFirst);

            uint lFlags = 0;
            if (srcLine.WordSynced) lFlags |= FoliaScriptConstants.LineWordSynced;
            if (srcLine.IsChorus) lFlags |= FoliaScriptConstants.LineIsChorus;
            if (srcLine.Translation.Length > 0) lFlags |= FoliaScriptConstants.LineHasTranslation;

            var timing = srcLine.Timing;
            lineTemp[li] = new FoliaScriptLine
            {
                Start = srcLine.Start,
                End = srcLine.End,
                RenderEnd = timing.RenderEnd,
                Text = new(lineTextOff, (uint)srcLine.Text.Length),
                Translation = new(lineTransOff, (uint)srcLine.Translation.Length),
                Words = new(wordFirst, (uint)srcLine.Words.Length),
                Glyphs = new(glyphFirst, glyphCountInLine),
                TranslationGlyphs = new(transGlyphFirst, transGlyphCount),
                Graphemes = lineGraphemeRanges[li],
                Enter = (float)timing.Enter,
                Exit = (float)timing.Exit,
                Hold = (float)timing.Hold,
                Width = preparedLine.Width,
                TranslationWidth = preparedLine.TranslationWidth,
                TimingMode = (uint)timing.Mode,
                Flags = lFlags
            };
        }

        wordCount = wordTemp.Count;
        glyphCount = glyphTemp.Count;
        graphemeCount = graphemeTextList.Count;
        int paletteCount = Math.Min(10, palette.Length);
        int paramCount = Math.Min(FoliaScriptConstants.MaxParameters, parameters.Length);

        static int Align16(int n) => (n + 15) & ~15;

        int offText = 0;
        int offLines = Align16(offText + textLength * sizeof(char));
        int offWords = Align16(offLines + lineCount * sizeof(FoliaScriptLine));
        int offGlyphs = Align16(offWords + wordCount * sizeof(FoliaScriptWord));
        int offMetrics = Align16(offGlyphs + glyphCount * sizeof(FoliaScriptGlyph));
        int offGraphemes = Align16(offMetrics + metrics.Count * sizeof(FoliaScriptMetric));
        int offPalette = Align16(offGraphemes + graphemeCount * sizeof(FoliaScriptGrapheme));
        int offParams = Align16(offPalette + paletteCount * sizeof(FoliaFloat4));
        int totalBytes = Math.Max(16, Align16(offParams + paramCount * sizeof(FoliaFloat4)));

        byte* basePtr = (byte*)NativeMemory.AllocZeroed((nuint)totalBytes);
        try
        {
            char* pText = (char*)(basePtr + offText);
            for (int i = 0; i < lineTexts.Count; i++)
            {
                var (s, off, len) = lineTexts[i];
                if (len > 0) s.AsSpan().CopyTo(new Span<char>(pText + off, len));
            }

            var pLines = (FoliaScriptLine*)(basePtr + offLines);
            lineTemp.AsSpan().CopyTo(new Span<FoliaScriptLine>(pLines, lineCount));

            var pWords = (FoliaScriptWord*)(basePtr + offWords);
            CollectionsMarshal.AsSpan(wordTemp).CopyTo(new Span<FoliaScriptWord>(pWords, wordCount));

            var pGlyphs = (FoliaScriptGlyph*)(basePtr + offGlyphs);
            CollectionsMarshal.AsSpan(glyphTemp).CopyTo(new Span<FoliaScriptGlyph>(pGlyphs, glyphCount));

            var pMetrics = (FoliaScriptMetric*)(basePtr + offMetrics);
            CollectionsMarshal.AsSpan(metrics).CopyTo(new Span<FoliaScriptMetric>(pMetrics, metrics.Count));

            var pGraphemes = (FoliaScriptGrapheme*)(basePtr + offGraphemes);
            CollectionsMarshal.AsSpan(graphemeTextList).CopyTo(new Span<FoliaScriptGrapheme>(pGraphemes, graphemeCount));

            var pPalette = (FoliaFloat4*)(basePtr + offPalette);
            for (int i = 0; i < paletteCount; i++)
                pPalette[i] = new(palette[i].X, palette[i].Y, palette[i].Z, palette[i].W);

            var pParams = (FoliaFloat4*)(basePtr + offParams);
            for (int i = 0; i < paramCount; i++)
                pParams[i] = new(parameters[i].X, parameters[i].Y, parameters[i].Z, parameters[i].W);

            var data = new FoliaScriptSongData
            {
                AbiVersion = FoliaScriptConstants.AbiVersion,
                StructSize = (uint)sizeof(FoliaScriptSongData),
                Duration = song.Duration,
                Title = new(titleOffset, (uint)song.Title.Length),
                Artist = new(artistOffset, (uint)song.Artist.Length),
                Text = pText,
                TextLength = (uint)textLength,
                Lines = pLines,
                LineCount = (uint)lineCount,
                Words = pWords,
                WordCount = (uint)wordCount,
                Glyphs = pGlyphs,
                GlyphCount = (uint)glyphCount,
                Metrics = pMetrics,
                MetricCount = (uint)metrics.Count,
                Graphemes = pGraphemes,
                GraphemeCount = (uint)graphemeCount,
                Palette = pPalette,
                PaletteCount = (uint)paletteCount,
                Parameters = pParams,
                ParameterCount = (uint)paramCount,
                WidthDip = widthDip,
                HeightDip = heightDip,
                FontScale = fontScale,
                BottomInsetDip = bottomInsetDip,
                PlanWidth = FoliaPlanNumber.FromSingle(widthDip),
                PlanFontScale = FoliaPlanNumber.FromSingle(fontScale)
            };

            return new FoliaScriptSongArena((nint)basePtr, data, glyphTexts.ToArray(), atlas);
        }
        catch
        {
            NativeMemory.Free(basePtr);
            throw;
        }
    }

    public void Dispose()
    {
        nint ptr = System.Threading.Interlocked.Exchange(ref _buffer, 0);
        if (ptr != 0) NativeMemory.Free((void*)ptr);
    }
}
