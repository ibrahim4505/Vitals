using System;
using System.Runtime.InteropServices;

namespace TempPulse
{
    /// <summary>
    /// Native zero-dependency AMD Radeon Display Library (atiadlxx.dll) reader.
    /// Supports modern RDNA / RX 5000 / 6000 / 7000 / Radeon iGPU via Overdrive 8 PMLog
    /// and Polaris / Vega / older GPUs via OverdriveN temperature fallback.
    /// </summary>
    public sealed class AmdAdlReader : IDisposable
    {
        private const string DllName = "atiadlxx.dll";
        private const int ADL_OK = 0;
        private const int ADL_PMLOG_MAX_SENSORS = 256;

        // ADLPMLogSensors indices (matches AMD ADL SDK)
        private const int ADL_PMLOG_CLK_GFXCLK = 1;
        private const int ADL_PMLOG_CLK_MEMCLK = 2;
        private const int ADL_PMLOG_TEMPERATURE_EDGE = 8;
        private const int ADL_PMLOG_TEMPERATURE_MEM = 9;
        private const int ADL_PMLOG_FAN_RPM = 14;
        private const int ADL_PMLOG_FAN_PERCENTAGE = 15;
        private const int ADL_PMLOG_INFO_ACTIVITY_GFX = 19;
        private const int ADL_PMLOG_ASIC_POWER = 23;
        private const int ADL_PMLOG_TEMPERATURE_HOTSPOT = 27;
        private const int ADL_PMLOG_TEMPERATURE_GFX = 28;
        private const int ADL_PMLOG_GFX_POWER = 30;
        private const int ADL_PMLOG_BOARD_POWER = 73;

        private const int ADL_DL_FANCTRL_SPEED_TYPE_PERCENT = 1;
        private const int ADL_DL_FANCTRL_SPEED_TYPE_RPM = 2;

        public delegate IntPtr ADL_Main_Memory_AllocDelegate(int size);

        // Keep delegate alive for the lifetime of the process so GC never collects it
        private static readonly ADL_Main_Memory_AllocDelegate AllocCallback = Marshal.AllocHGlobal;

        [StructLayout(LayoutKind.Sequential)]
        private struct ADLSingleSensorData
        {
            public int Supported;
            public int Value;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ADLFanSpeedValue
        {
            public int iSize;
            public int iSpeedType;
            public int iFanSpeed;
            public int iFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ADLODNPerformanceStatus
        {
            public int iCoreClock;
            public int iMemoryClock;
            public int iDCEFClock;
            public int iGFXClock;
            public int iUVDClock;
            public int iVCEClock;
            public int iGPUActivityPercent;
            public int iCurrentCorePerformanceLevel;
            public int iCurrentMemoryPerformanceLevel;
            public int iCurrentDCEFPerformanceLevel;
            public int iCurrentGFXPerformanceLevel;
            public int iUVDPerformanceLevel;
            public int iVCEPerformanceLevel;
            public int iCurrentBusSpeed;
            public int iCurrentBusLanes;
            public int iMaximumBusLanes;
            public int iVDDC;
            public int iVDDCI;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ADLPMLogDataOutput
        {
            public int Size;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = ADL_PMLOG_MAX_SENSORS)]
            public ADLSingleSensorData[] Sensors;
        }

        private IntPtr _context = IntPtr.Zero;
        private int _adapterIndex = -1;
        private bool _disposed;
        private ADLPMLogDataOutput _pmLog;

        public bool IsActive { get { return _context != IntPtr.Zero && _adapterIndex >= 0; } }
        public bool IsDiscrete { get; private set; }
        public string Status { get; private set; }
        public bool IsDiscreteOrActive { get { return IsActive; } }
        public bool LastHasHotSpot { get; private set; }
        public float LastHotSpotC { get; private set; }
        public bool LastHasVramTemp { get; private set; }
        public float LastVramTempC { get; private set; }

        internal static bool IsValidGpuTempC(int value)
        {
            return value >= 5 && value <= 130;
        }

        public AmdAdlReader()
        {
            _pmLog = new ADLPMLogDataOutput
            {
                Size = Marshal.SizeOf(typeof(ADLPMLogDataOutput)),
                Sensors = new ADLSingleSensorData[ADL_PMLOG_MAX_SENSORS]
            };
            TryInitialize();
        }

