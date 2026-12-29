using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperScenePackage
{
    private readonly Dictionary<string, WallpaperSoundClip?> _soundClips = new(StringComparer.OrdinalIgnoreCase);
    private byte[]? _soundBuffer;
    private int _soundBytes = 64 * MiB, _soundRecords = 262144;

    // Loading a scene and running its script clock never opens a decoder or an
    // output endpoint. Keep only the validated extent, even for multi-hour clips.
    internal double SoundDuration(string source) => SoundClip(source)?.Duration ?? 0;

    internal WallpaperSoundClip? SoundClip(string source)
    {
        _cancellation.ThrowIfCancellationRequested();
        string key = Normalize(source);
        if (_soundClips.TryGetValue(key, out var cached)) return cached;
        if (_soundClips.Count >= 128 || _soundRecords <= 0 || _soundBytes <= 0)
        {
            BudgetExceeded = true;
            return null;
        }
        _soundClips.Add(key, null);
        string extension = Path.GetExtension(key).ToLowerInvariant();
        if (extension is not (".wav" or ".flac" or ".ogg" or ".mp3")) return null;
        if (_package != null)
        {
            if (!_entries.TryGetValue(key, out var entry)) return null;
            return Inspect(_package, "scene.pkg", _dataStart + entry.Offset, entry.Size);
        }
        else
        {
            if (WallpaperLibrary.ResolveAsset(_folder, key) is not { } path) return null;
            using var file = File.OpenRead(path);
            return Inspect(file, key, 0, file.Length);
        }

        WallpaperSoundClip? Inspect(FileStream file, string relative, long start, long length)
        {
            double duration = new HeaderReader(this, file, start, length).Duration(extension);
            if (duration is not (> 0 and <= 86400)) return null;
            return _soundClips[key] = new(_folder, relative, start, length, File.GetLastWriteTimeUtc(file.SafeFileHandle),
                extension, duration);
        }
    }

    private sealed class HeaderReader(WallpaperScenePackage owner, FileStream file, long start, long size)
    {
        private long _offset = -1;
        private int _available;

        private ReadOnlySpan<byte> Read(long position, int length)
        {
            owner._cancellation.ThrowIfCancellationRequested();
            if (position < 0 || length < 1 || length > 512 || position > size - length)
                throw new InvalidDataException();
            if (--owner._soundRecords < 0)
            {
                owner.BudgetExceeded = true;
                throw new InvalidDataException();
            }
            var bytes = owner._soundBuffer ??= new byte[16384];
            if (_offset < 0 || position < _offset || position + length > _offset + _available)
            {
                _offset = position;
                _available = (int)Math.Min(size - position, bytes.Length);
                if (_available > owner._soundBytes)
                {
                    owner.BudgetExceeded = true;
                    throw new InvalidDataException();
                }
                owner._soundBytes -= _available;
                file.Position = start + position;
                file.ReadExactly(bytes.AsSpan(0, _available));
            }
            return bytes.AsSpan((int)(position - _offset), length);
        }

        internal double Duration(string extension) => extension switch
        {
            ".wav" => Wave(),
            ".flac" => Flac(),
            ".ogg" => Ogg(),
            ".mp3" => Mpeg(),
            _ => 0
        };

        private static uint UInt(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        private static ushort Short(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);

        private double Wave()
        {
            var header = Read(0, 12);
            long end = 8L + UInt(header[4..]);
            if (!header.StartsWith("RIFF"u8) || !header[8..].SequenceEqual("WAVE"u8) || end > size) return 0;
            uint rate = 0;
            int stride = 0;
            for (long p = 12; p <= end - 8;)
            {
                var chunk = Read(p, 8);
                uint length = UInt(chunk[4..]);
                p += 8;
                if (length > end - p) return 0;
                if (chunk.StartsWith("fmt "u8))
                {
                    if (length < 16) return 0;
                    var format = Read(p, 16);
                    int encoding = Short(format), channels = Short(format[2..]), bits = Short(format[14..]);
                    rate = UInt(format[4..]);
                    stride = Short(format[12..]);
                    if (encoding is not (1 or 3) || channels is < 1 or > 32 || rate is < 1000 or > 768000 ||
                        bits is not (8 or 16 or 24 or 32 or 64) || stride != channels * bits / 8 ||
                        UInt(format[8..]) != rate * stride) return 0;
                }
                else if (chunk.StartsWith("data"u8))
                    return stride == 0 || length % stride != 0 ? 0 : (double)length / stride / rate;
                p += length + (long)(length & 1);
            }
            return 0;
        }

        private double Flac()
        {
            var info = Read(0, 42);
            if (!info.StartsWith("fLaC"u8) || (info[4] & 127) != 0 ||
                (BinaryPrimitives.ReadUInt32BigEndian(info[4..]) & 0xffffff) != 34) return 0;
            ulong packed = BinaryPrimitives.ReadUInt64BigEndian(info[18..]);
            ulong rate = packed >> 44, samples = packed & 0xfffffffffUL;
            if (rate == 0 || samples == 0) return 0;
            long p = 42;
            bool last = (info[4] & 128) != 0;
            while (!last)
            {
                var block = Read(p, 4);
                last = (block[0] & 128) != 0;
                p += 4 + (BinaryPrimitives.ReadUInt32BigEndian(block) & 0xffffff);
            }
            var sync = Read(p, 6);
            return sync[0] == 255 && (sync[1] & 254) == 248 ? (double)samples / rate : 0;
        }

        private double Ogg()
        {
            uint serial = 0, sequence = 0, rate = 0;
            int skip = 0;
            for (long p = 0; p < size;)
            {
                var header = Read(p, 27);
                if (!header.StartsWith("OggS"u8) || header[4] != 0 || UInt(header[18..]) != sequence++) return 0;
                uint id = UInt(header[14..]);
                long granule = BinaryPrimitives.ReadInt64LittleEndian(header[6..]);
                int flags = header[5], segments = header[26], bytes = 0;
                if (segments == 0) return 0;
                foreach (byte n in Read(p + 27, segments)) bytes += n;
                p += 27 + segments;
                if (bytes > size - p) return 0;
                if (sequence == 1)
                {
                    if ((flags & 2) == 0 || bytes < 19) return 0;
                    serial = id;
                    var codec = Read(p, 19);
                    if (codec.StartsWith("OpusHead"u8))
                    {
                        rate = 48000;
                        skip = Short(codec[10..]);
                    }
                    else if (codec[0] == 1 && codec[1..].StartsWith("vorbis"u8)) rate = UInt(codec[12..]);
                    else return 0;
                }
                if (serial != id || rate == 0) return 0;
                p += bytes;
                if ((flags & 4) != 0)
                    return sequence > 1 && granule > skip && p == size ? (double)(granule - skip) / rate : 0;
            }
            return 0;
        }

        private double Mpeg()
        {
            // Count Layer II/III frames, including variable bit-rate streams. This
            // yields encoded time, without gapless encoder padding correction.
            ReadOnlySpan<short> mpeg1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
            ReadOnlySpan<short> layer2 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 0];
            ReadOnlySpan<short> mpeg2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];
            var tag = Read(0, 10);
            long p = 0;
            if (tag.StartsWith("ID3"u8))
            {
                if (tag[3] is < 2 or > 4 || tag[6..].ContainsAnyExceptInRange((byte)0, (byte)127)) return 0;
                p = 10 + (tag[6] << 21) + (tag[7] << 14) + (tag[8] << 7) + tag[9];
                if (tag[3] == 4 && (tag[5] & 16) != 0) p += 10;
            }
            int rate = 0, count = 0, layer = 0;
            long samples = 0;
            while (p < size)
            {
                var h = Read(p, 4);
                if (size - p == 128 && h.StartsWith("TAG"u8)) break;
                int version = (h[1] >> 3) & 3;
                int format = (h[1] >> 1) & 3;
                if (h[0] != 255 || (h[1] & 0xe0) != 0xe0 || version == 1 ||
                    format is not (1 or 2) || count > 0 && format != layer) return 0;
                layer = format;
                int hz = ((h[2] >> 2) & 3) switch { 0 => 44100, 1 => 48000, 2 => 32000, _ => 0 };
                hz >>= version == 3 ? 0 : version == 2 ? 1 : 2;
                if (hz == 0 || rate != 0 && rate != hz) return 0;
                rate = hz;
                int bitrate = (version != 3 ? mpeg2 : layer == 2 ? layer2 : mpeg1)[h[2] >> 4];
                if (bitrate == 0) return 0;
                int n = version == 3 || layer == 2 ? 1152 : 576;
                int bytes = n * 125 * bitrate / rate + ((h[2] >> 1) & 1);
                // Info/Xing stores the frame and byte counts before trailing
                // ID3, APE and padding. Avoid scanning hours of encoded data.
                if (count == 0 && layer == 1 && p + bytes + 4 <= size)
                {
                    bool mono = (h[3] >> 6) == 3;
                    int info = 4 + (version == 3 ? mono ? 17 : 32 : mono ? 9 : 17);
                    if (bytes >= info + 16)
                    {
                        var block = Read(p + info, 16);
                        if ((block.StartsWith("Xing"u8) || block.StartsWith("Info"u8)) && (block[7] & 3) == 3)
                        {
                            uint frames = BinaryPrimitives.ReadUInt32BigEndian(block[8..]);
                            uint length = BinaryPrimitives.ReadUInt32BigEndian(block[12..]);
                            var next = Read(p + bytes, 4);
                            if (frames > 0 && length > bytes && length <= size - p &&
                                length >= frames * 24L && length <= (frames + 1L) * 1441 &&
                                next[0] == 255 && (next[1] & 0xfe) == (0xe2 | version << 3))
                                return (double)frames * n / rate;
                        }
                    }
                }
                p += bytes;
                if (p > size) return 0;
                samples += n;
                count++;
            }
            return count > 1 ? (double)samples / rate : 0;
        }
    }
}
