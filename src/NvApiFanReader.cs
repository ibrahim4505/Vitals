using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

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

        private const int MAX_FAN_COOLERS_STATUS_ITEMS = 32;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvAPI_InitializeDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvAPI_EnumPhysicalGPUsDelegate([Out] IntPtr[] gpuHandles, out int gpuCount);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvAPI_GPU_GetTachReadingDelegate(IntPtr gpuHandle, out int rpm);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvAPI_GPU_ClientFanCoolersGetStatusDelegate(IntPtr gpuHandle, ref NvFanCoolersStatus status);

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
        private IntPtr _gpuHandle = IntPtr.Zero;
        private NvFanCoolersStatus _coolerStatus;
        private bool _supported = true;
        private int _notSupportedStreak;
        private bool _disposed;
        private long _lastReadTicks;
        private bool _cachedHasRpm;
        private int _cachedRpm = -1;
        private bool _cachedHasPct;
        private int _cachedPct = -1;

        public bool IsActive { get { return _gpuHandle != IntPtr.Zero && _supported && !_disposed; } }

        public NvApiFanReader()
        {
            _coolerStatus = new NvFanCoolersStatus
            {
                Version = (uint)(Marshal.SizeOf(typeof(NvFanCoolersStatus)) | (1 << 16)),
                Items = new NvFanCoolersStatusItem[MAX_FAN_COOLERS_STATUS_ITEMS]
            };
            for (int i = 0; i < MAX_FAN_COOLERS_STATUS_ITEMS; i++)
                _coolerStatus.Items[i].Reserved = new uint[8];

            TryInitialize();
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

                _gpuHandle = handles[0];

                IntPtr pStat = NvAPI_QueryInterface(NVAPI_ID_CLIENT_FAN_COOLERS_GET_STATUS);
                if (pStat != IntPtr.Zero)
                    _getCoolersStatus = (NvAPI_GPU_ClientFanCoolersGetStatusDelegate)Marshal.GetDelegateForFunctionPointer(
                        pStat, typeof(NvAPI_GPU_ClientFanCoolersGetStatusDelegate));

                IntPtr pTach = NvAPI_QueryInterface(NVAPI_ID_GET_TACH_READING);
                if (pTach != IntPtr.Zero)
                    _getTach = (NvAPI_GPU_GetTachReadingDelegate)Marshal.GetDelegateForFunctionPointer(
                        pTach, typeof(NvAPI_GPU_GetTachReadingDelegate));

                if (_getCoolersStatus == null && _getTach == null)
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

        public void ResetOnResume()
        {
            if (_disposed || _gpuHandle == IntPtr.Zero) return;
            _supported = true;
            _notSupportedStreak = 0;
            _lastReadTicks = 0;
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
