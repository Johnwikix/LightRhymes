using System;
using System.IO;
using System.Threading;

namespace WinExSpectrumTest.Service;

// The render thread posts one latest presentation time and never waits for
// decoding. The worker owns the reader and buffers until it hands off a frame.
internal sealed class WallpaperVideoReader : IDisposable
{
    // Reserved by Host.js for stop and the end of non-looping playback.
    // Unlike a loop through zero, these commands supersede in-flight work.
    internal const int Stopped = 1 << 24;
    private readonly object _gate = new();
    private readonly WallpaperVideo _source;
    private readonly long _duration;
    private byte[] _front = [], _back = [];
    private bool _stopping, _waiting, _ready;
    private long _requested = -1, _decoding = -1;
    private long _lastTarget = -1;
    private bool _exactPending;
    private volatile Exception? _failure;
    private volatile bool _exited;
    internal Exception? Failure => _failure;
    internal bool Exited => _exited;
    internal long Presented { get; private set; } = -1;
    internal bool Current { get; private set; }
    private long _readyTime, _readyStart, _readyEnd;

    internal WallpaperVideoReader(WallpaperVideo source)
    {
        _source = source;
        // tkhd/elst can round a fraction of a millisecond up. Source Reader
        // seeks in the media timeline, whose last valid instant is earlier.
        _duration = Math.Min(source.MediaTicks, (long)Math.Round(source.Duration * TimeSpan.TicksPerSecond));
        new Thread(Produce) { IsBackground = true, Name = "Wallpaper video" }.Start();
    }

    // The returned memory is stable until the next successful swap on this
    // render thread, including while the next frame is being decoded.
    internal ReadOnlySpan<byte> Request(double seconds, int epoch)
    {
        if (_exited) return default;
        // Render-thread state survives a failed TryEnter. If a target is
        // held while the worker owns the gate, its retry is already exact.
        long ticks = Math.Clamp((long)Math.Round(seconds * TimeSpan.TicksPerSecond), 0, _duration - 1);
        _exactPending |= ticks == _lastTarget || epoch == Stopped;
        _lastTarget = ticks;
        if (!Monitor.TryEnter(_gate)) return default;
        try
        {
            if (_stopping) return default;
            bool moving = ticks != _requested;
            bool exact = _exactPending;
            _exactPending = false;
            // A held target supersedes older work even if playback resumes
            // before its native read returns. Keep an exact read in progress.
            if (exact && _decoding != ticks) _decoding = -1;
            _requested = ticks;
            if (_waiting && (moving || _ready)) Monitor.Pulse(_gate);
            if (!_ready) return default;
            _ready = false;
            // A two-sample loop can reverse direction on every call. The
            // sole producer must hand off its completed frame before it can
            // decode the latest target. This preserves submission order even
            // when loops or scripted seeks outpace decoding. Once stationary,
            // only a sample covering the requested interval can replace it.
            if (exact && !Covers(ticks))
            {
                _readyEnd = 0;
                return default;
            }
            (_front, _back) = (_back, _front);
            Presented = _readyTime;
            Current = true;
            return _front;
        }
        finally { Monitor.Exit(_gate); }
    }

    private bool Covers(long ticks) => ticks >= _readyStart && ticks < _readyEnd;

    // Called with _gate held. Only pulse an actual waiter so a first request
    // racing startup never allocates monitor wait state on the render thread.
    private void WaitForRequest()
    {
        _waiting = true;
        Monitor.Wait(_gate);
        _waiting = false;
    }

    private void Produce()
    {
        try
        {
            // A hidden layer or uninstantiated template needs no decoder.
            lock (_gate)
            {
                while (!_stopping && _requested < 0) WaitForRequest();
                if (_stopping) return;
            }
            using var decoder = new WallpaperVideoDecoder(_source);
            if (!decoder.Advance()) throw new InvalidDataException("Missing initial video frame.");
            long origin = decoder.Time;
            int size = _source.Width * _source.Height * 4;
            _front = GC.AllocateUninitializedArray<byte>(size);
            _back = GC.AllocateUninitializedArray<byte>(size);

            while (true)
            {
                long ticks;
                lock (_gate)
                {
                    while (!_stopping && (_ready || Covers(_requested)))
                        WaitForRequest();
                    if (_stopping) return;
                    _decoding = ticks = _requested;
                }

                // Source Reader timestamps can start after the composition
                // delay of B frames. Seek in stream units and compare PTS
                // (including variable sample durations) in scene units.
                if (ticks < decoder.Time - origin || ticks > decoder.End - origin + TimeSpan.TicksPerSecond / 2)
                {
                    decoder.Seek(ticks);
                    if (!decoder.Advance()) throw new InvalidDataException("Video seek failed.");
                }
                int steps = 0;
                while (ticks >= decoder.End - origin && decoder.End - origin + 100 < _duration)
                {
                    lock (_gate)
                    {
                        if (_stopping) return;
                        if (_decoding != ticks) break;
                    }
                    if (++steps > Math.Min(_source.Frames, 600) || !decoder.Advance())
                        throw new InvalidDataException("Truncated video timeline.");
                }
                lock (_gate)
                {
                    if (_stopping) return;
                    if (_decoding != ticks) continue;
                }
                decoder.CopyTo(_back);
                lock (_gate)
                {
                    if (_stopping) return;
                    if (_decoding != ticks) continue;
                    _decoding = -1;
                    _readyTime = decoder.Time - origin;
                    // Independent MF timestamp rounding can leave a small
                    // gap between one sample's end and the next sample's PTS.
                    _readyStart = Math.Min(ticks, _readyTime);
                    _readyEnd = decoder.End - origin;
                    if (_readyEnd + 100 >= _duration) _readyEnd = _duration;
                    _ready = true;
                }
            }
        }
        catch (Exception error)
        {
            _failure = error;
            AppLog.Caught(error);
        }
        finally { _exited = true; }
    }

    public void Dispose()
    {
        // No decoder thread touches the device. It can finish an in-flight
        // native read and release COM independently of UI and GPU teardown.
        lock (_gate)
        {
            _stopping = true;
            if (_waiting) Monitor.Pulse(_gate);
        }
    }
}
