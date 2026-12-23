using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Rendering;

internal sealed partial class HardwareTelemetrySampler
{
    // ---- Intel Graphics Control Library (IGCL / ControlLib.dll, no admin required) ----

    internal sealed unsafe class IgclProbe : IGpuTelemetryProbe
    {
        private const uint CtlDeviceTypeGraphics = 1;
        private const uint CtlUnitFrequencyMhz = 0;
        private const uint CtlUnitTemperatureCelsius = 5;
        private const uint CtlUnitEnergyJoules = 6;
        private const uint CtlUnitTimeSeconds = 7;

        private const uint CtlDataTypeInt8 = 0;
        private const uint CtlDataTypeUint8 = 1;
        private const uint CtlDataTypeInt16 = 2;
        private const uint CtlDataTypeUint16 = 3;
        private const uint CtlDataTypeInt32 = 4;
        private const uint CtlDataTypeUint32 = 5;
        private const uint CtlDataTypeInt64 = 6;
        private const uint CtlDataTypeUint64 = 7;
        private const uint CtlDataTypeFloat = 8;
        private const uint CtlDataTypeDouble = 9;

        private nint _library;
        private nint _apiHandle;
        private nint _device;
        private string? _deviceName;
        private bool _useTelemetryV0;

        private bool _hasEnergyBaseline;
        private bool _usingCardEnergy;
        private double _prevEnergyJoules;
        private double _prevEnergyTimestamp;

        private bool _hasActivityBaseline;
        private double _prevActivitySeconds;
        private double _prevActivityTimestamp;

        private delegate* unmanaged[Cdecl]<nint, int> _close;
        private delegate* unmanaged[Cdecl]<nint, CtlPowerTelemetry*, int> _powerTelemetryGet;

        public bool IsAvailable => _apiHandle != 0 && _device != 0 && _powerTelemetryGet != null;

        internal IgclProbe(long preferredLuid, uint preferredDeviceId, string? preferredAdapterName)
        {
            if (!NativeLibrary.TryLoad("ControlLib.dll", out _library)) return;
            try
            {
                var init = (delegate* unmanaged[Cdecl]<CtlInitArgs*, nint*, int>)GetProc("ctlInit");
                _close = (delegate* unmanaged[Cdecl]<nint, int>)GetProc("ctlClose");
                var enumDevices = (delegate* unmanaged[Cdecl]<nint, uint*, nint*, int>)GetProc("ctlEnumerateDevices");
                var getProps = (delegate* unmanaged[Cdecl]<nint, CtlDeviceAdapterProperties*, int>)GetProc("ctlGetDeviceProperties");
                _powerTelemetryGet = (delegate* unmanaged[Cdecl]<nint, CtlPowerTelemetry*, int>)GetProc("ctlPowerTelemetryGet");

                if (init == null || _close == null || enumDevices == null || getProps == null || _powerTelemetryGet == null)
                {
                    Dispose();
                    return;
                }

                var args = new CtlInitArgs
                {
                    Size = (uint)sizeof(CtlInitArgs),
                    Version = 0,
                    AppVersion = (1u << 16) | 0u, // IGCL 1.0 baseline (compatible with 1.0/1.1+ drivers, no Level0 flag)
                    Flags = 0
                };
                nint apiHandle = 0;
                if (init(&args, &apiHandle) != 0 || apiHandle == 0)
                {
                    Dispose();
                    return;
                }
                _apiHandle = apiHandle;

                uint count = 0;
                if (enumDevices(_apiHandle, &count, null) != 0 || count == 0 || count > 64)
                {
                    Dispose();
                    return;
                }

                uint capacity = count;
                nint* handles = stackalloc nint[(int)capacity];
                if (enumDevices(_apiHandle, &count, handles) != 0)
                {
                    Dispose();
                    return;
                }
                count = Math.Min(count, capacity);

                nint bestDevice = 0;
                string? bestName = null;
                int bestScore = -1;

                for (uint i = 0; i < count; i++)
                {
                    nint candidate = handles[i];
                    if (candidate == 0) continue;

                    long luid = 0;
                    CtlDeviceAdapterProperties props = default;
                    props.Size = (uint)sizeof(CtlDeviceAdapterProperties);
                    props.Version = 0;
                    props.PDeviceId = &luid;
                    props.DeviceIdSize = sizeof(long);

                    if (getProps(candidate, &props) != 0) continue;
                    if (props.DeviceType != CtlDeviceTypeGraphics) continue;

                    var rawName = new ReadOnlySpan<byte>(props.Name, 100);
                    int nameLength = rawName.IndexOf((byte)0);
                    string? name = System.Text.Encoding.UTF8.GetString(nameLength < 0 ? rawName : rawName[..nameLength]).Trim();
                    int score = 0;
                    if (preferredLuid != 0 && luid == preferredLuid) score = 4;
                    else if (preferredDeviceId != 0 && props.PciDeviceId == preferredDeviceId) score = 3;
                    else if (!string.IsNullOrWhiteSpace(preferredAdapterName) && !string.IsNullOrWhiteSpace(name)
                        && (preferredAdapterName.Contains(name, StringComparison.OrdinalIgnoreCase)
                            || name.Contains(preferredAdapterName, StringComparison.OrdinalIgnoreCase)))
                        score = 2;
                    else if (bestDevice == 0) score = 1;

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestDevice = candidate;
                        bestName = name;
                        if (score == 4) break;
                    }
                }

                if (bestDevice == 0)
                {
                    Dispose();
                    return;
                }
                _device = bestDevice;
                _deviceName = bestName;
            }
            catch (Exception ex)
            {
                AppLog.Caught(ex, "IGCL initialization failed.");
                Dispose();
            }
        }

