using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinExSpectrumTest.Service;

// Width/Height 保留逻辑尺寸，实际像素按裁剪后的行宽紧密排列。
// Encoded 保留 PNG/JPEG，解码后使用预乘 BGRA8，单页遮罩可直接保留 R8 或 RG88。
internal sealed record WallpaperPixels(int Width, int Height, byte[] Data, bool Encoded)
{
    internal WallpaperMediaSlot Media { get; init; }
    internal int X { get; init; }
    internal int Y { get; init; }
    internal int StoredWidth { get; init; } = Width;
    internal int StoredHeight { get; init; } = Height;
    // An explicit material LOD is uploaded as a standalone, uncropped image.
    // Resolution uniforms still describe the base level of the source TEX.
    internal (int Width, int Height)? MipSource { get; init; }
    internal int Channels { get; init; } = 4;
    // BC1 atlas pages and straight-alpha BC1/BC3 model materials can
    // preserve their native 4x4 blocks all the way to GPU upload.
    internal bool BlockCompressed { get; init; }
    internal bool AlphaBlocks { get; init; }
    internal bool OpaqueBlocks { get; init; }
    internal int BlockBytes { get; init; } = 8;
    internal bool StraightAlpha { get; init; }
    internal int TextureFlags { get; init; }
    internal int TextureFormat { get; init; }
    internal bool GlyphCoverage { get; init; }
    internal WallpaperAtlas? Atlas { get; init; }
    internal WallpaperStreamPlan? Stream { get; init; }
    internal WallpaperVideo? Video { get; init; }

    // Only the primary image can use cropped UVs. Preserve every nonzero component,
    // including hidden RGB, and one transparent texel for bilinear clamping at each cut.
    internal WallpaperPixels Trim(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Encoded || Channels != 4 || BlockCompressed || Atlas != null || Stream != null || Video != null ||
            StoredWidth != Width || StoredHeight != Height) return this;
        if (Data.Length != (long)Width * Height * 4) throw new InvalidDataException();
        var pixels = MemoryMarshal.Cast<byte, uint>(Data.AsSpan());
        int left = Width, top = Height, right = 0, bottom = 0;
        for (int y = 0; y < Height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = pixels.Slice(y * Width, Width);
            int first = row.IndexOfAnyExcept(0u);
            if (first < 0) continue;
            left = Math.Min(left, first);
            right = Math.Max(right, row.LastIndexOfAnyExcept(0u) + 1);
            top = Math.Min(top, y);
            bottom = y + 1;
        }
        if (bottom == 0)
            return this with { StoredWidth = 1, StoredHeight = 1, Data = new byte[4] };

        left = Math.Max(0, left - 1);
        top = Math.Max(0, top - 1);
        int w = Math.Min(Width, right + 1) - left;
        int h = Math.Min(Height, bottom + 1) - top;
        if (w == Width && h == Height) return this;
        var trimmed = GC.AllocateUninitializedArray<byte>(w * h * 4);
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            Data.AsSpan(((top + y) * Width + left) * 4, w * 4).CopyTo(trimmed.AsSpan(y * w * 4));
        }
        return this with { X = left, Y = top, StoredWidth = w, StoredHeight = h, Data = trimmed };
    }
}

internal sealed class WallpaperAtlas(int width, int height, WallpaperAtlas.Frame[] frames)
{
    internal readonly record struct Frame(double End, Vector4 Uv);
    internal int Width => width;
    internal int Height => height;
    internal int FrameCount => frames.Length;
    internal ReadOnlySpan<Frame> Timeline => frames;
    internal Vector4 FrameAtIndex(int index) => frames[index].Uv;
    internal double Duration => frames[^1].End;

    // 粒子图集按生命进度读取相邻两帧。最后一帧保持到消亡，不能回绕到第一帧。
    internal void FramePairAt(double fraction, out Vector4 current, out Vector4 next, out float blend)
    {
        double position = Math.Clamp(fraction, 0, 1) * frames.Length;
        int index = Math.Min((int)position, frames.Length - 1);
        current = frames[index].Uv;
        next = frames[Math.Min(index + 1, frames.Length - 1)].Uv;
        blend = index == frames.Length - 1 ? 0 : (float)(position - index);
    }

    // 每帧只查一次累计时长，变速图集也不必重传纹理或逐帧累加计时误差。
    internal Vector4 FrameAt(double seconds)
    {
        // 粒子系统可提供全零时长的索引表。这种表没有自主播放的时钟。
        if (Duration == 0) return frames[0].Uv;
        double time = seconds % Duration;
        int lo = 0, hi = frames.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (time < frames[mid].End) hi = mid;
            else lo = mid + 1;
        }
        return frames[lo].Uv;
    }
}

