using ComputeSharp;
using ComputeSharp.Interop;
using System;
using System.Diagnostics;
using System.Threading;
using Vortice.Direct3D12;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Rendering;

/// <summary>Keeps each ComputeSharp device instance alive while warmup or a renderer owns resources.</summary>
internal sealed class GpuDeviceLease : IDisposable
{
    private sealed class SharedDevice
    {
        internal readonly object CapabilityGate = new();
        internal readonly GraphicsDevice Device;
        internal nint DevicePointer;
        internal int Owners;
        internal nint ReconstructionDevice;
        internal bool RetentionAttempted;
        internal bool Invalidated;
        internal long ReconstructionCapabilityState;

        internal SharedDevice(GraphicsDevice device) => Device = device;
    }

    private static readonly object Gate = new();
    private static SharedDevice? _current;
    private static readonly System.Collections.Generic.HashSet<GraphicsDevice> Retired =
        new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
    private readonly SharedDevice _shared;
    private bool _disposed;
    internal GraphicsDevice Device => _shared.Device;

    private GpuDeviceLease(SharedDevice shared) => _shared = shared;

    internal unsafe ID3D12Device OpenNativeDevice()
    {
        Guid deviceId = new("189819F1-1DB6-4B57-BE54-1821339B85F7");
        void* native = null;
        InteropServices.GetID3D12Device(Device, &deviceId, &native);
        lock (Gate)
        {
            if (_shared.DevicePointer == 0) _shared.DevicePointer = (nint)native;
            if (!_shared.RetentionAttempted)
            {
                _shared.RetentionAttempted = true;
                if (TemporalReconstruction.RetainDevice((nint)native)) _shared.ReconstructionDevice = (nint)native;
            }
        }
        return new ID3D12Device((nint)native);
    }

    internal (uint Known, uint Supported) GetKnownReconstructionCapabilities()
    {
        ulong packed = (ulong)Volatile.Read(ref _shared.ReconstructionCapabilityState);
        return ((uint)(packed >> 32), (uint)packed);
    }

    internal (uint Known, uint Supported) GetReconstructionCapabilities(ID3D12Device device, uint requiredMask)
    {
        requiredMask &= TemporalReconstruction.AllCapabilitiesMask;
        var (known, supported) = GetKnownReconstructionCapabilities();
        if ((known & requiredMask) == requiredMask) return (known, supported);

        // SDK discovery can block for a while. Device acquisition and release of other
        // owners must remain independent so they can start rendering spatially.
        lock (_shared.CapabilityGate)
        {
            (known, supported) = GetKnownReconstructionCapabilities();
            uint missing = requiredMask & ~known;
            if (missing != 0)
            {
                uint found = TemporalReconstruction.Capabilities(device, missing);
                known |= missing;
                supported |= found & missing;
                ulong packed = ((ulong)known << 32) | supported;
                Volatile.Write(ref _shared.ReconstructionCapabilityState, (long)packed);
            }
            return (known, supported);
        }
    }

    internal uint GetReconstructionCapabilities(ID3D12Device device) =>
        GetReconstructionCapabilities(device, TemporalReconstruction.AllCapabilitiesMask).Supported;

    internal void Invalidate()
    {
        lock (Gate)
        {
            if (!_disposed && !_shared.Invalidated && IsDeviceLost(Device)) Retire(_shared);
        }
    }

    // Called under Gate. ComputeSharp can keep returning the same default object
    // while another window owns it. Never create a second owner count for it.
    private static void Retire(SharedDevice shared)
    {
        shared.Invalidated = true;
        Retired.Add(shared.Device);
        if (ReferenceEquals(_current, shared)) _current = null;
    }

    private static unsafe bool IsDeviceLost(GraphicsDevice device)
    {
        try
        {
            Guid deviceId = new("189819F1-1DB6-4B57-BE54-1821339B85F7");
            void* native = null;
            InteropServices.GetID3D12Device(device, &deviceId, &native);
            if (native == null) return true;
            using var nativeDevice = new ID3D12Device((nint)native);
            return nativeDevice.DeviceRemovedReason.Failure;
        }
        catch (Exception)
        {
            return true;
        }
    }

    internal static GpuDeviceLease Acquire()
    {
        lock (Gate)
        {
            if (_current != null && IsDeviceLost(_current.Device)) Retire(_current);
            if (_current == null)
            {
                var device = GraphicsDevice.GetDefault();
                if (Retired.Contains(device))
                    throw new InvalidOperationException("The removed graphics device is still draining.");
                _current = new SharedDevice(device);
            }
            _current.Owners++;
            return new GpuDeviceLease(_current);
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (--_shared.Owners != 0) return;
            Retired.Remove(Device);
            if (ReferenceEquals(_current, _shared)) _current = null;
            Volatile.Write(ref _shared.ReconstructionCapabilityState, 0);
            nint reconstructionDevice = _shared.ReconstructionDevice;
            _shared.ReconstructionDevice = 0;
            _shared.RetentionAttempted = false;
            long totalStart = Stopwatch.GetTimestamp();
            double reconstructionMs = 0;
            double pipelineCacheMs = 0;
            double deviceDisposeMs = 0;
            try
            {
                if (reconstructionDevice != 0)
                {
                    long stageStart = Stopwatch.GetTimestamp();
                    try { TemporalReconstruction.ReleaseDevice(reconstructionDevice); }
                    finally { reconstructionMs = Stopwatch.GetElapsedTime(stageStart).TotalMilliseconds; }
                }
            }
            finally
            {
                try
                {
                    long stageStart = Stopwatch.GetTimestamp();
                    try
                    {
                        if (_shared.Invalidated && _current != null && _shared.DevicePointer != 0)
                            GpuPipelineCache.ReleaseDeviceCache(_shared.DevicePointer);
                        else
                            GpuPipelineCache.ReleaseDeviceCache();
                    }
                    finally { pipelineCacheMs = Stopwatch.GetElapsedTime(stageStart).TotalMilliseconds; }
                }
                finally
                {
                    long stageStart = Stopwatch.GetTimestamp();
                    try { _shared.Device.Dispose(); }
                    finally
                    {
                        deviceDisposeMs = Stopwatch.GetElapsedTime(stageStart).TotalMilliseconds;
                        double totalMs = Stopwatch.GetElapsedTime(totalStart).TotalMilliseconds;
                        AppLog.Info(FormattableString.Invariant(
                            $"GPU device lease released: total={totalMs:F1}ms, reconstruction={reconstructionMs:F1}ms, pipelineCache={pipelineCacheMs:F1}ms, device={deviceDisposeMs:F1}ms."));
                    }
                }
            }
        }
    }
}
