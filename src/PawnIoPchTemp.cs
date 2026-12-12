using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace TempPulse
{
    /// <summary>
    /// Reads real hardware Intel PCH (Motherboard / Chipset) temperature directly via
    /// the official WHQL-signed PawnIO kernel driver and embedded IntelPCHThermal.bin module.
    /// Supports both fixed PWRM window (Intel 400/500/600/700/800) and legacy PCI BAR0 thermal route.
    /// </summary>
    public sealed class PawnIoPchTemp : IDisposable
    {
        private const uint DEVICE_TYPE = 41394u << 16;
        private const uint IOCTL_PIO_LOAD_BINARY = DEVICE_TYPE | (0x821u << 2);
        private const uint IOCTL_PIO_EXECUTE_FN = DEVICE_TYPE | (0x841u << 2);
        private const int FN_NAME_LENGTH = 32;

        private const ulong PCH_THERMAL_ROUTE_PCI_BAR0 = 1;
        private const ulong PCH_THERMAL_ROUTE_FIXED_PWRM = 2;

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        private IntPtr _handle = INVALID_HANDLE_VALUE;
        private bool _isIntel;
        private bool _disposed;
        private long _lastAttachTicks;
        private long _lastReadTicks;
        private float _lastTempC = -1f;
        private int _readFailStreak;

        private readonly byte[] _inBuf = new byte[FN_NAME_LENGTH];
        private readonly byte[] _outBuf = new byte[16];

        public bool IsActive { get { return _handle != INVALID_HANDLE_VALUE; } }

        public PawnIoPchTemp()
        {
            byte[] fnBytes = Encoding.ASCII.GetBytes("ioctl_read_raw");
            Buffer.BlockCopy(fnBytes, 0, _inBuf, 0, fnBytes.Length);

            DetectIntelVendor();
            TryInitialize();
        }

        private void DetectIntelVendor()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    if (key != null)
                    {
                        string vendor = (key.GetValue("VendorIdentifier") ?? "").ToString();
                        _isIntel = vendor.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                }
            }
            catch
            {
                _isIntel = false;
            }
        }

        public void TryAutoAttach()
        {
            if (_disposed || !_isIntel || IsActive) return;
            long now = Stopwatch.GetTimestamp();
            if (_lastAttachTicks != 0 && (now - _lastAttachTicks) < Stopwatch.Frequency * 5)
                return;
            _lastAttachTicks = now;
            TryInitialize();
        }

        private void TryInitialize()
        {
            if (!_isIntel) return;

            IntPtr h = CreateFile(
                @"\\?\GLOBALROOT\Device\PawnIO",
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                IntPtr.Zero);

            if (h == IntPtr.Zero || h == INVALID_HANDLE_VALUE)
                return;

            byte[] moduleBytes = LoadEmbeddedModule("IntelPCHThermal.bin");
            if (moduleBytes == null || moduleBytes.Length == 0)
            {
                CloseHandle(h);
                return;
            }

            uint returned;
            bool loaded = DeviceIoControl(
                h,
                IOCTL_PIO_LOAD_BINARY,
                moduleBytes,
                (uint)moduleBytes.Length,
                null,
                0,
                out returned,
                IntPtr.Zero);

            if (!loaded)
            {
                CloseHandle(h);
                return;
            }

            _handle = h;
        }

        public void ResetRateLimit()
        {
            _lastReadTicks = 0;
            _readFailStreak = 0;
        }

        public bool TryReadTempC(out float tempC)
        {
            tempC = _lastTempC;
            if (_disposed || !IsActive) return false;

            long now = Stopwatch.GetTimestamp();
            if (_lastReadTicks != 0 && (now - _lastReadTicks) < (Stopwatch.Frequency * 85L / 100L))
                return _lastTempC > 0f;

            uint returned;
            bool ok = DeviceIoControl(
                _handle,
                IOCTL_PIO_EXECUTE_FN,
                _inBuf,
                (uint)_inBuf.Length,
                _outBuf,
                (uint)_outBuf.Length,
                out returned,
                IntPtr.Zero);

            if (!ok || returned < 16)
            {
                _lastReadTicks = now;
                _readFailStreak++;
                if (_readFailStreak >= 3)
                {
                    _lastTempC = -1f;
                    tempC = -1f;
                }
                return _lastTempC > 0f;
            }

            ulong raw = BitConverter.ToUInt64(_outBuf, 0);
            ulong route = BitConverter.ToUInt64(_outBuf, 8);
            float c = -1f;

            if (route == PCH_THERMAL_ROUTE_FIXED_PWRM)
            {
                uint t = (uint)(raw & 0x1FFUL);
                if ((raw & 0x200UL) != 0 && t > 0 && t < 0x1FF)
                    c = (float)t;
            }
            else if (route == PCH_THERMAL_ROUTE_PCI_BAR0)
            {
                uint t = (uint)(raw & 0x1FFUL);
                if (t > 0 && t < 0x1FF)
                    c = t * 0.5f - 50.0f;
            }

            if (c >= 10.0f && c <= 125.0f)
            {
                _readFailStreak = 0;
                _lastTempC = c;
                _lastReadTicks = now;
                tempC = c;
                return true;
            }

            _lastReadTicks = now;
            _readFailStreak++;
            if (_readFailStreak >= 3)
            {
                _lastTempC = -1f;
                tempC = -1f;
            }
            return _lastTempC > 0f;
        }

        private static byte[] LoadEmbeddedModule(string suffix)
        {
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                string[] names = asm.GetManifestResourceNames();
                for (int i = 0; i < names.Length; i++)
                {
                    if (names[i].EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        using (Stream s = asm.GetManifestResourceStream(names[i]))
                        {
                            if (s == null) return null;
                            byte[] data = new byte[s.Length];
                            int read = 0;
                            while (read < data.Length)
                            {
                                int n = s.Read(data, read, data.Length - read);
                                if (n <= 0) break;
                                read += n;
                            }
                            return data;
                        }
                    }
                }
            }
            catch { }
            return null;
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
