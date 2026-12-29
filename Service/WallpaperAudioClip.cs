using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System;
using System.IO;
using System.Threading;

namespace WinExSpectrumTest.Service;

internal sealed record WallpaperSoundClip(string Folder, string FileName, long Offset, long Length,
    DateTime Modified, string Extension, double Duration)
{
    // Decoder callbacks may seek and read from arbitrary positions. Only expose
    // the declared file or PKG entry, and reject changed projects on reopen.
    internal Stream Open(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        for (var directory = new DirectoryInfo(Folder); directory != null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
        string path = WallpaperLibrary.ResolveAsset(Folder, FileName) ?? throw new FileNotFoundException();
        var file = File.OpenRead(path);
        try
        {
            if (File.GetLastWriteTimeUtc(file.SafeFileHandle) != Modified || Offset > file.Length - Length)
                throw new InvalidDataException();
            return new ClipStream(file, Offset, Length, cancellation);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private sealed class ClipStream(FileStream source, long start, long length, CancellationToken cancellation) : Stream
    {
        private readonly Lock _gate = new();
        private long _position;
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => source.CanSeek;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get { lock (_gate) return _position; }
            set => Seek(value, SeekOrigin.Begin);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            lock (_gate)
            {
                long basis = origin switch
                {
                    SeekOrigin.Begin => 0,
                    SeekOrigin.Current => _position,
                    SeekOrigin.End => Length,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin))
                };
                if (offset < -basis || offset > long.MaxValue - basis) throw new IOException();
                return _position = basis + offset;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            lock (_gate)
            {
                if (cancellation.IsCancellationRequested || _position >= length) return 0;
                int count = RandomAccess.Read(source.SafeFileHandle, buffer[..(int)Math.Min(buffer.Length, length - _position)],
                    start + _position);
                _position += count;
                return count;
            }
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) source.Dispose();
            base.Dispose(disposing);
        }
    }
}

internal sealed class WallpaperSoundDecoder : IDisposable
{
    private readonly Stream _stream;
    private readonly StreamMediaFoundationReader _reader;
    private readonly ISampleProvider _samples;

    internal WallpaperSoundDecoder(WallpaperSoundClip clip, double position, CancellationToken cancellation)
    {
        _stream = clip.Open(cancellation);
        try
        {
            // One source reader per active voice, confined to the mixer thread.
            // Never seek a reader with outstanding sample requests. Resume by
            // positioning a fresh reader before asking it for its first block.
            _reader = new(_stream, new() { SingleReaderObject = true, RequestFloatOutput = true },
                originName: "scene" + clip.Extension);
            var format = _reader.WaveFormat;
            if (format.Channels is < 1 or > 2 || format.SampleRate is < 8000 or > 192000 ||
                format.BitsPerSample != 32 || format.Encoding != WaveFormatEncoding.IeeeFloat)
                throw new InvalidDataException();
            if (position > 0) _reader.CurrentTime = TimeSpan.FromSeconds(Math.Min(position, clip.Duration));
            ISampleProvider samples = new WaveToSampleProvider(_reader);
            if (format.SampleRate != SampleRate) samples = new WdlResamplingSampleProvider(samples, SampleRate);
            if (format.Channels == 1) samples = new MonoToStereoSampleProvider(samples);
            _samples = samples;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal const int SampleRate = 48000;
    internal int Read(Span<float> stereo) => _samples.Read(stereo);

    public void Dispose()
    {
        try { _reader?.Dispose(); }
        finally { _stream.Dispose(); }
    }
}
