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
        private delegate int NvAPI_GPU_ClientFanCoolersGetStatusDelegate(IntPtr gpuHandle, [In, Out] uint[] status);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvAPI_GPU_GetBusIdDelegate(IntPtr gpuHandle, out uint busId);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvAPI_GPU_ThermalGetSensorsDelegate(IntPtr gpuHandle, [In, Out] int[] sensors);

        // Both structures are plain 32-bit fields, so they are passed as arrays: a structure with arrays inside would be
        // copied into new ones on every call.
        // NVAPI 0x65FE3AAD v2 (0x200a8 = 168 bytes): Version + Mask + 8 reserved ints + 32 sensor ints (1/256 C)
        internal const int ThermalInts = 2 + MAX_THERMAL_SENSORS, ThermalVersion = ThermalInts * 4 | 2 << 16, ThermalFirst = 2 + 8;
        // Version + Count + 32 reserved bytes, then 32 coolers of 52 bytes: id, rpm, min, max, level, 8 reserved
        internal const int CoolerFirst = 10, CoolerInts = 13, CoolersInts = CoolerFirst + MAX_FAN_COOLERS_STATUS_ITEMS * CoolerInts;
        internal const uint CoolersVersion = CoolersInts * 4 | 1 << 16;
        [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr NvAPI_QueryInterface(uint offset);

        private NvAPI_GPU_GetTachReadingDelegate _getTach;
        private NvAPI_GPU_ClientFanCoolersGetStatusDelegate _getCoolersStatus;
        private NvAPI_GPU_ThermalGetSensorsDelegate _getThermalSensors;
        private IntPtr _gpuHandle = IntPtr.Zero;
        private readonly uint[] _coolerStatus = new uint[CoolersInts];
        private readonly int[] _thermalSensors = new int[ThermalInts];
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
        private string _coreName;
        private int _coreChannel = -1;

        /// <summary>Never connected; its reads return at once. See NvidiaDriver.Prepare.</summary>
        internal static NvApiFanReader Unconnected() { return new NvApiFanReader(false); }
        private NvApiFanReader(bool connect) { _expectedPciBusId = -1; if (connect) TryInitialize(); }

        public NvApiFanReader(int expectedPciBusId = -1)
        {
            _expectedPciBusId = expectedPciBusId;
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
                    _coolerStatus[0] = CoolersVersion;
                    _coolerStatus[1] = 0;
                    if (_getCoolersStatus(_gpuHandle, _coolerStatus) == 0 && _coolerStatus[1] > 0)
                    {
                        uint cnt = Math.Min(_coolerStatus[1], (uint)MAX_FAN_COOLERS_STATUS_ITEMS);
                        for (uint i = 0; i < cnt; i++)
                        {
                            uint r = _coolerStatus[CoolerFirst + i * CoolerInts + 1];
                            if (r <= 12000u)
                            {
                                gotRpm = true;
                                if ((int)r > bestRpm) bestRpm = (int)r;
                            }
                            uint lvl = _coolerStatus[CoolerFirst + i * CoolerInts + 4];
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

                _thermalSensors[0] = ThermalVersion;
                _thermalSensors[1] = unchecked((int)(_thermalMask));
                if (_getThermalSensors(_gpuHandle, _thermalSensors) == 0)
                {
                    bool hsOk = false;
                    float hsVal = 0f;
                    if (_hotSpotBit >= 0 && (_thermalMask & (1u << _hotSpotBit)) != 0)
                    {
                        float c = _thermalSensors[ThermalFirst + _hotSpotBit] / 256.0f;
                        if (IsValidNvApiThermalC(c)) { hsOk = true; hsVal = c; }
                    }

                    bool vramOk = false;
                    float vramVal = 0f;
                    if (_vramBit >= 0 && (_thermalMask & (1u << _vramBit)) != 0)
                    {
                        float c = _thermalSensors[ThermalFirst + _vramBit] / 256.0f;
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
            _thermalSensors[0] = ThermalVersion;
            _thermalSensors[1] = unchecked((int)((1u << bit)));
            if (_getThermalSensors(_gpuHandle, _thermalSensors) != 0) return false;
            float c = _thermalSensors[ThermalFirst + bit] / 256.0f;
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
            if (_coreName != gpuName) { _coreChannel = ResolveNvidiaCoreChannel(gpuName); _coreName = gpuName; } // the lookup makes strings
            int bit = _coreChannel;
            if (bit < 0 || bit + 8 >= MAX_THERMAL_SENSORS) return false;
            try
            {
                _thermalSensors[0] = ThermalVersion;
                _thermalSensors[1] = unchecked((int)(1u << bit));
                if (_getThermalSensors(_gpuHandle, _thermalSensors) != 0) return false;
                float c = _thermalSensors[ThermalFirst + bit] / 256.0f;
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
