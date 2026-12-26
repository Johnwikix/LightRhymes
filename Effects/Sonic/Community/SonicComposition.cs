using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct3D12;
using WinExSpectrumTest.Audio;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service.SonicModes;

namespace WinExSpectrumTest.Effects.Sonic.Community;

/// <summary>All objects for one main scene and its active layers. Never shared across windows.</summary>
internal sealed class SonicComposition : IDisposable
{
    private const int AudioBytes = (512 + 64) * sizeof(float);
    private const int UniformBytes = 768; // 44 float4, rounded to CBV alignment
    private readonly SonicProgram[] _programs;
    private readonly int _stride;
    private readonly ID3D12Device _device;
    private ID3D12Resource _upload = null!;
    private unsafe byte* _mapped;
    private SonicGraph[] _graphs = [];
    private GpuRenderSize _size;
    private int _frames;
    private bool _temporal;
    private bool _probing = true;
    private SonicSelection? _lastRequest;
    internal bool HasMutedLayers { get; private set; }
    internal bool Probing => _probing;
    private uint _index;
    private double _time;
    private int _pulse, _meteor;
    private bool _reset = true;
    private bool _frameReset;
    private ulong _baseAddress;
    internal SonicSelection Selection { get; set; }
    internal bool HasScene => Selection.Scene != null;
    internal bool Faulted { get; private set; }
    internal bool SupportsTemporal => Selection.Scene?.Package.Manifest.Temporal ?? true;
    internal bool ReadsDepth { get; }
    internal void ResetHistory() => _reset = true;

    private SonicComposition(ID3D12Device device, SonicSelection selection, SonicProgram[] programs)
    {
        _device = device;
        _programs = programs;
        Selection = selection;
        ReadsDepth = Array.Exists(programs, static program =>
            Array.Exists(program.Package.Manifest.Passes, static pass => pass.Depth));
        _stride = AudioBytes + programs.Length * UniformBytes;
    }

    internal static async Task<SonicComposition> PrepareAsync(ID3D12Device device, SonicSelection selection, CancellationToken token)
    {
        var programs = new List<SonicProgram>();
        try
        {
            if (selection.Scene != null)
                programs.Add(await SonicProgram.CreateAsync(device, selection.Scene.Package, -1, token).ConfigureAwait(false));
            for (int i = 0; i < selection.RenderLayers.Length; ++i)
            {
                SonicPackage package = selection.RenderLayers[i].Package;
                programs.Add(await SonicProgram.CreateAsync(device, package, i, token).ConfigureAwait(false));
            }
            var result = new SonicComposition(device, selection, programs.ToArray());
            try
            {
                result.InitializeUpload();
                return result;
            }
            catch
            {
                GpuGraphics.DisposeResource(result._upload);
                throw;
            }
        }
        catch
        {
            foreach (var program in programs) GpuGraphics.DisposeResource(program);
            throw;
        }
    }

