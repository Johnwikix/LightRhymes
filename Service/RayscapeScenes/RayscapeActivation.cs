using System;
using System.Threading;

namespace WinExSpectrumTest.Service.RayscapeScenes;

/// <summary>One activation per window and preparation attempt, including on shared geometry cache hits.</summary>
internal sealed class RayscapeActivation : IDisposable
{
    internal const int HealthyFrames = 10;
    private readonly RayscapeSceneService _owner;
    private readonly Action _clearProbe;
    private int _frames;
    private int _ended;
    internal bool Probing => _frames < HealthyFrames;

    internal string ActivationId { get; } = Guid.NewGuid().ToString("N");
    internal RayscapeSceneDefinition Scene { get; }

    internal RayscapeActivation(RayscapeSceneService owner, RayscapeSceneDefinition scene)
    {
        _owner = owner;
        Scene = scene;
        _clearProbe = () => owner.ClearProbe(ActivationId);
    }

    // Called from the render worker after a completed submission. Later failures still isolate this version.
    internal void RecordCompletedFrame()
    {
        if (Probing && ++_frames == HealthyFrames)
            _owner.Enqueue(_clearProbe);
    }

    internal void Fail(string reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 0)
            _owner.EndActivation(this, reason);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _ended, 1) == 0)
            _owner.EndActivation(this, null);
    }
}
