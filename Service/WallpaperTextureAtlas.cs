using System;
using System.IO;
using System.Threading;

namespace WinExSpectrumTest.Service;

internal static partial class WallpaperTexture
{
    private readonly record struct AtlasPage(int Width, int Height, int Offset, int Length, int Unpacked);

    private static WallpaperPixels DecodeAtlas(ReadOnlySpan<byte> source, int count, int format,
        int maxPixels, CancellationToken cancellation, bool straightAlpha, bool blockCompressed)
    {
        // 旧版 TEXI 写的是单帧尺寸。新版也可能在图集末列使用超出逻辑宽度的填充像素。
        // 以各页最高分辨率 mip 的实际宽高校验坐标及预算，多页沿 Y 方向合并。
        if (count is < 1 or > 32) throw new InvalidDataException("Invalid TEX page count.");
        Span<AtlasPage> pages = stackalloc AtlasPage[count];
        var data = source;
        int width = 0, height = 0;
        for (int i = 0; i < count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            int mips = ReadInt(ref data);
            int w = ReadInt(ref data);
            int h = ReadInt(ref data);
            int compression = ReadInt(ref data);
            int unpacked = ReadInt(ref data);
            int size = ReadInt(ref data);
            if (mips is < 1 or > 32 || compression is not (0 or 1) || size <= 0 || size > data.Length ||
                (compression == 0 ? unpacked != 0 && unpacked != size : unpacked <= 0))
                throw new InvalidDataException("Invalid TEX page.");
            ValidateSize(w, h, maxPixels);
            width = Math.Max(width, w);
            height += h;
            ValidateSize(width, height, Math.Min(maxPixels, MaxStoragePixels));
            pages[i] = new(w, h, source.Length - data.Length, size, compression == 0 ? 0 : unpacked);
            data = SkipMips(data[size..], mips - 1);
        }

        var atlas = ReadAtlas(data, pages);
        if (blockCompressed && (width & 3) == 0 && (height & 3) == 0)
        {
            var page = pages[0];
            int expected = checked(width * height / 2);
            if ((page.Unpacked == 0 ? page.Length : page.Unpacked) != expected)
                throw new InvalidDataException("Incorrect DXT1 atlas block count.");
            var blocks = source.Slice(page.Offset, page.Length);
            var payload = page.Unpacked == 0 ? blocks.ToArray() : Unpack(blocks, expected, cancellation);
            return new(width, height, payload, false) { Atlas = atlas, BlockCompressed = true };
        }
        byte[]? combined = count == 1 ? null : new byte[width * height * 4];
        int y = 0;
        foreach (var page in pages)
        {
            cancellation.ThrowIfCancellationRequested();
            bool compressed = page.Unpacked > 0;
            var pixels = DecodePixels(source.Slice(page.Offset, page.Length), format, page.Width, page.Height,
                page.Width, page.Height, compressed, compressed ? page.Unpacked : page.Length, cancellation,
                straightAlpha: straightAlpha);
            if (combined == null) return pixels with { Atlas = atlas };
            for (int row = 0; row < page.Height; row++)
                pixels.Data.AsSpan(row * page.Width * 4, page.Width * 4).CopyTo(combined.AsSpan((y + row) * width * 4));
            y += page.Height;
        }
        return new(width, height, combined!, false) { Atlas = atlas };
    }
}
