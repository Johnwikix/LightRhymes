using System;

namespace WinExSpectrumTest.Service;

// State belongs to a single renderer and never to the shared decoded scene.
internal sealed class WallpaperScriptPlayer : IDisposable
{
    private readonly WallpaperScriptSession? _session;
    private readonly WallpaperScriptCapabilities _localCapabilities;
    internal WallpaperScriptCapabilities LocalCapabilities => _localCapabilities;
    internal WallpaperScriptCapabilities Capabilities =>
        _localCapabilities | (_session?.Capabilities ?? WallpaperScriptCapabilities.None);
    internal WallpaperScriptStatus Status => _session?.State ?? WallpaperScriptStatus.Local;
    internal WallpaperScriptSession? Session => _session;
    internal long SubmittedFrame => _session?.Submitted ?? 0;
    internal long CompletedFrame => _session?.Completed ?? 0;
    internal void ApplyCompleted() => _session?.ApplyCompleted();
    internal bool HasResult(WallpaperScript program) => _session?.State == WallpaperScriptStatus.Running &&
        program.Index >= 0 && _session.Current[program.Index].Valid;
    internal ReadOnlySpan<WallpaperDynamicLayer> DynamicLayers =>
        _session?.Topology is { } topology ? topology.Layers.AsSpan(0, topology.Count) : default;
    internal int LayerOrder(int sourceId, int fallbackIndex) =>
        _session?.OrderOf(sourceId, fallbackIndex) ?? fallbackIndex;
    internal int LayerOrderAt(int index) =>
        _session?.Topology is { } t && (uint)index < (uint)t.Order.Length ? t.Order[index] : index;

    public void Dispose()
    {
        _session?.Stop();
        GC.SuppressFinalize(this);
    }

    ~WallpaperScriptPlayer() => _session?.Stop();
    private readonly WallpaperScript.Machine[] _bindings;
    internal readonly bool Audio, Clock, Cursor;
    private readonly bool _hover;
    internal bool Started { get; private set; }

    internal WallpaperScriptPlayer(WallpaperScript[] programs)
    {
        _bindings = new WallpaperScript.Machine[programs.Length];
        int capacity = 0;
        foreach (var program in programs) capacity = Math.Max(capacity, program.SharedCapacity);
        var shared = new WallpaperScript.Value[capacity];
        Array.Fill(shared, WallpaperScript.Value.Invalid);
        foreach (var program in programs)
        {
            _bindings[program.Index] = new(program, _bindings, shared);
            Audio |= program.Audio;
            Clock |= program.Clock;
            Cursor |= program.Cursor;
            if (program.HasLocalPlan && program.Cost > 0)
            {
                if (program.Audio) _localCapabilities |= WallpaperScriptCapabilities.Audio;
                if (program.Cursor) _localCapabilities |= WallpaperScriptCapabilities.Cursor;
            }
            _hover |= program.Hover;
        }
        if (programs.Length > 0 && programs[0].Package != null)
            _session = new WallpaperScriptSession(programs);
        else GC.SuppressFinalize(this);
    }

    internal WallpaperScript.Value this[WallpaperScript program]
    {
        get
        {
            if (_session != null && (_session.State == WallpaperScriptStatus.Running || program.Cost == 0) &&
                _session.Current[program.Index] is { Valid: true } value) return value;
            return _bindings[program.Index].Current;
        }
    }

    internal void Advance(in WallpaperScriptFrame frame, bool applyCompleted = true)
    {
        if (applyCompleted) ApplyCompleted();
        if (Started && frame.Delta <= 0) return;
        _session?.Submit(this, frame);
        if (!Started)
        {
            Started = true;
            foreach (var binding in _bindings) binding.Initialize(frame);
            foreach (var binding in _bindings) binding.Apply(frame);
        }
        if (_hover)
            foreach (var binding in _bindings) binding.Dispatch(this, frame);
        foreach (var binding in _bindings) binding.Advance(frame);
    }
}
