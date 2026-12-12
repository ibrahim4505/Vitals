using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TempPulse
{
    /// <summary>
    /// Reads real hardware CPU & GPU fan speeds (RPM) on ASUS laptops/motherboards
    /// via the read-only ATKACPI DSTS IOCTL (\\.\ATKACPI), zero WMI/admin lock overhead.
    /// Rate-limited to once per second to remain 100% harmonious with G-Helper / Armoury Crate.
    /// </summary>
    public sealed class AsusAcpiFanReader : IDisposable
    {
        private const uint IOCTL_ATKACPI = 0x0022240Cu;
        private const uint DSTS_METHOD = 0x53545344u; // "DSTS"
        private const uint DEVID_CPU_FAN = 0x00110013u;
        private const uint DEVID_GPU_FAN = 0x00110014u;

        private const uint GENERIC_READ = 0x80000000u;
        private const uint GENERIC_WRITE = 0x40000000u;
        private const uint FILE_SHARE_READ = 0x00000001u;
        private const uint FILE_SHARE_WRITE = 0x00000002u;
        private const uint OPEN_EXISTING = 3u;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80u;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        private IntPtr _handle = INVALID_HANDLE_VALUE;
        private bool _disposed;
        private long _lastReadTicks;
        private int _cachedCpuRpm = -1;
        private int _cachedGpuRpm = -1;
        private int _cpuFailStreak;
        private int _gpuFailStreak;

        private readonly byte[] _inBuf = new byte[16];
        private readonly byte[] _outBuf = new byte[16];

        public bool IsAvailable { get { return _handle != INVALID_HANDLE_VALUE && _handle != IntPtr.Zero; } }

        public AsusAcpiFanReader()
        {
            BitConverter.GetBytes(DSTS_METHOD).CopyTo(_inBuf, 0);
            BitConverter.GetBytes(8u).CopyTo(_inBuf, 4);
            TryOpen();
        }

        private void TryOpen()
        {
            try
            {
                IntPtr h = CreateFile(
                    @"\\.\ATKACPI",
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_ATTRIBUTE_NORMAL,
                    IntPtr.Zero);

                if (h != IntPtr.Zero && h != INVALID_HANDLE_VALUE)
                {
                    _handle = h;
                }
            }
            catch
            {
                _handle = INVALID_HANDLE_VALUE;
            }
        }

        public void ResetRateLimit()
        {
            _lastReadTicks = 0;
            _cpuFailStreak = 0;
            _gpuFailStreak = 0;
        }

        public bool TryReadFans(out bool hasCpu, out int cpuRpm, out bool hasGpu, out int gpuRpm)
        {
            hasCpu = _cachedCpuRpm >= 0;
            cpuRpm = _cachedCpuRpm;
            hasGpu = _cachedGpuRpm >= 0;
            gpuRpm = _cachedGpuRpm;

            if (_disposed || !IsAvailable) return false;

            long now = Stopwatch.GetTimestamp();
            if (_lastReadTicks != 0 && (now - _lastReadTicks) < (Stopwatch.Frequency * 85L / 100L))
                return hasCpu || hasGpu;

            _lastReadTicks = now;

            int c;
            if (ReadFanRpm(DEVID_CPU_FAN, out c))
            {
                _cpuFailStreak = 0;
                _cachedCpuRpm = c;
                hasCpu = true;
                cpuRpm = c;
            }
            else
            {
                _cpuFailStreak++;
                if (_cpuFailStreak >= 3)
                {
                    _cachedCpuRpm = -1;
                    hasCpu = false;
                    cpuRpm = -1;
                }
            }

            int g;
            if (ReadFanRpm(DEVID_GPU_FAN, out g))
            {
                _gpuFailStreak = 0;
                _cachedGpuRpm = g;
                hasGpu = true;
                gpuRpm = g;
            }
            else
            {
                _gpuFailStreak++;
                if (_gpuFailStreak >= 3)
                {
                    _cachedGpuRpm = -1;
                    hasGpu = false;
                    gpuRpm = -1;
                }
            }

            return hasCpu || hasGpu;
        }

        private bool ReadFanRpm(uint devId, out int rpm)
        {
            rpm = -1;
            if (!IsAvailable) return false;

            for (int i = 0; i < 4; i++)
                _inBuf[8 + i] = (byte)(devId >> (i * 8));
            Array.Clear(_inBuf, 12, 4);

            uint returned;
            if (!DeviceIoControl(
                _handle,
                IOCTL_ATKACPI,
                _inBuf,
                (uint)_inBuf.Length,
                _outBuf,
                (uint)_outBuf.Length,
                out returned,
                IntPtr.Zero))
            {
                return false;
            }

            if (returned < 4) return false;
            uint raw = BitConverter.ToUInt32(_outBuf, 0);
            return DecodeFan(raw, out rpm);
        }

        internal static bool DecodeFan(uint raw, out int rpm)
        {
            rpm = -1;
            // DSTS bit 16 signals presence. Some firmware sets additional status bits.
            if ((raw & 0x00010000u) == 0 || (raw & 0x80000000u) != 0)
                return false;

            int v = (int)(raw & 0xFFFFu);
            int parsed = (v > 0 && v <= 150) ? (v * 100) : v;
            if (parsed >= 0 && parsed <= 12000)
            {
                rpm = parsed;
                return true;
            }
            return false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_handle != INVALID_HANDLE_VALUE && _handle != IntPtr.Zero)
            {
                try { CloseHandle(_handle); } catch { }
                _handle = INVALID_HANDLE_VALUE;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            IntPtr hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            uint nInBufferSize,
            byte[] lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
    }
}
