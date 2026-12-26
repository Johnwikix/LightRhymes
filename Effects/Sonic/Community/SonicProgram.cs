using System;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct3D12;
using WinExSpectrumTest.Effects.Folia;
using WinExSpectrumTest.Effects.Folia.Scripting;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service.SonicModes;

namespace WinExSpectrumTest.Effects.Sonic.Community;

/// <summary>One window's pipelines, script VM and activation probe for a single content version.</summary>
internal sealed class SonicProgram : IDisposable
{
    private const int ActivationFrames = 10;
    private IDisposable? _activation;
    private int _completedFrames;
    private int _pendingSlots;
    private FoliaScriptSession? _script;
    private readonly FoliaInstance[] _commands;
    private readonly FoliaFloat4[] _parameters;
    internal SonicPackage Package { get; }
    internal SonicPipelines Pipelines { get; private set; } = null!;
    internal int Index { get; }
    internal bool Failed { get; private set; }
    internal bool Muted { get; set; }
    internal float[]? FallbackValues { get; set; }

    private SonicProgram(SonicPackage package, int index)
    {
        Package = package;
        Index = index;
        _commands = package.Script == null ? [] : new FoliaInstance[16];
        _parameters = package.Script == null ? [] : new FoliaFloat4[package.Manifest.Parameters.Length];
    }

    internal static async Task<SonicProgram> CreateAsync(ID3D12Device device, SonicPackage package, int index, CancellationToken token)
    {
        var program = new SonicProgram(package, index);
        try
        {
            program._activation = await SonicModeService.Shared.BeginActivationAsync(package, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            program.Pipelines = new SonicPipelines(device, package, token);
            if (package.Script is { } bytes)
            {
                program._script = FoliaScriptSession.Create(FoliaScriptConstants.CapSonic | FoliaScriptConstants.CapAudio,
                    0, out var error, memoryLimitBytes: 8 * 1024 * 1024, frameHardTimeoutMs: 5)
                    ?? throw new InvalidOperationException(error?.Message ?? "Cannot create Sonic script runtime.");
                token.ThrowIfCancellationRequested();
                if (!SonicModeService.Shared.Current.IsCurrent(package)) throw new OperationCanceledException();
                int code = program._script.Compile(bytes, package.Manifest.Script!, token);
                token.ThrowIfCancellationRequested();
                if (code != FoliaScriptConstants.Ok) throw new InvalidDataException(program.ScriptError(code));
            }
            token.ThrowIfCancellationRequested();
            return program;
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && error is InvalidDataException)
                program.Fail(error.Message);
            program.Dispose();
            throw;
        }
    }

    private string ScriptError(int code) => _script!.LastError is { } error
        ? $"{Package.Manifest.Script}({error.Line},{error.Column}) {error.Message}"
        : $"{Package.Manifest.Script} error {code}";

    internal unsafe void Animate(ReadOnlySpan<float> bands, ReadOnlySpan<float> features, float[] values, Span<Vector4> constants)
    {
        if (_script == null || Failed) return;
        for (int i = 0; i < values.Length; ++i) _parameters[i].X = values[i];
        Array.Clear(_commands);
        fixed (FoliaInstance* commands = _commands)
        fixed (FoliaFloat4* parameters = _parameters)
        fixed (float* spectrum = bands, analysis = features)
        {
            var input = new FoliaScriptFrameInput
            {
                AbiVersion = FoliaScriptConstants.AbiVersion,
                StructSize = (uint)sizeof(FoliaScriptFrameInput),
                Flags = FoliaScriptConstants.FrameAudioEnabled | (constants[0].W > 0 ? FoliaScriptConstants.FrameLayoutReset : 0),
                FrameIndex = (uint)constants[0].Z,
                AmbientTime = constants[0].X,
                DeltaTime = constants[0].Y,
                StagePosition = constants[3].Z,
                AnimationTime = constants[3].W,
                RenderWidth = (uint)constants[1].X,
                RenderHeight = (uint)constants[1].Y,
                Bands = spectrum,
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
            int code = _script.ExecuteFrame(ref input, ref buffers, out _, out _);
            if (code != FoliaScriptConstants.Ok)
            {
                Fail(ScriptError(code));
                return;
            }
        }
        for (int i = 0; i < _commands.Length; ++i) constants[8 + i] = _commands[i].Rect;
    }

    internal void Disable() => Failed = true;

    internal void Fail(string reason)
    {
        if (Failed) return;
        Failed = true;
        SonicModeService.Shared.ReportFailure(Package, reason);
    }

    // A layer can be muted or restored between submission and the matching post fence.
    internal void RecordActivationFrame(int slot)
    {
        if (ActivationPending) _pendingSlots |= 1 << slot;
    }

    internal bool ActivationPending => !Failed && _completedFrames < ActivationFrames && _activation != null;

    internal void OnFrameCompleted(int slot)
    {
        int bit = 1 << slot;
        if ((_pendingSlots & bit) == 0) return;
        _pendingSlots &= ~bit;
        if (!ActivationPending) return;
        _completedFrames++;
        if (_completedFrames != ActivationFrames) return;
        _pendingSlots = 0;
        SonicModeService.Shared.MarkHealthy(Package, _activation);
    }

    public void Dispose()
    {
        GpuGraphics.DisposeResource(Pipelines);
        GpuGraphics.DisposeResource(_script);
        GpuGraphics.DisposeResource(_activation);
        _activation = null;
    }
}