        private void TryInitialize()
        {
            try
            {
                IntPtr ctx;
                int rc = ADL2_Main_Control_Create(AllocCallback, 1, out ctx);
                if (rc != ADL_OK || ctx == IntPtr.Zero)
                {
                    Status = "init-error-" + rc;
                    return;
                }

                _context = ctx;

                int count = 0;
                if (ADL2_Adapter_NumberOfAdapters_Get(_context, out count) != ADL_OK || count <= 0)
                {
                    Status = "no-adapters";
                    ShutdownContext();
                    return;
                }

                // Score all adapters so discrete Radeon RX dGPU is preferred over integrated Radeon APU
                int bestIndex = -1;
                int bestScore = -1;
                bool bestDiscrete = false;

                for (int i = 0; i < count; i++)
                {
                    int active = 0;
                    bool isActive = (ADL2_Adapter_Active_Get(_context, i, out active) == ADL_OK && active != 0);
                    bool adapterDiscrete;
                    int score = ScoreAdapter(i, isActive, out adapterDiscrete);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestIndex = i;
                        bestDiscrete = adapterDiscrete;
                    }
                }

                if (bestIndex >= 0)
                {
                    _adapterIndex = bestIndex;
                    IsDiscrete = bestDiscrete;
                    Status = "ok";
                    return;
                }
                Status = "no-telemetry";

                ShutdownContext();
            }
            catch (DllNotFoundException)
            {
                Status = "dll-missing";
                ShutdownContext();
            }
            catch (EntryPointNotFoundException)
            {
                Status = "missing-exports";
                ShutdownContext();
            }
            catch
            {
                if (string.IsNullOrEmpty(Status)) Status = "init-failed";
                ShutdownContext();
            }
        }

        private int ScoreAdapter(int index, bool isActive, out bool isDiscrete)
        {
            int score = -1;
            isDiscrete = false;
            try
            {
                _pmLog.Size = Marshal.SizeOf(typeof(ADLPMLogDataOutput));
                if (ADL2_New_QueryPMLogData_Get(_context, index, ref _pmLog) == ADL_OK && _pmLog.Sensors != null)
                {
                    var s = _pmLog.Sensors;
                    score = isActive ? 100 : 10;

                    if ((s[ADL_PMLOG_FAN_RPM].Supported != 0) || (s[ADL_PMLOG_FAN_PERCENTAGE].Supported != 0))
                    {
                        score += 50; // Strong discrete GPU indicator
                        isDiscrete = true;
                    }
                    if ((s[ADL_PMLOG_BOARD_POWER].Supported != 0 && s[ADL_PMLOG_BOARD_POWER].Value > 0) ||
                        (s[ADL_PMLOG_ASIC_POWER].Supported != 0 && s[ADL_PMLOG_ASIC_POWER].Value > 0))
                    {
                        score += 30;
                        if (s[ADL_PMLOG_BOARD_POWER].Supported != 0 && s[ADL_PMLOG_BOARD_POWER].Value > 0)
                            isDiscrete = true;
                    }
                    if (s[ADL_PMLOG_CLK_MEMCLK].Supported != 0 && s[ADL_PMLOG_CLK_MEMCLK].Value > 0)
                        score += 20;
                    if ((s[ADL_PMLOG_TEMPERATURE_EDGE].Supported != 0 && s[ADL_PMLOG_TEMPERATURE_EDGE].Value > 0) ||
                        (s[ADL_PMLOG_TEMPERATURE_GFX].Supported != 0 && s[ADL_PMLOG_TEMPERATURE_GFX].Value > 0))
                        score += 10;

                    return score;
                }
            }
            catch { }

            try
            {
                int milliC;
                if (ADL2_OverdriveN_Temperature_Get(_context, index, 1, out milliC) == ADL_OK && milliC > 0)
                    return isActive ? 90 : 5;
            }
            catch { }

            return -1;
        }