internal static partial class WallpaperTexture
{
    private const int MaxDimension = 16384;
    private const int MaxStoragePixels = 64 * 1024 * 1024;
    private const int MaxEncodedBytes = 64 * 1024 * 1024;
    private const int SpriteSheet = 4;
    internal const int Rgba = 0, Dxt3 = 6;
    private const int Dxt5 = 4, Dxt1 = 7, Rg88 = 8, R8 = 9;
    private const int Raw = -1, Jpeg = 2, Png = 13;

    // Check the sampler contract of the installed fallback. Decode still
    // validates dimensions, byte counts and compression under the caller's budget.
    internal static bool IsStaticMask(ReadOnlySpan<byte> data)
    {
        if (data.Length < 87 || !data.StartsWith("TEXV0005\0TEXI0001\0"u8) ||
            !data[46..55].SequenceEqual("TEXB0003\0"u8)) return false;
        var fields = data[18..46];
        if (ReadInt(ref fields) != R8 || ReadInt(ref fields) != 2 || !fields[..8].SequenceEqual(fields[8..16]))
            return false;
        fields = data[55..];
        return ReadInt(ref fields) == 1 && ReadInt(ref fields) == Raw && ReadInt(ref fields) == 1;
    }

    // 仅由已确认唯一全画幅图层的场景入口调用。普通纹理解码不能将任意 TEX 当作视频播放。
    internal static bool TryGetVideo(ReadOnlySpan<byte> data, int width, int height, out byte[]? video)
    {
        video = null;
        const int header = 87;
        if (width is < 1 or > MaxDimension || height is < 1 or > MaxDimension ||
            width * height > MaxStoragePixels || data.Length < header + 16 || data.Length > header + MaxEncodedBytes ||
            !data.StartsWith("TEXV0005\0TEXI0001\0"u8) || !data[46..55].SequenceEqual("TEXB0003\0"u8)) return false;
        var fields = data[18..46];
        if (ReadInt(ref fields) != Rgba || ReadInt(ref fields) != 34 ||
            ReadInt(ref fields) != width || ReadInt(ref fields) != height ||
            ReadInt(ref fields) != width || ReadInt(ref fields) != height) return false;
        var mip = data[55..header];
        if (ReadInt(ref mip) != 1 || ReadInt(ref mip) != Raw || ReadInt(ref mip) != 1 ||
            ReadInt(ref mip) != width || ReadInt(ref mip) != height || ReadInt(ref mip) != 0 ||
            ReadInt(ref mip) != 0 || ReadInt(ref mip) != data.Length - header) return false;
        var payload = data[header..];
        int size = BinaryPrimitives.ReadInt32BigEndian(payload);
        if (size < 16 || size > payload.Length || !payload[4..8].SequenceEqual("ftyp"u8)) return false;
        video = payload.ToArray();
        return true;
    }

