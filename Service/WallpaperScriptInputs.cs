using System;
using System.Numerics;
using System.Threading;

namespace WinExSpectrumTest.Service;

// One mailbox per project. A device rebuild can create a new player while a
// callback from a previous generation is still waiting on the UI dispatcher.
internal sealed class WallpaperScriptInputs(Action<WallpaperScriptInputs> enqueue)
{
    private Binding? _current;
    private int _pending;
    internal Binding? Current => Volatile.Read(ref _current);
    internal void Acknowledge() => Volatile.Write(ref _pending, 0);

    private void Notify()
    {
        if (Interlocked.Exchange(ref _pending, 1) == 0) enqueue(this);
    }

    internal Binding Attach(WallpaperScriptPlayer? player, bool materialAudio, WallpaperSound[]? sounds = null,
        bool mediaTexture = false, bool limited = false)
    {
        var binding = new Binding(this, player?.Session,
            (player?.LocalCapabilities ?? WallpaperScriptCapabilities.None) |
            (materialAudio ? WallpaperScriptCapabilities.Audio : WallpaperScriptCapabilities.None) |
            (mediaTexture ? WallpaperScriptCapabilities.Media | WallpaperScriptCapabilities.Thumbnail : 0),
            sounds, mediaTexture, limited);
        player?.Session?.SetInputEpoch(null);
        var previous = Interlocked.Exchange(ref _current, binding);
        previous?.Dispose();
        if (player?.Session is { } session) session.Observe(binding);
        else Notify();
        return binding;
    }

    internal sealed class Access(WallpaperScriptCapabilities channels,
        Func<WallpaperMediaFrame?>? readMedia, WallpaperScriptButtons? buttons,
        Func<WallpaperArtwork?>? readArtwork = null)
    {
        // Only the identity travels with a queued frame. It cannot retain a
        // media reader, event queue, or any other window-owned resources.
        internal readonly object Epoch = new();
        internal readonly WallpaperScriptCapabilities Channels = channels;
        internal readonly Func<WallpaperMediaFrame?>? ReadMedia = readMedia;
        internal readonly Func<WallpaperArtwork?>? ReadArtwork = readArtwork;
        internal readonly WallpaperScriptButtons? Buttons = buttons;
    }

    internal sealed class Binding(WallpaperScriptInputs owner, WallpaperScriptSession? session,
        WallpaperScriptCapabilities local, WallpaperSound[]? sounds, bool mediaTexture, bool limited) : IWallpaperScriptObserver, IDisposable
    {
        private volatile Access? _access;
        private readonly Lock _gate = new();
        private bool _disposed;
        private int _limited = limited ? 1 : 0;
        internal bool Limited => Volatile.Read(ref _limited) != 0;

        // Once a fallback was observed keep it visible for this binding.
        // A device rebuild publishes a new binding and a fresh result.
        internal void ReportFallback()
        {
            if (!Limited && Interlocked.Exchange(ref _limited, 1) == 0 && owner.Current == this)
                owner.Notify();
        }
        internal WallpaperScriptCapabilities Requested =>
            local | (session?.Capabilities ?? WallpaperScriptCapabilities.None);
        internal Access? Granted => _access;
        internal bool MediaTexture { get; } = mediaTexture;
        internal WallpaperSoundState? Sound { get; } = sounds is { Length: > 0 } ? new(sounds, session != null, session) : null;

        internal void PublishSounds()
        {
            if (session != null && _access != null) Sound?.Publish(session);
        }

        internal void Grant(Access? access)
        {
            lock (_gate)
            {
                if (_disposed || owner.Current != this) return;
                session?.SetInputEpoch(access?.Epoch);
                _access = access;
            }
        }

        public void ScriptStateChanged(WallpaperScriptSession sender)
        {
            if (sender != session || owner.Current != this) return;
            if (sender.Stopped) Sound?.StopInterpreter();
            if (sender.Stopped || sender.HasLimitations) Volatile.Write(ref _limited, 1);
            owner.Notify();
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                Sound?.StopInterpreter();
                session?.SetInputEpoch(null);
                session?.Observe(null);
                _access = null;
            }
            if (Interlocked.CompareExchange(ref owner._current, null, this) == this)
                owner.Notify();
        }
    }
}

internal sealed class WallpaperScriptButtons
{
    private readonly (bool Down, Vector2 Position)[] _edges = new (bool, Vector2)[16];
    private int _head, _count;
    private bool _published, _consumed;
    private volatile bool _pending;
    private volatile bool _enabled;
    internal bool Enabled => _enabled;

    // One UI producer. A quick press and release can both arrive between frames.
    internal void Publish(bool down, Vector2 position)
    {
        lock (_edges)
        {
            if (!_enabled || _published == down) return;
            if (_count == _edges.Length)
            {
                // Never fabricate a click from unmatched edges after a long stall.
                ResetLocked();
                if (!down) return;
            }
            _published = down;
            _edges[(_head + _count) % _edges.Length] = (down, position);
            _count++;
            _pending = true;
        }
    }

    internal void SetActive(bool active)
    {
        lock (_edges)
        {
            _enabled = active;
            if (!active) ResetLocked();
        }
    }

    private void ResetLocked()
    {
        _head = 0;
        _count = _consumed ? 1 : 0;
        _published = false;
        _edges[0] = (false, new(float.NaN));
        _pending = _consumed;
    }

    // One render consumer. An invalid release position cancels a press without
    // firing cursorClick. Idle frames take no lock and keep following the pointer.
    internal bool Sample(out Vector2? position)
    {
        position = null;
        if (_pending)
        {
            lock (_edges)
            {
                if (_count > 0)
                {
                    (_consumed, position) = _edges[_head];
                    _head = (_head + 1) % _edges.Length;
                    _count--;
                    _pending = _count != 0;
                }
            }
        }
        return _consumed;
    }
}
