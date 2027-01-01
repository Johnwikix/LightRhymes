using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Native = WinExSpectrumTest.Service.WallpaperDialectCompiler.Native;

namespace WinExSpectrumTest.Service;

internal enum WallpaperScriptStatus { Local, Queued, Starting, Running, Unavailable, Invalid, Timeout, Exited, Stopped, Overflow }

[Flags]
internal enum WallpaperScriptCapabilities
{
    None, Media = 1, Thumbnail = 2, Button = 4, Audio = 8, Cursor = 16, Metadata = 32
}

// A notification only invalidates a subscription snapshot. Queue any UI work
// asynchronously and re-check the current scene identity when it executes.
internal interface IWallpaperScriptObserver
{
    void ScriptStateChanged(WallpaperScriptSession session);
}

[Flags]
internal enum WallpaperScriptGaps
{
    None, Api = 1, Animation = 2, Button = 4, Media = 8, Thumbnail = 16,
    Glyphs = 32, VolatileStorage = 64, HostOnly = 128, Topology = 256,
    MutedSound = 512, UnavailableSound = 1024, Compatibility = 2048,
    StorageQuota = 4096 // Host-only, outside the worker's 12-bit status.
}

[Flags]
internal enum WallpaperModuleState
{
    None, Loaded = 1, Init = 2, Update = 4, Apply = 8, Event = 16, Written = 32,
    LoadError = 64, CallbackError = 128, TargetError = 256, UnsupportedText = 512
}

[Flags]
internal enum WallpaperScriptAdaptation
{
    None, IdentityScale = 1, VisibleGroup = 2, OriginCallback = 4, SpriteEvents = 8
}

internal enum WallpaperModuleFailure
{
    None, Topology, Animation, Rig, Media, Timer, Denied, Numeric, Audio, Reference,
    Syntax, Range, MissingObject, Type, Other, TextureAnimation, AnimationLayer, LayerLookup,
    MaterialLookup, Playback, Vector, Properties, Shared, Engine, UnavailableTemplate
}

// Exactly one producer (renderer) and one consumer (IPC thread). Only the producer
// retires replies. A frame is never recycled until the consumer publishes a reply.
// The interpreter sees private copies of data, never either host's backing memory.
internal sealed class WallpaperScriptSession
{
    internal const int MaximumBindings = 1024, PayloadLimit = (4 << 20) - 65;
    private const int FrameOffset = 4 << 20, StorageOffset = 5 << 20;
    private const int Capacity = StorageOffset + 2 * WallpaperScriptStorage.Limit;
    private const int QueueLength = 8, ReservedEvents = 5;
    private static int _generation;
    private const int Limit = 8;
    private static readonly Lock Gate = new();
    private static readonly HashSet<WallpaperScriptSession> Running = [];
    private static readonly LinkedList<WallpaperScriptSession> Pending = [];
    private static TaskCompletionSource? _drained;
    private LinkedListNode<WallpaperScriptSession>? _queued;

    private sealed class Frame(int size, WallpaperTopology? topology, int bones, int characters)
    {
        internal readonly double[] Input = new double[2048 + 3 * size + 12 * bones + 3 * (topology?.Limit ?? 0)];
        internal object? InputEpoch;
        internal readonly WallpaperScript.Value[] Values = new WallpaperScript.Value[size];
        internal char[] Characters = characters == 0 ? [] : new char[characters];
        internal readonly WallpaperTopology.Snapshot? Layout = topology == null ? null : new(topology);
    }

