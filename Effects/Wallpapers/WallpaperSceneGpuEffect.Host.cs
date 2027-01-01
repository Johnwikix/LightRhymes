using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

// Only the owning graphics worker can select the larger placement. Keep the
// original decoded scene alive until every optional resource has been created.
internal sealed partial class WallpaperSceneGpuHost(WallpaperScene scene, WallpaperPointer? pointer,
    string projectPath, CancellationToken cancellation, WallpaperScriptInputs? inputs = null)
    : IGpuVisualizerEffect, IGpuSceneTargetEffect, IGpuFrameCompletionObserver, IGpuFrameRateAware
{
    private WallpaperScene? _prepared = scene;
    private WallpaperSceneGpuEffect? _effect;
    private Lease? _lease;
    private bool _disposed;

    internal WallpaperSceneGpuEffect Effect => _effect ?? throw new InvalidOperationException();

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Size, Load;
        internal ulong Physical, Available, Commit, AvailableCommit, Virtual, AvailableVirtual, Extended;
    }

    [LibraryImport("kernel32.dll")]
    private static partial int GlobalMemoryStatusEx(ref MemoryStatus status);

    private static bool CanDecodeAgain()
    {
        // The original pixels, a second decode and aligned uploads can
        // coexist until device initialization succeeds.
        MemoryStatus memory = new() { Size = (uint)Unsafe.SizeOf<MemoryStatus>() };
        const ulong headroom = 8UL * (ulong)WallpaperUploadLayout.ByteLimit;
        return GlobalMemoryStatusEx(ref memory) != 0 && memory.Available >= headroom &&
            memory.AvailableCommit >= headroom;
    }

    // A device recreation or a second window can overlap disposal of the old
    // renderer. The LUID stays claimed until its last resource is released.
    internal sealed class Lease : IDisposable
    {
        private static readonly HashSet<long> Owners = [];
        private readonly long _luid;
        private readonly IDXGIAdapter3 _adapter;
        private bool _released;
        internal WallpaperSceneCapacity Capacity { get; }

        private Lease(long luid, IDXGIAdapter3 adapter, WallpaperSceneCapacity capacity) =>
            (_luid, _adapter, Capacity) = (luid, adapter, capacity);

        internal static Lease? Acquire(ID3D12Device device)
        {
            long luid = device.AdapterLuid;
            if (luid == 0) return null;
            lock (Owners)
                if (!Owners.Add(luid)) return null;
            IDXGIAdapter3? adapter = null;
            bool accepted = false;
            try
            {
                using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory4>(false);
                adapter = factory.EnumAdapterByLuid<IDXGIAdapter3>(Unsafe.BitCast<long, Vortice.Luid>(luid));
                var desc = adapter.Description1;
                if ((desc.Flags & AdapterFlags.Software) != 0 || desc.DedicatedVideoMemory < 8UL << 30 ||
                    device.CheckHighestShaderModel(ShaderModel.Model6_0) < ShaderModel.Model6_0) return null;
                // Conservative hardware class for the bounded 4K workload.
                // Lane count is a parallelism check, not a frame-time estimate.
                var options = device.CheckFeatureSupport<FeatureDataD3D12Options1>(Vortice.Direct3D12.Feature.Options1);
                if (!options.WaveOps || options.TotalLaneCount < 8192) return null;
                // Keep the same single-owner, shader and memory checks for
                // either tier. Only the last replay gets extra program slots.
                var capacity = desc.DedicatedVideoMemory >= 12UL << 30 &&
                    adapter.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local).Budget >= 8UL << 30
                    ? WallpaperSceneCapacity.Detailed : WallpaperSceneCapacity.Standard;
                var lease = new Lease(luid, adapter, capacity);
                if (!lease.HasHeadroom()) return null;
                accepted = true;
                return lease;
            }
            finally
            {
                if (!accepted)
                {
                    GpuGraphics.DisposeResource(adapter);
                    lock (Owners) Owners.Remove(luid);
                }
            }
        }

        internal bool Owns(ID3D12Device device) => !_released && _luid == device.AdapterLuid;

        internal bool HasHeadroom()
        {
            var memory = _adapter.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
            // The scene's upload envelope and target pool are separate.
            // Leave at least another GiB for viewport resources and other
            // allocations made while the old and new effects overlap.
            const ulong envelope = WallpaperSceneCapacity.TargetBytes + (ulong)WallpaperUploadLayout.ByteLimit;
            ulong reserve = Math.Max(1UL << 30, memory.Budget / 4);
            return memory.Budget >= 4UL << 30 && memory.CurrentUsage < memory.Budget &&
                memory.Budget - memory.CurrentUsage >= reserve + envelope;
        }

        public void Dispose()
        {
            if (_released) return;
            _released = true;
            GpuGraphics.DisposeResource(_adapter);
            lock (Owners) Owners.Remove(_luid);
        }
    }

    private static bool Eligible(in GpuRenderSize size) =>
        size.Width > 0 && size.Height > 0 && size.OutputWidth > 0 && size.OutputHeight > 0 &&
        (long)size.Width * size.Height <= 3840L * 2160 &&
        (long)size.OutputWidth * size.OutputHeight <= 3840L * 2160;

    private static bool NeedsProjection(WallpaperScene source)
    {
        foreach (var layer in source.Layers)
            if (layer.ProjectedCapture ||
                layer.Passes is [.., WallpaperDialect { Samples: > 8 } or WallpaperDialect { ReplacesNativeKernel: true }])
                return true;
        return false;
    }

    public void Initialize(in GpuEffectServices services)
    {
        var original = Interlocked.Exchange(ref _prepared, null) ?? throw new InvalidOperationException();
        cancellation.ThrowIfCancellationRequested();
        if (original.Expanded || original.KernelReads != 0 || original.ParticleSlots != WallpaperScene.BaseParticleSlots)
            throw new InvalidDataException("An expanded scene needs a device lease.");
        var device = services.Device;
        bool projection = NeedsProjection(original);
        // A transferable text allowance belongs to the original, unaliased
        // slots and includes both work and reads. Never spend either twice.
        bool missing = original.CanRetryDevice && original.TextSamples is not { Available: > 0 };
        if ((projection || missing || original.CanGrowParticles) && Eligible(services.InitialSize))
        {
            try
            {
                _lease = Lease.Acquire(device);
                if (_lease != null && missing && CanDecodeAgain()) TryExpand(services, original, _lease);
                if (_effect == null && _lease != null && original.CanGrowParticles && _lease.HasHeadroom())
                    TryPrepare(services, original, original, _lease);
            }
            catch (Exception error) when (Recoverable(error, device))
            {
                AppLog.Caught(error, "Optional scene placement unavailable.");
            }
            if (_effect != null)
            {
                _effect.ActivateExpanded(services);
                return;
            }
            if (!projection)
            {
                _lease?.Dispose();
                _lease = null;
            }
        }
        cancellation.ThrowIfCancellationRequested();
        _effect = new(original, pointer, projectPath, cancellation, inputs) { AllowCaptureTargets = _lease != null };
        _effect.Initialize(services);
    }

    private bool TryExpand(in GpuEffectServices services, WallpaperScene original, Lease lease)
    {
        var candidate = WallpaperBitmapDecoder.LoadCandidateAsync(projectPath, cancellation, true,
            original.PropertyPlan?.Source, capacity: lease.Capacity).GetAwaiter().GetResult();
        if ((candidate.Expanded ? !candidate.VerifyTargetPlan() : candidate.KernelReads <= 0) ||
            !Preserves(original, candidate) ||
            !WallpaperBitmapDecoder.CompatiblePlan(original, candidate, cancellation) || !lease.HasHeadroom())
            return false;
        return TryPrepare(services, original, candidate, lease);
    }

    private bool TryPrepare(in GpuEffectServices services, WallpaperScene original, WallpaperScene candidate, Lease lease)
    {
        bool decoded = !ReferenceEquals(original, candidate);
        candidate = candidate.GrowParticlePools(lease.Capacity);
        if (!decoded && ReferenceEquals(candidate, original)) return false;
        var trial = new WallpaperSceneGpuEffect(candidate, pointer, projectPath, cancellation, inputs);
        try
        {
            trial.PrepareExpanded(services, lease);
            trial.Resize(services.InitialSize);
            cancellation.ThrowIfCancellationRequested();
            if (!lease.HasHeadroom() || decoded && !WallpaperBitmapDecoder.TryAdoptNativePlan(original, candidate, cancellation))
                return false;
            _effect = trial;
        }
        finally
        {
            if (_effect != trial) trial.Dispose();
        }
        return true;
    }

    private static bool Preserves(WallpaperScene source, WallpaperScene candidate)
    {
        if (candidate.Layers.Length < source.Layers.Length || !candidate.SupportsExpandedPlan ||
            source.LocalCapabilities != candidate.LocalCapabilities ||
            candidate.NeedsMaterialAudio != source.NeedsMaterialAudio ||
            candidate.PropertyPlan?.UsesSchemeColor != source.PropertyPlan?.UsesSchemeColor ||
            candidate.Sounds.Length != source.Sounds.Length || candidate.ScriptCount != source.ScriptCount ||
            candidate.Meshes.Length != source.Meshes.Length || candidate.Groups.Length != source.Groups.Length)
            return false;
        if ((source.Scripts is [{ Package: not null }, ..]) != (candidate.Scripts is [{ Package: not null }, ..]) ||
            source.Scripts.Length == 0 && candidate.Scripts.Length != 0) return false;
        if (!PreservesBindings(source, candidate)) return false;
        if (source.DynamicPlan is { } plan)
        {
            if (candidate.DynamicPlan is not { } next || plan.Limit != next.Limit ||
                !plan.MovableIds.AsSpan().SequenceEqual(next.MovableIds) ||
                plan.Templates.Length != next.Templates.Length) return false;
            for (int i = 0; i < plan.Templates.Length; i++)
            {
                var a = plan.Templates[i];
                var b = next.Templates[i];
                if (a.Key != b.Key || a.Kind != b.Kind || a.Size != b.Size || a.SourceId != b.SourceId ||
                    a.Shader?.Samples != b.Shader?.Samples || (a.Opacity == null) != (b.Opacity == null))
                    return false;
            }
        }
        else if (candidate.DynamicPlan != null) return false;
        for (int i = 0; i < source.Sounds.Length; i++)
        {
            var a = source.Sounds[i];
            var b = candidate.Sounds[i];
            if (a.Layer != b.Layer || a.Mode != b.Mode || a.AutoPlay != b.AutoPlay || (a.Slot < 0) != (b.Slot < 0) ||
                !a.Clips.AsSpan().SequenceEqual(b.Clips)) return false;
        }
        int retained = 0;
        bool improved = candidate.KernelReads > 0;
        foreach (var layer in candidate.Layers)
        {
            if (layer.ExpandedLayer)
            {
                improved = true;
                continue;
            }
            if (retained >= source.Layers.Length) return false;
            var prior = source.Layers[retained++];
            var preserved = layer.BasePasses ?? layer.Passes;
            improved |= preserved.Length < layer.Passes.Length;
            if (prior.SourceIndex != layer.SourceIndex || prior.SourceId != layer.SourceId ||
                prior.Source != layer.Source || prior.Particle?.Count != layer.Particle?.Count ||
                prior.Text?.RasterSize != layer.Text?.RasterSize ||
                (prior.Pixels.Video == null) != (layer.Pixels.Video == null) ||
                (prior.Pixels.Video?.Controller == null) != (layer.Pixels.Video?.Controller == null) ||
                prior.Passes.Length != preserved.Length || prior.Scripts.Length != layer.Scripts.Length)
                return false;
            for (int i = 0; i < prior.Passes.Length; i++)
            {
                var a = prior.Passes[i];
                var b = preserved[i];
                if (a.GetType() != b.GetType() &&
                    (b is not WallpaperDialect { UsesNativeAllowance: true, HasDynamicInputs: false,
                        NativeFallback: { } native } || native.GetType() != a.GetType())) return false;
                if (a.Graph is not { } before || b.Graph is not { } after ||
                    before.Steps.Length != after.Steps.Length) return false;
                for (int j = 0; j < before.Steps.Length; j++)
                    if (before.Steps[j].Shader != after.Steps[j].Shader ||
                        before.Steps[j].OperationIndex != after.Steps[j].OperationIndex) return false;
            }
        }
        return improved && retained == source.Layers.Length;
    }

    private readonly record struct Binding(int? Owner, WallpaperField Field, int Cost, bool Source, int MaterialScript,
        bool HostOnly, bool Local, bool Audio, bool Cursor, bool Media, bool Thumbnail, bool Button);

    private static bool PreservesBindings(WallpaperScene source, WallpaperScene candidate)
    {
        // Linking orders producers before their consumers. A newly rendered
        // layer can move existing bindings without changing their owner.
        Dictionary<Binding, int> counts = [];
        foreach (var script in candidate.Scripts)
        {
            var key = Key(script);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        foreach (var script in source.Scripts)
        {
            var key = Key(script);
            if (counts.GetValueOrDefault(key) <= 0)
            {
                // Match an active material script only at its original
                // declaration. Keep the same input capabilities and program.
                if (key is not { Owner: int id, Field: WallpaperField.Material, HostOnly: true,
                    Local: false, Cost: 0 } || key.Source && key.MaterialScript == 0 ||
                    !Array.Exists(candidate.Layers, layer => layer.ExpandedLayer && layer.SourceId == id))
                    return false;
                key = key with { HostOnly = false, Local = true };
                if (counts.GetValueOrDefault(key) <= 0) return false;
            }
            counts[key]--;
        }
        return true;

        static Binding Key(WallpaperScript s) => new(s.OwnerId, s.Field, s.Cost, s.HasSource,
            s.MaterialScriptOrdinal, s.HostOnly,
            s.HasLocalPlan, s.Audio, s.Cursor, s.ReceivesMedia, s.ReceivesThumbnail, s.ReceivesButton);
    }

    internal static bool Recoverable(Exception error, ID3D12Device device) =>
        !device.DeviceRemovedReason.Failure && error is (IOException or NotSupportedException or ArgumentException or
            UnauthorizedAccessException or InvalidDataException or SharpGen.Runtime.SharpGenException or
            System.Runtime.InteropServices.COMException);

    public void Resize(in GpuRenderSize size)
    {
        bool enabled = false;
        if (_lease != null && Eligible(size))
        {
            try { enabled = _lease.HasHeadroom(); }
            catch (SharpGen.Runtime.SharpGenException error) { AppLog.Caught(error, "Scene memory budget unavailable."); }
        }
        Effect.ReadCapacity = _lease?.Capacity ?? WallpaperSceneCapacity.Standard;
        Effect.ExpandedBudget = enabled;
        Effect.Resize(size);
    }

    public void SetFrameRate(double framesPerSecond) => Effect.SetFrameRate(framesPerSecond);
    public void PrepareFrame(double elapsedSeconds, int detail) => Effect.PrepareFrame(elapsedSeconds, detail);
    public bool CanRetainScene => Effect.CanRetainScene;
    public void BindSceneColor(ID3D12Resource? sceneColor) => Effect.BindSceneColor(sceneColor);
    public void RecordScene(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target) =>
        Effect.RecordScene(commands, target);
    public void RecordScene(ID3D12GraphicsCommandList commands, CpuDescriptorHandle target, ID3D12Resource sceneColor) =>
        Effect.RecordScene(commands, target, sceneColor);
    public void OnGpuFrameCompleted() => Effect.OnGpuFrameCompleted();
    public void OnGpuFrameFailed(Exception error) => Effect.OnGpuFrameFailed(error);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _prepared = null;
        try { _effect?.Dispose(); }
        finally { _lease?.Dispose(); }
    }
}
