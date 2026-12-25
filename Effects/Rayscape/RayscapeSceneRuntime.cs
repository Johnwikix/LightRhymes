using System;
using System.IO;
using System.Numerics;
using System.Threading;
using WinExSpectrumTest.Effects.Folia;
using WinExSpectrumTest.Effects.Folia.Scripting;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Service.RayscapeScenes;

namespace WinExSpectrumTest.Effects.Rayscape;

/// <summary>
/// One script per active window and package version. The preparation worker holds one
/// reference and every upload holds its own until the render worker retires that upload.
/// Only the render worker calls the VM after compilation, including during song changes.
/// </summary>
internal sealed class RayscapeSceneRuntime : IDisposable
{
    private readonly FoliaScriptSession? _script;
    private readonly RayscapeActivation _activation;
    private readonly FoliaInstance[] _commands;
    private readonly Vector4[] _poses;
    private readonly FoliaFloat4[] _parameters;
    private int _leases = 1;
    private uint _frameIndex;
    internal FoliaMachi Geometry { get; }
    internal RayscapeSceneDefinition Definition => _activation.Scene;
    internal bool Probing => _activation.Probing;
    private volatile bool _failed;
    internal bool Failed => _failed;

    private RayscapeSceneRuntime(RayscapeActivation activation, FoliaMachi geometry, FoliaScriptSession? script)
    {
        _activation = activation;
        Geometry = geometry;
        _script = script;
        var manifest = Definition.Manifest;
        _commands = script == null ? [] : new FoliaInstance[manifest.Actors.Length];
        _poses = script == null ? [] : new Vector4[_commands.Length];
        _parameters = script == null ? [] : new FoliaFloat4[manifest.Parameters.Length];
    }

    internal static RayscapeSceneRuntime Prepare(RayscapeSceneDefinition definition, CancellationToken token)
    {
        // This is the CPU preparation queue. The durable probe precedes both decoding and JS evaluation.
        var service = RayscapeSceneService.Shared;
        var activation = service.BeginActivationAsync(definition, token).GetAwaiter().GetResult();
        FoliaScriptSession? script = null;
        try
        {
            FoliaMachi asset;
            try { asset = FoliaMachi.LoadCommunity(definition, token); }
            catch (Exception error) when (IsFileAccessFailure(error))
            {
                // An export may replace or lock the file after discovery. Retry once only
                // if the catalog still identifies the exact version covered by this probe.
                service.RecheckAsync(definition, token).GetAwaiter().GetResult();
                if (!service.Current.TryGet(definition.Id, out var current) || !ReferenceEquals(current, definition))
                    throw new OperationCanceledException("The scene changed during preparation.", error, token);
                asset = FoliaMachi.LoadCommunity(definition, token);
            }
            token.ThrowIfCancellationRequested();
            if (definition.Script is { } bytes)
            {
                script = FoliaScriptSession.Create(FoliaScriptConstants.CapRayscape | FoliaScriptConstants.CapAudio,
                    0, out var error) ?? throw new InvalidOperationException(error?.Message ?? "QuickJS initialization failed.");
                int result = script.Compile(bytes, "scene.js", token);
                token.ThrowIfCancellationRequested();
                if (result != FoliaScriptConstants.Ok)
                    throw new InvalidDataException(ScriptError(script, result));
            }
            return new(activation, asset, script);
        }
        catch (Exception error)
        {
            script?.Dispose();
            if (!token.IsCancellationRequested && error is InvalidDataException or EndOfStreamException)
                activation.Fail(error.Message);
            else
                activation.Dispose();
            throw;
        }
    }

    private static bool IsFileAccessFailure(Exception error) =>
        error is IOException and not EndOfStreamException or UnauthorizedAccessException;

    private static string ScriptError(FoliaScriptSession script, int result) =>
        script.LastError is { } error
            ? $"scene.js({error.Line},{error.Column}) {error.Message}" : $"scene.js error {result}";

    internal RayscapeSceneRuntime Retain()
    {
        Interlocked.Increment(ref _leases);
        return this;
    }

    internal void RecordCompletedFrame()
    {
        if (!Failed) _activation.RecordCompletedFrame();
    }

    private void Fail(string reason)
    {
        _failed = true;
        _activation.Fail(reason);
    }

    internal unsafe void Animate(Span<Matrix4x4> transforms, RayscapeSelection selection, double time,
        double position, float delta, bool playing, ReadOnlySpan<float> bands, ReadOnlySpan<float> features)
    {
        if (_script != null && !Failed)
        {
            for (int i = 0; i < _parameters.Length; i++)
                _parameters[i].X = ReferenceEquals(selection.Definition, Definition)
                    ? selection.Parameters[i] : Definition.Manifest.Parameters[i].Default;
            _commands.AsSpan().Clear();
            fixed (float* audio = bands, analysis = features)
            fixed (FoliaFloat4* parameters = _parameters)
            fixed (FoliaInstance* commands = _commands)
            {
                var input = new FoliaScriptFrameInput
                {
                    AbiVersion = FoliaScriptConstants.AbiVersion,
                    StructSize = (uint)sizeof(FoliaScriptFrameInput),
                    FrameIndex = _frameIndex++,
                    Flags = FoliaScriptConstants.FrameAudioEnabled | (playing ? FoliaScriptConstants.FramePlaying : 0),
                    AmbientTime = time,
                    Position = position,
                    DeltaTime = delta,
                    Bands = audio,
                    BandCount = (uint)bands.Length,
                    Features = analysis,
                    FeatureCount = (uint)features.Length,
                    Parameters = parameters,
                    ParameterCount = (uint)_parameters.Length
                };
                var buffers = new FoliaScriptFrameBuffers
                {
                    Main = new() { Items = commands, Capacity = (uint)_commands.Length }
                };
                int result = _script.ExecuteFrame(ref input, ref buffers, out _, out _);
                if (result != FoliaScriptConstants.Ok) Fail(ScriptError(_script, result));
                else
                    for (int i = 0; i < _poses.Length; i++)
                        _poses[i] = _commands[i].Rect;
            }
        }
        Geometry.WriteCommunityTransforms(transforms, time, bands, _poses);
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _leases) != 0) return;
        try { _script?.Dispose(); }
        finally { _activation.Dispose(); }
    }
}