    private unsafe void InitializeUpload()
    {
        _upload = _device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer((ulong)_stride * 2), ResourceStates.GenericRead);
        _mapped = _upload.Map<byte>(0);
        new Span<byte>(_mapped, _stride * 2).Clear();
    }

    // All callers have drained prior work. On a failed resize no partial graph can be recorded.
    internal void Configure(GpuRenderSize size, int frames, bool temporal)
    {
        if (_size == size && _frames == frames && _temporal == temporal) return;
        var next = new SonicGraph[_programs.Length];
        long copies = 0;
        try
        {
            for (int i = 0; i < next.Length; i++)
            {
                var p = _programs[i];
                var passes = p.Package.Manifest.Passes;
                if (Array.Exists(passes, static pass => pass.Color && pass.Stage == "scene"))
                    copies += (long)size.Width * size.Height * 8;
                if (Array.Exists(passes, static pass => pass.Color && pass.Stage == "overlay"))
                    copies += (temporal ? (long)size.OutputWidth * size.OutputHeight : (long)size.Width * size.Height) * 8;
                if (copies > 512L * 1024 * 1024)
                    throw new InvalidOperationException("Sonic scene color copies exceed 512 MiB at this size.");
            }
            for (int i = 0; i < next.Length; i++)
            {
                var p = _programs[i];
                p.Pipelines.Configure(temporal);
                next[i] = new SonicGraph(_device, p.Package, p.Pipelines, size, frames, temporal);
            }
        }
        catch
        {
            foreach (var graph in next) GpuGraphics.DisposeResource(graph);
            throw;
        }
        foreach (var graph in _graphs) GpuGraphics.DisposeResource(graph);
        _graphs = next;
        _size = size;
        _frames = frames;
        _temporal = temporal;
        _reset = true;
    }

    internal unsafe void Update(SpectrumAnalyzer analyzer, int slot, double elapsed, TemporalFrame frame,
        TemporalCamera camera, ReadOnlySpan<Vector4> view)
    {
        using var audio = analyzer.ReadFrame();
        byte* destination = _mapped + slot * _stride;
        _baseAddress = _upload.GPUVirtualAddress + (ulong)(slot * _stride);
        var bands = audio.CurrentBands;
        var features = audio.CurrentFeatures;
        bands.CopyTo(new Span<float>(destination, 512));
        features.CopyTo(new Span<float>(destination + 512 * sizeof(float), 64));

        float dt = (float)Math.Clamp(elapsed, 0, .1);
        _time += dt;
        _frameReset = _reset || frame.Reset;
        _reset = false;
        Span<Vector4> constants = stackalloc Vector4[44];
        constants.Clear();
        constants[0] = new((float)_time, dt, _index++, _frameReset ? 1 : 0);
        constants[1] = new(_size.Width, _size.Height, _temporal ? _size.OutputWidth : _size.Width, _temporal ? _size.OutputHeight : _size.Height);
        constants[2] = new(camera.NearPlane, camera.FarPlane, camera.VerticalFieldOfView, _temporal ? 1 : 0);
        constants[3] = new(frame.JitterX, frame.JitterY,
            !_frameReset && _pulse != audio.PulseTriggerCount ? audio.PulseTriggerStrength : 0,
            !_frameReset && _meteor != audio.MeteorTriggerCount ? audio.MeteorTriggerStrength : 0);
        _pulse = audio.PulseTriggerCount;
        _meteor = audio.MeteorTriggerCount;
        view.CopyTo(constants[24..28]);
        for (int i = 0; i < _programs.Length; ++i)
        {
            var program = _programs[i];
            if (program.Muted || program.Failed) continue;
            var values = program.FallbackValues ??
                (program.Index < 0 ? Selection.Scene! : Selection.RenderLayers[program.Index]).Values;
            constants[4..24].Clear();
            values.AsSpan().CopyTo(MemoryMarshal.Cast<Vector4, float>(constants[4..8]));
            program.Animate(bands, features, values, constants);
            if (program.Failed && program.Index < 0) Faulted = true;
            if (program.Index < 0) constants[8..24].CopyTo(constants[28..]);
            constants.CopyTo(new Span<Vector4>(destination + AudioBytes + i * UniformBytes, 44));
        }
    }

    internal void Record(ID3D12GraphicsCommandList commands, bool overlay, int slot, ID3D12Resource target,
        CpuDescriptorHandle rtv, ID3D12Resource depth, CpuDescriptorHandle dsv,
        CpuDescriptorHandle motion = default, CpuDescriptorHandle reactive = default)
    {
        for (int i = 0; i < _graphs.Length; ++i)
        {
            var program = _programs[i];
            if (program.Failed || program.Muted) continue;
            _graphs[i].Record(commands, overlay, slot, _baseAddress + AudioBytes + (ulong)(i * UniformBytes),
                _baseAddress, target, rtv, depth, dsv, motion, reactive, _frameReset);
            // Both scene-only and overlay-only programs reach this final recording stage.
            if (_probing && overlay) program.RecordActivationFrame(slot);
        }
    }

    internal void OnCompleted(int slot)
    {
        if (!_probing) return;
        _probing = false;
        foreach (var program in _programs)
        {
            program.OnFrameCompleted(slot);
            _probing |= program.ActivationPending;
        }
    }

    // Keep a known-good version during an edit, never run an explicitly removed effect.
    internal bool CanContinue(SonicSelection next)
    {
        if (next.IsBuiltIn || Faulted) return false;
        if (ReferenceEquals(_lastRequest, next)) return true;
        if (Selection.Scene?.Package.Manifest.Id != next.Scene?.Package.Manifest.Id) return false;
        _lastRequest = next;
        HasMutedLayers = false;
        foreach (var program in _programs)
        {
            SonicPart? requested = program.Index < 0 ? next.Scene : null;
            // The old scene can still provide depth while its replacement is being prepared.
            if (program.Index >= 0)
            {
                foreach (var part in next.Layers)
                {
                    if (part.Package.Manifest.Id != program.Package.Manifest.Id) continue;
                    requested = part;
                    break;
                }
            }
            program.Muted = requested == null;
            HasMutedLayers |= program.Muted;
            // Only a matching package has the same parameter layout and bounds.
            program.FallbackValues = ReferenceEquals(requested?.Package, program.Package) ? requested.Values : null;
        }
        return true;
    }

    // Disable removed or quarantined layers immediately, even while the replacement is being prepared.
    internal bool CheckLiveVersions(SonicCatalog catalog)
    {
        foreach (var program in _programs)
        {
            if (catalog.IsLive(program.Package)) continue;
            if (program.Index < 0) return false;
            program.Disable();
        }
        return true;
    }

    internal string DeviceFailure(Exception error, string? previous)
    {
        var running = Array.FindAll(_programs, static p => !p.Muted && !p.Failed);
        string key = string.Join("/", Array.ConvertAll(running, static p => p.Package.Hash));
        if (previous == key)
            foreach (var program in running) program.Fail($"Repeated GPU failure in this combination. {error.Message}");
        return key;
    }

    public void Dispose()
    {
        foreach (var graph in _graphs) GpuGraphics.DisposeResource(graph);
        foreach (var program in _programs) GpuGraphics.DisposeResource(program);
        GpuGraphics.DisposeResource(_upload);
    }
}
