using System;
using System.IO;
using System.Threading;

namespace WinExSpectrumTest.Service;

/// <summary>
/// One producer and one render-thread consumer. Neither file access nor decompression runs
/// on the render thread. Without a fresh request the producer stops after one strip of lookahead.
/// </summary>
internal sealed class WallpaperTextureReader : IDisposable
{
    private readonly WallpaperStreamPlan _plan;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _worker;
    private volatile Exception? _error;
    private byte[] _front = [];
    private byte[] _back = [];
    private int _active = -1, _ready = -1, _requested = -1;
    private bool _exited;

    internal WallpaperTextureReader(WallpaperStreamPlan plan)
    {
        _plan = plan;
        _worker = new Thread(Produce) { IsBackground = true, Name = "Wallpaper atlas" };
        _worker.Start();
    }

    // The returned span remains owned by this reader until the next call on the same thread.
    internal ReadOnlySpan<byte> TryGet(int frame)
    {
        if (_error is { } error) throw new InvalidDataException("Reading wallpaper frames failed.", error);
        int strip = _plan.StripFor(frame);
        if (strip != _requested || (strip != _active && strip != 0))
        {
            if (Monitor.TryEnter(_gate))
            {
                try
                {
                    _requested = strip;
                    if (strip == 0) _active = 0;
                    else if (_ready == strip)
                    {
                        (_front, _back) = (_back, _front);
                        _active = strip;
                        _ready = -1;
                    }
                    Monitor.Pulse(_gate);
                }
                finally { Monitor.Exit(_gate); }
            }
        }
        if (strip != 0 && strip != _active) return default;
        var buffer = strip == 0 ? _plan.FirstStrip : _front;
        return buffer.AsSpan(_plan.Offset(frame, strip), _plan.FrameBytes);
    }

    private void Produce()
    {
        var token = _stop.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            using var file = _plan.Open();
            token.ThrowIfCancellationRequested();
            var packed = GC.AllocateUninitializedArray<byte>(_plan.PackedSize);
            var raw = GC.AllocateUninitializedArray<byte>(_plan.RawSize + ushort.MaxValue);
            token.ThrowIfCancellationRequested();
            var front = GC.AllocateUninitializedArray<byte>(_plan.BufferSize);
            _back = GC.AllocateUninitializedArray<byte>(_plan.BufferSize);
            lock (_gate) _front = front;
            while (true)
            {
                int index;
                lock (_gate)
                {
                    while (true)
                    {
                        if (token.IsCancellationRequested) return;
                        index = _requested != _active ? _requested : _active + 1;
                        if (index > 0 && index < _plan.StripCount && index != _ready) break;
                        Monitor.Wait(_gate);
                    }
                    _ready = -1;
                }
                _plan.Decode(file, index, packed, raw, _back, token);
                lock (_gate) _ready = index;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { _error = error; }
        finally
        {
            lock (_gate)
            {
                _exited = true;
                _stop.Dispose();
            }
        }
    }

    public void Dispose()
    {
        // Only the producer owns the file handle. It never accesses D3D resources and can
        // finish a pending file read independently during an effect change or shutdown.
        lock (_gate)
        {
            if (_exited) return;
            _stop.Cancel();
            Monitor.Pulse(_gate);
        }
    }
}
