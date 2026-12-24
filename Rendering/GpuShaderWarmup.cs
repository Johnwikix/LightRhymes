using ComputeSharp;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinExSpectrumTest.Audio;
using WinExSpectrumTest.Effects;
using WinExSpectrumTest.Effects.Sonic;

namespace WinExSpectrumTest.Rendering;

internal readonly record struct MachiStartupHint(string SceneId, string Denoiser, int SamplesPerPixel,
    bool SuperResolution, bool Bloom);

/// <summary>One startup warmup, with no window, audio capture, or UI-thread GPU work.</summary>
internal sealed class GpuShaderWarmup
{
    private enum WarmupState { Idle, Scheduled, Running, HandingOff, HandedOff, Stopped }

    private readonly object _gate = new();
    private readonly List<Task> _backgroundWork = [];
    private readonly CancellationTokenSource _shutdownCts = new();
    private WarmupState _state = WarmupState.Idle;
    private int _stopRequested;
    private CancellationTokenSource? _delayCts;
    private Task? _delayTask;
    private Task? _work;
    private Task? _shutdown;
    private GpuDeviceLease? _device;
    private bool _sweep;
    private MachiStartupHint? _machiHint;
    private Func<Vortice.Direct3D12.ID3D12Device, MachiStartupHint, CancellationToken, Task>? _machiWarmup;
    private Func<Vortice.Direct3D12.ID3D12Device, CancellationToken, Task>? _foliaWarmup;
    private bool _autoMachiSr;
    private uint _capabilityProbeMask = TemporalReconstruction.AllCapabilitiesMask;
    internal uint PreparedModes { get; private set; }
    internal uint PreparedDlssPresets { get; private set; }

    // The live render worker uses spatial AA until warmup releases all SDK contexts.
    // NGX initialization/shutdown is device-wide and must not race the warmup contexts.
    internal bool IsReady => Volatile.Read(ref _work)?.IsCompleted ?? true;

