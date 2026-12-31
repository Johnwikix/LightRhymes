using System;
using System.Collections.Generic;
using System.Numerics;

namespace WinExSpectrumTest.Service;

// State belongs to a single renderer and never to the shared decoded scene.
internal sealed class WallpaperScriptPlayer : IDisposable
{
    // Borrowed from the renderer so hit testing can use its last published text layout.
    internal WallpaperGlyphs.LiveRuns? LiveText { get; set; }
    private Dictionary<WallpaperText, Matrix3x2>? _textTransforms;

    // A shared scene can have several players with different times and
    // fallback decisions. Store the inverse of the last rendered pass here.
    internal void RegisterTextTransform(WallpaperText text) =>
        (_textTransforms ??= new(ReferenceEqualityComparer.Instance))[text] = Matrix3x2.Identity;

    internal void SetTextInverse(WallpaperText text, Matrix3x2 inverse) => _textTransforms![text] = inverse;

    internal bool ProjectText(WallpaperText text, double x, double y, out Vector2 uv)
    {
        if (_textTransforms != null && _textTransforms.TryGetValue(text, out var inverse) && !inverse.IsIdentity)
            (x, y) = (x * inverse.M11 + y * inverse.M21 + inverse.M31,
                x * inverse.M12 + y * inverse.M22 + inverse.M32);
        return text.Resolve(this).TryProject(x, y, out uv);
    }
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
    private bool? _frameRunning;
    private bool Running => _frameRunning ?? _session?.State == WallpaperScriptStatus.Running;
    internal bool HasResult(WallpaperScript program) => _session != null && Running &&
        program.Index >= 0 && _session.Current[program.Index].Valid;

    // Current belongs to the render thread until the next ApplyCompleted.
    // A worker exit can still change State asynchronously. Price and record
    // the same layer visibility, text and transforms across both visits.
    internal readonly ref struct FrameRead
    {
        private readonly WallpaperScriptPlayer? _player;
        private readonly bool? _previous;

        internal FrameRead(WallpaperScriptPlayer? player)
        {
            _player = player;
            _previous = player?._frameRunning;
            if (player != null) player._frameRunning = player.Running;
        }

        public void Dispose()
        {
            if (_player != null) _player._frameRunning = _previous;
        }
    }
    internal ReadOnlySpan<WallpaperDynamicLayer> DynamicLayers =>
        _session?.Topology is { } topology ? topology.Layers.AsSpan(0, topology.Count) : default;
    internal int LayerOrder(int sourceId, int fallbackIndex) =>
        _session?.OrderOf(sourceId, fallbackIndex) ?? fallbackIndex;
    internal int LayerOrderAt(int index) =>
        _session?.Topology is { } t && (uint)index < (uint)t.Order.Length ? t.Order[index] : index;

    public void Dispose()
    {
        LiveText = null;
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
            if (_session != null && (Running || program.Cost == 0) &&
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
