using System;
using System.Runtime.InteropServices;
using Stopwatch = TempPulse.HelperClock;

namespace TempPulse
{
    /// <summary>
    /// Reads NVIDIA Desktop GPU fan RPM and duty cycle (%) via nvapi64.dll
    /// (ClientFanCoolersGetStatus for RTX 20/30/40/50 multi-fan coolers + GetTachReading fallback).
    /// Cleanly returns false on NVIDIA laptops whose fans are EC-controlled (-104 NVAPI_NOT_SUPPORTED).
    /// </summary>
    public sealed class NvApiFanReader : IDisposable
    {
        private const uint NVAPI_ID_INITIALIZE = 0x0150E828u;
        private const uint NVAPI_ID_ENUM_PHYSICAL_GPUS = 0xE5AC921Fu;
        private const uint NVAPI_ID_GET_TACH_READING = 0x5F608315u;
        private const uint NVAPI_ID_CLIENT_FAN_COOLERS_GET_STATUS = 0x35AED5E8u;
        private const uint NVAPI_ID_THERMAL_GET_SENSORS = 0x65FE3AADu;
        private const uint NVAPI_ID_GPU_GET_BUS_ID = 0x1BE0B8E5u;

        private const int MAX_FAN_COOLERS_STATUS_ITEMS = 32;
        private const int MAX_THERMAL_SENSORS = 40;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvAPI_InitializeDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvAPI_EnumPhysicalGPUsDelegate([Out] IntPtr[] gpuHandles, out int gpuCount);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvAPI_GPU_GetTachReadingDelegate(IntPtr gpuHandle, out int rpm);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvAPI_GPU_ClientFanCoolersGetStatusDelegate(IntPtr gpuHandle, ref NvFanCoolersStatus status);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvAPI_GPU_GetBusIdDelegate(IntPtr gpuHandle, out uint busId);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvAPI_GPU_ThermalGetSensorsDelegate(IntPtr gpuHandle, ref NvThermalSensors sensors);

