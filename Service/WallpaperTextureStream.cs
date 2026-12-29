using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;

namespace WinExSpectrumTest.Service;

/// <summary>
/// A regular row-major atlas can be indexed without retaining a whole decompressed page.
/// Each strip holds one row of frames. An LZ4 checkpoint makes it independently seekable.
/// </summary>
internal sealed class WallpaperStreamPlan
{
    private const int MiB = 1024 * 1024;
    private const int MaxStrip = 48 * MiB;
    private const int MaxPages = 16;
    private const int MaxRows = 256;
    internal const int MaxStreams = 2;

    // A reader shares one producer, packed buffer and raw buffer. The front,
    // back and startup strips remain independent, as do the GPU footprints.
    internal struct Budget
    {
        private int _streams, _rows, _pages;
        private long _input, _expanded, _retained;
        private int _packed, _raw;
        private double _bandwidth;
        private const long InputLimit = 512L * MiB;

        // A large rig also consumes sequential package input during load.
        // It has no streaming texture, playback reader or frame buffers.
        internal bool TryReserveRigInput(int bytes)
        {
            if (bytes <= 0 || _input + bytes > InputLimit) return false;
            _input += bytes;
            return true;
        }

        internal bool TryReserve(WallpaperStreamPlan plan) => TryReserve(plan._input, plan._expanded,
            plan._pages, plan.StripCount, plan.BufferSize, plan.RawSize, plan.PackedSize, plan.FrameBytes / plan.Interval);

        internal bool TryReserve(long input, long expanded, int pages, int rows, int buffer,
            int raw, int packed, double bandwidth)
        {
            int maxRaw = Math.Max(_raw, raw);
            int maxPacked = Math.Max(_packed, packed);
            long retained = _retained + 3L * buffer;
            if (_streams >= MaxStreams || _pages + pages > MaxPages || _rows + rows > MaxRows ||
                _input + input > InputLimit || _expanded + expanded > 1024L * MiB ||
                retained + maxRaw + maxPacked > 5L * MaxStrip || _bandwidth + bandwidth > 256 * MiB)
                return false;
            _streams++;
            _pages += pages;
            _rows += rows;
            _input += input;
            _expanded += expanded;
            _retained = retained;
            _raw = maxRaw;
            _packed = maxPacked;
            _bandwidth += bandwidth;
            return true;
        }
    }
    private readonly record struct Page(int Width, int Height, int Length, long Address);
    private readonly record struct Strip(long Address, int Packed, int Remaining, int Width,
        byte[] History, WallpaperTexture.Lz4Cursor Cursor);
    private readonly Strip[] _strips;
    private readonly string _path;
    private readonly long _length;
    private readonly DateTime _modified;
    private readonly int _width, _height, _format;
    private readonly long _input, _expanded;
    private readonly int _pages;
    private readonly int[] _first;
    internal int FrameBytes => _width * _height * 4;
    internal int StripCount => _strips.Length;
    internal int FrameCount => _first[^1];
    internal double Interval { get; }
    internal int BufferSize { get; }
    internal int RawSize => _format == WallpaperTexture.Dxt3 ? BufferSize / 4 : BufferSize;
    internal int PackedSize { get; }
    internal byte[] FirstStrip { get; }

    private WallpaperStreamPlan(FileStream source, int format, int width, int height, double interval,
        Strip[] strips, int[] first, byte[] startup, long input, long expanded, int pages)
    {
        _path = source.Name;
        _length = source.Length;
        _modified = File.GetLastWriteTimeUtc(_path);
        _format = format;
        _input = input;
        _expanded = expanded;
        _pages = pages;
        _width = width;
        _height = height;
        _strips = strips;
        _first = first;
        FirstStrip = startup;
        Interval = interval;
        foreach (var strip in strips)
        {
            BufferSize = Math.Max(BufferSize, strip.Width * height * 4);
            PackedSize = Math.Max(PackedSize, strip.Packed);
        }
    }

    internal int StripFor(int frame)
    {
        int i = Array.BinarySearch(_first, frame);
        return i >= 0 ? i : ~i - 1;
    }

    internal int Offset(int frame, int strip) => (frame - _first[strip]) * FrameBytes;

