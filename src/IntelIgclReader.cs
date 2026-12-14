using System;
using System.IO;
using System.Runtime.InteropServices;

namespace TempPulse
{
    /// <summary>
    /// Native zero-dependency Intel Graphics Control Library (ControlLib.dll / IGCL) reader.
    /// Provides real-time GPU temperature, clock, VRAM clock, power (W), utilization (%), and fan RPM
    /// for Intel Arc discrete GPUs and modern Intel Iris Xe / Arc / UHD integrated GPUs.
    /// Silently stays inactive if ControlLib.dll is absent or driver lacks IGCL telemetry.
    /// </summary>
    public sealed class IntelIgclReader : IDisposable
    {
        private const string DllName = "ControlLib.dll";
        private const int CTL_RESULT_SUCCESS = 0;
        private const int CTL_FAN_COUNT = 5;
        private const int CTL_PSU_COUNT = 5;
        private const int CTL_MAX_DEVICE_NAME_LEN = 100;
        private const int CTL_MAX_RESERVED_SIZE = 108;
        private const uint CTL_IMPL_VERSION = (1u << 16) | 1u;
        private const uint CTL_INIT_FLAG_USE_LEVEL_ZERO = 1u << 0;
        private const uint CTL_ADAPTER_PROPERTIES_FLAG_INTEGRATED = 1u << 0;
        private const int CTL_DEVICE_TYPE_GRAPHICS = 1;
        private const int CTL_FREQ_DOMAIN_GPU = 0;
        private const int CTL_FREQ_DOMAIN_MEMORY = 1;
        private const int CTL_FAN_SPEED_UNITS_RPM = 0;

        private const int CTL_DATA_TYPE_INT8 = 0;
        private const int CTL_DATA_TYPE_UINT8 = 1;
        private const int CTL_DATA_TYPE_INT16 = 2;
        private const int CTL_DATA_TYPE_UINT16 = 3;
        private const int CTL_DATA_TYPE_INT32 = 4;
        private const int CTL_DATA_TYPE_UINT32 = 5;
        private const int CTL_DATA_TYPE_INT64 = 6;
        private const int CTL_DATA_TYPE_UINT64 = 7;
        private const int CTL_DATA_TYPE_FLOAT = 8;
        private const int CTL_DATA_TYPE_DOUBLE = 9;

        private IntPtr _dllModule = IntPtr.Zero;
        private IntPtr _apiHandle = IntPtr.Zero;
        private IntPtr _deviceHandle = IntPtr.Zero;
        private IntPtr _gpuFreqHandle = IntPtr.Zero;
        private IntPtr _memFreqHandle = IntPtr.Zero;
        private IntPtr _fanHandle = IntPtr.Zero;
        private byte _telemetryVersion = 1;
        private long _retryTelemetryAt;
        internal ulong AdapterLuid { get; private set; }
        private int _telemetryFailStreak;
        private bool _disposed;

        // Energy & activity delta tracking
        private double _lastTimestamp = double.NaN;
        private double _lastTotalEnergy = double.NaN;
        private double _lastGpuEnergy = double.NaN;
        private double _lastActivity = double.NaN;
        private float _lastPowerW = -1f;
        private float _lastLoadPct = -1f;

        public bool IsActive { get { return !_disposed && _apiHandle != IntPtr.Zero && _deviceHandle != IntPtr.Zero; } }
        public bool IsDiscrete { get; private set; }
        public string DeviceName { get; private set; }
        public string Status { get; private set; }
        public bool LastHasVramTemp { get; private set; }
        public float LastVramTempC { get; private set; }

        public IntelIgclReader()
        {
            DeviceName = "";
            TryInitialize();
        }

        public void ResetOnResume()
        {
            _retryTelemetryAt = 0;
            _telemetryVersion = 1;
            _telemetryFailStreak = 0;
            _lastTimestamp = double.NaN;
            _lastTotalEnergy = double.NaN;
            _lastGpuEnergy = double.NaN;
            _lastActivity = double.NaN;
            _lastPowerW = -1f;
            _lastLoadPct = -1f;
            LastHasVramTemp = false;
            LastVramTempC = 0f;
        }