    private readonly AutoResetEvent _wake = new(false);
    private readonly WallpaperScript[] _programs;
    private readonly Frame[] _frames = new Frame[QueueLength];
    private readonly int _boneCount;
    private readonly Matrix4x4[] _model;
    private readonly uint _id;
    private long _submitted, _completed, _retired;
    private volatile bool _stopping, _stopped, _overflow;
    private volatile WallpaperScriptStatus _state = WallpaperScriptStatus.Starting;
    private volatile WallpaperScriptCapabilities _capabilities;
    private readonly Lock _delivery = new();
    private volatile object? _inputEpoch;
    private bool _resetButton;
    private volatile WeakReference<IWallpaperScriptObserver>? _observer;
    private double _skippedDelta;
    private bool? _lastButton;
    private bool _inside;
    private WallpaperMediaFrame? _lastMedia;
    private string? _language;
    internal readonly WallpaperScript.Value[] Current;
    private char[] _currentCharacters;
    internal readonly WallpaperModuleState[] Modules;
    internal readonly WallpaperScriptAdaptation[] Adaptations;
    internal readonly WallpaperModuleFailure[] Failures;
    internal readonly ushort[] ErrorLines;
    private readonly WallpaperTopology.Snapshot? _topology;
    internal WallpaperTopology.Snapshot? Topology => _retired == 0 ? null : _topology;
    internal int OrderOf(int id, int fallback) => Topology is { } layout &&
        _programs[0].Topology!.Indices.TryGetValue(id, out int index) ? layout.Order[index] : fallback;
    internal WallpaperScriptStatus State => _overflow ? WallpaperScriptStatus.Overflow : _state;
    internal WallpaperScriptCapabilities Capabilities =>
        !_stopping && State == WallpaperScriptStatus.Running ? _capabilities : WallpaperScriptCapabilities.None;
    internal long Submitted => Volatile.Read(ref _submitted);
    // Only the renderer reads the sequence associated with Current.
    internal long Retired => _retired;
    // Coalescible edits must never consume slots reserved for pointer and media transitions.
    internal bool CanSendProperties => !_stopping && _state != WallpaperScriptStatus.Queued &&
        _submitted - _retired < QueueLength - ReservedEvents;
    internal long Completed => Volatile.Read(ref _completed);
    internal int Errors { get; private set; }
    internal int FirstError { get; private set; }
    internal int FirstStage { get; private set; }
    internal int NativeError { get; private set; }
    internal int InvalidSlot { get; private set; } = -1;
    internal WallpaperScriptGaps Gaps { get; private set; }
    internal bool HasLimitations { get; private set; }
    internal long Skipped { get; private set; }
    internal bool Stopped => _stopped;
    internal static int Active { get { lock (Gate) return Running.Count; } }
    internal static int Waiting { get { lock (Gate) return Pending.Count; } }

    internal void Observe(IWallpaperScriptObserver? observer)
    {
        _observer = observer == null ? null : new(observer);
        if (observer != null) Notify();
    }

    // Unbound players accept synthetic frames. Once attached, only the exact
    // current grant is valid. Revocation cannot match a frame with no grant.
    internal void SetInputEpoch(object? epoch)
    {
        lock (_delivery)
        {
            _inputEpoch = epoch ?? this;
            _resetButton = true;
        }
    }

    private void Notify()
    {
        if (_observer is not { } reference || !reference.TryGetTarget(out var observer)) return;
        try { observer.ScriptStateChanged(this); }
        catch (Exception error) { Debug.WriteLine(error); }
    }

    internal WallpaperScriptSession(WallpaperScript[] programs)
    {
        _programs = programs;
        Current = new WallpaperScript.Value[programs.Length];
        Modules = new WallpaperModuleState[programs.Length];
        Adaptations = new WallpaperScriptAdaptation[programs.Length];
        Failures = new WallpaperModuleFailure[programs.Length];
        ErrorLines = new ushort[programs.Length];
        Array.Fill(Current, WallpaperScript.Value.Invalid);
        var topology = programs[0].Topology;
        if (topology != null) _topology = new(topology);
        int largest = 0;
        foreach (var skin in programs[0].PoseSources)
        {
            int count = skin.Rig.Bones.Length;
            _boneCount += count;
            largest = Math.Max(largest, count);
        }
        if (_boneCount > 2048) throw new InvalidDataException();
        _model = largest == 0 ? [] : new Matrix4x4[largest];
        int slots = 0;
        foreach (var script in programs)
            if (script.Field == WallpaperField.Text) slots++;
        if (topology != null && (slots != 0 || topology.HasText)) slots += topology.Limit;
        _currentCharacters = slots == 0 ? [] : new char[slots * WallpaperScript.Value.WireLimit];
        for (int i = 0; i < _frames.Length; i++)
            _frames[i] = new(programs.Length, topology, _boneCount, _currentCharacters.Length);
        do { _id = unchecked((uint)Interlocked.Increment(ref _generation)); } while (_id == 0);
        lock (Gate)
        {
            if (_drained != null)
            {
                Retire();
                return;
            }
            if (Running.Count >= Limit)
            {
                _state = WallpaperScriptStatus.Queued;
                _queued = Pending.AddLast(this);
                return;
            }
            Running.Add(this);
        }
        StartWorker();
    }