        public void Prime()
        {
            if (!IsAvailable) return;
            CtlPowerTelemetry telemetry = default;
            if (!TryReadTelemetry(&telemetry)) return;

            double timestamp = ReadTimestampSeconds(in telemetry);
            if (TrySelectEnergyCounter(in telemetry, out double energyJoules, out bool isCardEnergy))
            {
                _usingCardEnergy = isCardEnergy;
                _prevEnergyJoules = energyJoules;
                _prevEnergyTimestamp = timestamp;
                _hasEnergyBaseline = true;
            }

            if (ReadTelemetryDouble(in telemetry.GlobalActivityCounter, CtlUnitTimeSeconds) is double activity)
            {
                _prevActivitySeconds = activity;
                _prevActivityTimestamp = timestamp;
                _hasActivityBaseline = true;
            }
        }

        public bool TrySample(out GpuTelemetrySample sample)
        {
            sample = default;
            if (!IsAvailable) return false;

            CtlPowerTelemetry telemetry = default;
            if (!TryReadTelemetry(&telemetry)) return false;

            double? clock = ReadTelemetryDouble(in telemetry.GpuCurrentClockFrequency, CtlUnitFrequencyMhz);
            if (clock is not (> 0 and < 10000) && !_useTelemetryV0)
                clock = ReadTelemetryDouble(in telemetry.GpuEffectiveClock, CtlUnitFrequencyMhz);
            if (clock is not (> 0 and < 10000)) clock = null;

            double? temp = ReadTelemetryDouble(in telemetry.GpuCurrentTemperature, CtlUnitTemperatureCelsius);
            if (temp is not (> 0 and < 150)) temp = null;

            double timestamp = ReadTimestampSeconds(in telemetry);

            double? power = null;
            if (TrySelectEnergyCounter(in telemetry, out double energyJoules, out bool isCardEnergy))
            {
                if (!_hasEnergyBaseline || _usingCardEnergy != isCardEnergy || energyJoules < _prevEnergyJoules)
                {
                    _usingCardEnergy = isCardEnergy;
                    _prevEnergyJoules = energyJoules;
                    _prevEnergyTimestamp = timestamp;
                    _hasEnergyBaseline = true;
                }
                else
                {
                    double dt = timestamp - _prevEnergyTimestamp;
                    if (dt is > 0.01 and < 60.0)
                    {
                        double dE = energyJoules - _prevEnergyJoules;
                        _prevEnergyJoules = energyJoules;
                        _prevEnergyTimestamp = timestamp;
                        double watts = dE / dt;
                        if (double.IsFinite(watts) && watts is >= 0.05 and < 2000.0)
                            power = watts;
                    }
                    else if (dt >= 60.0 || dt < 0)
                    {
                        _prevEnergyJoules = energyJoules;
                        _prevEnergyTimestamp = timestamp;
                    }
                }
            }

            double? util = null;
            if (ReadTelemetryDouble(in telemetry.GlobalActivityCounter, CtlUnitTimeSeconds) is double activity)
            {
                if (!_hasActivityBaseline || activity < _prevActivitySeconds)
                {
                    _prevActivitySeconds = activity;
                    _prevActivityTimestamp = timestamp;
                    _hasActivityBaseline = true;
                }
                else
                {
                    double dt = timestamp - _prevActivityTimestamp;
                    if (dt is > 0.01 and < 60.0)
                    {
                        double dA = activity - _prevActivitySeconds;
                        _prevActivitySeconds = activity;
                        _prevActivityTimestamp = timestamp;
                        double pct = (dA / dt) * 100.0;
                        if (double.IsFinite(pct))
                            util = Math.Clamp(pct, 0.0, 100.0);
                    }
                    else if (dt >= 60.0 || dt < 0)
                    {
                        _prevActivitySeconds = activity;
                        _prevActivityTimestamp = timestamp;
                    }
                }
            }

            sample = new GpuTelemetrySample(
                _deviceName,
                util,
                clock,
                power,
                temp,
                MemoryUsedBytes: null,
                MemoryTotalBytes: null,
                PreferUtilizationOverPdh: false);
            return clock.HasValue || power.HasValue || temp.HasValue || util.HasValue;
        }