        public bool TryReadTelemetry(
            out bool hasTemp, out float tempC,
            out bool hasLoad, out float loadPct,
            out bool hasGpuClk, out int gpuClkMhz,
            out bool hasVramClk, out int vramClkMhz,
            out bool hasPower, out float powerW,
            out bool hasFanRpm, out int fanRpm,
            out bool hasFanPct, out int fanPct)
        {
            hasTemp = false; tempC = 0f;
            hasLoad = false; loadPct = 0f;
            hasGpuClk = false; gpuClkMhz = 0;
            hasVramClk = false; vramClkMhz = 0;
            hasPower = false; powerW = 0f;
            hasFanRpm = false; fanRpm = 0;
            hasFanPct = false; fanPct = 0;
            LastHasHotSpot = false; LastHotSpotC = 0f;
            LastHasVramTemp = false; LastVramTempC = 0f;

            if (_disposed || !IsActive) return false;

            try
            {
                _pmLog.Size = Marshal.SizeOf(typeof(ADLPMLogDataOutput));
                if (ADL2_New_QueryPMLogData_Get(_context, _adapterIndex, ref _pmLog) == ADL_OK && _pmLog.Sensors != null)
                {
                    var s = _pmLog.Sensors;
                    if (s[ADL_PMLOG_TEMPERATURE_EDGE].Supported != 0 && s[ADL_PMLOG_TEMPERATURE_EDGE].Value > 0 && s[ADL_PMLOG_TEMPERATURE_EDGE].Value < 130)
                    {
                        hasTemp = true;
                        tempC = s[ADL_PMLOG_TEMPERATURE_EDGE].Value;
                    }
                    else if (s[ADL_PMLOG_TEMPERATURE_GFX].Supported != 0 && s[ADL_PMLOG_TEMPERATURE_GFX].Value > 0 && s[ADL_PMLOG_TEMPERATURE_GFX].Value < 130)
                    {
                        hasTemp = true;
                        tempC = s[ADL_PMLOG_TEMPERATURE_GFX].Value;
                    }

                    if (s[ADL_PMLOG_TEMPERATURE_HOTSPOT].Supported != 0 && IsValidGpuTempC(s[ADL_PMLOG_TEMPERATURE_HOTSPOT].Value))
                    {
                        LastHasHotSpot = true;
                        LastHotSpotC = s[ADL_PMLOG_TEMPERATURE_HOTSPOT].Value;
                    }
                    if (s[ADL_PMLOG_TEMPERATURE_MEM].Supported != 0 && IsValidGpuTempC(s[ADL_PMLOG_TEMPERATURE_MEM].Value))
                    {
                        LastHasVramTemp = true;
                        LastVramTempC = s[ADL_PMLOG_TEMPERATURE_MEM].Value;
                    }

                    if (s[ADL_PMLOG_INFO_ACTIVITY_GFX].Supported != 0 && s[ADL_PMLOG_INFO_ACTIVITY_GFX].Value >= 0 && s[ADL_PMLOG_INFO_ACTIVITY_GFX].Value <= 100)
                    {
                        hasLoad = true;
                        loadPct = s[ADL_PMLOG_INFO_ACTIVITY_GFX].Value;
                    }

                    if (s[ADL_PMLOG_CLK_GFXCLK].Supported != 0 && s[ADL_PMLOG_CLK_GFXCLK].Value > 0)
                    {
                        hasGpuClk = true;
                        gpuClkMhz = s[ADL_PMLOG_CLK_GFXCLK].Value;
                    }

                    if (s[ADL_PMLOG_CLK_MEMCLK].Supported != 0 && s[ADL_PMLOG_CLK_MEMCLK].Value > 0)
                    {
                        hasVramClk = true;
                        vramClkMhz = s[ADL_PMLOG_CLK_MEMCLK].Value;
                    }

                    if (s[ADL_PMLOG_ASIC_POWER].Supported != 0 && s[ADL_PMLOG_ASIC_POWER].Value > 0)
                    {
                        hasPower = true;
                        powerW = s[ADL_PMLOG_ASIC_POWER].Value;
                    }
                    else if (s[ADL_PMLOG_GFX_POWER].Supported != 0 && s[ADL_PMLOG_GFX_POWER].Value > 0)
                    {
                        hasPower = true;
                        powerW = s[ADL_PMLOG_GFX_POWER].Value;
                    }
                    else if (s[ADL_PMLOG_BOARD_POWER].Supported != 0 && s[ADL_PMLOG_BOARD_POWER].Value > 0)
                    {
                        hasPower = true;
                        powerW = s[ADL_PMLOG_BOARD_POWER].Value;
                    }

                    if (s[ADL_PMLOG_FAN_RPM].Supported != 0 && s[ADL_PMLOG_FAN_RPM].Value >= 0 && s[ADL_PMLOG_FAN_RPM].Value <= 12000)
                    {
                        hasFanRpm = true;
                        fanRpm = s[ADL_PMLOG_FAN_RPM].Value;
                    }

                    if (s[ADL_PMLOG_FAN_PERCENTAGE].Supported != 0 && s[ADL_PMLOG_FAN_PERCENTAGE].Value >= 0 && s[ADL_PMLOG_FAN_PERCENTAGE].Value <= 100)
                    {
                        hasFanPct = true;
                        fanPct = s[ADL_PMLOG_FAN_PERCENTAGE].Value;
                    }
                }
            }
            catch { }

            if (!hasTemp)
            {
                try
                {
                    int milliC;
                    if (ADL2_OverdriveN_Temperature_Get(_context, _adapterIndex, 1, out milliC) == ADL_OK)
                    {
                        float c = milliC / 1000f;
                        if (c > 0f && c < 130f)
                        {
                            hasTemp = true;
                            tempC = c;
                        }
                    }
                }
                catch { }
            }

            if (!hasLoad || !hasGpuClk || !hasVramClk)
            {
                try
                {
                    ADLODNPerformanceStatus perf;
                    if (ADL2_OverdriveN_PerformanceStatus_Get(_context, _adapterIndex, out perf) == ADL_OK)
                    {
                        if (!hasLoad && perf.iGPUActivityPercent >= 0 && perf.iGPUActivityPercent <= 100)
                        {
                            hasLoad = true;
                            loadPct = perf.iGPUActivityPercent;
                        }
                        if (!hasGpuClk && perf.iCoreClock > 0)
                        {
                            // ADL OverdriveN reports clocks in 10 kHz units (MHz * 100)
                            int mhz = perf.iCoreClock / 100;
                            if (mhz > 50 && mhz < 6000)
                            {
                                hasGpuClk = true;
                                gpuClkMhz = mhz;
                            }
                        }
                        if (!hasVramClk && perf.iMemoryClock > 0)
                        {
                            int mhz = perf.iMemoryClock / 100;
                            if (mhz > 50 && mhz < 25000)
                            {
                                hasVramClk = true;
                                vramClkMhz = mhz;
                            }
                        }
                    }
                }
                catch { }
            }

            if (!hasPower)
            {
                try
                {
                    int rawPower = 0;
                    if (ADL2_Overdrive6_CurrentPower_Get(_context, _adapterIndex, 0, ref rawPower) == ADL_OK && rawPower > 0)
                    {
                        float w = rawPower / 256.0f;
                        if (w > 0.5f && w < 1000f)
                        {
                            hasPower = true;
                            powerW = w;
                        }
                    }
                }
                catch { }
            }

            if (!hasFanRpm)
            {
                try
                {
                    ADLFanSpeedValue fanRpmVal = new ADLFanSpeedValue
                    {
                        iSize = Marshal.SizeOf(typeof(ADLFanSpeedValue)),
                        iSpeedType = ADL_DL_FANCTRL_SPEED_TYPE_RPM
                    };
                    if (ADL2_Overdrive5_FanSpeed_Get(_context, _adapterIndex, 0, ref fanRpmVal) == ADL_OK &&
                        fanRpmVal.iFanSpeed >= 0 && fanRpmVal.iFanSpeed <= 12000)
                    {
                        hasFanRpm = true;
                        fanRpm = fanRpmVal.iFanSpeed;
                    }
                }
                catch { }
            }

            if (!hasFanPct)
            {
                try
                {
                    ADLFanSpeedValue fanPctVal = new ADLFanSpeedValue
                    {
                        iSize = Marshal.SizeOf(typeof(ADLFanSpeedValue)),
                        iSpeedType = ADL_DL_FANCTRL_SPEED_TYPE_PERCENT
                    };
                    if (ADL2_Overdrive5_FanSpeed_Get(_context, _adapterIndex, 0, ref fanPctVal) == ADL_OK &&
                        fanPctVal.iFanSpeed >= 0 && fanPctVal.iFanSpeed <= 100)
                    {
                        hasFanPct = true;
                        fanPct = fanPctVal.iFanSpeed;
                    }
                }
                catch { }
            }

            return hasTemp || hasLoad || hasGpuClk || hasVramClk || hasPower || hasFanRpm || hasFanPct;
        }