    private void StartWorker()
    {
        try
        {
            var thread = new Thread(Run) { Name = "SceneScript IPC", IsBackground = true };
            thread.Start();
        }
        catch (Exception ex)
        {
            NativeError = ex.HResult;
            _state = WallpaperScriptStatus.Unavailable;
            Finish();
        }
    }

    internal void ApplyCompleted()
    {
        long last = Completed;
        if (last == _retired) return;
        var frame = _frames[(last - 1) % QueueLength];
        frame.Values.AsSpan().CopyTo(Current);
        if (frame.Layout != null) _topology!.CopyFrom(frame.Layout);
        // Retiring permits immediate reuse by the worker. Keep ownership of
        // all characters referenced by Current and the published topology.
        (_currentCharacters, frame.Characters) = (frame.Characters, _currentCharacters);
        _retired = last;
    }

    internal void Submit(WallpaperScriptPlayer player, in WallpaperScriptFrame frame)
    {
        if (_stopping) return;
        // The scene hasn't started while queued. Do not replay stale clicks or
        // media after admission. Its first live frame supplies the initial state.
        if (_state == WallpaperScriptStatus.Queued)
        {
            Skipped++;
            return;
        }
        long next = _submitted;
        var grants = ReferenceEquals(_inputEpoch, frame.InputEpoch) ? Capabilities : WallpaperScriptCapabilities.None;
        if (frame.Granted is { } accepted) grants &= accepted;
        var button = (grants & WallpaperScriptCapabilities.Button) != 0 ? frame.LeftButton : null;
        var snapshot = (grants & WallpaperScriptCapabilities.Media) != 0 ? frame.Media : null;
        bool pointer = (grants & WallpaperScriptCapabilities.Cursor) != 0;
        bool languageChange = frame.Language is { Length: > 0 and <= 16 } && _language != frame.Language;
        bool transition = languageChange || !frame.Changes.IsEmpty || _lastButton != button || _inside != (pointer && frame.Inside) ||
            (!ReferenceEquals(_lastMedia, snapshot) && (_lastMedia?.State != snapshot?.State ||
                _lastMedia?.Title != snapshot?.Title || _lastMedia?.Artist != snapshot?.Artist ||
                _lastMedia?.Album != snapshot?.Album || _lastMedia?.ThumbnailRevision != snapshot?.ThumbnailRevision));
        if (next - _retired >= (transition ? QueueLength : QueueLength - ReservedEvents))
        {
            // Coalesce time-only frames. Do not silently lose discrete transitions.
            if (transition)
            {
                _overflow = true;
                Stop();
            }
            _skippedDelta += frame.Delta;
            Skipped++;
            return;
        }
        _lastButton = button;
        _inside = pointer && frame.Inside;
        _lastMedia = snapshot;
        var slot = _frames[next % QueueLength];
        slot.InputEpoch = frame.InputEpoch;
        var input = slot.Input;
        input.AsSpan().Clear();
        input[0] = frame.Seconds;
        input[1] = frame.Delta + _skippedDelta;
        _skippedDelta = 0;
        input[2] = (frame.Local.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond;
        input[3] = frame.Local.TimeOfDay.TotalDays;
        input[4] = frame.Canvas.X;
        input[5] = frame.Canvas.Y;
        input[6] = frame.Screen.X;
        input[7] = frame.Screen.Y;
        input[8] = pointer ? frame.Cursor.X : 0;
        input[9] = pointer ? frame.Cursor.Y : 0;
        // Two reserved v5 words after the audio bands. Clip coordinates are
        // local to the render target, independent of scene pan and zoom.
        if (pointer && (frame.Inside || frame.CursorClip != default) &&
            float.IsFinite(frame.CursorClip.X) && float.IsFinite(frame.CursorClip.Y))
        {
            input[992] = Math.Clamp((1 + frame.CursorClip.X) * .5f, 0, 1) * frame.Screen.X;
            input[993] = Math.Clamp((1 - frame.CursorClip.Y) * .5f, 0, 1) * frame.Screen.Y;
        }
        input[10] = _inside ? 1 : 0;
        input[11] = button is { } left ? left ? 1 : 0 : -1;
        input[12] = snapshot == null ? 0 : 1;
        input[19] = (int)grants;
        if (!WriteChanges(input, frame.Changes))
        {
            _overflow = true;
            Stop();
            return;
        }
        if (languageChange) _language = frame.Language;
        WriteText(input, 1015, _language ?? "");
        if (snapshot is { } media)
        {
            input[13] = Math.Clamp(media.State, 0, 2);
            double position = media.At(Stopwatch.GetTimestamp());
            input[14] = double.IsFinite(position) ? Math.Clamp(position, 0, 1e9) : 0;
            input[15] = double.IsFinite(media.Duration) ? Math.Clamp(media.Duration, 0, 1e9) : 0;
            if ((grants & WallpaperScriptCapabilities.Thumbnail) != 0)
                input[16] = media.ThumbnailRevision;
            if ((grants & WallpaperScriptCapabilities.Thumbnail) != 0 && media.Palette is { } palette)
            {
                input[17] = 1;
                Color(input, 1000, palette.Primary);
                Color(input, 1003, palette.Secondary);
                Color(input, 1006, palette.Tertiary);
                Color(input, 1009, palette.Text);
                Color(input, 1012, palette.HighContrast);
            }
            if ((grants & WallpaperScriptCapabilities.Metadata) != 0)
            {
                WriteText(input, 20, media.Title);
                WriteText(input, 276, media.Artist);
                WriteText(input, 532, media.Album);
            }
        }
        if ((grants & WallpaperScriptCapabilities.Audio) != 0)
            for (int i = 0; i < 64; i++)
            {
                input[800 + i] = frame.Average(64, i);
                input[864 + i] = frame.LeftBand(64, i);
                input[928 + i] = frame.RightBand(64, i);
            }
        for (int i = 0; pointer && i < _programs.Length; i++)
        {
            if (_programs[i].HitRegion is not { } region) continue;
            int offset = 2048 + 3 * i;
            input[offset] = region.TryProject(player, frame, out var uv) ? 1 : 0;
            input[offset + 1] = uv.X;
            input[offset + 2] = uv.Y;
        }
        if (_boneCount != 0) CapturePose(player, frame.PoseSeconds, input.AsSpan(2048 + 3 * _programs.Length));
        // v7 appends (signed instance token, u, v) after the pose data.
        // Replies may be several simulation steps ahead of the displayed
        // snapshot. A recycled order index must never inherit a press.
        if (pointer && _programs[0].Topology is { Regions: { } regions, Limit: > 0 } topology)
        {
            int offset = input.Length - 3 * topology.Limit;
            foreach (ref readonly var layer in player.DynamicLayers)
            {
                if (regions[layer.Template] is not { } region) continue;
                bool hit = region.TryProject(player, frame, layer, out var uv);
                input[offset++] = hit ? layer.Token : -layer.Token;
                input[offset++] = uv.X;
                input[offset++] = uv.Y;
            }
        }
        Volatile.Write(ref _submitted, next + 1);
        Signal();
    }

    private void CapturePose(WallpaperScriptPlayer player, double seconds, Span<double> target)
    {
        foreach (var skin in _programs[0].PoseSources)
        {
            for (int i = 0; i < skin.Rig.Bones.Length; i++)
            {
                var local = skin.SampleBone(i, player, seconds, _model);
                Store(target, local);
                Store(target[6..], WallpaperSkin.Project(_model[i]));
                target = target[12..];
            }
        }

        static void Store(Span<double> data, Matrix3x2 matrix)
        {
            data[0] = matrix.M11;
            data[1] = matrix.M12;
            data[2] = matrix.M21;
            data[3] = matrix.M22;
            data[4] = matrix.M31;
            data[5] = matrix.M32;
        }
    }

    // The otherwise reserved part of a frame holds eight typed deltas. All
    // are sent in order or none are published. No render-thread JSON or IPC.
    private bool WriteChanges(double[] input, ReadOnlySpan<WallpaperUserProperty> changes)
    {
        input[18] = changes.Length;
        if (changes.IsEmpty) return true;
        if (changes.Length > 8 || _programs[0].PropertyIndices is not { } indices) return false;
        for (int i = 0; i < changes.Length; i++)
        {
            ref readonly var change = ref changes[i];
            if (change.Name == null || !indices.TryGetValue(change.Name, out int key)) return false;
            int offset = 1040 + 126 * i;
            input[offset] = key;
            if (change.Text != null)
            {
                if (change.Text.Length > 123) return false;
                input[offset + 1] = -1;
                WriteText(input, offset + 2, change.Text);
            }
            else
            {
                if (!change.Value.Valid || change.Value.Size is not (1 or 3)) return false;
                input[offset + 1] = change.Value.Size;
                for (int k = 0; k < change.Value.Size; k++) input[offset + 2 + k] = change.Value.At(k);
            }
        }
        return true;
    }

    private static void WriteText(double[] frame, int offset, string text)
    {
        int length = Math.Min(255, text.Length);
        if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        frame[offset] = length;
        for (int i = 0; i < length; i++) frame[offset + 1 + i] = text[i];
    }

    private static void Color(double[] frame, int offset, Vector3 value)
    {
        for (int i = 0; i < 3; i++)
            frame[offset + i] = float.IsFinite(value[i]) ? Math.Clamp(value[i], 0, 1) : 0;
    }

    private void PrepareDelivery(Frame frame)
    {
        var input = frame.Input.AsSpan();
        var allowed = ReferenceEquals(frame.InputEpoch, _inputEpoch)
            ? (WallpaperScriptCapabilities)(int)input[19] & Capabilities : WallpaperScriptCapabilities.None;
        input[19] = (int)allowed;
        if ((allowed & WallpaperScriptCapabilities.Button) == 0) input[11] = -1;
        if ((allowed & WallpaperScriptCapabilities.Cursor) == 0)
        {
            input[8..11].Clear();
            input[992..994].Clear();
            input.Slice(2048, 3 * _programs.Length).Clear();
            input[(2048 + 3 * _programs.Length + 12 * _boneCount)..].Clear();
        }
        if ((allowed & WallpaperScriptCapabilities.Media) == 0) input[12..18].Clear();
        if ((allowed & WallpaperScriptCapabilities.Metadata) == 0) input[20..788].Clear();
        if ((allowed & WallpaperScriptCapabilities.Thumbnail) == 0)
        {
            input[16..18].Clear();
            input[1000..1015].Clear();
        }
        if ((allowed & WallpaperScriptCapabilities.Audio) == 0) input[800..992].Clear();

        // The first reserved word after the language resets the old gesture
        // before the worker processes a possible new press in this same frame.
        input[1032] = _resetButton ? 1 : 0;
        _resetButton = false;
    }

    private void Signal()
    {
        try { _wake.Set(); }
        catch (ObjectDisposedException) when (_stopping) { }
    }

    internal void Stop()
    {
        lock (Gate)
        {
            if (_stopping) return;
            if (_queued != null)
            {
                Pending.Remove(_queued);
                Retire();
            }
            else
            {
                _stopping = true;
                Signal();
            }
        }
        Notify();
    }

    // Called after window shutdown. The gate protects only ownership changes.
    // Process waits and all profile IO run outside it on the worker threads.
    internal static Task StopAsync()
    {
        WallpaperScriptSession[] waiting;
        lock (Gate)
        {
            if (_drained != null) return _drained.Task;
            _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting = [.. Pending];
            foreach (var session in waiting) session.Retire();
            Pending.Clear();
            foreach (var session in Running)
            {
                session._stopping = true;
                session.Signal();
            }
            if (Running.Count == 0) _drained.TrySetResult();
        }
        foreach (var session in waiting) session.Notify();
        return _drained.Task;
    }

    private void Retire()
    {
        _stopping = true;
        _queued = null;
        if (_state is WallpaperScriptStatus.Queued or WallpaperScriptStatus.Starting or WallpaperScriptStatus.Running)
            _state = WallpaperScriptStatus.Stopped;
        _wake.Dispose();
        _stopped = true;
    }

    private void Finish()
    {
        WallpaperScriptSession? next = null;
        lock (Gate)
        {
            Retire();
            Running.Remove(this);
            if (Pending.First is { } first)
            {
                Pending.RemoveFirst();
                next = first.Value;
                next._queued = null;
                next._state = WallpaperScriptStatus.Starting;
                Running.Add(next);
            }
            if (Running.Count == 0) _drained?.TrySetResult();
        }
        next?.StartWorker();
        Notify();
    }

    private void Run()
    {
        try
        {
            if (_stopping) return;
            using var manifest = typeof(WallpaperScriptSession).Assembly.GetManifestResourceStream(
                "Spectrum.SceneWorker.Integrity") ?? throw new NotSupportedException();
            using var hashes = new StreamReader(manifest);
            string directory = Path.Combine(AppContext.BaseDirectory, "SceneScript");
            string exe = Path.Combine(directory, "WallpaperSceneWorker.exe");
            if (((File.GetAttributes(directory) | File.GetAttributes(exe)) & FileAttributes.ReparsePoint) != 0)
                throw new NotSupportedException();
            using var binary = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (binary.Length > 16 << 20 || !string.Equals(Convert.ToHexString(SHA256.HashData(binary)),
                hashes.ReadLine(), StringComparison.OrdinalIgnoreCase)) throw new NotSupportedException();
            while (!_stopping && Submitted == 0) _wake.WaitOne();
            if (!_stopping) Exchange(directory, exe);
        }
        catch (TimeoutException) { _state = WallpaperScriptStatus.Timeout; }
        catch (InvalidDataException) { _state = WallpaperScriptStatus.Invalid; }
        catch (Win32Exception ex)
        {
            NativeError = ex.NativeErrorCode;
            _state = WallpaperScriptStatus.Unavailable;
        }
        catch (Exception ex)
        {
            NativeError = ex.HResult;
            _state = WallpaperScriptStatus.Unavailable;
        }
        finally { Finish(); }
    }

    private unsafe void Exchange(string directory, string exe)
    {
        using var container = new Native.Container();
        if (_stopping) return;
        using var job = Native.Job(resident: true);
        using var request = Native.Signal();
        using var response = Native.Signal();
        using var section = Native.Section(Capacity);
        var ptr = (byte*)Native.Map(section, Capacity);
        try
        {
            using var storage = _programs[0].Storage is { } location ? new WallpaperScriptStorage(location) : null;
            var storageBytes = new Span<byte>(ptr + StorageOffset, Capacity - StorageOffset);
            var data = _programs[0].Package!;
            if (data.Length is 0 or > PayloadLimit || _programs.Length > MaximumBindings) throw new InvalidDataException();
            var header = new Span<uint>(ptr, 16);
            header[0] = 0x57455343;
            header[1] = 7;
            header[2] = _id;
            header[3] = (uint)data.Length;
            header[4] = (uint)_programs.Length;
            var topology = _programs[0].Topology;
            header[8] = (uint)(topology?.Movable.Length ?? 0);
            header[9] = (uint)(topology?.Limit ?? 0);
            header[10] = (uint)_boneCount;
            int characters = _frames[0].Characters.Length;
            header[11] = (uint)(characters / WallpaperScript.Value.WireLimit);
            header[14] = storage == null ? 0u : 1u;
            var storageSizes = header.Slice(12, 2);
            data.AsSpan().CopyTo(new Span<byte>(ptr + 64, data.Length));
            int baseLength = 8 + 7 * _programs.Length;
            int outputLength = baseLength + (topology?.Extra ?? 0);
            if ((_frames[0].Input.Length + outputLength) * sizeof(double) + characters * sizeof(char) > StorageOffset - FrameOffset)
                throw new InvalidDataException();
            var input = new Span<double>(ptr + FrameOffset, _frames[0].Input.Length);
            var output = new ReadOnlySpan<double>(ptr + FrameOffset + input.Length * 8, outputLength);
            var textOutput = new ReadOnlySpan<char>(ptr + FrameOffset + (input.Length + outputLength) * 8, characters);
            var snapshot = new double[output.Length];
            if (_stopping) return;
            using var process = Native.StartInterpreter(container, directory, exe, job, section, request, response);
            try
            {
                for (uint seq = 1; !_stopping && seq != 0; seq++)
                {
                    while (!_stopping && Submitted < seq) _wake.WaitOne();
                    if (_stopping) break;
                    var frame = _frames[(seq - 1) % QueueLength];
                    storage?.Send(storageSizes, storageBytes);
                    // Check again at delivery. Scrub the private frame before it
                    // enters shared memory, even if the new grant has identical
                    // flags. No waits for the worker run under this lock.
                    lock (_delivery)
                    {
                        PrepareDelivery(frame);
                        frame.Input.AsSpan().CopyTo(input);
                        header[5] = seq;
                        if (Native.SetEvent(request) == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
                    }
                    if (!Wait(response, process, seq == 1 ? 2500 : 250)) return;
                    output.CopyTo(snapshot);
                    textOutput.CopyTo(frame.Characters);
                    if (header[2] != _id || header[4] != _programs.Length || header[6] != seq || header[7] != 0)
                        throw new InvalidDataException();
                    Decode(snapshot, frame.Values, frame.Characters, topology?.Limit ?? 0);
                    frame.Layout?.Read(snapshot.AsSpan(baseLength), snapshot[4], frame.Characters);
                    double requestMask = snapshot[5];
                    if (!(requestMask >= 0 && requestMask <= 63 && requestMask == (int)requestMask))
                        throw new InvalidDataException();
                    bool quotaExceeded = ReceiveStorage(storage, storageSizes, storageBytes);
                    var capabilities = (WallpaperScriptCapabilities)(int)requestMask;
                    bool changed = _state != WallpaperScriptStatus.Running || capabilities != _capabilities || quotaExceeded;
                    if (!HasLimitations && (Errors != 0 || Gaps != WallpaperScriptGaps.None))
                    {
                        HasLimitations = true;
                        changed = true;
                    }
                    _capabilities = capabilities;
                    _state = WallpaperScriptStatus.Running;
                    Volatile.Write(ref _completed, seq);
                    if (changed) Notify();
                }
                storageSizes.Clear();
                header[5] = 0;
                Native.SetEvent(request);
                if (Native.WaitForSingleObject(process, 100) == 0 && header[15] == 1 && header[7] == 0)
                    ReceiveStorage(storage, storageSizes, storageBytes);
            }
            finally
            {
                // The job must be closed and any in-flight process gone before its
                // private AppContainer profile is removed. Never wait on the renderer.
                job.Dispose();
                Native.WaitForSingleObject(process, 1000);
            }
        }
        finally { Native.UnmapViewOfFile(ptr); }
    }

    private bool ReceiveStorage(WallpaperScriptStorage? storage, ReadOnlySpan<uint> sizes, ReadOnlySpan<byte> bytes)
    {
        if (storage == null) return false;
        bool wasOverLimit = storage.MergeExceededLimit;
        storage.Receive(sizes, bytes);
        if (storage.Volatile) Gaps |= WallpaperScriptGaps.VolatileStorage;
        if (!storage.MergeExceededLimit || wasOverLimit) return false;
        Gaps |= WallpaperScriptGaps.StorageQuota;
        return true;
    }

    private bool Wait(SafeFileHandle reply, SafeFileHandle process, int timeout)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            uint status = Native.WaitForSingleObject(reply, 10);
            if (status == 0) return true;
            if (status != 258) throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (Native.WaitForSingleObject(process, 0) == 0)
            {
                Native.GetExitCodeProcess(process, out uint code);
                NativeError = (int)code;
                _state = code == 5 ? WallpaperScriptStatus.Timeout : WallpaperScriptStatus.Exited;
                return false;
            }
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > (_stopping ? 80 : timeout))
                throw new TimeoutException();
        }
    }

    private static void DecodeStatus(double packed, out WallpaperModuleState state,
        out WallpaperModuleFailure failure, out ushort line, out WallpaperScriptAdaptation adaptation)
    {
        // The status buffer is a double array. Bits 0..30 retain the complete
        // pre-existing status. Bits 31..34 are independent recovery flags.
        if (!(packed >= 0 && packed < (1L << 35) && packed == (long)packed)) throw new InvalidDataException();
        long bits = (long)packed;
        state = (WallpaperModuleState)(bits & 1023);
        failure = (WallpaperModuleFailure)((bits >> 10) & 31);
        line = (ushort)((bits >> 15) & 65535);
        adaptation = (WallpaperScriptAdaptation)(bits >> 31);
        if (failure > WallpaperModuleFailure.UnavailableTemplate) throw new InvalidDataException();
    }

    private void Decode(double[] result, WallpaperScript.Value[] values, char[] storage, int nextText)
    {
        int Check(int i, int max)
        {
            double n = result[i];
            if (!(n >= 0 && n <= max && n == (int)n)) throw new InvalidDataException();
            return (int)n;
        }

        Errors = Check(0, values.Length);
        FirstError = Check(1, values.Length - 1);
        FirstStage = Check(3, 4);
        Gaps = (Gaps & WallpaperScriptGaps.StorageQuota) | (WallpaperScriptGaps)Check(2, 4095);
        for (int i = 0; i < values.Length; i++)
        {
            InvalidSlot = i;
            int start = 8 + 6 * i;
            DecodeStatus(result[8 + 6 * values.Length + i], out Modules[i], out Failures[i],
                out ErrorLines[i], out Adaptations[i]);
            int textSlot = _programs[i].Field == WallpaperField.Text ? nextText++ : -1;
            if (Check(start, 1) == 0)
            {
                values[i] = WallpaperScript.Value.Invalid;
                continue;
            }
            double size = result[start + 1];
            var value = new WallpaperScript.Value(result[start + 2], result[start + 3],
                result[start + 4], result[start + 5], (int)size);
            if (value.Size != size || !value.Valid) throw new InvalidDataException();
            if (textSlot >= 0)
            {
                if (value.X != 0 || value.Y != 0 || value.Z != 0 || value.W != 0)
                    throw new InvalidDataException();
                value = WallpaperScript.Value.FromWire(storage, textSlot, -1 - value.Size);
            }
            else if (size != _programs[i].Initial.Size) throw new InvalidDataException();
            if (_programs[i].Field == WallpaperField.ParticlePlayback)
                _ = WallpaperParticlePlayback.Read(value.X, value.Y, value.Z);
            if (_programs[i].Sound is { } sound &&
                !(value.X == (int)value.X && value.X >= 0 && value.X < sound.Clips.Length &&
                  value.Y == (int)value.Y && value.Y >= 0 &&
                  value.Z >= 0 && value.Z <= sound.Clips[(int)value.X].Duration &&
                  value.W is >= 0 and <= 1))
                throw new InvalidDataException();
            if (_programs[i].VideoDuration is > 0 and var duration)
            {
                if (!(value.X >= 0 && value.X <= duration &&
                    value.Y is >= 0 and <= WallpaperVideoReader.Stopped && value.Y == (int)value.Y &&
                    (value.Y != WallpaperVideoReader.Stopped || value.X == 0 || value.X == duration)))
                    throw new InvalidDataException();
            }
            if (_programs[i].AnimationBank is { } bank)
            {
                // A dynamic layer selects from the loader's immutable clip
                // table. Validate the index and transport before publication.
                if (!(value.Y >= 0 && value.Y < bank.Length && value.Y == (int)value.Y &&
                    value.X >= 0 && value.X <= bank[(int)value.Y].Duration + 1e-6 &&
                    value.Z is >= 0 and <= 1 && value.W is 0 or 1 or 2))
                    throw new InvalidDataException();
            }
            values[i] = value;
        }
        InvalidSlot = -1;
    }
}
