using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.UI;

namespace WinExSpectrumTest.Effects.Folia;

internal static class FoliaAssets
{
    internal sealed record EmojiAtlas(byte[] Pixels, int Width, int Height, Vector4[] Rects);
    private static readonly Lazy<EmojiAtlas> EmojiCache = new(BuildEmojis);
    private static readonly Lazy<byte[]> NoiseCache = new(LoadNoise);
    internal static EmojiAtlas Emojis => EmojiCache.Value;

    private static EmojiAtlas BuildEmojis()
    {
        string[] names = ["happy1.png", "love1.png", "normal1.png", "sleepy1.png", "sleepy2.png", "sleepy3.png", "vibe1.png", "vibe2.png", "vibe3.png"];
        const int tile = 256, size = tile * 3;
        using var device = new CanvasDevice();
        using var target = new CanvasRenderTarget(device, size, size, 96);
        var rects = new Vector4[names.Length];
        using (var draw = target.CreateDrawingSession())
        {
            draw.Clear(Color.FromArgb(0, 0, 0, 0));
            for (int i = 0; i < names.Length; i++)
            {
                using var source = typeof(FoliaAssets).Assembly.GetManifestResourceStream("Spectrum.Folia.Emoji." + names[i])
                    ?? throw new InvalidOperationException("Missing Folia emoji " + names[i]);
                using var memory = new MemoryStream();
                source.CopyTo(memory);
                memory.Position = 0;
                using var bitmap = CanvasBitmap.LoadAsync(device, memory.AsRandomAccessStream()).AsTask().GetAwaiter().GetResult();
                float x = i % 3 * tile, y = i / 3 * tile;
                double fit = Math.Min((tile - 16) / bitmap.Size.Width, (tile - 16) / bitmap.Size.Height);
                double w = bitmap.Size.Width * fit, h = bitmap.Size.Height * fit;
                draw.DrawImage(bitmap, new Rect(x + (tile - w) * .5, y + (tile - h) * .5, w, h));
                rects[i] = new(x / size, y / size, 1f / 3, 1f / 3);
            }
        }
        return new(target.GetPixelBytes(), size, size, rects);
    }

    internal static byte[] Noise() => NoiseCache.Value;

    private static byte[] LoadNoise()
    {
        using var source = typeof(FoliaAssets).Assembly.GetManifestResourceStream("Spectrum.Folia.noise.png")
            ?? throw new InvalidOperationException("Missing Folia noise texture.");
        return DecodePngToBgra8(source);
    }

    /// <summary>Decodes non-interlaced 8-bit PNG assets directly into BGRA8 without creating a Win2D CanvasDevice.</summary>
    internal static byte[] DecodePngToBgra8(Stream stream)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Span<byte> header = stackalloc byte[8];
        stream.ReadExactly(header);
        if (!header.SequenceEqual(signature))
            throw new InvalidDataException("Invalid PNG signature.");

        int width = 0, height = 0;
        byte bitDepth = 0, colorType = 0;
        bool hasIhdr = false;
        byte[]? palette = null;
        byte[]? transparency = null;
        using var idat = new MemoryStream();
        Span<byte> chunkHeader = stackalloc byte[8];
        Span<byte> ihdr = stackalloc byte[13];
        Span<byte> crc = stackalloc byte[4];

        while (true)
        {
            stream.ReadExactly(chunkHeader);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(chunkHeader[..4]);
            if (length > 16 * 1024 * 1024)
                throw new InvalidDataException("PNG chunk exceeds size limit.");
            uint type = BinaryPrimitives.ReadUInt32BigEndian(chunkHeader[4..]);

            if (type == 0x49484452u) // IHDR
            {
                if (length != 13) throw new InvalidDataException("Invalid IHDR chunk length.");
                stream.ReadExactly(ihdr);
                uint w = BinaryPrimitives.ReadUInt32BigEndian(ihdr[..4]);
                uint h = BinaryPrimitives.ReadUInt32BigEndian(ihdr[4..8]);
                bitDepth = ihdr[8];
                colorType = ihdr[9];
                byte compression = ihdr[10];
                byte filter = ihdr[11];
                byte interlace = ihdr[12];
                if (w == 0 || h == 0 || w > 2048 || h > 2048)
                    throw new InvalidDataException($"Unsupported PNG dimensions: {w}x{h}.");
                if (bitDepth != 8 || colorType is not (0 or 2 or 3 or 4 or 6) || compression != 0 || filter != 0 || interlace != 0)
                    throw new InvalidDataException($"Unsupported PNG format: bitDepth={bitDepth}, colorType={colorType}, interlace={interlace}.");
                width = (int)w;
                height = (int)h;
                hasIhdr = true;
            }
            else if (type == 0x504C5445u) // PLTE
            {
                if (length == 0 || length % 3 != 0 || length > 256 * 3)
                    throw new InvalidDataException("Invalid PLTE chunk.");
                palette = new byte[length];
                stream.ReadExactly(palette);
            }
            else if (type == 0x74524E53u) // tRNS
            {
                transparency = new byte[length];
                stream.ReadExactly(transparency);
            }
            else if (type == 0x49444154u) // IDAT
            {
                int remaining = (int)length;
                byte[] buffer = new byte[Math.Min(remaining, 16 * 1024)];
                while (remaining > 0)
                {
                    int read = stream.Read(buffer, 0, Math.Min(remaining, buffer.Length));
                    if (read == 0) throw new EndOfStreamException("Unexpected EOF inside PNG IDAT chunk.");
                    idat.Write(buffer, 0, read);
                    remaining -= read;
                }
            }
            else if (type == 0x49454E44u) // IEND
            {
                if (length != 0) SkipBytes(stream, length);
                stream.ReadExactly(crc);
                break;
            }
            else
            {
                SkipBytes(stream, length);
            }
            stream.ReadExactly(crc);
        }

