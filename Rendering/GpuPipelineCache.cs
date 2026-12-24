using WinExSpectrumTest.Service;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SharpGen.Runtime;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace WinExSpectrumTest.Rendering;

/// <summary>Reuses immutable PSOs on the leased device; driver blobs accelerate later processes.</summary>
internal static class GpuPipelineCache
{
    private static readonly object Gate = new();
    private static readonly object DiskGate = new();
    private static long _cacheGeneration;
    internal static long Generation => Interlocked.Read(ref _cacheGeneration);
    private static readonly string CacheDirectory = ResolveCacheDirectory("PipelineCache");
    internal static string ResolveCacheDirectory(string name)
    {
        try { return Path.Combine(Windows.Storage.ApplicationData.Current.LocalCacheFolder.Path, name); }
        catch (Exception ex) when (ex is InvalidOperationException or COMException)
        {
            return RenderCacheFile.DirectoryFor(name);
        }
    }
    private readonly record struct CachedPipeline(ID3D12PipelineState Pipeline, string Layout);
    private readonly record struct DriverIdentity(string Key, string Label, bool Persistent);
    private static readonly Dictionary<(nint Device, string Key), CachedPipeline> Pipelines = new();
    private static readonly Dictionary<((nint Device, string Key) Identity, long Generation), TaskCompletionSource> InFlight = new();
    private static readonly Dictionary<nint, DriverIdentity> Drivers = new();
    // Only the application's irreversible exit path opts in. Final Release of
    // trace PSOs can block inside the driver for tens of seconds after GPU idle.
    // Root just these cache references until process teardown. Render resources,
    // SDK contexts and device leases still drain normally.
    private static readonly List<ID3D12PipelineState> ProcessLifetimePipelines = new();
    private static volatile bool _processExiting;
    internal static void BeginProcessExit() => _processExiting = true;

    private static long _releaseTicks;
    private static long _releasedCount;
    internal static (long Ticks, long Count) ReleaseStats =>
        (Interlocked.Read(ref _releaseTicks), Interlocked.Read(ref _releasedCount));

    private static DriverIdentity CachedDriverIdentity(ID3D12Device device)
    {
        nint pointer = device.NativePointer;
        lock (Gate)
            if (Drivers.TryGetValue(pointer, out var known)) return known;
        var identity = ReadDriverIdentity(device);
        lock (Gate)
            Drivers.TryAdd(pointer, identity);
        return identity;
    }

    private static DriverIdentity ReadDriverIdentity(ID3D12Device device)
    {
        try
        {
            using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory4>(false);
            using var adapter = factory.EnumAdapterByLuid<IDXGIAdapter1>(System.Runtime.CompilerServices.Unsafe.BitCast<long, Vortice.Luid>(device.AdapterLuid));
            var info = adapter.Description1;
            bool available = adapter.CheckInterfaceSupport(typeof(IDXGIDevice).GUID, out long driver).Success && driver != 0;
            string key = FormattableString.Invariant($"{device.AdapterLuid:X16}/{info.VendorId:X8}/{info.DeviceId:X8}/{info.SubsystemId:X8}/{info.Revision:X8}/{driver:X16}/{Environment.OSVersion.Version}");
            string driverVersion;
            if (available)
            {
                ulong raw = unchecked((ulong)driver);
                driverVersion = FormattableString.Invariant($"{(raw >> 48) & 0xFFFF}.{(raw >> 32) & 0xFFFF}.{(raw >> 16) & 0xFFFF}.{raw & 0xFFFF}");
            }
            else
            {
                driverVersion = "unknown";
            }
            string label = FormattableString.Invariant($"0x{info.VendorId:X4}:0x{info.DeviceId:X4} driver={driverVersion}");
            return new DriverIdentity(key, label, available);
        }
        catch (SharpGenException caughtException)
        {
            AppLog.Caught(caughtException);
            return new DriverIdentity(device.AdapterLuid.ToString(),
                FormattableString.Invariant($"luid=0x{device.AdapterLuid:X16} driver=unknown"), false);
        }
    }
    internal static int MemoryHits { get; private set; }
    internal static int DiskHits { get; private set; }
    internal static int Created { get; private set; }

