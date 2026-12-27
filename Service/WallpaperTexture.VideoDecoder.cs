using System;
using System.IO;
using System.Runtime.InteropServices;

namespace WinExSpectrumTest.Service;

// Created, read and released on one dedicated MTA thread. The Source Reader
// owns only a bounded memory stream, with no playback session, sink or URL.
internal sealed unsafe partial class WallpaperVideoDecoder : IDisposable
{
    private const int AllStreams = -2, Video = -4;
    private readonly WallpaperVideo _source;
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid Stride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid Rgb32 = new("00000016-0000-0010-8000-00aa00389b71");
    private nint _reader, _sample;
    private bool _com, _mf;
    private int _pitch;
    internal long Time { get; private set; }
    internal long End { get; private set; }

    internal WallpaperVideoDecoder(WallpaperVideo source)
    {
        _source = source;
        nint memory = 0, stream = 0, attributes = 0, type = 0, reader = 0;
        try
        {
            Check(CoInitializeEx(0, 0));
            _com = true;
            Check(MFStartup(0x20070, 1)); // MFSTARTUP_NOSOCKET
            _mf = true;
            fixed (byte* bytes = source.Data)
                memory = SHCreateMemStream(bytes, (uint)source.Data.Length);
            if (memory == 0) throw new OutOfMemoryException();
            Check(MFCreateMFByteStreamOnStream(memory, &stream));
            Check(MFCreateAttributes(&attributes, 1));
            // Advanced processing can resample variable-rate H.264 to a
            // constant cadence. Use conversion only for variable timing.
            Guid processing = source.VariableTiming ? new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d") :
                new("0f81da2c-b537-4672-a8b2-a681b17307a3");
            Check(((delegate* unmanaged<nint, Guid*, uint, int>)Method(attributes, 21))(attributes, &processing, 1));
            Check(MFCreateSourceReaderFromByteStream(stream, attributes, &reader));
            var select = (delegate* unmanaged<nint, int, int, int>)Method(reader, 4);
            Check(select(reader, AllStreams, 0));
            Check(select(reader, Video, 1));
            ValidateFormat(reader, native: true);
            Check(MFCreateMediaType(&type));
            SetGuid(type, new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), new("73646976-0000-0010-8000-00aa00389b71"));
            SetGuid(type, Subtype, Rgb32);
            if (!source.VariableTiming)
            {
                Guid strideKey = Stride;
                Check(((delegate* unmanaged<nint, Guid*, int, int>)Method(type, 21))(type, &strideKey, 4 * source.Width));
            }
            Check(((delegate* unmanaged<nint, int, nint, nint, int>)Method(reader, 7))(reader, Video, 0, type));
            ValidateFormat(reader, native: false);
            _reader = reader;
            reader = 0;
        }
        finally
        {
            Release(ref type);
            Release(ref reader);
            Release(ref attributes);
            Release(ref stream);
            Release(ref memory);
            if (_reader == 0) Dispose();
        }
    }

    private void ValidateFormat(nint reader, bool native)
    {
        nint type = 0;
        try
        {
            if (native)
                Check(((delegate* unmanaged<nint, int, int, nint*, int>)Method(reader, 5))(reader, Video, 0, &type));
            else
                Check(((delegate* unmanaged<nint, int, nint*, int>)Method(reader, 6))(reader, Video, &type));
            Guid key = FrameSize;
            ulong size;
            Check(((delegate* unmanaged<nint, Guid*, ulong*, int>)Method(type, 8))(type, &key, &size));
            key = Subtype;
            Guid subtype;
            Check(((delegate* unmanaged<nint, Guid*, Guid*, int>)Method(type, 10))(type, &key, &subtype));
            if (size != ((ulong)_source.Width << 32 | (uint)_source.Height) ||
                subtype != (native ? new Guid("34363248-0000-0010-8000-00aa00389b71") : Rgb32))
                throw new InvalidDataException("Unexpected AVC texture format.");
            if (native) return;
            key = Stride;
            int pitch;
            int hr = ((delegate* unmanaged<nint, Guid*, int*, int>)Method(type, 7))(type, &key, &pitch);
            _pitch = hr < 0 ? 4 * _source.Width : pitch;
            if (Math.Abs((long)_pitch) != 4 * _source.Width) throw new InvalidDataException("Unexpected video stride.");
        }
        finally { Release(ref type); }
    }

    internal void Seek(long ticks)
    {
        Release(ref _sample);
        Guid format = default;
        long* position = stackalloc long[3] { 20, ticks, 0 }; // PROPVARIANT, VT_I8
        Check(((delegate* unmanaged<nint, Guid*, long*, int>)Method(_reader, 8))(_reader, &format, position));
    }

    // The application can skip copying intermediate samples between a
    // preceding sync point and the requested presentation timestamp.
    internal bool Advance()
    {
        Release(ref _sample);
        for (int i = 0; i < 16; i++)
        {
            int flags;
            long time;
            nint sample = 0;
            int hr = ((delegate* unmanaged<nint, int, int, int*, int*, long*, nint*, int>)Method(_reader, 9))
                (_reader, Video, 0, null, &flags, &time, &sample);
            _sample = sample;
            Check(hr);
            if ((flags & ~(2 | 0x10 | 0x20 | 0x100)) != 0) throw new InvalidDataException("Unexpected video stream change.");
            if ((flags & 0x30) != 0) ValidateFormat(_reader, native: false);
            if (sample == 0)
            {
                if ((flags & 2) != 0) return false;
                continue;
            }
            long duration;
            Check(((delegate* unmanaged<nint, long*, int>)Method(sample, 37))(sample, &duration));
            if (duration <= 0 || time is < -10_000_000 or > 6_010_000_000 || duration > 6_000_000_000)
                throw new InvalidDataException("Invalid video timestamp.");
            Time = time;
            End = time + duration;
            return true;
        }
        throw new InvalidDataException("Missing video samples.");
    }

    internal void CopyTo(Span<byte> destination)
    {
        nint buffer = 0;
        try
        {
            Check(((delegate* unmanaged<nint, nint*, int>)Method(_sample, 41))(_sample, &buffer));
            byte* bytes;
            uint length;
            Check(((delegate* unmanaged<nint, byte**, uint*, uint*, int>)Method(buffer, 3))(buffer, &bytes, null, &length));
            try
            {
                int stride = _source.Width * 4, size = stride * _source.Height;
                if (length < size || destination.Length != size) throw new InvalidDataException("Truncated video sample.");
                // RGB32 is BGRX. The D3D12 SRV forces opaque alpha.
                if (_pitch > 0) new ReadOnlySpan<byte>(bytes, size).CopyTo(destination);
                else
                    for (int y = 0; y < _source.Height; y++)
                        new ReadOnlySpan<byte>(bytes + size - (y + 1) * stride, stride).CopyTo(destination[(y * stride)..]);
            }
            finally { Check(((delegate* unmanaged<nint, int>)Method(buffer, 4))(buffer)); }
        }
        finally { Release(ref buffer); }
    }

    public void Dispose()
    {
        Release(ref _sample);
        Release(ref _reader);
        if (_mf) MFShutdown();
        if (_com) CoUninitialize();
        _mf = _com = false;
    }

    // x64 ABI. Use the SDK's IMFAttributes, IMFSourceReader, IMFSample and
    // IMFMediaBuffer vtables directly, without RCWs or runtime marshalling.
    private static nint Method(nint instance, int slot) => (*(nint**)instance)[slot];
    private static void SetGuid(nint type, Guid key, Guid value) =>
        Check(((delegate* unmanaged<nint, Guid*, Guid*, int>)Method(type, 24))(type, &key, &value));

    private static void Release(ref nint instance)
    {
        if (instance != 0) ((delegate* unmanaged<nint, uint>)Method(instance, 2))(instance);
        instance = 0;
    }

    private static void Check(int hr)
    {
        if (hr < 0) throw new InvalidDataException($"Media Foundation video texture failed (0x{hr:X8}).");
    }

    [LibraryImport("ole32.dll")] private static partial int CoInitializeEx(nint reserved, uint flags);
    [LibraryImport("ole32.dll")] private static partial void CoUninitialize();
    [LibraryImport("shlwapi.dll")] private static partial nint SHCreateMemStream(byte* source, uint size);
    [LibraryImport("mfplat.dll")] private static partial int MFStartup(uint version, uint flags);
    [LibraryImport("mfplat.dll")] private static partial int MFShutdown();
    [LibraryImport("mfplat.dll")] private static partial int MFCreateAttributes(nint* attributes, uint size);
    [LibraryImport("mfplat.dll")] private static partial int MFCreateMediaType(nint* mediaType);
    [LibraryImport("mfplat.dll")] private static partial int MFCreateMFByteStreamOnStream(nint source, nint* stream);
    [LibraryImport("mfreadwrite.dll")] private static partial int MFCreateSourceReaderFromByteStream(nint stream,
        nint attributes, nint* reader);
}
