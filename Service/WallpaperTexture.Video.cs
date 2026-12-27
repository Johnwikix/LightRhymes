using System;
using System.IO;
using System.Text;
using System.Threading;
using static System.Buffers.Binary.BinaryPrimitives;

namespace WinExSpectrumTest.Service;

// Admit a single in-package, non-fragmented H.264 video track. Preserve the
// original stco offsets in a sparse memory image. Retain video samples and
// playback metadata, excluding non-video tracks and user metadata boxes.
internal sealed class WallpaperVideo
{
    internal const int MaxVideos = 4, MaxPixels = 4096 * 2160, MaxBytes = 64 << 20, Header = 87;
    private const int MaxFrames = 36000;
    internal int Width { get; }
    internal int Height { get; }
    internal int Frames { get; }
    internal double Duration { get; }
    internal long MediaTicks { get; }
    internal bool VariableTiming { get; }
    internal byte[] Data { get; }
    internal WallpaperScript? Controller { get; set; }

    internal static bool IsVideo(ReadOnlySpan<byte> tex) => tex.Length > 103 &&
        tex.StartsWith("TEXV0005\0TEXI0001\0"u8) && tex[46..55].SequenceEqual("TEXB0003\0"u8) &&
        ReadInt32LittleEndian(tex[22..]) is 34 or 35 && tex[91..95].SequenceEqual("ftyp"u8);

    internal WallpaperVideo(ReadOnlySpan<byte> tex, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsVideo(tex) || tex.Length - Header > MaxBytes) throw Invalid();
        Width = ReadInt32LittleEndian(tex[34..]);
        Height = ReadInt32LittleEndian(tex[38..]);
        if (Width is < 2 or > 4096 || Height is < 2 or > 4096 || Width * Height > MaxPixels ||
            ((Width | Height) & 1) != 0 || ReadInt32LittleEndian(tex[18..]) != 0 ||
            !tex[26..34].SequenceEqual(tex[34..42]) || ReadInt32LittleEndian(tex[55..]) != 1 ||
            ReadInt32LittleEndian(tex[59..]) != -1 || ReadInt32LittleEndian(tex[63..]) != 1 ||
            !tex[67..75].SequenceEqual(tex[34..42]) || tex[75..83].ContainsAnyExcept((byte)0) ||
            ReadInt32LittleEndian(tex[83..]) != tex.Length - Header) throw Invalid();