    internal static WallpaperPixels Decode(ReadOnlySpan<byte> data, int maxPixels, CancellationToken cancellation,
        bool straightAlpha = false, bool blockCompressed = false, int mip = 0, bool retainOpaque = false,
        bool clampSingleLevel = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (mip != 0 && (mip is < 1 or > 14 || !data.StartsWith("TEXV"u8)))
            throw new NotSupportedException("Explicit mip requires a TEX texture.");
        if (data.Length >= 2 && (data[0] == 137 || (data[0] == 0xff && data[1] == 0xd8)))
        {
            if (data.Length > MaxEncodedBytes)
                throw new InvalidDataException("Encoded image exceeds the byte budget.");
            var (w, h) = data[0] == 137 ? ReadPngSize(data) : ReadJpegSize(data, cancellation);
            ValidateSize(w, h, Math.Min(maxPixels, MaxStoragePixels));
            return new(w, h, data.ToArray(), true);
        }

        if (data.Length < 55 || !data.StartsWith("TEXV0005\0TEXI0001\0"u8))
            throw new InvalidDataException("Invalid TEX header.");

        int format = BinaryPrimitives.ReadInt32LittleEndian(data[18..]);
        int flags = BinaryPrimitives.ReadInt32LittleEndian(data[22..]);
        int storageWidth = BinaryPrimitives.ReadInt32LittleEndian(data[26..]);
        int storageHeight = BinaryPrimitives.ReadInt32LittleEndian(data[30..]);
        int width = BinaryPrimitives.ReadInt32LittleEndian(data[34..]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(data[38..]);
        ValidateSize(storageWidth, storageHeight, MaxStoragePixels);
        ValidateSize(width, height, maxPixels);
        if (width > storageWidth || height > storageHeight)
            throw new InvalidDataException("Image exceeds its TEX storage.");

        // TEXB0003 新增图片格式，TEXB0004 另有视频标志。
        if (!data[46..53].SequenceEqual("TEXB000"u8) || data[54] != 0)
            throw new InvalidDataException("Invalid TEX container.");
        int version = data[53] - '0';
        if (mip != 0 && (version == 1 || flags != 0 && !(straightAlpha && blockCompressed && flags == 2) ||
            width != storageWidth || height != storageHeight))
            throw new NotSupportedException("Explicit mip requires an unpadded static TEX.");
        if (version == 1)
        {
            if (format != Rgba || flags != 0 || width != storageWidth || height != storageHeight ||
                width > 1024 || height > 1024)
                throw new NotSupportedException("Unsupported legacy TEX format.");
            return DecodeLegacyConstant(data[55..], width, height, cancellation, straightAlpha);
        }
        if (version is < 2 or > 4)
            throw new NotSupportedException("Unsupported TEX container.");
        data = data[55..];
        int pages = ReadInt(ref data);
        int codec = version >= 3 ? ReadInt(ref data) : Raw;
        if (version >= 4 && ReadInt(ref data) != 0)
            throw new NotSupportedException("Video textures are unsupported.");
        if (mip != 0)
        {
            if (pages != 1 || codec != Raw)
                throw new NotSupportedException("Explicit mip requires a single raw TEX page.");
            return DecodeMip(data, format, width, height, mip, straightAlpha, straightAlpha && blockCompressed,
                clampSingleLevel, cancellation);
        }
        if ((flags & SpriteSheet) != 0 && codec == Raw)
            return DecodeAtlas(data, pages, format, maxPixels, cancellation, straightAlpha,
                blockCompressed && !straightAlpha && format == Dxt1 && pages == 1);
        if (pages != 1) throw new NotSupportedException("Unsupported TEX page count.");
        int mipCount = ReadInt(ref data);
        if (mipCount is < 1 or > 32)
            throw new InvalidDataException("Invalid TEX mip count.");

        int mipWidth = ReadInt(ref data);
        int mipHeight = ReadInt(ref data);
        int compression = ReadInt(ref data);
        int unpackedSize = ReadInt(ref data);
        int packedSize = ReadInt(ref data);
        if (compression is not (0 or 1) || packedSize <= 0 || packedSize > data.Length ||
            (compression == 0 && unpackedSize != 0 && unpackedSize != packedSize))
            throw new InvalidDataException("Invalid TEX payload.");
        int size = compression == 1 ? unpackedSize : packedSize;
        var atlas = (flags & SpriteSheet) == 0 ? null :
            ReadAtlas(SkipMips(data[packedSize..], mipCount - 1), [new(width, height, 0, 0, 0)]);
        data = data[..packedSize];

        // 嵌入文件的 mip 已经去掉 padding，原始数据则按存储尺寸逐行排列。
        if (codec != Raw)
        {
            if (codec is not (Png or Jpeg))
                throw new NotSupportedException("Unsupported embedded image.");
            if (mipWidth != width || mipHeight != height || size is <= 0 or > MaxEncodedBytes)
                throw new InvalidDataException("Invalid embedded image size.");
            // 嵌入文件也可能再次用 LZ4 压缩。限制每张小图可膨胀的附加元数据，防止绕过整包像素预算。
            if (compression == 1 && size > 4L * width * height + 64 * 1024)
                throw new InvalidDataException("Oversized compressed image metadata.");
            byte[] encoded = compression == 1 ? Unpack(data, size, cancellation) : data.ToArray();
            var dimensions = codec == Png ? ReadPngSize(encoded) : ReadJpegSize(encoded, cancellation);
            if (dimensions != (width, height))
                throw new InvalidDataException("Embedded image disagrees with TEX dimensions.");
            return new(width, height, encoded, true) { Atlas = atlas };
        }

        if (mipWidth != storageWidth || mipHeight != storageHeight)
            throw new InvalidDataException("Inconsistent TEX mip dimensions.");
        if (compression == 0 && unpackedSize == 0 && data.Length >= 8 && data[4..8].SequenceEqual("ftyp"u8))
            throw new NotSupportedException("Embedded video textures are unsupported.");
        if (storageWidth > Math.Max(8, width * 2) || storageHeight > Math.Max(8, height * 2))
            throw new InvalidDataException("Excessive TEX padding.");
        if ((straightAlpha || retainOpaque && atlas == null) && blockCompressed && format is Dxt1 or Dxt5 && width == storageWidth &&
            height == storageHeight && (width | height) % 4 == 0)
        {
            if (size != PixelBytes(format, width, height))
                throw new InvalidDataException("Incorrect block-compressed model texture length.");
            byte[] blocks = compression != 0 ? Unpack(data, size, cancellation) : data.ToArray();
            // The image path expects premultiplied data. A verified opaque BC
            // source has identical straight and premultiplied RGB. Keep the
            // original GPU blocks in mixed scenes to leave space for models.
            if (!straightAlpha && !IsOpaque(blocks, format, cancellation))
                return DecodePixels(blocks, format, width, height, width, height, false, size, cancellation,
                    compactMask: true);
            return new(width, height, blocks, false)
            {
                BlockCompressed = true,
                BlockBytes = format == Dxt1 ? 8 : 16,
                OpaqueBlocks = !straightAlpha,
                StraightAlpha = straightAlpha
            };
        }
        return DecodePixels(data, format, storageWidth, storageHeight, width, height, compression == 1, size, cancellation,
            compactMask: true, straightAlpha: straightAlpha);
    }

    private static bool IsOpaque(ReadOnlySpan<byte> blocks, int format, CancellationToken cancellation)
    {
        int stride = format == Dxt1 ? 8 : 16;
        for (int i = 0; i < blocks.Length; i += stride)
        {
            if ((i & 65535) == 0) cancellation.ThrowIfCancellationRequested();
            var block = blocks[i..];
            if (format == Dxt1)
            {
                if (BinaryPrimitives.ReadUInt16LittleEndian(block) > BinaryPrimitives.ReadUInt16LittleEndian(block[2..]))
                    continue;
                uint selectors = BinaryPrimitives.ReadUInt32LittleEndian(block[4..]);
                if ((selectors & selectors >> 1 & 0x55555555u) != 0) return false;
                continue;
            }

            // BC3 alpha selectors 0 and 1 are endpoints. Selectors 2..5
            // interpolate both endpoints. In six-alpha mode 7 means 255.
            int accepted = (block[0] == 255 ? 1 : 0) | (block[1] == 255 ? 2 : 0);
            if (accepted == 3) accepted |= 0x3c;
            if (block[0] <= block[1]) accepted |= 0x80;
            ulong codes = BinaryPrimitives.ReadUInt64LittleEndian(block) >> 16;
            for (int j = 0; j < 16; j++, codes >>= 3)
                if ((accepted & (1 << (int)(codes & 7))) == 0) return false;
        }
        return true;
    }

    // TEXB0001 stores just width, height and byte count per mip. Verify the whole
    // chain before accepting a constant map. Lower levels may differ by rounding.
    private static WallpaperPixels DecodeLegacyConstant(ReadOnlySpan<byte> data, int width, int height,
        CancellationToken cancellation, bool straightAlpha)
    {
        if (ReadInt(ref data) != 1)
            throw new NotSupportedException("Unsupported legacy TEX page count.");
        int count = ReadInt(ref data);
        if (count < 1 || count > 1 + BitOperations.Log2((uint)Math.Max(width, height)))
            throw new InvalidDataException("Invalid legacy TEX mip count.");
        ReadOnlySpan<byte> top = default;
        for (int i = 0; i < count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            int w = Math.Max(1, width >> i);
            int h = Math.Max(1, height >> i);
            int size = w * h * 4;
            if (ReadInt(ref data) != w || ReadInt(ref data) != h || ReadInt(ref data) != size || size > data.Length)
                throw new InvalidDataException("Invalid legacy TEX mip.");
            var pixels = MemoryMarshal.Cast<byte, uint>(data[..size]);
            if (pixels.ContainsAnyExcept(pixels[0]))
                throw new NotSupportedException("Nonconstant legacy TEX is unsupported.");
            if (i == 0) top = data[..size];
            data = data[size..];
        }
        if (!data.IsEmpty) throw new InvalidDataException("Unexpected legacy TEX data.");
        return DecodePixels(top, Rgba, width, height, width, height, false, top.Length, cancellation,
            straightAlpha: straightAlpha);
    }

    // Validate the entire chain before allocating only the requested level.
    // The base size has already passed both the storage and logical pixel caps.
    private static WallpaperPixels DecodeMip(ReadOnlySpan<byte> data, int format, int width, int height,
        int mip, bool straightAlpha, bool keepBlocks, bool clampSingleLevel, CancellationToken cancellation)
    {
        int count = ReadInt(ref data);
        // A sampler on an explicitly single-level resource clamps every
        // positive LOD to zero. Validate that sole level and the end of the
        // container below. A damaged or incomplete chain must still fail.
        if (clampSingleLevel && count == 1) mip = 0;
        if (count <= mip || count > 1 + BitOperations.Log2((uint)Math.Max(width, height)))
            throw new InvalidDataException("Invalid or absent TEX mip level.");
        ReadOnlySpan<byte> payload = default;
        bool compressed = false;
        int selected = 0;
        for (int i = 0; i < count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            int w = Math.Max(1, width >> i), h = Math.Max(1, height >> i);
            if (ReadInt(ref data) != w || ReadInt(ref data) != h)
                throw new InvalidDataException("Invalid TEX mip dimensions.");
            int compression = ReadInt(ref data), unpacked = ReadInt(ref data), packed = ReadInt(ref data);
            int expected = PixelBytes(format, w, h);
            if (packed <= 0 || packed > data.Length || compression is not (0 or 1) ||
                (compression == 0 && (packed != expected || unpacked != 0 && unpacked != expected)) ||
                (compression == 1 && (unpacked != expected || expected > packed * 255L)))
                throw new InvalidDataException("Invalid TEX mip size.");
            if (i == mip)
            {
                payload = data[..packed];
                compressed = compression == 1;
                selected = expected;
            }
            else if (compression == 1)
            {
                ValidateLz4Length(data[..packed], expected, cancellation);
            }
            data = data[packed..];
        }
        if (!data.IsEmpty) throw new InvalidDataException("Unexpected TEX mip data.");
        int levelWidth = Math.Max(1, width >> mip), levelHeight = Math.Max(1, height >> mip);
        if (keepBlocks && format is Dxt1 or Dxt5 && (levelWidth | levelHeight) % 4 == 0)
        {
            return new(levelWidth, levelHeight, compressed ? Unpack(payload, selected, cancellation) : payload.ToArray(), false)
            {
                MipSource = (width, height),
                StraightAlpha = true,
                BlockCompressed = true,
                BlockBytes = format == Dxt1 ? 8 : 16
            };
        }
        return DecodePixels(payload, format, levelWidth, levelHeight, levelWidth, levelHeight, compressed,
            selected, cancellation, compactMask: true, straightAlpha: straightAlpha) with { MipSource = (width, height) };
    }

    // Validate skipped compressed levels without allocating decoded images or
    // replaying runs. Only the count of bytes available to back-references matters.
    private static void ValidateLz4Length(ReadOnlySpan<byte> data, int expected, CancellationToken cancellation)
    {
        int produced = 0;
        while (produced < expected)
        {
            cancellation.ThrowIfCancellationRequested();
            if (data.IsEmpty) throw new InvalidDataException("Truncated LZ4 block.");
            int token = data[0];
            data = data[1..];
            int literals = ReadLength(ref data, token >> 4, expected - produced);
            if (data.Length < literals) throw new InvalidDataException("Truncated LZ4 run.");
            data = data[literals..];
            produced += literals;
            if (produced == expected) break;
            if (!BinaryPrimitives.TryReadUInt16LittleEndian(data, out ushort distance) ||
                distance == 0 || distance > produced)
                throw new InvalidDataException("Invalid LZ4 match distance.");
            data = data[2..];
            produced += 4 + ReadLength(ref data, token & 15, expected - produced - 4);
        }
        if (!data.IsEmpty) throw new InvalidDataException("Unexpected data after LZ4 block.");
    }

    private static int PixelBytes(int format, int storageWidth, int storageHeight)
    {
        int blocks = ((storageWidth + 3) / 4) * ((storageHeight + 3) / 4);
        return format switch
        {
            Rgba => storageWidth * storageHeight * 4,
            Rg88 => storageWidth * storageHeight * 2,
            R8 => storageWidth * storageHeight,
            Dxt1 => blocks * 8,
            Dxt3 or Dxt5 => blocks * 16,
            _ => throw new NotSupportedException("Unsupported TEX pixel format.")
        };
    }

    private static WallpaperPixels DecodePixels(ReadOnlySpan<byte> data, int format, int storageWidth, int storageHeight,
        int width, int height, bool compressed, int size, CancellationToken cancellation, bool compactMask = false,
        bool straightAlpha = false)
    {
        int expected = PixelBytes(format, storageWidth, storageHeight);
        if (size != expected)
            throw new InvalidDataException("Incorrect TEX pixel count.");

        byte[]? unpacked = null;
        if (compressed)
        {
            unpacked = Unpack(data, expected, cancellation);
            data = unpacked;
        }

        if (compactMask && format is R8 or Rg88)
        {
            int channels = format == R8 ? 1 : 2;
            int pitch = width * channels;
            if (unpacked?.Length == pitch * height)
                return new(width, height, unpacked, false) { Channels = channels };
            byte[] mask = GC.AllocateUninitializedArray<byte>(pitch * height);
            for (int y = 0; y < height; y++)
            {
                cancellation.ThrowIfCancellationRequested();
                data.Slice(y * storageWidth * channels, pitch).CopyTo(mask.AsSpan(y * pitch));
            }
            return new(width, height, mask, false) { Channels = channels };
        }

        // RGBA 无填充时可在解压缓冲区原地换序，避免同时保留两份全分辨率图像。
        byte[] pixels = format == Rgba && unpacked?.Length == width * height * 4
            ? unpacked : GC.AllocateUninitializedArray<byte>(width * height * 4);
        if (format == Rgba)
            ConvertRgba(data, pixels, storageWidth, width, height, cancellation, straightAlpha);
        else if (format is R8 or Rg88)
            ConvertMask(data, pixels, format == R8 ? 1 : 2, storageWidth, width, height, cancellation);
        else
            ConvertDxt(data, pixels, format, storageWidth, width, height, cancellation, straightAlpha);
        return new(width, height, pixels, false);
    }

    private static ReadOnlySpan<byte> SkipMips(ReadOnlySpan<byte> data, int lowerMips)
    {
        // 定位到最后一个 mip 后的帧表，不能在压缩内容里搜索字符串。
        for (int i = 0; i < lowerMips; i++)
        {
            if (data.Length < 20) throw new InvalidDataException("Truncated TEX mip.");
            int size = BinaryPrimitives.ReadInt32LittleEndian(data[16..]);
            if (size <= 0 || size > data.Length - 20) throw new InvalidDataException("Invalid TEX mip length.");
            data = data[(20 + size)..];
        }
        return data;
    }

    private static WallpaperAtlas ReadAtlas(ReadOnlySpan<byte> data, ReadOnlySpan<AtlasPage> pages)
    {
        bool legacy = data.StartsWith("TEXS0002\0"u8);
        if (!legacy && !data.StartsWith("TEXS0003\0"u8)) throw new NotSupportedException("Unsupported TEX frame table.");
        data = data[9..];
        int count = ReadInt(ref data);
        if (legacy && data.Length < 32) throw new InvalidDataException("Missing legacy TEX frame.");
        int w = legacy ? (int)BinaryPrimitives.ReadSingleLittleEndian(data[16..]) : ReadInt(ref data);
        int h = legacy ? (int)BinaryPrimitives.ReadSingleLittleEndian(data[28..]) : ReadInt(ref data);
        int width = 0, height = 0;
        foreach (var p in pages)
        {
            width = Math.Max(width, p.Width);
            height += p.Height;
        }
        if (count is < 1 or > 4096 || data.Length != count * 32 || w < 1 || h < 1 || w > width || h > height)
            throw new InvalidDataException("Invalid TEX frame table.");

        var frames = new WallpaperAtlas.Frame[count];
        // A rounded-up cell width can make the exporter wrap a column early. The particle
        // shader instead walks a full grid. Accept only a single consistent, complete grid.
        int columns = 0, rows = 0, writtenColumns = 0;
        float cellWidth = 0, cellHeight = 0;
        double end = 0;
        for (int i = 0; i < count; i++)
        {
            int page = ReadInt(ref data);
            float interval = ReadFloat(ref data);
            float x = ReadFloat(ref data);
            float y = ReadFloat(ref data);
            float dx = ReadFloat(ref data), sy = ReadFloat(ref data);
            float sx = ReadFloat(ref data), dy = ReadFloat(ref data);
            if ((uint)page >= pages.Length || sy != 0 || sx != 0 || !(interval >= 0 && interval <= 3600))
                throw new NotSupportedException("Unsupported TEX frame transform.");
            end += interval;
            if (i == 0 && pages.Length == 1 && dx >= w && dx < w + 1 && dy >= h && dy < h + 1 &&
                (dx != w || dy != h))
            {
                columns = (int)MathF.Round(width / dx);
                rows = (int)MathF.Round(height / dy);
                writtenColumns = (int)(width / dx);
                if (columns * rows != count || writtenColumns < 1 ||
                    Math.Abs(width - columns * dx) > 1 || Math.Abs(height - rows * dy) > 1)
                    throw new NotSupportedException("Unsupported fractional TEX layout.");
                cellWidth = dx;
                cellHeight = dy;
            }
            if (columns != 0)
            {
                if (dx != cellWidth || dy != cellHeight ||
                    !(Math.Abs(x - i % writtenColumns * dx) < .02f && Math.Abs(y - i / writtenColumns * dy) < .02f))
                    throw new InvalidDataException("Inconsistent TEX frame grid.");
                frames[i] = new(end, new((float)(i % columns) / columns, (float)(i / columns) / rows,
                    1f / columns, 1f / rows));
                continue;
            }
            if (!(dx == w && dy == h && x >= 0 && x <= pages[page].Width - w &&
                y >= 0 && y <= pages[page].Height - h &&
                x == MathF.Truncate(x) && y == MathF.Truncate(y)))
                throw new InvalidDataException("Invalid TEX frame bounds or duration.");
            for (int j = 0; j < page; j++) y += pages[j].Height;
            frames[i] = new(end, new(x / width, y / height, (float)w / width, (float)h / height));
        }
        return new(w, h, frames);
    }

    private static float ReadFloat(ref ReadOnlySpan<byte> data) => BitConverter.Int32BitsToSingle(ReadInt(ref data));

    private static int ReadInt(ref ReadOnlySpan<byte> data)
    {
        if (!BinaryPrimitives.TryReadInt32LittleEndian(data, out int value))
            throw new InvalidDataException("Truncated TEX header.");
        data = data[4..];
        return value;
    }

    private static void ValidateSize(int width, int height, int limit)
    {
        if (width is <= 0 or > MaxDimension || height is <= 0 or > MaxDimension || width * height > limit)
            throw new InvalidDataException("Texture dimensions exceed the pixel budget.");
    }

    private static (int, int) ReadPngSize(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 33 || bytes[0] != 137 || !bytes[1..].StartsWith("PNG\r\n\u001a\n"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(bytes[8..]) != 13 || !bytes[12..16].SequenceEqual("IHDR"u8))
            throw new InvalidDataException("Invalid PNG header.");
        return (BinaryPrimitives.ReadInt32BigEndian(bytes[16..]), BinaryPrimitives.ReadInt32BigEndian(bytes[20..]));
    }

    private static (int, int) ReadJpegSize(ReadOnlySpan<byte> bytes, CancellationToken cancellation)
    {
        if (bytes.Length < 2 || bytes[0] != 0xff || bytes[1] != 0xd8)
            throw new InvalidDataException("Invalid JPEG header.");
        int offset = 2;
        while (offset < bytes.Length && bytes[offset] == 0xff)
        {
            cancellation.ThrowIfCancellationRequested();
            while (offset < bytes.Length && bytes[offset] == 0xff)
                offset++;
            if (offset > bytes.Length - 3)
                break;
            int marker = bytes[offset++];
            int length = BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);
            if (marker is 0 or 0xda or 0xd9 || length < 2 || length > bytes.Length - offset)
                break;
            // SOF0/1/2 包含基线、扩展顺序与渐进 JPEG 的尺寸，忽略 APP 内的缩略图。
            if (marker is 0xc0 or 0xc1 or 0xc2 && length >= 8)
                return (BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 5)..]),
                        BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 3)..]));
            offset += length;
        }
        throw new InvalidDataException("Missing JPEG frame dimensions.");
    }

    private static byte[] Unpack(ReadOnlySpan<byte> input, int expected, CancellationToken cancellation)
    {
        // LZ4 block 无自描述长度。先以像素格式或嵌入文件上限约束分配，再逐段检查长度与回溯距离。
        if (expected > input.Length * 255L)
            throw new InvalidDataException("Impossible LZ4 size.");
        byte[] output = GC.AllocateUninitializedArray<byte>(expected);
        var cursor = new Lz4Cursor();
        cursor.Expand(input, output, 0, expected, cancellation);
        return output;
    }

    // 同一解码器既能整块解压，也能停在任意一行。断点只保留未完成的段和此前最多 65535 字节。
    internal struct Lz4Cursor
    {
        private int _token, _literals, _distance, _match;

        internal int Expand(ReadOnlySpan<byte> input, Span<byte> buffer, int prefix, int remaining,
            CancellationToken cancellation)
        {
            int packed = input.Length;
            int position = prefix;
            int end = prefix + remaining;
            while (position < buffer.Length)
            {
                cancellation.ThrowIfCancellationRequested();
                if (_match == 0)
                {
                    if (_literals == 0)
                    {
                        if (input.IsEmpty) throw new InvalidDataException("Truncated LZ4 output.");
                        _token = input[0];
                        input = input[1..];
                        _literals = ReadLength(ref input, _token >> 4, end - position);
                    }

                    int size = Math.Min(_literals, buffer.Length - position);
                    if (size > input.Length) throw new InvalidDataException("Truncated LZ4 literals.");
                    input[..size].CopyTo(buffer[position..]);
                    input = input[size..];
                    _literals -= size;
                    position += size;
                    if (_literals != 0 || position == end) break;
                    if (!BinaryPrimitives.TryReadUInt16LittleEndian(input, out ushort distance) ||
                        distance == 0 || distance > position)
                        throw new InvalidDataException("Invalid LZ4 match distance.");
                    input = input[2..];
                    _distance = distance;
                    _match = ReadLength(ref input, _token & 15, end - position - 4) + 4;
                }

                // 重叠匹配重复已生成的前缀，不能用一次 memmove 复制未写入区域。
                int start = position - _distance;
                int finish = Math.Min(position + _match, buffer.Length);
                _match -= finish - position;
                while (position < finish)
                {
                    int count = Math.Min(position - start, finish - position);
                    buffer.Slice(start, count).CopyTo(buffer[position..]);
                    position += count;
                    if (count >= 1024 * 1024) cancellation.ThrowIfCancellationRequested();
                }
            }
            if (position == end && !input.IsEmpty)
                throw new InvalidDataException("Unexpected data after LZ4 block.");
            return packed - input.Length;
        }
    }

    private static int ReadLength(ref ReadOnlySpan<byte> input, int length, int limit)
    {
        if (length == 15)
        {
            int extra;
            do
            {
                if (input.IsEmpty || length > limit)
                    throw new InvalidDataException("Invalid LZ4 run.");
                extra = input[0];
                input = input[1..];
                length += extra;
            } while (extra == 255);
        }
        if (length > limit)
            throw new InvalidDataException("LZ4 run exceeds its buffer.");
        return length;
    }

    private static void ConvertMask(ReadOnlySpan<byte> source, Span<byte> output, int channels, int stride,
        int width, int height, CancellationToken cancellation)
    {
        for (int y = 0; y < height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int offset = (y * stride + x) * channels;
                byte r = source[offset];
                int target = (y * width + x) * 4;
                output[target] = channels == 1 ? r : (byte)0;
                output[target + 1] = channels == 1 ? r : source[offset + 1];
                output[target + 2] = r;
                output[target + 3] = 255;
            }
        }
    }

    internal static void ConvertRgba(ReadOnlySpan<byte> source, Span<byte> output, int stride,
        int width, int height, CancellationToken cancellation, bool straightAlpha = false)
    {
        for (int y = 0; y < height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            var row = source.Slice(y * stride * 4, width * 4);
            var dest = output.Slice(y * width * 4, width * 4);
            for (int i = 0; i < row.Length; i += 4)
                Store(dest[i..], new(row[i], row[i + 1], row[i + 2]), row[i + 3], straightAlpha);
        }
    }

    private readonly record struct Rgb(int R, int G, int B)
    {
        internal static Rgb From565(int value)
        {
            int r = value >> 11, g = (value >> 5) & 63, b = value & 31;
            return new((r << 3) | (r >> 2), (g << 2) | (g >> 4), (b << 3) | (b >> 2));
        }

        internal static Rgb Mix(Rgb a, Rgb b, int weight) =>
            new((a.R * weight + b.R) / (weight + 1),
                (a.G * weight + b.G) / (weight + 1),
                (a.B * weight + b.B) / (weight + 1));
    }

    private static void Store(Span<byte> pixel, Rgb color, int alpha, bool straightAlpha)
    {
        // A normal map stores independent components even where alpha is zero.
        int multiplier = straightAlpha ? 255 : alpha;
        pixel[0] = (byte)((color.B * multiplier + 127) / 255);
        pixel[1] = (byte)((color.G * multiplier + 127) / 255);
        pixel[2] = (byte)((color.R * multiplier + 127) / 255);
        pixel[3] = (byte)alpha;
    }

    internal static void ConvertDxt(ReadOnlySpan<byte> source, Span<byte> output, int format,
        int stride, int width, int height, CancellationToken cancellation, bool straightAlpha = false)
    {
        int blockSize = format == Dxt1 ? 8 : 16;
        int blockStride = (stride + 3) / 4;
        Span<Rgb> colors = stackalloc Rgb[4];
        Span<int> alpha = stackalloc int[8];
        for (int y = 0; y < height; y += 4)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x += 4)
            {
                int blockIndex = y / 4 * blockStride + x / 4;
                var block = source.Slice(blockIndex * blockSize, blockSize);
                var rgb = block[^8..];
                int a = BinaryPrimitives.ReadUInt16LittleEndian(rgb);
                int b = BinaryPrimitives.ReadUInt16LittleEndian(rgb[2..]);
                uint indices = BinaryPrimitives.ReadUInt32LittleEndian(rgb[4..]);
                colors[0] = Rgb.From565(a);
                colors[1] = Rgb.From565(b);
                bool cutout = format == Dxt1 && a <= b;
                colors[2] = Rgb.Mix(colors[0], colors[1], cutout ? 1 : 2);
                colors[3] = cutout ? default : Rgb.Mix(colors[1], colors[0], 2);

                ulong bits = BinaryPrimitives.ReadUInt64LittleEndian(block);
                if (format == Dxt5)
                {
                    alpha[0] = block[0];
                    alpha[1] = block[1];
                    alpha[6] = 0;
                    alpha[7] = 255;
                    int steps = alpha[0] > alpha[1] ? 7 : 5;
                    for (int i = 1; i < steps; i++)
                        alpha[i + 1] = ((steps - i) * alpha[0] + i * alpha[1]) / steps;
                    bits >>= 16;
                }

                for (int dy = 0; dy < 4 && y + dy < height; dy++)
                {
                    for (int dx = 0; dx < 4 && x + dx < width; dx++)
                    {
                        int i = 4 * dy + dx;
                        int index = (int)((indices >> (2 * i)) & 3);
                        int opacity = format switch
                        {
                            Dxt3 => (int)((bits >> (4 * i)) & 15) * 17,
                            Dxt5 => alpha[(int)((bits >> (3 * i)) & 7)],
                            _ => cutout && index == 3 ? 0 : 255
                        };
                        int offset = ((y + dy) * width + x + dx) * 4;
                        Store(output[offset..], colors[index], opacity, straightAlpha);
                    }
                }
            }
        }
    }
}