        // NVAPI 0x65FE3AAD v2 (0x200a8 = 168 bytes): Version(4) + Mask(4) + 8 reserved ints + 32 sensor ints (1/256 C)
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct NvThermalSensors
        {
            public uint Version;
            public uint Mask;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = MAX_THERMAL_SENSORS)]
            public int[] Temperatures;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct NvFanCoolersStatusItem
        {
            public uint CoolerId;
            public uint CurrentRpm;
            public uint CurrentMinLevel;
            public uint CurrentMaxLevel;
            public uint CurrentLevel;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8, ArraySubType = UnmanagedType.U4)]
            public uint[] Reserved;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct NvFanCoolersStatus
        {
            public uint Version;
            public uint Count;
            public ulong Reserved1;
            public ulong Reserved2;
            public ulong Reserved3;
            public ulong Reserved4;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = MAX_FAN_COOLERS_STATUS_ITEMS)]
            public NvFanCoolersStatusItem[] Items;
        }

        [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr NvAPI_QueryInterface(uint offset);

        private NvAPI_GPU_GetTachReadingDelegate _getTach;
        private NvAPI_GPU_ClientFanCoolersGetStatusDelegate _getCoolersStatus;
        private NvAPI_GPU_ThermalGetSensorsDelegate _getThermalSensors;
        private IntPtr _gpuHandle = IntPtr.Zero;
        private NvFanCoolersStatus _coolerStatus;
        private NvThermalSensors _thermalSensors;
        private uint _thermalMask;
        private int _hotSpotBit = -1;
        private int _vramBit = -1;
        private bool _thermalProbed;
        private int _thermalProbeAttempts;
        private long _lastThermalProbeTicks;
        private long _lastThermalTicks;
        private bool _cachedHasHotSpot;
        private float _cachedHotSpotC;
        private bool _cachedHasVramTemp;
        private float _cachedVramTempC;
        private bool _supported = true;
        private int _notSupportedStreak;
        private bool _disposed;
        private long _lastReadTicks;
        private bool _cachedHasRpm;
        private int _cachedRpm = -1;
        private bool _cachedHasPct;
        private int _cachedPct = -1;

        public bool IsActive { get { return _gpuHandle != IntPtr.Zero && _supported && !_disposed; } }
        public bool IsThermalActive { get { return _gpuHandle != IntPtr.Zero && _getThermalSensors != null && !_disposed; } }

        private readonly int _expectedPciBusId;

        public NvApiFanReader(int expectedPciBusId = -1)
        {
            _expectedPciBusId = expectedPciBusId;
            _coolerStatus = new NvFanCoolersStatus
            {
                Version = (uint)(Marshal.SizeOf(typeof(NvFanCoolersStatus)) | (1 << 16)),
                Items = new NvFanCoolersStatusItem[MAX_FAN_COOLERS_STATUS_ITEMS]
            };
            for (int i = 0; i < MAX_FAN_COOLERS_STATUS_ITEMS; i++)
                _coolerStatus.Items[i].Reserved = new uint[8];

            _thermalSensors = new NvThermalSensors
            {
                Version = (uint)(Marshal.SizeOf(typeof(NvThermalSensors)) | (2 << 16)),
                Temperatures = new int[MAX_THERMAL_SENSORS]
            };

            TryInitialize();
        }

        internal static int SelectMatchingGpuIndex(int count, int expectedPciBusId, Func<int, int?> getBusId)
        {
            if (count <= 0) return -1;
            if (count == 1) return 0;
            if (expectedPciBusId < 0 || getBusId == null) return -1;
            int matchIdx = -1;
            int matchCount = 0;
            for (int i = 0; i < count; i++)
            {
                int? bus = getBusId(i);
                if (bus.HasValue && bus.Value == expectedPciBusId)
                {
                    matchIdx = i;
                    matchCount++;
                }
            }
            return matchCount == 1 ? matchIdx : -1;
        }

        private void TryInitialize()
        {
            try
            {
                IntPtr pInit = NvAPI_QueryInterface(NVAPI_ID_INITIALIZE);
                IntPtr pEnum = NvAPI_QueryInterface(NVAPI_ID_ENUM_PHYSICAL_GPUS);
                if (pInit == IntPtr.Zero || pEnum == IntPtr.Zero)
                    return;

                var init = (NvAPI_InitializeDelegate)Marshal.GetDelegateForFunctionPointer(pInit, typeof(NvAPI_InitializeDelegate));
                var enumGpus = (NvAPI_EnumPhysicalGPUsDelegate)Marshal.GetDelegateForFunctionPointer(pEnum, typeof(NvAPI_EnumPhysicalGPUsDelegate));

                if (init() != 0)
                    return;

                IntPtr[] handles = new IntPtr[64];
                int count = 0;
                if (enumGpus(handles, out count) != 0 || count <= 0 || handles[0] == IntPtr.Zero)
                    return;

                IntPtr pGetBusId = NvAPI_QueryInterface(NVAPI_ID_GPU_GET_BUS_ID);
                NvAPI_GPU_GetBusIdDelegate getBusIdDel = pGetBusId != IntPtr.Zero
                    ? (NvAPI_GPU_GetBusIdDelegate)Marshal.GetDelegateForFunctionPointer(pGetBusId, typeof(NvAPI_GPU_GetBusIdDelegate))
                    : null;
                int matchedIdx = SelectMatchingGpuIndex(count, _expectedPciBusId, idx =>
                {
                    if (getBusIdDel == null || handles[idx] == IntPtr.Zero) return null;
                    uint b;
                    return getBusIdDel(handles[idx], out b) == 0 ? (int?)b : null;
                });
                if (matchedIdx < 0 || handles[matchedIdx] == IntPtr.Zero)
                    return;

                _gpuHandle = handles[matchedIdx];

                IntPtr pStat = NvAPI_QueryInterface(NVAPI_ID_CLIENT_FAN_COOLERS_GET_STATUS);
                if (pStat != IntPtr.Zero)
                    _getCoolersStatus = (NvAPI_GPU_ClientFanCoolersGetStatusDelegate)Marshal.GetDelegateForFunctionPointer(
                        pStat, typeof(NvAPI_GPU_ClientFanCoolersGetStatusDelegate));

                IntPtr pTach = NvAPI_QueryInterface(NVAPI_ID_GET_TACH_READING);
                if (pTach != IntPtr.Zero)
                    _getTach = (NvAPI_GPU_GetTachReadingDelegate)Marshal.GetDelegateForFunctionPointer(
                        pTach, typeof(NvAPI_GPU_GetTachReadingDelegate));

                IntPtr pTherm = NvAPI_QueryInterface(NVAPI_ID_THERMAL_GET_SENSORS);
                if (pTherm != IntPtr.Zero)
                    _getThermalSensors = (NvAPI_GPU_ThermalGetSensorsDelegate)Marshal.GetDelegateForFunctionPointer(
                        pTherm, typeof(NvAPI_GPU_ThermalGetSensorsDelegate));

                if (_getCoolersStatus == null && _getTach == null && _getThermalSensors == null)
                    _gpuHandle = IntPtr.Zero;
            }
            catch
            {
                _gpuHandle = IntPtr.Zero;
            }
        }

        public bool TryReadGpuFan(out bool hasRpm, out int rpm, out bool hasPct, out int pct)
        {
            hasRpm = _cachedHasRpm;
            rpm = _cachedRpm;
            hasPct = _cachedHasPct;
            pct = _cachedPct;

            if (!IsActive) return false;

            long now = Stopwatch.GetTimestamp();
            if (_lastReadTicks != 0 && (now - _lastReadTicks) < (Stopwatch.Frequency * 85L / 100L))
                return hasRpm || hasPct;

            _lastReadTicks = now;

            bool gotRpm = false;
            int bestRpm = -1;
            bool gotPct = false;
            int bestPct = -1;

            if (_getCoolersStatus != null)
            {
                try
                {
                    _coolerStatus.Version = (uint)(Marshal.SizeOf(typeof(NvFanCoolersStatus)) | (1 << 16));
                    _coolerStatus.Count = 0;
                    if (_getCoolersStatus(_gpuHandle, ref _coolerStatus) == 0 && _coolerStatus.Count > 0)
                    {
                        uint cnt = Math.Min(_coolerStatus.Count, (uint)MAX_FAN_COOLERS_STATUS_ITEMS);
                        for (uint i = 0; i < cnt; i++)
                        {
                            uint r = _coolerStatus.Items[i].CurrentRpm;
                            if (r <= 12000u)
                            {
                                gotRpm = true;
                                if ((int)r > bestRpm) bestRpm = (int)r;
                            }
                            uint lvl = _coolerStatus.Items[i].CurrentLevel;
                            if (lvl <= 100u)
                            {
                                gotPct = true;
                                if ((int)lvl > bestPct) bestPct = (int)lvl;
                            }
                        }
                    }
                }
                catch { }
            }

            if (!gotRpm && _getTach != null)
            {
                try
                {
                    int tachRpm;
                    if (_getTach(_gpuHandle, out tachRpm) == 0 && tachRpm >= 0 && tachRpm <= 12000)
                    {
                        gotRpm = true;
                        bestRpm = tachRpm;
                    }
                }
                catch { }
            }

            if (gotRpm || gotPct)
            {
                _notSupportedStreak = 0;
                _cachedHasRpm = gotRpm;
                _cachedRpm = gotRpm ? bestRpm : -1;
                _cachedHasPct = gotPct;
                _cachedPct = gotPct ? bestPct : -1;

                hasRpm = _cachedHasRpm;
                rpm = _cachedRpm;
                hasPct = _cachedHasPct;
                pct = _cachedPct;
                return true;
            }

            _notSupportedStreak++;
            if (_notSupportedStreak >= 3)
            {
                // Laptop GPU whose fans are managed by OEM EC instead of GPU VBIOS
                _supported = false;
            }

            return false;
        }

        /// <summary>
        /// Maps consumer GeForce GPU generation to verified NVAPI 0x65FE3AAD thermal channel indices
        /// (matching LibreHardwareMonitor NvidiaGpu.cs):
        /// GeForce RTX 50xx (Blackwell): Core=1 (no NVAPI HotSpot), VRAM=2;
        /// GeForce RTX 40xx (Ada): HotSpot=1, VRAM=7;
        /// GeForce RTX 30xx (Ampere): HotSpot=1, VRAM=9;
        /// GeForce RTX 20xx / GTX 16xx (Turing): HotSpot=1, VRAM=none.
        /// Workstation cards (Quadro RTX 5000, RTX 5000 Ada, RTX A-series) and unknown/older GPUs
        /// return (-1, -1) to avoid mislabeling sensors.
        /// </summary>
        internal static void ResolveNvidiaThermalChannels(string gpuName, out int hotSpotBit, out int vramBit)
        {
            hotSpotBit = -1;
            vramBit = -1;
            if (string.IsNullOrEmpty(gpuName)) return;

            string u = gpuName.ToUpperInvariant();
            // Strictly require consumer GeForce naming and reject workstation/Quadro/Ada Generation cards
            if (!u.Contains("GEFORCE") || u.Contains("QUADRO") || u.Contains("ADA GENERATION") || u.Contains("TESLA"))
                return;

            if (MatchesGeForceSeries(u, "RTX", 50))
            {
                hotSpotBit = -1; // Blackwell uses channel 1 for Core; HotSpot is not exposed via 0x65FE3AAD
                vramBit = 2;
                return;
            }
            if (MatchesGeForceSeries(u, "RTX", 40))
            {
                hotSpotBit = 1;
                vramBit = 7;
                return;
            }
            if (MatchesGeForceSeries(u, "RTX", 30))
            {
                hotSpotBit = 1;
                vramBit = 9;
                return;
            }
            if (MatchesGeForceSeries(u, "RTX", 20) || MatchesGeForceSeries(u, "GTX", 16))
            {
                hotSpotBit = 1;
                vramBit = -1;
            }
        }

        private static bool MatchesGeForceSeries(string upperName, string prefix, int seriesPrefix)
        {
            string twoDigit = seriesPrefix.ToString();
            int idx = 0;
            while ((idx = upperName.IndexOf(prefix, idx, StringComparison.Ordinal)) >= 0)
            {
                int pos = idx + prefix.Length;
                while (pos < upperName.Length && upperName[pos] == ' ') pos++;
                // Expect exact 4-digit consumer GeForce model like 5070/4080/3060/2060/1660 (rejects 5000/4000/3000/2000)
                if (pos + 4 <= upperName.Length &&
                    upperName[pos] == twoDigit[0] && upperName[pos + 1] == twoDigit[1] &&
                    upperName[pos + 2] >= '1' && upperName[pos + 2] <= '9' &&
                    upperName[pos + 3] >= '0' && upperName[pos + 3] <= '9')
                {
                    bool endOk = (pos + 4 == upperName.Length) || !char.IsDigit(upperName[pos + 4]);
                    if (endOk) return true;
                }
                idx += prefix.Length;
            }
            return false;
        }

        internal static bool IsValidNvApiThermalC(float tempC)
        {
            return !float.IsNaN(tempC) && !float.IsInfinity(tempC) && tempC >= 10f && tempC <= 120f;
        }

        public bool TryReadExtraTemps(string gpuName, out bool hasHotSpot, out float hotSpotC, out bool hasVramTemp, out float vramTempC)
        {
            hasHotSpot = false;
            hotSpotC = 0f;
            hasVramTemp = false;
            vramTempC = 0f;

            if (!IsThermalActive)
            {
                ClearCachedTemps();
                return false;
            }

            long now = Stopwatch.GetTimestamp();
            if (_lastThermalTicks != 0 && (now - _lastThermalTicks) < (Stopwatch.Frequency * 85L / 100L))
            {
                hasHotSpot = _cachedHasHotSpot;
                hotSpotC = _cachedHotSpotC;
                hasVramTemp = _cachedHasVramTemp;
                vramTempC = _cachedVramTempC;
                return hasHotSpot || hasVramTemp;
            }
            _lastThermalTicks = now;

            try
            {
                if (!_thermalProbed)
                {
                    ResolveNvidiaThermalChannels(gpuName, out _hotSpotBit, out _vramBit);
                    if (_hotSpotBit < 0 && _vramBit < 0)
                    {
                        _thermalProbed = true;
                        _thermalMask = 0;
                    }
                    else if (_lastThermalProbeTicks == 0 || (now - _lastThermalProbeTicks) >= Stopwatch.Frequency * 5L)
                    {
                        _lastThermalProbeTicks = now;
                        _thermalProbeAttempts++;
                        uint mask = 0;
                        if (_hotSpotBit >= 0 && ProbeSingleThermalBit(_hotSpotBit))
                            mask |= (1u << _hotSpotBit);
                        if (_vramBit >= 0 && ProbeSingleThermalBit(_vramBit))
                            mask |= (1u << _vramBit);
                        _thermalMask = mask;
                        // Lock in once a channel succeeds or after 3 failed attempts across D0 transitions
                        if (mask != 0 || _thermalProbeAttempts >= 3)
                            _thermalProbed = true;
                    }
                }

                if (_thermalMask == 0)
                {
                    ClearCachedTemps();
                    return false;
                }

                _thermalSensors.Version = (uint)(Marshal.SizeOf(typeof(NvThermalSensors)) | (2 << 16));
                _thermalSensors.Mask = _thermalMask;
                if (_getThermalSensors(_gpuHandle, ref _thermalSensors) == 0)
                {
                    bool hsOk = false;
                    float hsVal = 0f;
                    if (_hotSpotBit >= 0 && (_thermalMask & (1u << _hotSpotBit)) != 0)
                    {
                        float c = _thermalSensors.Temperatures[_hotSpotBit + 8] / 256.0f;
                        if (IsValidNvApiThermalC(c)) { hsOk = true; hsVal = c; }
                    }

                    bool vramOk = false;
                    float vramVal = 0f;
                    if (_vramBit >= 0 && (_thermalMask & (1u << _vramBit)) != 0)
                    {
                        float c = _thermalSensors.Temperatures[_vramBit + 8] / 256.0f;
                        if (IsValidNvApiThermalC(c)) { vramOk = true; vramVal = c; }
                    }

                    _cachedHasHotSpot = hsOk;
                    _cachedHotSpotC = hsVal;
                    _cachedHasVramTemp = vramOk;
                    _cachedVramTempC = vramVal;
                    hasHotSpot = hsOk;
                    hotSpotC = hsVal;
                    hasVramTemp = vramOk;
                    vramTempC = vramVal;
                    return hsOk || vramOk;
                }
            }
            catch { }

            // Failed fresh poll: clear cached temps so stale values never freeze on screen
            ClearCachedTemps();
            return false;
        }

        public void ClearCachedTemps()
        {
            _cachedHasHotSpot = false;
            _cachedHotSpotC = 0f;
            _cachedHasVramTemp = false;
            _cachedVramTempC = 0f;
        }

        public void ResetThermalProbe()
        {
            ClearCachedTemps();
            if (_thermalMask == 0)
            {
                // Allow re-probing on genuine D3 -> D0 wake or driver reset
                _thermalProbed = false;
                _thermalProbeAttempts = 0;
                _lastThermalProbeTicks = 0;
            }
        }

        private bool ProbeSingleThermalBit(int bit)
        {
            if (bit < 0 || bit + 8 >= MAX_THERMAL_SENSORS) return false;
            _thermalSensors.Version = (uint)(Marshal.SizeOf(typeof(NvThermalSensors)) | (2 << 16));
            _thermalSensors.Mask = (1u << bit);
            if (_getThermalSensors(_gpuHandle, ref _thermalSensors) != 0) return false;
            float c = _thermalSensors.Temperatures[bit + 8] / 256.0f;
            return IsValidNvApiThermalC(c);
        }

        /// Core channel: Blackwell 1, Turing/Ampere/Ada 0 (LibreHardwareMonitor mapping; channel 0 measured on an
        /// RTX 3060 Laptop). -1 when the generation is not mapped.
        internal static int ResolveNvidiaCoreChannel(string gpuName)
        {
            int hotSpot, vram;
            ResolveNvidiaThermalChannels(gpuName, out hotSpot, out vram);
            if (hotSpot < 0 && vram < 0) return -1; // not a mapped consumer GeForce
            if (MatchesGeForceSeries(gpuName.ToUpperInvariant(), "RTX", 50)) return 1;
            return hotSpot == 1 ? 0 : -1; // Turing/Ampere/Ada: HotSpot 1, Core 0
        }

        /// Uncached core temperature, only to check an NVML reading right after a wake: measured on an RTX 3060
        /// Laptop, NVAPI returned the live core temperature while NVML still returned its cached idle snapshot.
        public bool TryReadCoreTemp(string gpuName, out float coreC)
        {
            coreC = 0f;
            if (!IsThermalActive) return false;
            int bit = ResolveNvidiaCoreChannel(gpuName);
            if (bit < 0 || bit + 8 >= MAX_THERMAL_SENSORS) return false;
            try
            {
                _thermalSensors.Version = (uint)(Marshal.SizeOf(typeof(NvThermalSensors)) | (2 << 16));
                _thermalSensors.Mask = 1u << bit;
                if (_getThermalSensors(_gpuHandle, ref _thermalSensors) != 0) return false;
                float c = _thermalSensors.Temperatures[bit + 8] / 256.0f;
                if (!IsValidNvApiThermalC(c)) return false;
                coreC = c;
                return true;
            }
            catch (Exception ex)
            {
                AppSettings.LogError("NVAPI.Core", ex);
                return false;
            }
        }

        public void ResetOnResume()
        {
            if (_disposed || _gpuHandle == IntPtr.Zero) return;
            _supported = true;
            _notSupportedStreak = 0;
            _lastReadTicks = 0;
            _lastThermalTicks = 0;
            _thermalProbed = false;
            _thermalMask = 0;
            _cachedHasHotSpot = false;
            _cachedHasVramTemp = false;
        }

        public void Dispose()
        {
            _disposed = true;
            _gpuHandle = IntPtr.Zero;
            _getTach = null;
            _getCoolersStatus = null;
        }
    }
}