        private bool TryReadTelemetry(CtlPowerTelemetry* telemetry)
        {
            if (!_useTelemetryV0)
            {
                *telemetry = default;
                telemetry->Size = (uint)sizeof(CtlPowerTelemetry);
                telemetry->Version = 1;
                if (_powerTelemetryGet(_device, telemetry) == 0) return true;
                _useTelemetryV0 = true;
            }

            *telemetry = default;
            telemetry->Size = CtlPowerTelemetry.Version0Size;
            telemetry->Version = 0;
            return _powerTelemetryGet(_device, telemetry) == 0;
        }

        private static bool TrySelectEnergyCounter(in CtlPowerTelemetry telemetry, out double joules, out bool isCardEnergy)
        {
            if (ReadTelemetryDouble(in telemetry.TotalCardEnergyCounter, CtlUnitEnergyJoules) is double cardJ && cardJ >= 0)
            {
                joules = cardJ;
                isCardEnergy = true;
                return true;
            }
            if (ReadTelemetryDouble(in telemetry.GpuEnergyCounter, CtlUnitEnergyJoules) is double gpuJ && gpuJ >= 0)
            {
                joules = gpuJ;
                isCardEnergy = false;
                return true;
            }
            joules = 0;
            isCardEnergy = false;
            return false;
        }

        private static double ReadTimestampSeconds(in CtlPowerTelemetry telemetry)
        {
            if (ReadTelemetryDouble(in telemetry.TimeStamp, CtlUnitTimeSeconds) is double ts && ts > 0)
                return ts;
            return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        }

        internal static double? ReadTelemetryDouble(in CtlOcTelemetryItem item, uint expectedUnit)
        {
            if (item.Supported == 0 || item.Units != expectedUnit) return null;
            ulong raw = item.RawValue;
            double value = item.Type switch
            {
                CtlDataTypeInt8 => unchecked((sbyte)(raw & 0xFF)),
                CtlDataTypeUint8 => (byte)(raw & 0xFF),
                CtlDataTypeInt16 => unchecked((short)(raw & 0xFFFF)),
                CtlDataTypeUint16 => (ushort)(raw & 0xFFFF),
                CtlDataTypeInt32 => unchecked((int)(raw & 0xFFFFFFFF)),
                CtlDataTypeUint32 => unchecked((uint)(raw & 0xFFFFFFFF)),
                CtlDataTypeInt64 => unchecked((long)raw),
                CtlDataTypeUint64 => raw,
                CtlDataTypeFloat => BitConverter.Int32BitsToSingle(unchecked((int)(raw & 0xFFFFFFFF))),
                CtlDataTypeDouble => BitConverter.Int64BitsToDouble(unchecked((long)raw)),
                _ => double.NaN
            };
            return double.IsFinite(value) ? value : null;
        }

        private nint GetProc(string name) => NativeLibrary.TryGetExport(_library, name, out nint addr) ? addr : 0;

