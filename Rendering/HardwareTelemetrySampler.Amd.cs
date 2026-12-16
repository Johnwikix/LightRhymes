using System;
using System.Globalization;
using System.Runtime.InteropServices;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Rendering;

internal sealed partial class HardwareTelemetrySampler
{
    // ---- AMD Device Library eXtra (ADLX / amdadlx64.dll, no admin required) ----

    internal sealed unsafe class AdlxProbe : IGpuTelemetryProbe
    {
        private const int AdlxOk = 0;

        private nint _library;
        private bool _initialized;
        private AdlxSystem* _system; // Singleton owned by ADLX runtime; never Release().
        private AdlxPerfMonServices* _perfServices;
        private AdlxGpu* _gpu;
        private string? _deviceName;
        private ulong? _totalVramBytes;

        private delegate* unmanaged[Cdecl]<int> _terminate;

        public bool IsAvailable => _perfServices != null && _gpu != null;

        internal AdlxProbe(uint preferredDeviceId, uint preferredSubsystemId, string? preferredAdapterName)
        {
            if (!NativeLibrary.TryLoad("amdadlx64.dll", out _library)) return;
            try
            {
                var queryFullVersion = (delegate* unmanaged[Cdecl]<ulong*, int>)GetProc("ADLXQueryFullVersion");
                var init = (delegate* unmanaged[Cdecl]<ulong, AdlxSystem**, int>)GetProc("ADLXInitialize");
                var initCompat = (delegate* unmanaged[Cdecl]<ulong, AdlxSystem**, int>)GetProc("ADLXInitializeWithIncompatibleDriver");
                _terminate = (delegate* unmanaged[Cdecl]<int>)GetProc("ADLXTerminate");

                if (queryFullVersion == null || init == null || _terminate == null)
                {
                    Dispose();
                    return;
                }

                ulong version = 0;
                if (queryFullVersion(&version) != AdlxOk || version == 0)
                    version = (1UL << 48);

                AdlxSystem* system = null;
                int res = init(version, &system);
                if ((res != AdlxOk || system == null) && initCompat != null)
                {
                    system = null;
                    res = initCompat(version, &system);
                }

                // Only own the lifetime when ADLXInitialize returns ADLX_OK (do not attach to or terminate an external session).
                if (res != AdlxOk || system == null)
                {
                    Dispose();
                    return;
                }

                _initialized = true;
                if (!BindSystem(system, preferredDeviceId, preferredSubsystemId, preferredAdapterName))
                    Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Caught(ex, "ADLX initialization failed.");
                Dispose();
            }
        }

        // Exposed for offscreen COM vtable verification without loading amdadlx64.dll.
        internal AdlxProbe(AdlxSystem* system, uint preferredDeviceId, uint preferredSubsystemId, string? preferredAdapterName)
        {
            if (system == null || !BindSystem(system, preferredDeviceId, preferredSubsystemId, preferredAdapterName))
                Dispose();
        }