    internal static ID3D12RootSignature CreateRootSignature(ID3D12Device device, RootSignatureDescription1 description, out string layoutKey)
    {
        var error = D3D12.D3D12SerializeVersionedRootSignature(new VersionedRootSignatureDescription(description), out var serialized);
        using (serialized)
        {
            if (serialized == null) throw new InvalidOperationException(error ?? "Could not serialize the D3D12 root signature.");
            layoutKey = Convert.ToHexString(SHA256.HashData(serialized.AsSpan()));
            return device.CreateRootSignature(0, serialized);
        }
    }

    // layout identifies the root signature and fixed pipeline variant at the call site. Shader edits invalidate automatically.
    internal static ID3D12PipelineState Create(ID3D12Device device, GraphicsPipelineStateDescription description, string layout)
        => CreateGraphicsCore(device, description, layout, Generation);

    internal static ID3D12PipelineState CreateBackgroundGraphics(ID3D12Device device, GraphicsPipelineStateDescription description,
        string layout, long generation)
        => CreateGraphicsCore(device, description, layout, generation);

    private static ID3D12PipelineState CreateGraphicsCore(ID3D12Device device, GraphicsPipelineStateDescription description,
        string layout, long generation)
    {
        var driver = CachedDriverIdentity(device);
        string key = GraphicsKey(driver.Key, layout, description);
        var identity = (device.NativePointer, key);
        var flightKey = (identity, generation);
        while (true)
        {
            TaskCompletionSource? waiter;
            TaskCompletionSource? owner = null;
            lock (Gate)
            {
                if (generation == _cacheGeneration && Pipelines.TryGetValue(identity, out var existing))
                {
                    MemoryHits++;
                    return existing.Pipeline.QueryInterface<ID3D12PipelineState>();
                }
                if (!InFlight.TryGetValue(flightKey, out waiter))
                {
                    owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    InFlight.Add(flightKey, owner);
                }
            }
            if (owner == null)
            {
                waiter!.Task.GetAwaiter().GetResult();
                continue;
            }
            try
            {
                // Graphics stages on other workers may still need the cache while the driver builds this PSO.
                var pipeline = BuildGraphics(device, description, key, driver.Persistent, generation);
                lock (Gate)
                {
                    if (generation == _cacheGeneration && !Pipelines.ContainsKey(identity))
                        Pipelines.Add(identity, new CachedPipeline(pipeline.QueryInterface<ID3D12PipelineState>(), layout));
                }
                return pipeline;
            }
            finally
            {
                lock (Gate)
                {
                    if (InFlight.TryGetValue(flightKey, out var current) && ReferenceEquals(current, owner))
                        InFlight.Remove(flightKey);
                }
                owner.TrySetResult();
            }
        }
    }