        if (!hasIhdr) throw new InvalidDataException("Missing PNG IHDR chunk.");
        int bpp = colorType switch
        {
            0 => 1,
            2 => 3,
            3 => 1,
            4 => 2,
            6 => 4,
            _ => throw new InvalidDataException("Unsupported PNG color type.")
        };
        if (colorType == 3 && palette is null)
            throw new InvalidDataException("Indexed PNG is missing PLTE chunk.");

        int stride = checked(width * bpp);
        byte[] raw = new byte[checked(height * (stride + 1))];
        idat.Position = 0;
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true))
            zlib.ReadExactly(raw);

        byte[] prevRow = new byte[stride];
        byte[] curRow = new byte[stride];
        byte[] bgra = new byte[checked(width * height * 4)];

        for (int y = 0; y < height; y++)
        {
            int srcOffset = y * (stride + 1);
            byte filterType = raw[srcOffset++];
            ReadOnlySpan<byte> filtered = raw.AsSpan(srcOffset, stride);
            for (int x = 0; x < stride; x++)
            {
                byte a = x >= bpp ? curRow[x - bpp] : (byte)0;
                byte b = prevRow[x];
                byte c = x >= bpp ? prevRow[x - bpp] : (byte)0;
                byte value = filterType switch
                {
                    0 => filtered[x],
                    1 => unchecked((byte)(filtered[x] + a)),
                    2 => unchecked((byte)(filtered[x] + b)),
                    3 => unchecked((byte)(filtered[x] + ((a + b) >> 1))),
                    4 => unchecked((byte)(filtered[x] + Paeth(a, b, c))),
                    _ => throw new InvalidDataException($"Invalid PNG filter type: {filterType}.")
                };
                curRow[x] = value;
            }

            int dst = y * width * 4;
            switch (colorType)
            {
                case 0:
                    byte keyGray = transparency is { Length: >= 2 } ? transparency[1] : (byte)0;
                    bool hasKeyGray = transparency is { Length: >= 2 };
                    for (int x = 0; x < width; x++)
                    {
                        byte g = curRow[x];
                        bgra[dst++] = g;
                        bgra[dst++] = g;
                        bgra[dst++] = g;
                        bgra[dst++] = hasKeyGray && g == keyGray ? (byte)0 : (byte)255;
                    }
                    break;
                case 2:
                    bool hasKeyRgb = transparency is { Length: >= 6 };
                    byte kr = hasKeyRgb ? transparency![1] : (byte)0;
                    byte kg = hasKeyRgb ? transparency![3] : (byte)0;
                    byte kb = hasKeyRgb ? transparency![5] : (byte)0;
                    for (int x = 0; x < width; x++)
                    {
                        int s = x * 3;
                        byte r = curRow[s], g = curRow[s + 1], bl = curRow[s + 2];
                        bgra[dst++] = bl;
                        bgra[dst++] = g;
                        bgra[dst++] = r;
                        bgra[dst++] = hasKeyRgb && r == kr && g == kg && bl == kb ? (byte)0 : (byte)255;
                    }
                    break;
                case 3:
                    int entries = palette!.Length / 3;
                    for (int x = 0; x < width; x++)
                    {
                        int idx = curRow[x];
                        if (idx >= entries) throw new InvalidDataException("PNG palette index out of range.");
                        int p = idx * 3;
                        bgra[dst++] = palette[p + 2];
                        bgra[dst++] = palette[p + 1];
                        bgra[dst++] = palette[p];
                        bgra[dst++] = transparency != null && idx < transparency.Length ? transparency[idx] : (byte)255;
                    }
                    break;
                case 4:
                    for (int x = 0; x < width; x++)
                    {
                        int s = x * 2;
                        byte g = curRow[s];
                        bgra[dst++] = g;
                        bgra[dst++] = g;
                        bgra[dst++] = g;
                        bgra[dst++] = curRow[s + 1];
                    }
                    break;
                case 6:
                    for (int x = 0; x < width; x++)
                    {
                        int s = x * 4;
                        bgra[dst++] = curRow[s + 2];
                        bgra[dst++] = curRow[s + 1];
                        bgra[dst++] = curRow[s];
                        bgra[dst++] = curRow[s + 3];
                    }
                    break;
            }
            (prevRow, curRow) = (curRow, prevRow);
        }

        return bgra;
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    private static void SkipBytes(Stream stream, uint count)
    {
        if (stream.CanSeek)
        {
            stream.Position += count;
            return;
        }
        Span<byte> scratch = stackalloc byte[256];
        long remaining = count;
        while (remaining > 0)
        {
            int read = stream.Read(scratch[..(int)Math.Min(remaining, scratch.Length)]);
            if (read == 0) throw new EndOfStreamException("Unexpected EOF skipping PNG chunk.");
            remaining -= read;
        }
    }
}
