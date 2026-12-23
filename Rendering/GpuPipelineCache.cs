using WinExSpectrumTest.Service;
using System;
using System.Collections.Generic;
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
    private static readonly Dictionary<(nint Device, string Key), ID3D12PipelineState> Pipelines = new();
    private static readonly Dictionary<((nint Device, string Key) Identity, long Generation), TaskCompletionSource> InFlight = new();
    private static readonly Dictionary<nint, (string Key, bool Persistent)> Drivers = new();
    private static (string Key, bool Persistent) CachedDriverIdentity(ID3D12Device device)
    {
        nint pointer = device.NativePointer;
        lock (Gate)
            if (Drivers.TryGetValue(pointer, out var known)) return known;
        var identity = ReadDriverIdentity(device);
        lock (Gate)
            Drivers.TryAdd(pointer, identity);
        return identity;
    }

    private static (string Key, bool Persistent) ReadDriverIdentity(ID3D12Device device)
    {
        (string, bool) identity;
        try
        {
            using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory4>(false);
            using var adapter = factory.EnumAdapterByLuid<IDXGIAdapter1>(System.Runtime.CompilerServices.Unsafe.BitCast<long, Vortice.Luid>(device.AdapterLuid));
            var info = adapter.Description1;
            bool available = adapter.CheckInterfaceSupport(typeof(IDXGIDevice).GUID, out long driver).Success && driver != 0;
            identity = (FormattableString.Invariant($"{device.AdapterLuid:X16}/{info.VendorId:X8}/{info.DeviceId:X8}/{info.SubsystemId:X8}/{info.Revision:X8}/{driver:X16}/{Environment.OSVersion.Version}"), available);
        }
        catch (SharpGenException caughtException) { AppLog.Caught(caughtException); identity = (device.AdapterLuid.ToString(), false); }
        return identity;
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
                    return existing.QueryInterface<ID3D12PipelineState>();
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
                        Pipelines.Add(identity, pipeline.QueryInterface<ID3D12PipelineState>());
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
                    return existing.QueryInterface<ID3D12PipelineState>();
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
                        Pipelines.Add(identity, pipeline.QueryInterface<ID3D12PipelineState>());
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
        lock (Gate)
        {
            Interlocked.Increment(ref _cacheGeneration);
            foreach (var pipeline in Pipelines.Values) pipeline.Dispose();
            Pipelines.Clear();
            Drivers.Clear();
        }
    }

    internal static void ReleaseDeviceCache(nint devicePointer)
    {
        lock (Gate)
        {
            List<(nint Device, string Key)>? remove = null;
            foreach (var entry in Pipelines)
            {
                if (entry.Key.Device != devicePointer) continue;
                entry.Value.Dispose();
                (remove ??= []).Add(entry.Key);
            }
            if (remove != null)
                foreach (var key in remove) Pipelines.Remove(key);
            Drivers.Remove(devicePointer);
        }
    }
}