    internal Task Start(EffectHost startupHost, MachiStartupHint? machiHint = null,
        Func<Vortice.Direct3D12.ID3D12Device, MachiStartupHint, CancellationToken, Task>? machiWarmup = null,
        uint capabilityProbeMask = TemporalReconstruction.AllCapabilitiesMask,
        bool autoMachiSr = false,
        Func<Vortice.Direct3D12.ID3D12Device, CancellationToken, Task>? foliaWarmup = null)
    {
        lock (_gate)
        {
            if (_shutdown != null || _state == WarmupState.Stopped) return _shutdown ?? Task.CompletedTask;
            if (_work != null) return _work;
            if (_state == WarmupState.Scheduled)
            {
                _delayCts?.Cancel();
                _delayCts = null;
            }
            _sweep = startupHost == EffectHost.Win2D;
            _machiHint = _sweep ? null : machiHint;
            _machiWarmup = _sweep ? null : machiWarmup;
            _foliaWarmup = _sweep ? null : foliaWarmup;
            _capabilityProbeMask = _sweep ? TemporalReconstruction.AllCapabilitiesMask : capabilityProbeMask;
            _autoMachiSr = !_sweep && autoMachiSr;
            _state = WarmupState.Running;
            return _work = Task.Factory.StartNew(Run, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    /// <summary>Schedules the background Win2D->GPU sweep after initial startup settles.</summary>
    internal void ScheduleDelayedSweep(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            _ = Start(EffectHost.Win2D);
            return;
        }
        lock (_gate)
        {
            if (_shutdown != null || _state != WarmupState.Idle) return;
            _state = WarmupState.Scheduled;
            _sweep = true;
            _machiHint = null;
            _machiWarmup = null;
            var delayCts = new CancellationTokenSource();
            _delayCts = delayCts;
            _delayTask = Task.Run(() => RunDelayedSweepAsync(delay, delayCts), CancellationToken.None);
        }
    }

    private async Task RunDelayedSweepAsync(TimeSpan delay, CancellationTokenSource delayCts)
    {
        try
        {
            try { await Task.Delay(delay, delayCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            lock (_gate)
            {
                if (_shutdown != null || _state != WarmupState.Scheduled || Volatile.Read(ref _stopRequested) != 0)
                    return;
                _state = WarmupState.Running;
                _work = Task.Factory.StartNew(Run, CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_delayCts, delayCts)) _delayCts = null;
            }
            delayCts.Dispose();
        }
    }

    // Entering GPU rendering from Win2D only needs to wait for current work and SDK cleanup.
    internal void RequestRendererHandoff()
    {
        lock (_gate)
        {
            if (_state == WarmupState.Scheduled)
            {
                _state = WarmupState.HandedOff;
                _delayCts?.Cancel();
                _delayCts = null;
            }
            else if (_state == WarmupState.Running && _sweep)
            {
                _state = WarmupState.HandingOff;
                Volatile.Write(ref _stopRequested, 1);
            }
        }
    }

    private void Run()
    {
        try
        {
            if (Volatile.Read(ref _stopRequested) != 0) return;
            if (_sweep) Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            // Keep pipeline caches until a live renderer takes ownership, or application shutdown.
            _device = GpuDeviceLease.Acquire();
            if (!_sweep)
            {
                using var native = _device.OpenNativeDevice();
                if (_machiHint is { } hint && _machiWarmup is { } machiWarmup)
                {
                    Task background = machiWarmup(native, hint, _shutdownCts.Token);
                    if (!background.IsCompleted)
                    {
                        lock (_gate) _backgroundWork.Add(background);
                    }
                }
                if (_foliaWarmup is { } foliaWarmup)
                {
                    Task background = foliaWarmup(native, _shutdownCts.Token);
                    if (!background.IsCompleted)
                    {
                        lock (_gate) _backgroundWork.Add(background);
                    }
                }
                if (_autoMachiSr)
                    ProbeMachiAutoCapabilities(native);
                else if (_capabilityProbeMask != 0)
                    _device.GetReconstructionCapabilities(native, _capabilityProbeMask);
                return;
            }
            // 仅用静默合成输入预热；禁止为了预热启动 WASAPI 环回采集。
            using var analyzer = new SpectrumAnalyzer(captureAudio: false);
            using var graphics = new GpuGraphics(analyzer, static (_, _, _) => { }, 256, 144,
                static () => new SonicGpuEffect(new Model.AppSettings()), new(100, ReconstructionMode.Fxaa, 80));
            foreach (var mode in new[] { ReconstructionMode.Off, ReconstructionMode.Fxaa, ReconstructionMode.Smaa,
                ReconstructionMode.XeSS, ReconstructionMode.Fsr, ReconstructionMode.Dlss })
            {
                if (mode >= ReconstructionMode.XeSS && (graphics.Reconstruction.Capabilities & (1u << (int)mode)) == 0) continue;
                int presets = mode == ReconstructionMode.Dlss ? 4 : 1;
                for (int preset = 0; preset < presets; preset++)
                {
                    string name = preset switch { 1 => "j", 2 => "l", 3 => "m", _ => "k" };
                    for (int scale = mode >= ReconstructionMode.XeSS ? 50 : 100; scale <= 100; scale += 50)
                    {
                        if (Volatile.Read(ref _stopRequested) != 0) return;
                        try
                        {
                            graphics.Configure(new(scale, mode, 80, name));
                            // Real dispatch also warms kernels the SDK creates lazily on its first frame.
                            graphics.Render(1d / 60, 200, 1000);
                            if (graphics.Reconstruction.Active == mode)
                            {
                                PreparedModes |= 1u << (int)mode;
                                if (mode == ReconstructionMode.Dlss) PreparedDlssPresets |= 1u << preset;
                            }
                        }
                        catch (Exception ex)
                        {
                            App.WriteCrashLog("GPU shader warmup " + mode, ex.Message, ex);
                            // A partially recorded frame must not be reused after an unexpected failure.
                            return;
                        }
                    }
                }
            }
        }
        catch (Exception ex) { App.WriteCrashLog("GPU shader warmup", ex.Message, ex); }
        finally
        {
            lock (_gate)
            {
                if (_state is WarmupState.HandingOff) _state = WarmupState.HandedOff;
            }
        }
    }

    private void ProbeMachiAutoCapabilities(Vortice.Direct3D12.ID3D12Device native)
    {
        if (_device is null) return;
        uint vendorId = 0;
        try
        {
            using var factory = Vortice.DXGI.DXGI.CreateDXGIFactory2<Vortice.DXGI.IDXGIFactory4>(false);
            using var adapter = factory.EnumAdapterByLuid<Vortice.DXGI.IDXGIAdapter1>(
                System.Runtime.CompilerServices.Unsafe.BitCast<long, Vortice.Luid>(native.AdapterLuid));
            vendorId = adapter.Description1.VendorId;
        }
        catch (Exception ex) { App.WriteCrashLog("GPU adapter probe", ex.Message, ex); }

        const uint intelVendorId = 0x8086;
        var second = vendorId == intelVendorId ? ReconstructionMode.XeSS : ReconstructionMode.Fsr;
        var third = vendorId == intelVendorId ? ReconstructionMode.Fsr : ReconstructionMode.XeSS;
        if ((_device.GetReconstructionCapabilities(native, TemporalReconstruction.CapabilityBit(ReconstructionMode.Dlss)).Supported
            & TemporalReconstruction.CapabilityBit(ReconstructionMode.Dlss)) != 0) return;
        if ((_device.GetReconstructionCapabilities(native, TemporalReconstruction.CapabilityBit(second)).Supported
            & TemporalReconstruction.CapabilityBit(second)) != 0) return;
        _ = _device.GetReconstructionCapabilities(native, TemporalReconstruction.CapabilityBit(third));
    }

    internal Task StopAsync()
    {
        lock (_gate)
        {
            if (_shutdown != null) return _shutdown;
            _state = WarmupState.Stopped;
            Volatile.Write(ref _stopRequested, 1);
            _delayCts?.Cancel();
            _delayCts = null;
            _shutdownCts.Cancel();
            Task? delayTask = _delayTask;
            Task? work = _work;
            // Even an already completed warmup must release the device off the UI thread.
            return _shutdown = Task.Run(async () =>
            {
                try
                {
                    if (delayTask != null) await delayTask.ConfigureAwait(false);
                    Task? liveWork;
                    lock (_gate) liveWork = _work ?? work;
                    if (liveWork != null) await liveWork.ConfigureAwait(false);
                    Task[] background;
                    lock (_gate)
                    {
                        background = _backgroundWork.Count == 0 ? [] : _backgroundWork.ToArray();
                        _backgroundWork.Clear();
                    }
                    if (background.Length > 0)
                    {
                        try { await Task.WhenAll(background).ConfigureAwait(false); }
                        catch (Exception ex) { App.WriteCrashLog("GPU background warmup shutdown", ex.Message, ex); }
                    }
                }
                finally
                {
                    ReleaseDeviceCache();
                    _shutdownCts.Dispose();
                }
            });
        }
    }

    /// <summary>Hands cache ownership to the live renderer; also allows device recreation after failure.</summary>
    internal void ReleaseDeviceCache()
    {
        if (!IsReady) return;
        GpuGraphics.DisposeResource(Interlocked.Exchange(ref _device, null));
    }
}
