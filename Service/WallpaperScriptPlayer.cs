using System;

namespace WinExSpectrumTest.Service;

// State belongs to a single renderer and never to the shared decoded scene.
internal sealed class WallpaperScriptPlayer
{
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
            _hover |= program.Hover;
        }
    }

    internal WallpaperScript.Value this[WallpaperScript program] => _bindings[program.Index].Current;

    internal void Advance(in WallpaperScriptFrame frame)
    {
        if (Started && frame.Delta <= 0) return;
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
