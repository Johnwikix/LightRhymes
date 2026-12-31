using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace WinExSpectrumTest.Service;

internal static unsafe partial class WallpaperGlyphs
{
    internal sealed partial class LiveRuns
    {
        internal const int FaceCount = 7;
        private const int MaxOutput = MaxChars * 2 + 16;
        private const uint LogicalOrder = 1 << 14, NoGlyphIndex = 1 << 15, RightToLeft = 1 << 10;

        // System families only. No Workshop font path, byte buffer or family
        // name can enter the local GDI cache or the system shaping engine.
        private static nint CreateFace(int index)
        {
            string family = index switch
            {
                0 => "Arial",
                1 => "Segoe UI",
                2 => "Nirmala UI",
                3 => "Leelawadee UI",
                4 => "Myanmar Text",
                5 => "Ebrima",
                _ => "Microsoft Himalaya"
            };
            fixed (char* name = family)
                return CreateFontW(-Em, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 4, 0, name);
        }

        private int Compose(Entry entry, nint dc, Span<byte> image, Span<nint> fonts)
        {
            ushort* indices = stackalloc ushort[MaxOutput];
            ushort* clusters = stackalloc ushort[MaxChars];
            ushort* attributes = stackalloc ushort[MaxOutput];
            int* advances = stackalloc int[MaxOutput];
            long* offsets = stackalloc long[MaxOutput];
            int* bounds = stackalloc int[3];
            fixed (char* chars = entry.Text)
            {
                for (int f = 0; f < fonts.Length && !_rasterizer.Stopped; f++)
                {
                    if (fonts[f] == 0) fonts[f] = CreateFace(f);
                    if (fonts[f] == 0 || SelectObject(dc, fonts[f]) == 0) continue;
                    uint analysis = entry.Analysis | LogicalOrder;
                    nint cache = 0;
                    try
                    {
                        int count;
                        if (ScriptShape(dc, &cache, chars, entry.Length, MaxOutput, &analysis,
                            indices, clusters, attributes, &count) < 0 || count is <= 0 or > MaxOutput ||
                            (analysis & NoGlyphIndex) != 0 || clusters[0] != 0 ||
                            new ReadOnlySpan<ushort>(indices, count).Contains((ushort)0) ||
                            ScriptPlace(dc, &cache, indices, count, attributes, &analysis,
                                advances, offsets, bounds) < 0) continue;
                        int masks = Paint(entry, dc, image, &cache, &analysis, indices, clusters,
                            advances, offsets, count);
                        if (masks > 0) return masks;
                    }
                    finally { if (cache != 0) ScriptFreeCache(&cache); }
                }
            }
            return 0;
        }

        private int Paint(Entry entry, nint dc, Span<byte> image, nint* cache, uint* analysis,
            ushort* indices, ushort* clusters, int* advances, long* offsets, int count)
        {
            bool rtl = (*analysis & RightToLeft) != 0;
            uint previous = SetTextAlign(dc, 24u | (rtl ? 2u : 0u)); // TA_BASELINE | TA_RIGHT for logical RTL.
            if (previous == uint.MaxValue) return 0;
            try
            {
                int masks = 0;
                var text = entry.Text.AsSpan(0, entry.Length);
                for (int i = 0; i < text.Length;)
                {
                    if (_rasterizer.Stopped) return 0;
                    int next = i;
                    do next += StringInfo.GetNextTextElementLength(text[next..]);
                    while (next < text.Length && clusters[next] == clusters[next - 1]);
                    int first = clusters[i], last = next == text.Length ? count : clusters[next];
                    if (last <= first || last > count) return 0;
                    int advance = 0;
                    for (int j = first; j < last; j++) advance += advances[j];
                    if (advance is <= 0 or > WideWidth - 4) return 0;
                    int left = (WideWidth - advance) / 2;
                    image.Clear();
                    if (ScriptTextOut(dc, cache, rtl ? left + advance : left, Baseline, 0, null, analysis,
                        null, 0, indices + first, last - first, advances + first, null, offsets + first) < 0 ||
                        GdiFlush() == 0) return 0;
                    int mask = Pack(image, advance, left, ref masks);
                    if (mask < 0) return 0;
                    entry.Lengths[i] = (ushort)(next - i);
                    entry.Masks[i] = (byte)mask;
                    i = next;
                }
                return masks;
            }
            finally { SetTextAlign(dc, previous); }
        }

        private int Pack(ReadOnlySpan<byte> image, int advance, int origin, ref int count)
        {
            Span<byte> coverage = stackalloc byte[Area];
            int left = WideWidth, top = WideHeight, right = -1, bottom = -1;
            for (int i = 0; i < coverage.Length; i++)
            {
                byte value = image[4 * i];
                coverage[i] = value;
                if (value == 0) continue;
                int x = i % WideWidth, y = i / WideWidth;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = y;
            }
            if (bottom < 0 || left < 1 || top < 1 || right >= WideWidth - 1 || bottom >= WideHeight - 1)
                return -1;
            int width = right - left + 3, height = bottom - top + 3;
            Vector2 center = new(left - 1 + width * .5f - origin - advance * .5f, top - 1 + height * .5f - Baseline);
            Vector2 step = new(Em * .5f, Em);
            WallpaperFont.Glyph glyph = new(advance / step.X, center / step, new Vector2(width, height) / step,
                new(left - 1, top - 1, width, height), true);
            for (int i = 0; i < count; i++)
                if (_metrics[i] == glyph && coverage.SequenceEqual(_coverage.AsSpan(i * Area, Area)))
                    return i;
            if (count == MaxMasks) return -1;
            coverage.CopyTo(_coverage.AsSpan(count * Area, Area));
            _metrics[count] = glyph;
            return count++;
        }

        [LibraryImport(Gdi)] private static partial uint SetTextAlign(nint dc, uint align);
        [LibraryImport("icu.dll", EntryPoint = "u_charMirror")] private static partial int Mirror(int scalar);
        [LibraryImport("usp10.dll")] private static partial int ScriptGetProperties(uint*** properties, int* count);
        [LibraryImport("usp10.dll")] private static partial int ScriptShape(nint dc, nint* cache, char* text,
            int length, int capacity, uint* analysis, ushort* indices, ushort* clusters, ushort* attributes, int* count);
        [LibraryImport("usp10.dll")] private static partial int ScriptPlace(nint dc, nint* cache, ushort* indices,
            int count, ushort* attributes, uint* analysis, int* advances, long* offsets, int* bounds);
        [LibraryImport("usp10.dll")] private static partial int ScriptTextOut(nint dc, nint* cache, int x, int y,
            uint options, int* clip, uint* analysis, char* reserved, int reservedCount, ushort* indices, int count,
            int* advances, int* justification, long* offsets);
        [LibraryImport("usp10.dll")] private static partial int ScriptFreeCache(nint* cache);
    }
}
