using NAudio.Wave;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace WinExSpectrumTest.Service;

// One state per renderer, retained across visibility changes. A replacement
// renderer has its own clip table, session, and cursors. Only the single mixer
// worker owns decoder state. The renderer publishes the four numeric controls.
internal sealed class WallpaperSoundState
{
    internal readonly Voice[] Voices;
    private readonly Lock _gate = new();
    private readonly WallpaperScriptSession? _session;
    private AutoResetEvent? _wake;
    private long _firstSequence;
    private volatile bool _stopped;
    internal bool Enabled => Volatile.Read(ref _wake) != null;
    // Native tracks follow the mixer clock, including authored random gaps.
    // The clock freezes while this window has no active output.
    internal double Seconds { get; private set; }

    internal WallpaperSoundState(WallpaperSound[] sounds, bool hasInterpreter, WallpaperScriptSession? session = null)
    {
        _session = session;
        // Plain full-frame video uses the media host, which does not attach a
        // SceneScript interpreter. Honor authored values on this path too.
        Voices = new Voice[sounds.Length];
        for (int i = 0; i < sounds.Length; i++)
            Voices[i] = new(this, hasInterpreter ? sounds[i] : sounds[i] with { Slot = -1 });
    }

    internal void Begin(AutoResetEvent wake)
    {
        lock (_gate)
        {
            foreach (var voice in Voices) voice.Begin();
            // A previously submitted frame can finish after resume. Wait for
            // a command sampled after this handoff, even on endpoint recovery.
            _firstSequence = (_session?.Submitted ?? 0) + 1;
            Volatile.Write(ref _wake, wake);
        }
    }

    internal void End()
    {
        lock (_gate) Volatile.Write(ref _wake, null);
    }

    internal void StopInterpreter()
    {
        lock (_gate)
        {
            _stopped = true;
            _wake?.Set();
        }
    }

    internal void Publish(WallpaperScriptSession session)
    {
        if (!Enabled || _stopped) return;
        foreach (var voice in Voices)
        {
            int slot = voice.Sound.Slot;
            if (slot < 0) continue;
            var value = session.Current[slot];
            voice.Publish(session.State == WallpaperScriptStatus.Running && value.Valid
                ? new((int)value.X, (int)value.Y, value.Z, (float)value.W) : default, session.Retired);
        }
    }

    internal bool CanPlay => Array.Exists(Voices, static voice => voice.CanPlay);

    internal void Advance(double seconds) => Seconds += seconds;

    internal int IdleTimeout()
    {
        int wait = int.MaxValue;
        long now = Environment.TickCount64;
        foreach (var voice in Voices) wait = Math.Min(wait, voice.IdleTimeout(now));
        return wait == int.MaxValue ? Timeout.Infinite : wait;
    }

    internal readonly record struct Command(int Clip, int Epoch, double Seconds, float Volume);

    internal sealed class Voice(WallpaperSoundState owner, WallpaperSound sound)
    {
        internal readonly WallpaperSound Sound = sound;
        private Command _command;
        private bool _restart;
        private int _epoch, _selected = -1;
        private double _position, _playAfter;
        private bool _finished;
        private WallpaperSoundDecoder? _reader;
        private long _nextOpen;
        private bool _failed;
        internal bool CanPlay
        {
            get
            {
                if (Sound.Slot >= 0) return !owner._stopped;
                if (_finished || !Sound.AutoPlay || Sound.Mode == "") return false;
                if (Sound.VolumeTrack is not { } track) return Sound.Volume > 0;
                if (!track.StartPaused && track.Frames.Length > 1 &&
                    (track.Loop || owner.Seconds < track.Duration.TotalSeconds)) return true;
                return track.Sample(owner.Seconds) > 0;
            }
        }

        internal void Begin()
        {
            _command = default;
            _restart = false;
            _epoch = 0;
        }

        internal void Publish(Command value, long sequence = long.MaxValue)
        {
            lock (owner._gate)
            {
                if (owner._wake == null || owner._stopped || sequence < owner._firstSequence) return;
                // The latest position/gain is enough. A new play or resume
                // must also wake a mixer that has relinquished its endpoint.
                bool wake = value.Epoch != 0 && value.Volume > 0 &&
                    (_command.Epoch != value.Epoch || _command.Clip != value.Clip || _command.Volume == 0);
                _command = value;
                if (wake)
                {
                    _restart = true;
                    owner._wake.Set();
                }
            }
        }