        private void ShutdownContext()
        {
            _adapterIndex = -1;
            if (_context != IntPtr.Zero)
            {
                try { ADL2_Main_Control_Destroy(_context); } catch { }
                _context = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ShutdownContext();
        }

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Main_Control_Create(
            ADL_Main_Memory_AllocDelegate callback,
            int iEnumConnectedAdapters,
            out IntPtr context);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Main_Control_Destroy(IntPtr context);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr context, out int numAdapters);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Adapter_Active_Get(IntPtr context, int iAdapterIndex, out int status);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_New_QueryPMLogData_Get(
            IntPtr context,
            int iAdapterIndex,
            ref ADLPMLogDataOutput lpDataOutput);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_OverdriveN_Temperature_Get(
            IntPtr context,
            int iAdapterIndex,
            int iTemperatureType,
            out int iTemperature);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_OverdriveN_PerformanceStatus_Get(
            IntPtr context,
            int iAdapterIndex,
            out ADLODNPerformanceStatus lpODPerformanceStatus);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Overdrive6_CurrentPower_Get(
            IntPtr context,
            int iAdapterIndex,
            int iPowerType,
            ref int lpCurrentValue);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Overdrive5_FanSpeed_Get(
            IntPtr context,
            int iAdapterIndex,
            int iThermalControllerIndex,
            ref ADLFanSpeedValue lpFanSpeedValue);
    }
}