        var file = tex[Header..];
        var movie = Child(file, "moov"u8);
        var media = Child(file, "mdat"u8);
        var head = Child(file, "ftyp"u8);
        if (head.Length is < 8 or > 256 || movie.Length > 4 << 20 || media.IsEmpty) throw Invalid();
        var header = Child(movie, "mvhd"u8);
        if (header.Length != 100 || header[0] != 0) throw Invalid();
        int scale = Int(header[12..]);
        if (scale <= 0) throw Invalid();
        Data = new byte[file.Length];
        CopyContainer(file, Data);
        var moov = Data.AsSpan(Offset(file, movie), movie.Length);
        var remaining = movie;
        while (!remaining.IsEmpty)
        {
            var box = Next(ref remaining, out var type);
            if (type.SequenceEqual("mvhd"u8)) continue;
            if (type.SequenceEqual("trak"u8))
            {
                var track = Child(box, "mdia"u8);
                var handler = Child(track, "hdlr"u8);
                var minf = Child(track, "minf"u8);
                // Exactly one data entry, URL flag 1 (self-contained), with
                // no URL string. Reject an external reference on any track.
                var dinf = Child(minf, "dinf"u8);
                var reference = Child(dinf, "dref"u8);
                if (handler.Length < 12 || reference.Length != 20 || Int(reference) != 0 ||
                    Int(reference[4..]) != 1 || Int(reference[8..]) != 12 ||
                    !reference[12..16].SequenceEqual("url "u8) || Int(reference[16..]) != 1) throw Invalid();
                if (handler[8..12].SequenceEqual("vide"u8))
                {
                    if (Frames != 0) throw Invalid();
                    var tkhd = Child(box, "tkhd"u8);
                    if (tkhd.Length != 84 || tkhd[0] != 0) throw Invalid();
                    Duration = (double)Int(tkhd[20..]) / scale;
                    if (!(Duration >= .01 && Duration <= 600)) throw Invalid();
                    // A single rate-1 edit may offset the B-frame presentation
                    // origin. Empty edits and cut lists need another timeline.
                    var edits = Child(box, "edts"u8, optional: true);
                    if (!edits.IsEmpty)
                    {
                        var edit = Child(edits, "elst"u8);
                        if (edit.Length != 20 || Int(edit) != 0 || Int(edit[4..]) != 1 ||
                            Int(edit[8..]) <= 0 || Math.Abs((long)Int(edit[8..]) - Int(tkhd[20..])) * 1000 > scale ||
                            Int(edit[12..]) < 0 ||
                            Int(edit[16..]) != 65536) throw Invalid();
                        Keep(file, edits, "elst");
                    }
                    var mdhd = Child(track, "mdhd"u8);
                    if (mdhd.Length != 24 || mdhd[0] != 0 || Int(mdhd[12..]) <= 0 ||
                        Math.Abs((double)Int(mdhd[16..]) / Int(mdhd[12..]) - Duration) > .001) throw Invalid();
                    MediaTicks = (long)Math.Round((double)Int(mdhd[16..]) * TimeSpan.TicksPerSecond / Int(mdhd[12..]));
                    var table = Child(minf, "stbl"u8);
                    VariableTiming = Child(table, "stts"u8).Length > 16;
                    Frames = CopySamples(table, file, media, Int(mdhd[16..]), token);
                    if (Frames > 120 * Duration + 1) throw Invalid();
                    Keep(file, box, "tkhd", "edts", "mdia");
                    Keep(file, track, "mdhd", "hdlr", "minf");
                    Keep(file, minf, "vmhd", "hdlr", "dinf", "stbl");
                    Keep(file, dinf, "dref");
                    Keep(file, table, "stsd", "stts", "stss", "ctts", "sdtp", "stsc", "stsz", "stco");
                    continue;
                }
            }
            int offset = Offset(movie, box);
            "free"u8.CopyTo(moov[(offset - 4)..]);
            moov.Slice(offset, box.Length).Clear();
        }
        if (Frames == 0) throw Invalid();
    }

    private int CopySamples(ReadOnlySpan<byte> table, ReadOnlySpan<byte> file, ReadOnlySpan<byte> media,
        int duration, CancellationToken token)
    {
        var types = Child(table, "stsd"u8);
        if (types.Length < 8 || Int(types[4..]) != 1) throw Invalid();
        var avc = Child(types[8..], "avc1"u8);
        if (avc.Length < 78 || avc.Length != types.Length - 16 || ReadUInt16BigEndian(avc[6..]) != 1 ||
            ReadUInt16BigEndian(avc[24..]) != Width || ReadUInt16BigEndian(avc[26..]) != Height ||
            Child(avc[78..], "avcC"u8).Length is < 7 or > 65536) throw Invalid();
        Keep(file, avc[78..], "avcC", "colr", "pasp", "btrt");
        var sizes = Child(table, "stsz"u8);
        if (sizes.Length < 12 || Int(sizes[4..]) != 0) throw Invalid();
        int frames = Int(sizes[8..]);
        if (frames is < 1 or > MaxFrames || sizes.Length != 12 + 4 * frames) throw Invalid();
        var offsets = Entries(table, "stco"u8, 4, frames);
        var groups = Entries(table, "stsc"u8, 12, frames);
        var times = Entries(table, "stts"u8, 8, frames);
        int count = 0;
        long total = 0;
        for (int i = 0; i < times.Length; i += 8)
        {
            int n = Int(times[i..]);
            if (n < 1 || n > frames - count || Int(times[(i + 4)..]) < 1) throw Invalid();
            total += (long)n * Int(times[(i + 4)..]);
            count += n;
        }
        if (count != frames || total != duration || Int(groups) != 1) throw Invalid();
        // Bound seek work even when the caller repeatedly jumps close to
        // the end of a clip. No stss means every sample is a sync sample.
        var sync = Child(table, "stss"u8, optional: true);
        if (!sync.IsEmpty)
        {
            var keys = Entries(table, "stss"u8, 4, frames);
            if (Int(keys) != 1) throw Invalid();
            for (int i = 0; i < keys.Length; i += 4)
            {
                int key = Int(keys[i..]), next = i + 4 == keys.Length ? frames + 1 : Int(keys[(i + 4)..]);
                if (key <= 0 || key > frames || next <= key || next - key > 300) throw Invalid();
            }
        }
        var composition = Child(table, "ctts"u8, optional: true);
        if (!composition.IsEmpty)
        {
            var entries = Entries(table, "ctts"u8, 8, frames);
            int remaining = frames;
            for (int i = 0; i < entries.Length; i += 8)
            {
                int n = Int(entries[i..]);
                if (n <= 0 || n > remaining) throw Invalid();
                remaining -= n;
            }
            if (remaining != 0) throw Invalid();
        }
        int first = Offset(file, media), end = first + media.Length, sample = 0;
        for (int chunk = 1; chunk <= offsets.Length / 4; chunk++)
        {
            token.ThrowIfCancellationRequested();
            if (groups.Length > 12 && Int(groups[12..]) == chunk) groups = groups[12..];
            int n = Int(groups[4..]);
            if (Int(groups[8..]) != 1 || n < 1 || n > frames - sample) throw Invalid();
            int start = Int(offsets[((chunk - 1) * 4)..]);
            if (start < first || start >= end) throw Invalid();
            first = start;
            for (int i = 0; i < n; i++)
            {
                int size = Int(sizes[(12 + 4 * sample++)..]);
                if (size is < 1 or > (8 << 20) || size > end - first) throw Invalid();
                first += size;
            }
            file[start..first].CopyTo(Data.AsSpan(start));
        }
        if (sample != frames || groups.Length != 12) throw Invalid();
        return frames;
    }

    private static ReadOnlySpan<byte> Entries(ReadOnlySpan<byte> table, ReadOnlySpan<byte> name, int stride, int max)
    {
        var box = Child(table, name);
        if (box.Length < 8) throw Invalid();
        int n = Int(box[4..]);
        if (n <= 0 || n > max || box.Length != 8 + stride * n) throw Invalid();
        return box[8..];
    }

    // Keep box offsets stable, including when moov precedes mdat. Child()
    // has already bounded and validated each of these sibling lists.
    private void Keep(ReadOnlySpan<byte> file, ReadOnlySpan<byte> boxes, params ReadOnlySpan<string> allowed)
    {
        int offset = Offset(file, boxes);
        while (!boxes.IsEmpty)
        {
            int length = Int(boxes);
            var body = Next(ref boxes, out var type);
            if (length < 8) throw Invalid();
            if (!allowed.Contains(Encoding.ASCII.GetString(type)))
            {
                "free"u8.CopyTo(Data.AsSpan(offset + 4));
                Data.AsSpan(offset + 8, body.Length).Clear();
            }
            offset += length;
        }
    }

    private static void CopyContainer(ReadOnlySpan<byte> source, Span<byte> target)
    {
        var rest = source;
        while (!rest.IsEmpty)
        {
            var before = rest;
            var body = Next(ref rest, out var name);
            int pos = source.Length - before.Length;
            int header = before.Length - rest.Length - body.Length;
            bool copy = name.SequenceEqual("ftyp"u8) || name.SequenceEqual("moov"u8);
            before[..(header + (copy ? body.Length : 0))].CopyTo(target[pos..]);
            if (!copy && !name.SequenceEqual("mdat"u8))
                "free"u8.CopyTo(target[(pos + 4)..]);
        }
    }

    private static int Offset(ReadOnlySpan<byte> outer, ReadOnlySpan<byte> inner) =>
        outer.Overlaps(inner, out int offset) ? offset : throw Invalid();

    private static ReadOnlySpan<byte> Child(ReadOnlySpan<byte> boxes, ReadOnlySpan<byte> name, bool optional = false)
    {
        ReadOnlySpan<byte> result = default;
        int count = 0;
        while (!boxes.IsEmpty)
        {
            if (++count > 128) throw Invalid();
            var data = Next(ref boxes, out var type);
            if (!type.SequenceEqual(name)) continue;
            if (!result.IsEmpty || data.IsEmpty) throw Invalid();
            result = data;
        }
        return !optional && result.IsEmpty ? throw Invalid() : result;
    }

    private static ReadOnlySpan<byte> Next(scoped ref ReadOnlySpan<byte> boxes, out ReadOnlySpan<byte> type)
    {
        if (boxes.Length < 8) throw Invalid();
        int length = Int(boxes), header = 8;
        type = boxes[4..8];
        if (length == 1)
        {
            if (boxes.Length < 16 || !type.SequenceEqual("mdat"u8) || Int(boxes[8..]) != 0) throw Invalid();
            length = Int(boxes[12..]);
            header = 16;
        }
        if (length < header || length > boxes.Length) throw Invalid();
        var body = boxes[header..length];
        boxes = boxes[length..];
        return body;
    }

    private static int Int(ReadOnlySpan<byte> source) => ReadInt32BigEndian(source);
    private static InvalidDataException Invalid() => new("Unsupported or corrupt embedded AVC texture.");
}