        internal int IdleTimeout(long now)
        {
            if (!CanPlay || _finished || Sound.Slot >= 0 && _epoch == 0) return int.MaxValue;
            double retry = Math.Max(_nextOpen - now, (_playAfter - owner.Seconds) * 1000);
            return (int)Math.Clamp(Math.Ceiling(retry), 0, int.MaxValue - 1);
        }

        internal void Close()
        {
            var old = _reader;
            _reader = null;
            old?.Dispose();
        }

        internal bool Mix(Span<float> mix, Span<float> scratch, CancellationToken stop)
        {
            float gain = Sound.Volume;
            if (Sound.Slot >= 0)
            {
                Command command;
                bool restart;
                lock (owner._gate)
                {
                    command = owner._stopped ? default : _command;
                    restart = _restart;
                    _restart = false;
                }
                if (command.Epoch == 0 || command.Volume == 0)
                {
                    _epoch = 0;
                    Close();
                    return false;
                }
                if (restart || _epoch != command.Epoch || _selected != command.Clip)
                {
                    Close();
                    _epoch = command.Epoch;
                    _selected = command.Clip;
                    _position = command.Seconds;
                    _finished = false;
                }
                gain = command.Volume;
            }
            else
            {
                if (!CanPlay)
                {
                    Close();
                    return false;
                }
                if (owner.Seconds < _playAfter) return false;
                if (Sound.VolumeTrack is { } track) gain = (float)Math.Clamp(track.Sample(owner.Seconds), 0, 1);
                if (_selected < 0) _selected = Random.Shared.Next(Sound.Clips.Length);
            }
            if (_finished) return false;
            if (_reader == null)
            {
                // Bound repeated play() requests and malformed tiny loops. An
                // epoch received during the cooldown replaces the pending one.
                long now = Environment.TickCount64;
                if (now < _nextOpen) return false;
                _nextOpen = now + 50;
                _reader = new(Sound.Clips[_selected], _position, stop);
            }
            int count = _reader.Read(scratch);
            if (count == 0)
            {
                Close();
                _position = 0;
                if (Sound.Slot >= 0 || Sound.Mode == "single") _finished = true;
                else
                {
                    _selected = -1;
                    if (Sound.Mode == "random")
                        _playAfter = owner.Seconds + Sound.MinTime +
                            Random.Shared.NextDouble() * Math.Max(0, Sound.MaxTime - Sound.MinTime);
                }
                return false;
            }
            _failed = false;
            _position += (double)count / (2 * WallpaperSoundDecoder.SampleRate);
            for (int i = 0; i < count; i++)
                if (float.IsFinite(scratch[i])) mix[i] += gain * Math.Clamp(scratch[i], -1, 1);
            return true;
        }

        internal bool Fail()
        {
            _nextOpen = Environment.TickCount64 + 5000;
            bool first = !_failed;
            _failed = true;
            return first;
        }
    }
}

// UI-owned serial handoff. Cancelling revokes the current output immediately.
// The next worker waits for real decoder and endpoint teardown off the UI thread.
internal sealed class WallpaperAudioOutput(Action<Exception> report, Func<IWavePlayer>? createOutput = null)
{
    private WallpaperSoundState? _active;
    private volatile float _gain = 1;
    private CancellationTokenSource? _lifetime;
    private Task _tail = Task.CompletedTask;
    internal Task Drained => _tail;

    internal void Set(WallpaperSoundState? state, int volume = 100)
    {
        if (volume <= 0) state = null;
        if (state != null) _gain = Math.Min(volume, 100) / 100f;
        if (_active == state) return;
        _active?.End();
        _active = state;
        var previous = _lifetime;
        previous?.Cancel();
        _lifetime = state == null ? null : new();
        _tail = TransitionAsync(_tail, previous, state, _lifetime?.Token ?? default);
    }