        private void TryInitialize()
        {
            try
            {
                string sysPath = Path.Combine(Environment.SystemDirectory, DllName);
                if (!File.Exists(sysPath))
                {
                    Status = "dll-missing";
                    return;
                }

                _dllModule = LoadLibrary(sysPath);
                if (_dllModule == IntPtr.Zero)
                {
                    Status = "load-failed";
                    return;
                }

                if (GetProcAddress(_dllModule, "ctlInit") == IntPtr.Zero ||
                    GetProcAddress(_dllModule, "ctlEnumerateDevices") == IntPtr.Zero ||
                    GetProcAddress(_dllModule, "ctlClose") == IntPtr.Zero)
                {
                    Status = "missing-exports";
                    Shutdown();
                    return;
                }

                var initArgs = new ctl_init_args_t
                {
                    Size = (uint)Marshal.SizeOf(typeof(ctl_init_args_t)),
                    Version = 0,
                    AppVersion = CTL_IMPL_VERSION,
                    flags = CTL_INIT_FLAG_USE_LEVEL_ZERO,
                    ApplicationUID = new ctl_application_id_t { Data4 = new byte[8] }
                };

                IntPtr apiHandle = IntPtr.Zero;
                int res = ctlInit(ref initArgs, ref apiHandle);
                if (res != CTL_RESULT_SUCCESS || apiHandle == IntPtr.Zero)
                {
                    if (apiHandle != IntPtr.Zero)
                    {
                        try { ctlClose(apiHandle); } catch { }
                        apiHandle = IntPtr.Zero;
                    }
                    // Retry without Level Zero flag on older drivers
                    initArgs.flags = 0;
                    res = ctlInit(ref initArgs, ref apiHandle);
                    if (res != CTL_RESULT_SUCCESS || apiHandle == IntPtr.Zero)
                    {
                        if (apiHandle != IntPtr.Zero)
                        {
                            try { ctlClose(apiHandle); } catch { }
                        }
                        Status = "init-error-0x" + res.ToString("X");
                        Shutdown();
                        return;
                    }
                }
                _apiHandle = apiHandle;

                uint count = 0;
                if (ctlEnumerateDevices(_apiHandle, ref count, null) != CTL_RESULT_SUCCESS || count == 0)
                {
                    Status = "no-devices";
                    Shutdown();
                    return;
                }
                if (count > 32) count = 32;

                IntPtr[] devices = new IntPtr[count];
                if (ctlEnumerateDevices(_apiHandle, ref count, devices) != CTL_RESULT_SUCCESS || count == 0)
                {
                    Shutdown();
                    return;
                }

                // Prefer discrete Intel Arc GPU over integrated Intel UHD/Iris when both are present
                IntPtr bestDev = IntPtr.Zero;
                bool bestDiscrete = false;
                string bestName = "";

                for (uint i = 0; i < count; i++)
                {
                    if (devices[i] == IntPtr.Zero) continue;
                    ctl_device_adapter_properties_t props;
                    ulong luid;
                    if (!TryDeviceProps(devices[i], out props, out luid)) continue;
                    if (props.device_type != CTL_DEVICE_TYPE_GRAPHICS) continue;

                    bool integrated = (props.graphics_adapter_properties & CTL_ADAPTER_PROPERTIES_FLAG_INTEGRATED) != 0;
                    bool discrete = !integrated;
                    string name = (props.name ?? "").Trim();

                    if (bestDev == IntPtr.Zero || (discrete && !bestDiscrete))
                    {
                        AdapterLuid = luid;
                        bestDev = devices[i];
                        bestDiscrete = discrete;
                        bestName = name;
                    }
                }

                if (bestDev == IntPtr.Zero)
                {
                    Shutdown();
                    return;
                }

                _deviceHandle = bestDev;
                IsDiscrete = bestDiscrete;
                DeviceName = bestName;

                CacheSubHandles();
            }
            catch
            {
                Shutdown();
            }
        }