    internal bool Matches(FileStream file) =>
        string.Equals(file.Name, _path, StringComparison.OrdinalIgnoreCase) &&
        file.Length == _length && File.GetLastWriteTimeUtc(_path) == _modified;

    internal FileStream Open()
    {
        var file = File.OpenRead(_path);
        try
        {
            if (!Matches(file))
                throw new InvalidDataException("Atlas source changed.");
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    internal void Decode(FileStream file, int index, byte[] packed, byte[] raw, byte[] output, CancellationToken token)
    {
        var strip = _strips[index];
        file.Position = strip.Address;
        Read(file, packed.AsSpan(0, strip.Packed), token);
        int prefix = strip.History.Length;
        strip.History.CopyTo(raw, 0);
        var cursor = strip.Cursor;
        int length = strip.Width * _height * (_format == WallpaperTexture.Dxt3 ? 1 : 4);
        int bytes = cursor.Expand(packed.AsSpan(0, strip.Packed), raw.AsSpan(0, prefix + length), prefix, strip.Remaining, token);
        if (bytes != strip.Packed) throw new InvalidDataException("Atlas checkpoint mismatch.");
        ConvertStrip(raw.AsSpan(prefix, length), output, _format, strip.Width, _width, _height, token);
    }

    private static void ConvertStrip(ReadOnlySpan<byte> raw, Span<byte> output, int format, int stride, int width,
        int height, CancellationToken token)
    {
        // BC2 stores 16-byte blocks of four columns. Both formats advance four bytes per
        // column on a block-aligned frame boundary, despite their different row counts.
        for (int x = 0; x < stride; x += width)
        {
            var source = raw[(x * 4)..];
            var target = output.Slice(x * height * 4, width * height * 4);
            if (format == WallpaperTexture.Dxt3)
                WallpaperTexture.ConvertDxt(source, target, format, stride, width, height, token);
            else
                WallpaperTexture.ConvertRgba(source, target, stride, width, height, token);
        }
    }

    private static void Read(Stream file, Span<byte> destination, CancellationToken token)
    {
        while (!destination.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(MiB, destination.Length);
            file.ReadExactly(destination[..size]);
            destination = destination[size..];
        }
    }

    internal static WallpaperPixels? TryCreate(FileStream file, long length, int maxPixels, CancellationToken token,
        ref Budget budget)
    {
        // Only the bounded streaming path may cross the ordinary per-entry byte budget.
        if (length is < 128 or > 512 * MiB) return null;
        long end = file.Position + length;
        Span<byte> header = stackalloc byte[63];
        file.ReadExactly(header);
        int format = Int(header[18..]);
        if (!header.StartsWith("TEXV0005\0TEXI0001\0"u8) || format is not (WallpaperTexture.Rgba or WallpaperTexture.Dxt3) ||
            (Int(header[22..]) & 4) == 0 || !header[46..55].SequenceEqual("TEXB0003\0"u8) ||
            Int(header[59..]) != -1) return null;

        int count = Int(header[55..]);
        int bytesPerPixel = format == WallpaperTexture.Dxt3 ? 1 : 4;
        if (count is < 2 or > MaxPages) return null;
        Span<Page> pages = stackalloc Page[count];
        int packedSize = 0;
        long decoded = 0;
        for (int i = 0; i < count; i++)
        {
            if (end - file.Position < 24) throw new InvalidDataException();
            file.ReadExactly(header[..24]);
            int w = Int(header[4..]), h = Int(header[8..]), bytes = Int(header[20..]);
            if (Int(header) != 1 || w is <= 0 or > 16384 || h is <= 0 or > 16384 ||
                Int(header[12..]) != 1 || bytes is <= 0 or > 96 * MiB || bytes > end - file.Position ||
                (long)w * h * bytesPerPixel != Int(header[16..])) return null;
            pages[i] = new(w, h, bytes, file.Position);
            packedSize = Math.Max(packedSize, bytes);
            decoded += (long)w * h * 4;
            file.Position += bytes;
        }
        if (decoded <= 4L * maxPixels || decoded > 1024L * MiB) return null;
        long tableLength = end - file.Position;
        if (tableLength is < 53 or > 21 + 32 * 4096) throw new InvalidDataException();
        byte[] table = new byte[tableLength];
        file.ReadExactly(table);
        int frames = Int(table.AsSpan(9)), width = Int(table.AsSpan(13)), height = Int(table.AsSpan(17));
        if (!table.AsSpan().StartsWith("TEXS0003\0"u8) || frames is <= 0 or > 4096 ||
            tableLength != 21 + 32 * frames || width is <= 0 or > 4096 || height is <= 0 or > 4096 ||
            width * height > Math.Min(maxPixels, 4 * MiB) ||
            (format == WallpaperTexture.Dxt3 && ((width | height) & 3) != 0)) return null;
        float dt = Float(table.AsSpan(25));
        if (!(dt >= 1f / 60 && dt <= 60 && width * (double)height * 4 / dt <= 256 * MiB)) return null;

        int n = 0, rows = 0, peak = 0;
        for (int p = 0; p < count; p++)
        {
            var page = pages[p];
            if (page.Width % width != 0 || page.Height % height != 0 || page.Width * (long)height * 4 > MaxStrip)
                return null;
            peak = Math.Max(peak, page.Width * height * bytesPerPixel);
            rows += page.Height / height;
            if (rows > MaxRows) return null;
            for (int y = 0; y < page.Height; y += height)
            for (int x = 0; x < page.Width; x += width)
            {
                if (n >= frames) return null;
                var f = table.AsSpan(21 + 32 * n++, 32);
                if (Int(f) != p || Float(f[4..]) != dt || Float(f[8..]) != x || Float(f[12..]) != y ||
                    Float(f[16..]) != width || Float(f[20..]) != 0 || Float(f[24..]) != 0 || Float(f[28..]) != height)
                    return null;
            }
        }
        if (n != frames || rows < 2) return null;

        // Only the current row is expanded to RGBA. Count LZ4 output in its
        // actual native format, retaining the independent per-atlas area cap.
        long expanded = decoded / 4 * bytesPerPixel;
        if (!budget.TryReserve(length, expanded, count, rows, peak / bytesPerPixel * 4, peak,
            Math.Min(packedSize, MaxStrip), width * (double)height * 4 / dt)) return null;

        // Cold path: validate every block and retain only the dictionary at each strip boundary.
        var packed = GC.AllocateUninitializedArray<byte>(packedSize);
        var raw = GC.AllocateUninitializedArray<byte>(peak + ushort.MaxValue);
        var startup = GC.AllocateUninitializedArray<byte>(pages[0].Width * height * 4);
        var strips = new Strip[rows];
        var first = new int[rows + 1];
        int row = 0;
        foreach (var page in pages)
        {
            file.Position = page.Address;
            Read(file, packed.AsSpan(0, page.Length), token);
            int bytes = page.Width * height * bytesPerPixel;
            int remaining = page.Width * page.Height * bytesPerPixel;
            int pos = 0, prefix = 0;
            var cursor = new WallpaperTexture.Lz4Cursor();
            while (remaining > 0)
            {
                var before = cursor;
                byte[] history = raw.AsSpan(0, prefix).ToArray();
                int consumed = cursor.Expand(packed.AsSpan(pos, page.Length - pos),
                    raw.AsSpan(0, prefix + bytes), prefix, remaining, token);
                if (consumed > MaxStrip) throw new InvalidDataException();
                strips[row] = new(page.Address + pos, consumed, remaining, page.Width, history, before);
                first[row + 1] = first[row] + page.Width / width;
                if (row == 0)
                    ConvertStrip(raw.AsSpan(0, bytes), startup, format, page.Width, width, height, token);
                int next = Math.Min(ushort.MaxValue, prefix + bytes);
                raw.AsSpan(prefix + bytes - next, next).CopyTo(raw);
                prefix = next;
                pos += consumed;
                remaining -= bytes;
                row++;
            }
        }
        return new(width, height, startup.AsSpan(0, width * height * 4).ToArray(), false)
        {
            Stream = new(file, format, width, height, dt, strips, first, startup, length, expanded, count)
        };
    }

    private static int Int(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadInt32LittleEndian(bytes);
    private static float Float(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadSingleLittleEndian(bytes);
}