    private async Task TransitionAsync(Task prior, CancellationTokenSource? previous, WallpaperSoundState? state,
        CancellationToken stop)
    {
        try
        {
            await prior.ConfigureAwait(false);
            previous?.Dispose();
            if (state == null || stop.IsCancellationRequested || !state.CanPlay) return;
            await Task.Factory.StartNew(() => Run(state, stop), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        }
        catch (Exception error) { Report(error); }
    }

    private void Report(Exception error)
    {
        try { report(error); }
        catch (Exception failure) { Debug.WriteLine(failure); }
    }

    private sealed class OutputBuffer(BufferedWaveProvider queue, CancellationToken stop) : IWaveProvider
    {
        public WaveFormat WaveFormat => queue.WaveFormat;

        public int Read(Span<byte> destination)
        {
            if (!stop.IsCancellationRequested) return queue.Read(destination);
            destination.Clear();
            return destination.Length;
        }
    }

    private void Run(WallpaperSoundState state, CancellationToken stop)
    {
        const int samples = WallpaperSoundDecoder.SampleRate / 100 * 2;
        var mix = new float[samples];
        var scratch = new float[samples];
        var queue = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(WallpaperSoundDecoder.SampleRate, 2),
            TimeSpan.FromMilliseconds(60)) { ReadFully = true };
        var buffer = new OutputBuffer(queue, stop);
        using var wake = new AutoResetEvent(false);
        WaitHandle[] signals = [stop.WaitHandle, wake];
        IWavePlayer? output = null;
        bool outputFailed = false;
        int idle = 0;
        long fullSince = 0;
        try
        {
            if (stop.IsCancellationRequested) return;
            state.Begin(wake);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    if (output != null && output.PlaybackState == PlaybackState.Stopped)
                        throw new InvalidOperationException("Scene audio endpoint stopped.");
                    if (queue.BufferedBytes + samples * sizeof(float) > queue.BufferLength)
                    {
                        long now = Environment.TickCount64;
                        if (fullSince == 0) fullSince = now;
                        else if (now - fullSince > 2000)
                            throw new TimeoutException("Scene audio endpoint stopped consuming samples.");
                        stop.WaitHandle.WaitOne(5);
                        continue;
                    }
                    fullSince = 0;

                    bool playing = false;
                    Array.Clear(mix);
                    foreach (var voice in state.Voices)
                    {
                        if (stop.IsCancellationRequested) return;
                        try { playing |= voice.Mix(mix, scratch, stop); }
                        catch (Exception error)
                        {
                            if (stop.IsCancellationRequested) return;
                            if (voice.Fail()) Report(error);
                            CloseVoice(voice);
                        }
                    }
                    if (stop.IsCancellationRequested) return;
                    if (!playing && output == null && queue.BufferedBytes == 0)
                    {
                        if (!state.CanPlay) return;
                        int timeout = state.IdleTimeout();
                        long start = Stopwatch.GetTimestamp();
                        WaitHandle.WaitAny(signals, timeout);
                        state.Advance(Stopwatch.GetElapsedTime(start).TotalSeconds);
                        continue;
                    }
                    if (playing) idle = 0;
                    else if (++idle >= 30)
                    {
                        CloseOutput();
                        continue;
                    }
                    // The user's window level is independent of script volume.
                    // Clamp the sum before applying it, so it also caps peaks.
                    float gain = _gain;
                    for (int i = 0; i < mix.Length; i++) mix[i] = Math.Clamp(mix[i], -1, 1) * gain;
                    queue.AddSamples(MemoryMarshal.AsBytes(mix.AsSpan()));
                    state.Advance((double)samples / (2 * WallpaperSoundDecoder.SampleRate));
                    if (output != null || queue.BufferedBytes < 4 * samples * sizeof(float)) continue;
                    output = createOutput != null ? createOutput()
                        : new WasapiPlayerBuilder().WithSharedMode().WithLatency(40).Build();
                    output.Init(buffer);
                    if (stop.IsCancellationRequested) return;
                    output.Play();
                    outputFailed = false;
                }
                catch (Exception error)
                {
                    if (!outputFailed && !stop.IsCancellationRequested) Report(error);
                    outputFailed = true;
                    CloseOutput();
                    foreach (var voice in state.Voices) CloseVoice(voice);
                    state.Begin(wake);
                    stop.WaitHandle.WaitOne(2000);
                }
            }
        }
        finally
        {
            state.End();
            CloseOutput();
            foreach (var voice in state.Voices) CloseVoice(voice);
        }

        void CloseOutput()
        {
            var current = output;
            output = null;
            try { current?.Stop(); }
            catch (Exception error) { Report(error); }
            try { current?.Dispose(); }
            catch (Exception error) { Report(error); }
            queue.ClearBuffer();
            idle = 0;
        }

        void CloseVoice(WallpaperSoundState.Voice voice)
        {
            try { voice.Close(); }
            catch (Exception error) { Report(error); }
        }
    }
}
