using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinExSpectrumTest.Service;

internal static unsafe partial class WallpaperGlyphs
{
    internal const int WideWidth = CellWidth * 2, WideHeight = CellHeight;
    internal const int MaxCluster = 16;
    internal const int UploadPitch = 256, BatchSize = 16, StagingBytes = BatchSize * UploadPitch * WideHeight;

    // A fixed key covers combining marks, surrogate pairs and common emoji
    // sequences. NUL is not a valid text unit in the scene protocol.
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Key(ulong A, ulong B, ulong C, ulong D)
    {
        internal static Key Create(ReadOnlySpan<char> value)
        {
            Span<char> padded = stackalloc char[MaxCluster];
            padded.Clear();
            value.CopyTo(padded);
            return MemoryMarshal.Read<Key>(MemoryMarshal.AsBytes(padded));
        }
    }

    // Single producer (render thread) and single consumer (font thread).
    // A slot stays owned until its pixels have been copied into the GPU
    // staging buffer. No D3D resource or pointer crosses the thread boundary.
    internal sealed class Rasterizer : IDisposable
    {
        private const int Queue = 64, Area = WideWidth * WideHeight;
        private readonly int[] _slots = new int[Queue];
        private readonly Key[] _keys = new Key[Queue];
        private readonly byte[] _coverage = new byte[Queue * Area];
        private readonly AutoResetEvent _wake = new(false);
        private uint _submitted, _completed, _consumed;
        private volatile bool _stop, _failed;
        private static int _active;
        internal static int Active => Volatile.Read(ref _active);
        internal bool Failed => _failed;
        internal bool Stopped => _stop || _failed;
        internal bool CanRequest => !Stopped && _submitted - _consumed < Queue;
        internal LiveRuns Runs { get; }
        internal void Wake() => _wake.Set();

        internal Rasterizer()
        {
            Runs = new(this);
            Interlocked.Increment(ref _active);
            try { new Thread(Run) { Name = "Wallpaper glyphs", IsBackground = true }.Start(); }
            catch
            {
                Interlocked.Decrement(ref _active);
                _wake.Dispose();
                throw;
            }
        }

        internal bool Request(Key key, int slot)
        {
            if (!CanRequest) return false;
            uint i = _submitted % Queue;
            _keys[i] = key;
            _slots[i] = slot;
            Volatile.Write(ref _submitted, _submitted + 1);
            _wake.Set();
            return true;
        }

        internal bool TryCopy(Span<byte> staging, int pitch, out int slot)
        {
            slot = -1;
            if (_consumed == Volatile.Read(ref _completed)) return false;
            int i = (int)(_consumed % Queue);
            var pixels = _coverage.AsSpan(i * Area, Area);
            for (int row = 0; row < WideHeight; row++)
                pixels.Slice(row * WideWidth, WideWidth).CopyTo(staging[(row * pitch)..]);
            slot = _slots[i];
            _consumed++;
            return true;
        }

        public void Dispose()
        {
            if (_stop) return;
            _stop = true;
            _wake.Set();
            ReleaseWake();
        }

        // Owner and worker release their event reference independently.
        private int _references = 2;
        private void ReleaseWake()
        {
            if (Interlocked.Decrement(ref _references) == 0) _wake.Dispose();
        }

        private void Run()
        {
            nint dc = 0, dib = 0, original = 0, oldBitmap = 0;
            Span<nint> fonts = stackalloc nint[3];
            fonts.Clear();
            Span<nint> shapingFonts = stackalloc nint[LiveRuns.FaceCount];
            shapingFonts.Clear();
            try
            {
                // ASCII scenes never create native font resources.
                _wake.WaitOne();
                if (_stop) return;
                dc = CreateCompatibleDC(0);
                if (dc == 0) throw new NotSupportedException();
                int* header = stackalloc int[10] { 40, WideWidth, -WideHeight, (32 << 16) | 1, 0, 0, 0, 0, 0, 0 };
                byte* bits;
                dib = CreateDIBSection(dc, header, 0, &bits, 0, 0);
                if (dib == 0 || bits == null) throw new NotSupportedException();
                oldBitmap = SelectObject(dc, dib);
                if (oldBitmap == 0 || SetBkMode(dc, 1) == 0 || SetTextColor(dc, 0xffffff) == uint.MaxValue)
                    throw new NotSupportedException();
                fonts[0] = Face("Segoe UI");
                fonts[1] = Face("Microsoft YaHei UI");
                fonts[2] = Face("Segoe UI Emoji");
                original = SelectObject(dc, fonts[0]);
                if (original == 0) throw new NotSupportedException();
                Span<char> text = stackalloc char[MaxCluster];
                int* bounds = stackalloc int[2];
                var image = new Span<byte>(bits, Area * 4);
                while (!_stop)
                {
                    if (Runs.Produce(dc, image, shapingFonts)) continue;
                    if (_completed == Volatile.Read(ref _submitted))
                    {
                        _wake.WaitOne();
                        continue;
                    }
                    int i = (int)(_completed % Queue);
                    MemoryMarshal.Write(MemoryMarshal.AsBytes(text), in _keys[i]);
                    int count = text.IndexOf('\0');
                    if (count < 0) count = MaxCluster;
                    int face = text[0] is >= '\ud83c' and <= '\ud83e' || text.Contains('\ufe0f') ? 2 :
                        WallpaperText.Advance(text[..count]) == 2 ? 1 : 0;
                    if (SelectObject(dc, fonts[face]) == 0) throw new NotSupportedException();
                    image.Clear();
                    fixed (char* chars = text)
                    {
                        if (GetTextExtentPoint32W(dc, chars, count, bounds) == 0 ||
                            TextOutW(dc, (WideWidth - bounds[0]) / 2, (WideHeight - bounds[1]) / 2, chars, count) == 0 ||
                            GdiFlush() == 0) throw new NotSupportedException();
                    }
                    var coverage = _coverage.AsSpan(i * Area, Area);
                    for (int j = 0; j < coverage.Length; j++) coverage[j] = image[4 * j];
                    Volatile.Write(ref _completed, _completed + 1);
                }
            }
            catch (Exception) { _failed = true; }
            finally
            {
                if (original != 0) SelectObject(dc, original);
                if (oldBitmap != 0) SelectObject(dc, oldBitmap);
                if (dc != 0) DeleteDC(dc);
                foreach (nint font in fonts)
                    if (font != 0) DeleteObject(font);
                foreach (nint font in shapingFonts)
                    if (font != 0) DeleteObject(font);
                if (dib != 0) DeleteObject(dib);
                ReleaseWake();
                Interlocked.Decrement(ref _active);
            }
        }

        private static nint Face(string family)
        {
            fixed (char* name = family)
            {
                nint font = CreateFontW(-66, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 4, 0, name);
                return font == 0 ? throw new NotSupportedException() : font;
            }
        }
    }
}