        // Windows IGCL expects a caller-owned eight-byte LUID buffer, even for enumeration.
        private static bool TryDeviceProps(IntPtr device, out ctl_device_adapter_properties_t props, out ulong luid)
        {
            luid = 0;
            IntPtr id = Marshal.AllocHGlobal(8);
            try
            {
                for (int version = 2; version >= 0; version--)
                {
                    Marshal.WriteInt64(id, 0);
                    props = CreateDeviceProps((byte)version);
                    props.pDeviceID = id;
                    props.device_id_size = 8;
                    if (ctlGetDeviceProperties(device, ref props) == CTL_RESULT_SUCCESS)
                    {
                        if (props.device_id_size == 8) luid = unchecked((ulong)Marshal.ReadInt64(id));
                        props.pDeviceID = IntPtr.Zero;
                        return true;
                    }
                }
                // Preserve the original path on older runtimes without Windows ID support.
                props = CreateDeviceProps(0);
                return ctlGetDeviceProperties(device, ref props) == CTL_RESULT_SUCCESS;
            }
            finally { Marshal.FreeHGlobal(id); }
        }

        private static ctl_device_adapter_properties_t CreateDeviceProps(byte version)
        {
            return new ctl_device_adapter_properties_t
            {
                Size = (uint)Marshal.SizeOf(typeof(ctl_device_adapter_properties_t)),
                Version = version,
                reserved = new byte[CTL_MAX_RESERVED_SIZE]
            };
        }

