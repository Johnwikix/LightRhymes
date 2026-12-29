using System;
using System.IO;
using System.Threading;

namespace WinExSpectrumTest.Service;

/// <summary>
/// A single producer serves all streaming atlases in the package. Each atlas has
/// its own front and back strip, while decoding scratch is shared. The rendering
/// thread only publishes requests and swaps completed buffers.
/// </summary>
internal sealed class WallpaperTextureReader : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel[] _channels;
    private volatile Exception? _error;
    private bool _exited;

    internal sealed class Channel(WallpaperStreamPlan plan)
    {
        private WallpaperTextureReader? _owner;
        private byte[] _front = [];
        private byte[] _back = [];
        private int _active = -1, _ready = -1, _requested = -1;
        internal WallpaperStreamPlan Plan => plan;

        internal void Initialize(WallpaperTextureReader owner)
        {
            _owner = owner;
            _front = GC.AllocateUninitializedArray<byte>(plan.BufferSize);
            _back = GC.AllocateUninitializedArray<byte>(plan.BufferSize);
        }

        // The returned memory stays consumer-owned until the next request on this channel.
        internal ReadOnlySpan<byte> TryGet(int frame)
        {
            var owner = _owner!;
            if (owner._error is { } error) throw new InvalidDataException("Reading wallpaper frames failed.", error);
            int strip = plan.StripFor(frame);
            if (strip != _requested || (strip != _active && strip != 0))
            {
                if (Monitor.TryEnter(owner._gate))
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
                        Monitor.Pulse(owner._gate);
                    }
                    finally { Monitor.Exit(owner._gate); }
                }
            }
            if (strip != 0 && strip != _active) return default;
            var buffer = strip == 0 ? plan.FirstStrip : _front;
            return buffer.AsSpan(plan.Offset(frame, strip), plan.FrameBytes);
        }

        // Called under the scheduler lock. A claimed buffer cannot be swapped
        // into the renderer while the producer is writing to it.
        internal bool TryClaim(bool prefetch, out int strip, out byte[] output)
        {
            strip = prefetch ? _active + 1 : _requested;
            output = _back;
            if (prefetch != (_requested == _active) || strip <= 0 || strip >= plan.StripCount || strip == _ready)
                return false;
            _ready = -1;
            return true;
        }

        internal void Publish(int strip) => _ready = strip;
    }

    internal WallpaperTextureReader(Channel[] channels)
    {
        if (channels.Length is < 1 or > WallpaperStreamPlan.MaxStreams) throw new InvalidDataException();
        _channels = channels;
        foreach (var channel in channels) channel.Initialize(this);
        new Thread(Produce) { IsBackground = true, Name = "Wallpaper atlas" }.Start();
    }

    private void Produce()
    {
        var token = _stop.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            using var file = _channels[0].Plan.Open();
            int packedSize = 0, rawSize = 0;
            foreach (var channel in _channels)
            {
                if (!channel.Plan.Matches(file)) throw new InvalidDataException("Atlas package changed.");
                packedSize = Math.Max(packedSize, channel.Plan.PackedSize);
                rawSize = Math.Max(rawSize, channel.Plan.RawSize);
            }
            var packed = GC.AllocateUninitializedArray<byte>(packedSize);
            var raw = GC.AllocateUninitializedArray<byte>(rawSize + ushort.MaxValue);
            int next = 0;
            while (true)
            {
                Channel? selected = null;
                int strip = 0;
                byte[] output = [];
                lock (_gate)
                {
                    while (selected == null)
                    {
                        if (token.IsCancellationRequested) return;
                        // Round-robin current requests before any one-strip lookahead.
                        for (int i = 0; i < 2 * _channels.Length; i++)
                        {
                            int index = (next + i) % _channels.Length;
                            var channel = _channels[index];
                            if (!channel.TryClaim(i >= _channels.Length, out strip, out output)) continue;
                            selected = channel;
                            next = (index + 1) % _channels.Length;
                            break;
                        }
                        if (selected == null) Monitor.Wait(_gate);
                    }
                }
                selected.Plan.Decode(file, strip, packed, raw, output, token);
                lock (_gate) selected.Publish(strip);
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
        // The worker owns the file and scratch memory, never the mapped uploads.
        lock (_gate)
        {
            if (_exited) return;
            _stop.Cancel();
            Monitor.Pulse(_gate);
        }
    }
}