        private bool BindSystem(AdlxSystem* system, uint preferredDeviceId, uint preferredSubsystemId, string? preferredAdapterName)
        {
            _system = system;
            AdlxPerfMonServices* perfServices = null;
            if (system->Vtbl->GetPerformanceMonitoringServices(system, &perfServices) != AdlxOk || perfServices == null)
                return false;
            _perfServices = perfServices;

            AdlxGpuList* gpus = null;
            if (system->Vtbl->GetGPUs(system, &gpus) != AdlxOk || gpus == null)
                return false;

            try
            {
                uint count = gpus->Vtbl->Size(gpus);
                if (count == 0 || count > 32) return false;

                AdlxGpu* bestGpu = null;
                string? bestName = null;
                ulong? bestVram = null;
                int bestScore = -1;

                for (uint i = 0; i < count; i++)
                {
                    AdlxGpu* candidate = null;
                    if (gpus->Vtbl->AtGpuList(gpus, i, &candidate) != AdlxOk || candidate == null)
                        continue;

                    bool keep = false;
                    try
                    {
                        string? name = ReadGpuString(candidate, candidate->Vtbl->Name);
                        bool devMatch = preferredDeviceId != 0
                            && TryParseHexId(ReadGpuString(candidate, candidate->Vtbl->DeviceId), out uint devId)
                            && devId == preferredDeviceId;
                        bool subSysMatch = preferredSubsystemId != 0
                            && TryParseHexId(ReadGpuString(candidate, candidate->Vtbl->SubSystemId), out uint subId)
                            && TryParseHexId(ReadGpuString(candidate, candidate->Vtbl->SubSystemVendorId), out uint subVendor)
                            && ((subId << 16) | (subVendor & 0xFFFF)) == preferredSubsystemId;
                        bool nameMatch = !string.IsNullOrWhiteSpace(preferredAdapterName) && !string.IsNullOrWhiteSpace(name)
                            && (preferredAdapterName.Contains(name, StringComparison.OrdinalIgnoreCase)
                                || name.Contains(preferredAdapterName, StringComparison.OrdinalIgnoreCase));

                        int score = devMatch && (subSysMatch || nameMatch) ? 3
                            : devMatch ? 2
                            : nameMatch ? 1
                            : bestGpu == null ? 0 : -1;

                        if (score > bestScore)
                        {
                            if (bestGpu != null) bestGpu->Vtbl->Release((nint)bestGpu);
                            bestGpu = candidate;
                            bestScore = score;
                            bestName = name;
                            uint vramMb = 0;
                            bestVram = candidate->Vtbl->TotalVram(candidate, &vramMb) == AdlxOk && vramMb > 0
                                ? vramMb * 1024UL * 1024UL
                                : null;
                            keep = true;
                        }
                    }
                    finally
                    {
                        if (!keep) candidate->Vtbl->Release((nint)candidate);
                    }
                }

                if (bestGpu == null) return false;
                _gpu = bestGpu;
                _deviceName = bestName;
                _totalVramBytes = bestVram;
                return true;
            }
            finally
            {
                gpus->Vtbl->Release((nint)gpus);
            }
        }

        public void Prime() { }

        public bool TrySample(out GpuTelemetrySample sample)
        {
            sample = default;
            if (!IsAvailable) return false;

            AdlxGpuMetrics* metrics = null;
            if (_perfServices->Vtbl->GetCurrentGPUMetrics(_perfServices, _gpu, &metrics) != AdlxOk || metrics == null)
                return false;

            try
            {
                double? util = null;
                double rawUtil = 0;
                if (metrics->Vtbl->GpuUsage(metrics, &rawUtil) == AdlxOk && double.IsFinite(rawUtil) && rawUtil >= 0)
                    util = Math.Clamp(rawUtil, 0.0, 100.0);

                double? clock = null;
                int rawClock = 0;
                if (metrics->Vtbl->GpuClockSpeed(metrics, &rawClock) == AdlxOk && rawClock is > 0 and < 10000)
                    clock = rawClock;

                double? temp = null;
                double rawTemp = 0;
                if (metrics->Vtbl->GpuTemperature(metrics, &rawTemp) == AdlxOk && double.IsFinite(rawTemp) && rawTemp is > 0 and < 150)
                    temp = rawTemp;
                else if (metrics->Vtbl->GpuHotspotTemperature(metrics, &rawTemp) == AdlxOk && double.IsFinite(rawTemp) && rawTemp is > 0 and < 150)
                    temp = rawTemp;

                double? power = null;
                double rawPower = 0;
                if (metrics->Vtbl->GpuTotalBoardPower(metrics, &rawPower) == AdlxOk && double.IsFinite(rawPower) && rawPower is >= 0.05 and < 2000)
                    power = rawPower;
                else if (metrics->Vtbl->GpuPower(metrics, &rawPower) == AdlxOk && double.IsFinite(rawPower) && rawPower is >= 0.05 and < 2000)
                    power = rawPower;

                ulong? memUsed = null;
                int rawVramMb = 0;
                if (metrics->Vtbl->GpuVram(metrics, &rawVramMb) == AdlxOk && rawVramMb > 0)
                    memUsed = (ulong)rawVramMb * 1024UL * 1024UL;

                sample = new GpuTelemetrySample(
                    _deviceName,
                    util,
                    clock,
                    power,
                    temp,
                    memUsed,
                    _totalVramBytes,
                    PreferUtilizationOverPdh: true);
                return util.HasValue || clock.HasValue || power.HasValue || temp.HasValue || memUsed.HasValue;
            }
            finally
            {
                metrics->Vtbl->Release((nint)metrics);
            }
        }