        private void CacheSubHandles()
        {
            // Frequency domains (GPU + Memory)
            try
            {
                if (GetProcAddress(_dllModule, "ctlEnumFrequencyDomains") != IntPtr.Zero &&
                    GetProcAddress(_dllModule, "ctlFrequencyGetProperties") != IntPtr.Zero)
                {
                    uint fCount = 0;
                    if (ctlEnumFrequencyDomains(_deviceHandle, ref fCount, null) == CTL_RESULT_SUCCESS && fCount > 0)
                    {
                        if (fCount > 16) fCount = 16;
                        IntPtr[] fHandles = new IntPtr[fCount];
                        if (ctlEnumFrequencyDomains(_deviceHandle, ref fCount, fHandles) == CTL_RESULT_SUCCESS)
                        {
                            for (uint i = 0; i < fCount; i++)
                            {
                                var fp = new ctl_freq_properties_t
                                {
                                    Size = (uint)Marshal.SizeOf(typeof(ctl_freq_properties_t)),
                                    Version = 0
                                };
                                if (ctlFrequencyGetProperties(fHandles[i], ref fp) == CTL_RESULT_SUCCESS)
                                {
                                    if (fp.type == CTL_FREQ_DOMAIN_GPU && _gpuFreqHandle == IntPtr.Zero)
                                        _gpuFreqHandle = fHandles[i];
                                    else if (fp.type == CTL_FREQ_DOMAIN_MEMORY && _memFreqHandle == IntPtr.Zero)
                                        _memFreqHandle = fHandles[i];
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            // Fan handle (for discrete Intel Arc GPUs)
            try
            {
                if (GetProcAddress(_dllModule, "ctlEnumFans") != IntPtr.Zero &&
                    GetProcAddress(_dllModule, "ctlFanGetState") != IntPtr.Zero)
                {
                    uint fanCount = 0;
                    if (ctlEnumFans(_deviceHandle, ref fanCount, null) == CTL_RESULT_SUCCESS && fanCount > 0)
                    {
                        if (fanCount > 8) fanCount = 8;
                        IntPtr[] fans = new IntPtr[fanCount];
                        if (ctlEnumFans(_deviceHandle, ref fanCount, fans) == CTL_RESULT_SUCCESS && fanCount > 0)
                            _fanHandle = fans[0];
                    }
                }
            }
            catch { }
        }

        public bool TryReadTelemetry(
            out bool hasTemp, out float tempC,
            out bool hasLoad, out float loadPct,
            out bool hasGpuClk, out int gpuClkMhz,
            out bool hasVramClk, out int vramClkMhz,
            out bool hasPower, out float powerW,
            out bool hasFanRpm, out int fanRpm)
        {
            hasTemp = false; tempC = 0f;
            hasLoad = false; loadPct = 0f;
            hasGpuClk = false; gpuClkMhz = 0;
            hasVramClk = false; vramClkMhz = 0;
            hasPower = false; powerW = 0f;
            hasFanRpm = false; fanRpm = 0;
            LastHasVramTemp = false; LastVramTempC = 0f;

            if (!IsActive) return false;

            // 1. Power telemetry snapshot (temperature, clocks, energy -> watts, activity -> %, fans)
            if (_retryTelemetryAt == 0 || System.Diagnostics.Stopwatch.GetTimestamp() >= _retryTelemetryAt)
            {
                try
                {
                    var tel = new ctl_power_telemetry_t
                    {
                        Size = (uint)Marshal.SizeOf(typeof(ctl_power_telemetry_t)),
                        Version = _telemetryVersion,
                        psu = new ctl_psu_info_t[CTL_PSU_COUNT],
                        fanSpeed = new ctl_oc_telemetry_item_t[CTL_FAN_COUNT]
                    };

                    int res = ctlPowerTelemetryGet(_deviceHandle, ref tel);
                    if (res != CTL_RESULT_SUCCESS && _telemetryVersion == 1)
                    {
                        tel.Version = 0;
                        res = ctlPowerTelemetryGet(_deviceHandle, ref tel);
                        if (res == CTL_RESULT_SUCCESS) _telemetryVersion = 0;
                    }

                    if (res == CTL_RESULT_SUCCESS)
                    {
                        _telemetryFailStreak = 0;
                        _retryTelemetryAt = 0;
                        double ts = tel.timeStamp.bSupported != 0
                            ? ReadItemValue(tel.timeStamp)
                            : (DateTime.UtcNow.Ticks / 10000000.0);

                        if (tel.gpuCurrentTemperature.bSupported != 0)
                        {
                            double t = ReadItemValue(tel.gpuCurrentTemperature);
                            if (!double.IsNaN(t) && t >= 5.0 && t <= 130.0)
                            {
                                hasTemp = true;
                                tempC = (float)t;
                            }
                        }

                        LastHasVramTemp = false;
                        LastVramTempC = 0f;
                        if (tel.vramCurrentTemperature.bSupported != 0)
                        {
                            double vt = ReadItemValue(tel.vramCurrentTemperature);
                            if (!double.IsNaN(vt) && vt >= 5.0 && vt <= 130.0)
                            {
                                LastHasVramTemp = true;
                                LastVramTempC = (float)vt;
                            }
                        }

                        if (tel.gpuCurrentClockFrequency.bSupported != 0)
                        {
                            double c = ReadItemValue(tel.gpuCurrentClockFrequency);
                            if (!double.IsNaN(c) && c >= 50.0 && c <= 6000.0)
                            {
                                hasGpuClk = true;
                                gpuClkMhz = (int)Math.Round(c);
                            }
                        }

                        if (tel.vramCurrentClockFrequency.bSupported != 0)
                        {
                            double mc = ReadItemValue(tel.vramCurrentClockFrequency);
                            if (!double.IsNaN(mc) && mc >= 50.0 && mc <= 25000.0)
                            {
                                hasVramClk = true;
                                vramClkMhz = (int)Math.Round(mc);
                            }
                        }

                        _lastPowerW = _lastLoadPct = -1f;
                        double dt = (!double.IsNaN(_lastTimestamp) && !double.IsNaN(ts)) ? (ts - _lastTimestamp) : 0.0;

                        // Total card power preferred for Arc dGPU; fallback to GPU chip energy counter
                        double curTotalE = tel.totalCardEnergyCounter.bSupported != 0 ? ReadItemValue(tel.totalCardEnergyCounter) : double.NaN;
                        double curGpuE = tel.gpuEnergyCounter.bSupported != 0 ? ReadItemValue(tel.gpuEnergyCounter) : double.NaN;
                        if (dt > 0.05 && dt < 30.0)
                        {
                            double w = double.NaN;
                            if (!double.IsNaN(curTotalE) && !double.IsNaN(_lastTotalEnergy) && curTotalE >= _lastTotalEnergy)
                                w = (curTotalE - _lastTotalEnergy) / dt;
                            else if (!double.IsNaN(curGpuE) && !double.IsNaN(_lastGpuEnergy) && curGpuE >= _lastGpuEnergy)
                                w = (curGpuE - _lastGpuEnergy) / dt;

                            if (!double.IsNaN(w) && w >= 0.0 && w <= 600.0)
                                _lastPowerW = (float)w;
                        }
                        _lastTotalEnergy = curTotalE;
                        _lastGpuEnergy = curGpuE;

                        if (_lastPowerW >= 0f)
                        {
                            hasPower = true;
                            powerW = _lastPowerW;
                        }

                        // Global GPU activity (%)
                        double curAct = tel.globalActivityCounter.bSupported != 0 ? ReadItemValue(tel.globalActivityCounter) : double.NaN;
                        if (dt > 0.05 && dt < 30.0 && !double.IsNaN(curAct) && !double.IsNaN(_lastActivity) && curAct >= _lastActivity)
                        {
                            double pct = ((curAct - _lastActivity) / dt) * 100.0;
                            if (pct < 0.0) pct = 0.0;
                            if (pct > 100.0) pct = 100.0;
                            _lastLoadPct = (float)pct;
                        }
                        _lastActivity = curAct;
                        if (_lastLoadPct >= 0f)
                        {
                            hasLoad = true;
                            loadPct = _lastLoadPct;
                        }

                        // Fan RPM from telemetry struct if present
                        if (tel.fanSpeed != null)
                        {
                            for (int i = 0; i < tel.fanSpeed.Length; i++)
                            {
                                if (tel.fanSpeed[i].bSupported != 0)
                                {
                                    double rpm = ReadItemValue(tel.fanSpeed[i]);
                                    if (!double.IsNaN(rpm) && rpm >= 0.0 && rpm <= 12000.0)
                                    {
                                        hasFanRpm = true;
                                        fanRpm = (int)Math.Round(rpm);
                                        break;
                                    }
                                }
                            }
                        }

                        _lastTimestamp = ts;
                    }
                    else
                    {
                        TelemetryFailed();
                    }
                }
                catch
                {
                    TelemetryFailed();
                }
            }

            // 2. Frequency domain fallbacks (GPU & Memory clock)
            if (!hasGpuClk && _gpuFreqHandle != IntPtr.Zero)
            {
                try
                {
                    var st = new ctl_freq_state_t
                    {
                        Size = (uint)Marshal.SizeOf(typeof(ctl_freq_state_t)),
                        Version = 0
                    };
                    if (ctlFrequencyGetState(_gpuFreqHandle, ref st) == CTL_RESULT_SUCCESS && st.actual >= 50.0 && st.actual <= 6000.0)
                    {
                        hasGpuClk = true;
                        gpuClkMhz = (int)Math.Round(st.actual);
                    }
                }
                catch { }
            }

            if (!hasVramClk && _memFreqHandle != IntPtr.Zero)
            {
                try
                {
                    var st = new ctl_freq_state_t
                    {
                        Size = (uint)Marshal.SizeOf(typeof(ctl_freq_state_t)),
                        Version = 0
                    };
                    if (ctlFrequencyGetState(_memFreqHandle, ref st) == CTL_RESULT_SUCCESS && st.actual >= 400.0)
                    {
                        // Intel IGCL reports memory frequency multiplied by 8
                        double mhz = st.actual / 8.0;
                        if (mhz >= 50.0 && mhz <= 25000.0)
                        {
                            hasVramClk = true;
                            vramClkMhz = (int)Math.Round(mhz);
                        }
                    }
                }
                catch { }
            }

            // 3. Dedicated Fan handle fallback (Intel Arc dGPU)
            if (!hasFanRpm && _fanHandle != IntPtr.Zero)
            {
                try
                {
                    int speed = -1;
                    if (ctlFanGetState(_fanHandle, CTL_FAN_SPEED_UNITS_RPM, ref speed) == CTL_RESULT_SUCCESS &&
                        speed >= 0 && speed <= 12000)
                    {
                        hasFanRpm = true;
                        fanRpm = speed;
                    }
                }
                catch { }
            }

            return hasTemp || hasLoad || hasGpuClk || hasVramClk || hasPower || hasFanRpm;
        }

        private void TelemetryFailed()
        {
            _lastTimestamp = double.NaN;
            if (++_telemetryFailStreak >= 3)
            {
                _retryTelemetryAt = System.Diagnostics.Stopwatch.GetTimestamp() +
                    60L * System.Diagnostics.Stopwatch.Frequency;
                _telemetryVersion = 1;
            }
        }

        private static double ReadItemValue(ctl_oc_telemetry_item_t item)
        {
            switch (item.type)
            {
                case CTL_DATA_TYPE_FLOAT: return item.value.datafloat;
                case CTL_DATA_TYPE_DOUBLE: return item.value.datadouble;
                case CTL_DATA_TYPE_UINT32: return item.value.datau32;
                case CTL_DATA_TYPE_INT32: return item.value.data32;
                case CTL_DATA_TYPE_UINT64: return item.value.datau64;
                case CTL_DATA_TYPE_INT64: return item.value.data64;
                case CTL_DATA_TYPE_UINT16: return item.value.datau16;
                case CTL_DATA_TYPE_INT16: return item.value.data16;
                case CTL_DATA_TYPE_UINT8: return item.value.datau8;
                case CTL_DATA_TYPE_INT8: return item.value.data8;
                default: return double.NaN;
            }
        }

        private void Shutdown()
        {
            _deviceHandle = IntPtr.Zero;
            _gpuFreqHandle = IntPtr.Zero;
            _memFreqHandle = IntPtr.Zero;
            _fanHandle = IntPtr.Zero;

            if (_apiHandle != IntPtr.Zero)
            {
                try { ctlClose(_apiHandle); } catch { }
                _apiHandle = IntPtr.Zero;
            }

            if (_dllModule != IntPtr.Zero)
            {
                try { FreeLibrary(_dllModule); } catch { }
                _dllModule = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Shutdown();
        }

        #region IGCL C Structs (Exact MSVC x64 Layout from igcl_api.h)

        [StructLayout(LayoutKind.Explicit)]
        private struct ctl_data_value_t
        {
            [FieldOffset(0)] public sbyte data8;
            [FieldOffset(0)] public byte datau8;
            [FieldOffset(0)] public short data16;
            [FieldOffset(0)] public ushort datau16;
            [FieldOffset(0)] public int data32;
            [FieldOffset(0)] public uint datau32;
            [FieldOffset(0)] public long data64;
            [FieldOffset(0)] public ulong datau64;
            [FieldOffset(0)] public float datafloat;
            [FieldOffset(0)] public double datadouble;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ctl_application_id_t
        {
            public uint Data1;
            public ushort Data2;
            public ushort Data3;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public byte[] Data4;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ctl_init_args_t
        {
            public uint Size;
            public byte Version;
            public uint AppVersion;
            public uint flags;
            public uint SupportedVersion;
            public ctl_application_id_t ApplicationUID;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ctl_adapter_bdf_t
        {
            public byte bus;
            public byte device;
            public byte function;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ctl_firmware_version_t
        {
            public ulong major_version;
            public ulong minor_version;
            public ulong build_number;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        private struct ctl_device_adapter_properties_t
        {
            public uint Size;
            public byte Version;
            public IntPtr pDeviceID;
            public uint device_id_size;
            public int device_type;
            public uint supported_subfunction_flags;
            public ulong driver_version;
            public ctl_firmware_version_t firmware_version;
            public uint pci_vendor_id;
            public uint pci_device_id;
            public uint rev_id;
            public uint num_eus_per_sub_slice;
            public uint num_sub_slices_per_slice;
            public uint num_slices;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CTL_MAX_DEVICE_NAME_LEN)]
            public string name;
            public uint graphics_adapter_properties;
            public uint Frequency;
            public ushort pci_subsys_id;
            public ushort pci_subsys_vendor_id;
            public ctl_adapter_bdf_t adapter_bdf;
            public uint num_xe_cores;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = CTL_MAX_RESERVED_SIZE)]
            public byte[] reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ctl_freq_properties_t
        {
            public uint Size;
            public byte Version;
            public int type;
            public byte canControl;
            public double min;
            public double max;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ctl_freq_state_t
        {
            public uint Size;
            public byte Version;
            public double currentVoltage;
            public double request;
            public double tdp;
            public double efficient;
            public double actual;
            public uint throttleReasons;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ctl_oc_telemetry_item_t
        {
            public byte bSupported;
            public int units;
            public int type;
            public ctl_data_value_t value;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ctl_psu_info_t
        {
            public byte bSupported;
            public int psuType;
            public ctl_oc_telemetry_item_t energyCounter;
            public ctl_oc_telemetry_item_t voltage;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ctl_power_telemetry_t
        {
            public uint Size;
            public byte Version;
            public ctl_oc_telemetry_item_t timeStamp;
            public ctl_oc_telemetry_item_t gpuEnergyCounter;
            public ctl_oc_telemetry_item_t gpuVoltage;
            public ctl_oc_telemetry_item_t gpuCurrentClockFrequency;
            public ctl_oc_telemetry_item_t gpuCurrentTemperature;
            public ctl_oc_telemetry_item_t globalActivityCounter;
            public ctl_oc_telemetry_item_t renderComputeActivityCounter;
            public ctl_oc_telemetry_item_t mediaActivityCounter;
            public byte gpuPowerLimited;
            public byte gpuTemperatureLimited;
            public byte gpuCurrentLimited;
            public byte gpuVoltageLimited;
            public byte gpuUtilizationLimited;
            public ctl_oc_telemetry_item_t vramEnergyCounter;
            public ctl_oc_telemetry_item_t vramVoltage;
            public ctl_oc_telemetry_item_t vramCurrentClockFrequency;
            public ctl_oc_telemetry_item_t vramCurrentEffectiveFrequency;
            public ctl_oc_telemetry_item_t vramReadBandwidthCounter;
            public ctl_oc_telemetry_item_t vramWriteBandwidthCounter;
            public ctl_oc_telemetry_item_t vramCurrentTemperature;
            public byte vramPowerLimited;
            public byte vramTemperatureLimited;
            public byte vramCurrentLimited;
            public byte vramVoltageLimited;
            public byte vramUtilizationLimited;
            public ctl_oc_telemetry_item_t totalCardEnergyCounter;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = CTL_PSU_COUNT)]
            public ctl_psu_info_t[] psu;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = CTL_FAN_COUNT)]
            public ctl_oc_telemetry_item_t[] fanSpeed;
            public ctl_oc_telemetry_item_t gpuVrTemp;
            public ctl_oc_telemetry_item_t vramVrTemp;
            public ctl_oc_telemetry_item_t saVrTemp;
            public ctl_oc_telemetry_item_t gpuEffectiveClock;
            public ctl_oc_telemetry_item_t gpuOverVoltagePercent;
            public ctl_oc_telemetry_item_t gpuPowerPercent;
            public ctl_oc_telemetry_item_t gpuTemperaturePercent;
            public ctl_oc_telemetry_item_t vramReadBandwidth;
            public ctl_oc_telemetry_item_t vramWriteBandwidth;
        }

        #endregion

        #region Native Imports

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ctlInit(ref ctl_init_args_t pInitDesc, ref IntPtr phAPIHandle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ctlClose(IntPtr hAPIHandle);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ctlEnumerateDevices(IntPtr hAPIHandle, ref uint pCount, [Out] IntPtr[] phDevices);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ctlGetDeviceProperties(IntPtr hDAhandle, ref ctl_device_adapter_properties_t pProperties);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ctlPowerTelemetryGet(IntPtr hDeviceHandle, ref ctl_power_telemetry_t pTelemetryInfo);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ctlEnumFrequencyDomains(IntPtr hDAhandle, ref uint pCount, [Out] IntPtr[] phFrequency);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ctlFrequencyGetProperties(IntPtr hFrequency, ref ctl_freq_properties_t pProperties);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ctlFrequencyGetState(IntPtr hFrequency, ref ctl_freq_state_t pState);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ctlEnumFans(IntPtr hDAhandle, ref uint pCount, [Out] IntPtr[] phFan);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ctlFanGetState(IntPtr hFan, int units, ref int pSpeed);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        #endregion
    }
}