        public void Dispose()
        {
            if (_apiHandle != 0 && _close != null)
            {
                try { _close(_apiHandle); }
                catch (Exception ex) { AppLog.Caught(ex); }
            }
            _apiHandle = 0;
            _device = 0;
            _close = null;
            _powerTelemetryGet = null;
            _hasEnergyBaseline = false;
            _hasActivityBaseline = false;
            if (_library != 0)
            {
                NativeLibrary.Free(_library);
                _library = 0;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct CtlApplicationId
    {
        public uint Data1;
        public ushort Data2;
        public ushort Data3;
        public fixed byte Data4[8];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CtlInitArgs
    {
        public uint Size;
        public byte Version;
        public uint AppVersion;
        public uint Flags;
        public uint SupportedVersion;
        public CtlApplicationId ApplicationUid;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct CtlDeviceAdapterProperties
    {
        public uint Size;
        public byte Version;
        public void* PDeviceId;
        public uint DeviceIdSize;
        public uint DeviceType;
        public uint SupportedSubfunctionFlags;
        public ulong DriverVersion;
        public ulong FwMajor;
        public ulong FwMinor;
        public ulong FwBuild;
        public uint PciVendorId;
        public uint PciDeviceId;
        public uint RevId;
        public uint NumEusPerSubSlice;
        public uint NumSubSlicesPerSlice;
        public uint NumSlices;
        public fixed byte Name[100];
        public uint GraphicsAdapterProperties;
        public uint Frequency;
        public ushort PciSubsysId;
        public ushort PciSubsysVendorId;
        public byte BdfBus;
        public byte BdfDevice;
        public byte BdfFunction;
        public uint NumXeCores;
        public fixed byte Reserved[108];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CtlOcTelemetryItem
    {
        public byte Supported;
        public uint Units;
        public uint Type;
        public ulong RawValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CtlPsuInfo
    {
        public byte Supported;
        public uint PsuType;
        public CtlOcTelemetryItem EnergyCounter;
        public CtlOcTelemetryItem Voltage;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CtlPowerTelemetry
    {
        internal static readonly uint Version0Size = (uint)Marshal.OffsetOf<CtlPowerTelemetry>(nameof(GpuVrTemp));

        public uint Size;
        public byte Version;
        public CtlOcTelemetryItem TimeStamp;
        public CtlOcTelemetryItem GpuEnergyCounter;
        public CtlOcTelemetryItem GpuVoltage;
        public CtlOcTelemetryItem GpuCurrentClockFrequency;
        public CtlOcTelemetryItem GpuCurrentTemperature;
        public CtlOcTelemetryItem GlobalActivityCounter;
        public CtlOcTelemetryItem RenderComputeActivityCounter;
        public CtlOcTelemetryItem MediaActivityCounter;
        public byte GpuPowerLimited;
        public byte GpuTemperatureLimited;
        public byte GpuCurrentLimited;
        public byte GpuVoltageLimited;
        public byte GpuUtilizationLimited;
        public CtlOcTelemetryItem VramEnergyCounter;
        public CtlOcTelemetryItem VramVoltage;
        public CtlOcTelemetryItem VramCurrentClockFrequency;
        public CtlOcTelemetryItem VramCurrentEffectiveFrequency;
        public CtlOcTelemetryItem VramReadBandwidthCounter;
        public CtlOcTelemetryItem VramWriteBandwidthCounter;
        public CtlOcTelemetryItem VramCurrentTemperature;
        public byte VramPowerLimited;
        public byte VramTemperatureLimited;
        public byte VramCurrentLimited;
        public byte VramVoltageLimited;
        public byte VramUtilizationLimited;
        public CtlOcTelemetryItem TotalCardEnergyCounter;
        public CtlPsuInfo Psu0;
        public CtlPsuInfo Psu1;
        public CtlPsuInfo Psu2;
        public CtlPsuInfo Psu3;
        public CtlPsuInfo Psu4;
        public CtlOcTelemetryItem FanSpeed0;
        public CtlOcTelemetryItem FanSpeed1;
        public CtlOcTelemetryItem FanSpeed2;
        public CtlOcTelemetryItem FanSpeed3;
        public CtlOcTelemetryItem FanSpeed4;
        public CtlOcTelemetryItem GpuVrTemp;
        public CtlOcTelemetryItem VramVrTemp;
        public CtlOcTelemetryItem SaVrTemp;
        public CtlOcTelemetryItem GpuEffectiveClock;
        public CtlOcTelemetryItem GpuOverVoltagePercent;
        public CtlOcTelemetryItem GpuPowerPercent;
        public CtlOcTelemetryItem GpuTemperaturePercent;
        public CtlOcTelemetryItem VramReadBandwidth;
        public CtlOcTelemetryItem VramWriteBandwidth;
    }
}