        private static string? ReadGpuString(AdlxGpu* gpu, delegate* unmanaged[Stdcall]<AdlxGpu*, byte**, int> getter)
        {
            byte* ptr = null;
            return getter(gpu, &ptr) == AdlxOk && ptr != null
                ? Marshal.PtrToStringUTF8((nint)ptr)?.Trim()
                : null;
        }

        private static bool TryParseHexId(string? text, out uint value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var span = text.AsSpan().Trim();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) span = span[2..];
            return uint.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        private nint GetProc(string name) => NativeLibrary.TryGetExport(_library, name, out nint addr) ? addr : 0;

        public void Dispose()
        {
            if (_gpu != null)
            {
                try { _gpu->Vtbl->Release((nint)_gpu); }
                catch (Exception ex) { AppLog.Caught(ex); }
                _gpu = null;
            }
            if (_perfServices != null)
            {
                try { _perfServices->Vtbl->Release((nint)_perfServices); }
                catch (Exception ex) { AppLog.Caught(ex); }
                _perfServices = null;
            }
            _system = null;
            if (_initialized && _terminate != null)
            {
                try { _terminate(); }
                catch (Exception ex) { AppLog.Caught(ex); }
            }
            _initialized = false;
            _terminate = null;
            if (_library != 0)
            {
                NativeLibrary.Free(_library);
                _library = 0;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct AdlxSystem
    {
        public AdlxSystemVtbl* Vtbl;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct AdlxSystemVtbl
    {
        public delegate* unmanaged[Stdcall]<AdlxSystem*, int*, int> GetHybridGraphicsType;
        public delegate* unmanaged[Stdcall]<AdlxSystem*, AdlxGpuList**, int> GetGPUs;
        public delegate* unmanaged[Stdcall]<AdlxSystem*, char*, void**, int> QueryInterface;
        public delegate* unmanaged[Stdcall]<AdlxSystem*, void**, int> GetDisplaysServices;
        public delegate* unmanaged[Stdcall]<AdlxSystem*, void**, int> GetDesktopsServices;
        public delegate* unmanaged[Stdcall]<AdlxSystem*, void**, int> GetGPUsChangedHandling;
        public delegate* unmanaged[Stdcall]<AdlxSystem*, int, int, void*, char*, int> EnableLog;
        public delegate* unmanaged[Stdcall]<AdlxSystem*, void**, int> Get3DSettingsServices;
        public delegate* unmanaged[Stdcall]<AdlxSystem*, void**, int> GetGPUTuningServices;
        public delegate* unmanaged[Stdcall]<AdlxSystem*, AdlxPerfMonServices**, int> GetPerformanceMonitoringServices;
        public delegate* unmanaged[Stdcall]<AdlxSystem*, uint*, int> TotalSystemRAM;
        public delegate* unmanaged[Stdcall]<AdlxSystem*, AdlxGpu*, void**, int> GetI2C;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct AdlxGpuList
    {
        public AdlxGpuListVtbl* Vtbl;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct AdlxGpuListVtbl
    {
        public delegate* unmanaged[Stdcall]<nint, int> Acquire;
        public delegate* unmanaged[Stdcall]<nint, int> Release;
        public delegate* unmanaged[Stdcall]<nint, char*, void**, int> QueryInterface;
        public delegate* unmanaged[Stdcall]<AdlxGpuList*, uint> Size;
        public delegate* unmanaged[Stdcall]<AdlxGpuList*, byte> Empty;
        public delegate* unmanaged[Stdcall]<AdlxGpuList*, uint> Begin;
        public delegate* unmanaged[Stdcall]<AdlxGpuList*, uint> End;
        public delegate* unmanaged[Stdcall]<AdlxGpuList*, uint, void**, int> At;
        public delegate* unmanaged[Stdcall]<AdlxGpuList*, int> Clear;
        public delegate* unmanaged[Stdcall]<AdlxGpuList*, int> RemoveBack;
        public delegate* unmanaged[Stdcall]<AdlxGpuList*, void*, int> AddBack;
        public delegate* unmanaged[Stdcall]<AdlxGpuList*, uint, AdlxGpu**, int> AtGpuList;
        public delegate* unmanaged[Stdcall]<AdlxGpuList*, AdlxGpu*, int> AddBackGpuList;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct AdlxGpu
    {
        public AdlxGpuVtbl* Vtbl;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct AdlxGpuVtbl
    {
        public delegate* unmanaged[Stdcall]<nint, int> Acquire;
        public delegate* unmanaged[Stdcall]<nint, int> Release;
        public delegate* unmanaged[Stdcall]<nint, char*, void**, int> QueryInterface;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, byte**, int> VendorId;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, int*, int> AsicFamilyType;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, int*, int> Type;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, byte*, int> IsExternal;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, byte**, int> Name;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, byte**, int> DriverPath;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, byte**, int> PnpString;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, byte*, int> HasDesktops;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, uint*, int> TotalVram;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, byte**, int> VramType;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, byte**, byte**, byte**, int> BiosInfo;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, byte**, int> DeviceId;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, byte**, int> RevisionId;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, byte**, int> SubSystemId;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, byte**, int> SubSystemVendorId;
        public delegate* unmanaged[Stdcall]<AdlxGpu*, int*, int> UniqueId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct AdlxPerfMonServices
    {
        public AdlxPerfMonServicesVtbl* Vtbl;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct AdlxPerfMonServicesVtbl
    {
        public delegate* unmanaged[Stdcall]<nint, int> Acquire;
        public delegate* unmanaged[Stdcall]<nint, int> Release;
        public delegate* unmanaged[Stdcall]<nint, char*, void**, int> QueryInterface;
        public nint GetSamplingIntervalRange;
        public nint SetSamplingInterval;
        public nint GetSamplingInterval;
        public nint GetMaxPerformanceMetricsHistorySizeRange;
        public nint SetMaxPerformanceMetricsHistorySize;
        public nint GetMaxPerformanceMetricsHistorySize;
        public nint ClearPerformanceMetricsHistory;
        public nint GetCurrentPerformanceMetricsHistorySize;
        public nint StartPerformanceMetricsTracking;
        public nint StopPerformanceMetricsTracking;
        public nint GetAllMetricsHistory;
        public nint GetGPUMetricsHistory;
        public nint GetSystemMetricsHistory;
        public nint GetFPSHistory;
        public nint GetCurrentAllMetrics;
        public delegate* unmanaged[Stdcall]<AdlxPerfMonServices*, AdlxGpu*, AdlxGpuMetrics**, int> GetCurrentGPUMetrics;
        public nint GetCurrentSystemMetrics;
        public nint GetCurrentFPS;
        public nint GetSupportedGPUMetrics;
        public nint GetSupportedSystemMetrics;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct AdlxGpuMetrics
    {
        public AdlxGpuMetricsVtbl* Vtbl;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct AdlxGpuMetricsVtbl
    {
        public delegate* unmanaged[Stdcall]<nint, int> Acquire;
        public delegate* unmanaged[Stdcall]<nint, int> Release;
        public delegate* unmanaged[Stdcall]<nint, char*, void**, int> QueryInterface;
        public delegate* unmanaged[Stdcall]<AdlxGpuMetrics*, long*, int> TimeStamp;
        public delegate* unmanaged[Stdcall]<AdlxGpuMetrics*, double*, int> GpuUsage;
        public delegate* unmanaged[Stdcall]<AdlxGpuMetrics*, int*, int> GpuClockSpeed;
        public delegate* unmanaged[Stdcall]<AdlxGpuMetrics*, int*, int> GpuVramClockSpeed;
        public delegate* unmanaged[Stdcall]<AdlxGpuMetrics*, double*, int> GpuTemperature;
        public delegate* unmanaged[Stdcall]<AdlxGpuMetrics*, double*, int> GpuHotspotTemperature;
        public delegate* unmanaged[Stdcall]<AdlxGpuMetrics*, double*, int> GpuPower;
        public delegate* unmanaged[Stdcall]<AdlxGpuMetrics*, double*, int> GpuTotalBoardPower;
        public delegate* unmanaged[Stdcall]<AdlxGpuMetrics*, int*, int> GpuFanSpeed;
        public delegate* unmanaged[Stdcall]<AdlxGpuMetrics*, int*, int> GpuVram;
        public delegate* unmanaged[Stdcall]<AdlxGpuMetrics*, int*, int> GpuVoltage;
    }
}