    private static string GraphicsKey(string driver, string layout, GraphicsPipelineStateDescription description)
    {
        string material = "graphics-pso-v2\n" + driver + "\n" + layout + "\n"
            + Convert.ToHexString(SHA256.HashData(description.VertexShader.Span)) + "\n"
            + Convert.ToHexString(SHA256.HashData(description.PixelShader.Span));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private static unsafe ID3D12PipelineState BuildGraphics(ID3D12Device device, GraphicsPipelineStateDescription description,
        string key, bool persistent, long generation)
    {
        byte[]? cached = persistent ? RenderCacheFile.Read(CacheDirectory, key, 64 * 1024 * 1024) : null;
        if (cached != null)
            fixed (byte* pointer = cached)
            {
                description.CachedPSO = new CachedPipelineState { CachedBlob = (nint)pointer, CachedBlobSizeInBytes = (nuint)cached.Length };
                try
                {
                    var restored = device.CreateGraphicsPipelineState(description);
                    lock (Gate) DiskHits++;
                    return restored;
                }
                // Cached PSOs are driver-specific. An upgrade or incompatible blob simply rebuilds this pipeline.
                catch (SharpGenException error) { AppLog.Caught(error); }
                finally { description.CachedPSO = default; }
            }
        var pipeline = device.CreateGraphicsPipelineState(description);
        lock (Gate) Created++;
        if (persistent) Save(pipeline, key, generation);
        return pipeline;
    }

    internal static void ClearForRebuild()
    {
        ReleaseDeviceCache();
        lock (DiskGate)
            RenderCacheFile.Clear(CacheDirectory);
    }

    // A trace PSO can take seconds to compile. Its worker owns the returned COM reference
    // and must not serialize unrelated graphics/preview PSOs behind that driver call.
    internal static ID3D12PipelineState CreateBackgroundCompute(ID3D12Device device, ComputePipelineStateDescription description,
        string layout, long generation)
        => CreateComputeCore(device, description, layout, generation);

    internal static ID3D12PipelineState Create(ID3D12Device device, ComputePipelineStateDescription description, string layout)
        => CreateComputeCore(device, description, layout, Generation);

    private static ID3D12PipelineState CreateComputeCore(ID3D12Device device, ComputePipelineStateDescription description,
        string layout, long generation)
    {
        var driver = CachedDriverIdentity(device);
        string key = ComputeKey(driver.Key, layout, description);
        var identity = (device.NativePointer, key);
        var flightKey = (identity, generation);
        while (true)
        {
            TaskCompletionSource? waiter;
            TaskCompletionSource? owner = null;
            lock (Gate)
            {
                if (generation == _cacheGeneration && Pipelines.TryGetValue(identity, out var existing))
                {
                    MemoryHits++;
                    return existing.Pipeline.QueryInterface<ID3D12PipelineState>();
                }
                if (!InFlight.TryGetValue(flightKey, out waiter))
                {
                    owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    InFlight.Add(flightKey, owner);
                }
            }
            if (owner == null)
            {
                waiter!.Task.GetAwaiter().GetResult();
                continue;
            }
            try
            {
                var pipeline = BuildCompute(device, description, key, driver.Persistent, generation);
                lock (Gate)
                {
                    if (generation == _cacheGeneration && !Pipelines.ContainsKey(identity))
                        Pipelines.Add(identity, new CachedPipeline(pipeline.QueryInterface<ID3D12PipelineState>(), layout));
                }
                return pipeline;
            }
            finally
            {
                lock (Gate)
                {
                    if (InFlight.TryGetValue(flightKey, out var current) && ReferenceEquals(current, owner))
                        InFlight.Remove(flightKey);
                }
                owner.TrySetResult();
            }
        }
    }

    private static string ComputeKey(string driver, string layout, ComputePipelineStateDescription description)
    {
        string material = "compute-pso-v1\n" + driver + "\n" + layout + "\n"
            + Convert.ToHexString(SHA256.HashData(description.ComputeShader.Span));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private static unsafe ID3D12PipelineState BuildCompute(ID3D12Device device, ComputePipelineStateDescription description,
        string key, bool persistent, long generation)
    {
        byte[]? cached = persistent ? RenderCacheFile.Read(CacheDirectory, key, 64 * 1024 * 1024) : null;
        if (cached != null)
            fixed (byte* pointer = cached)
            {
                description.CachedPSO = new CachedPipelineState { CachedBlob = (nint)pointer, CachedBlobSizeInBytes = (nuint)cached.Length };
                try
                {
                    var restored = device.CreateComputePipelineState(description);
                    lock (Gate) DiskHits++;
                    return restored;
                }
                catch (SharpGenException error) { AppLog.Caught(error); }
                finally { description.CachedPSO = default; }
            }
        var pipeline = device.CreateComputePipelineState(description);
        lock (Gate) Created++;
        if (persistent) Save(pipeline, key, generation);
        return pipeline;
    }

    private static void Save(ID3D12PipelineState pipeline, string key, long generation)
    {
        try
        {
            using var blob = pipeline.CachedBlob;
            byte[] bytes = new byte[checked((int)(ulong)blob.BufferSize)];
            Marshal.Copy(blob.BufferPointer, bytes, 0, bytes.Length);
            lock (DiskGate)
                if (Interlocked.Read(ref _cacheGeneration) == generation)
                    RenderCacheFile.Write(CacheDirectory, key, bytes);
        }
        catch (SharpGenException error) { AppLog.Caught(error); }
    }

    /// <summary>Releases cache-owned references. Live effects retain separate COM references;
    /// the last device lease also calls this after every owning renderer has drained.</summary>
    internal static void ReleaseDeviceCache()
    {
        List<CachedPipeline> entries;
        string driverSummary;
        int diskHits;
        int created;
        int memoryHits;
        lock (Gate)
        {
            Interlocked.Increment(ref _cacheGeneration);
            entries = new List<CachedPipeline>(Pipelines.Count);
            entries.AddRange(Pipelines.Values);
            driverSummary = FormatDrivers(Drivers.Values);
            diskHits = DiskHits;
            created = Created;
            memoryHits = MemoryHits;
            Pipelines.Clear();
            Drivers.Clear();
        }
        DisposePipelines(entries, "all", driverSummary, diskHits, created, memoryHits);
    }

    internal static void ReleaseDeviceCache(nint devicePointer)
    {
        List<CachedPipeline>? entries = null;
        string driverSummary;
        int diskHits;
        int created;
        int memoryHits;
        lock (Gate)
        {
            List<(nint Device, string Key)>? remove = null;
            foreach (var entry in Pipelines)
            {
                if (entry.Key.Device != devicePointer) continue;
                (entries ??= []).Add(entry.Value);
                (remove ??= []).Add(entry.Key);
            }
            if (remove != null)
                foreach (var key in remove) Pipelines.Remove(key);
            driverSummary = Drivers.Remove(devicePointer, out var driver)
                ? driver.Label
                : FormattableString.Invariant($"device=0x{devicePointer:X}");
            diskHits = DiskHits;
            created = Created;
            memoryHits = MemoryHits;
        }
        if (entries != null)
            DisposePipelines(entries, FormattableString.Invariant($"device=0x{devicePointer:X}"),
                driverSummary, diskHits, created, memoryHits);
    }

    private static string FormatDrivers(ICollection<DriverIdentity> drivers)
    {
        if (drivers.Count == 0) return "none";
        var sb = new StringBuilder();
        foreach (var driver in drivers)
        {
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(driver.Label);
        }
        return sb.ToString();
    }

    private static void DisposePipelines(List<CachedPipeline> entries, string scope, string driverSummary,
        int diskHits, int created, int memoryHits)
    {
        if (entries.Count == 0) return;
        long totalStart = Stopwatch.GetTimestamp();
        int retained = 0;
        double maxMs = 0;
        string maxLayout = string.Empty;
        List<(double Ms, string Layout)>? slow = null;
        foreach (var entry in entries)
        {
            if (_processExiting && entry.Layout.StartsWith("Machi/Trace/", StringComparison.Ordinal))
            {
                lock (Gate) ProcessLifetimePipelines.Add(entry.Pipeline);
                retained++;
                continue;
            }
            long itemStart = Stopwatch.GetTimestamp();
            try { entry.Pipeline.Dispose(); }
            catch (Exception error) { AppLog.Caught(error, $"GPU pipeline disposal ({entry.Layout})"); }
            double itemMs = Stopwatch.GetElapsedTime(itemStart).TotalMilliseconds;
            if (itemMs > maxMs)
            {
                maxMs = itemMs;
                maxLayout = entry.Layout;
            }
            if (itemMs >= 100.0)
                (slow ??= []).Add((itemMs, entry.Layout));
        }
        long elapsedTicks = Stopwatch.GetTimestamp() - totalStart;
        double totalMs = Stopwatch.GetElapsedTime(0, Math.Max(0, elapsedTicks)).TotalMilliseconds;
        Interlocked.Add(ref _releaseTicks, Math.Max(0, elapsedTicks));
        Interlocked.Add(ref _releasedCount, entries.Count - retained);

        var message = new StringBuilder();
        message.Append(FormattableString.Invariant(
            $"GPU pipeline cache release: scope={scope}, count={entries.Count - retained}, processLifetime={retained}, elapsed={totalMs:F1}ms, max={maxMs:F1}ms ({maxLayout}), driver=[{driverSummary}], stats=(diskHits={diskHits}, created={created}, memoryHits={memoryHits})"));
        if (slow != null)
        {
            slow.Sort(static (a, b) => b.Ms.CompareTo(a.Ms));
            message.Append(", slow=[");
            int limit = Math.Min(slow.Count, 8);
            for (int i = 0; i < limit; i++)
            {
                if (i > 0) message.Append(", ");
                message.Append(FormattableString.Invariant($"{slow[i].Layout}={slow[i].Ms:F1}ms"));
            }
            if (slow.Count > limit)
                message.Append(FormattableString.Invariant($", ... +{slow.Count - limit} more"));
            message.Append(']');
        }
        message.Append('.');
        AppLog.Info(message.ToString());
    }
}
