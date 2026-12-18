using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace TempPulse
{
    /// <summary>
    /// Reads real hardware DDR4/DDR3 (JEDEC JC-42.4 TSOD, 0x18..0x1F) and DDR5 (SPD5118 Hub, 0x50..0x57)
    /// DIMM temperatures over the motherboard SMBus via official WHQL-signed PawnIO kernel driver
    /// (SmbusI801.bin / SmbusPIIX4.bin). Coordinates via Global\Access_SMBUS.HTP.Method mutex so
    /// HWiNFO64, AIDA64, Corsair iCUE, and 3DMark never experience SMBus lock contention.
    /// </summary>
    public sealed class PawnIoRamTemp : IDisposable
    {
        private const uint DEVICE_TYPE = 41394u << 16;
        private const uint IOCTL_PIO_LOAD_BINARY = DEVICE_TYPE | (0x821u << 2);
        private const uint IOCTL_PIO_EXECUTE_FN = DEVICE_TYPE | (0x841u << 2);
        private const int FN_NAME_LENGTH = 32;

        // PawnIO SMBus xfer constants (matches SmbusI801.p & SmbusPIIX4.p)
        private const ulong I2C_SMBUS_WRITE = 0;
        private const ulong I2C_SMBUS_READ = 1;
        private const ulong I2C_SMBUS_BYTE_DATA = 2;
        private const ulong I2C_SMBUS_WORD_DATA = 3;

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        private sealed class DimmSlot
        {
            public byte Address;
            public bool IsDdr5;
            public float Temperature;
        }

        private IntPtr _handle = INVALID_HANDLE_VALUE;
        private bool _isIntel;
        private bool _isAmd;
        private bool _scanComplete;
        private bool _disposed;
        internal string Status { get; private set; }
        private long _lastAttachTicks;
        private long _lastReadTicks;
        private float _lastMaxTemp = -1f;
        private int _readFailStreak;
        private int _emptyScans;
        private int _partialScans;
        private long _lastScanTicks, _retryBusAt;
        internal int ExpectedModules { get; set; }
        private long _lastGoodTicks;
        internal static int RetrySeconds(int scans)
        {
            // A missing TSOD is normal. Avoid continuous probing of an empty bus.
            return scans == 0 ? 5 : scans == 1 ? 15 : scans == 2 ? 60 : -1;
        }

        private Mutex _smbusMutex;
        private readonly List<DimmSlot> _slots = new List<DimmSlot>(4);

        // Pre-allocated zero-GC buffers: SmbusI801/SmbusPIIX4 require 9 input cells (72B) and 5 output cells (40B)
        private readonly byte[] _inBuf = new byte[FN_NAME_LENGTH + 72];
        private readonly byte[] _outBuf = new byte[40];

        public bool HasHardwareSensor { get { return _slots.Count > 0; } }
        public bool ScanCompleted { get { return _scanComplete; } }
        public int DetectedSensorCount { get { return _slots.Count; } }
        public string ScanDetail { get; private set; }
        public string StickyWriteError { get; private set; }
        internal bool IsDdr5;
        internal bool AllowMr11Page0Reset;
        internal bool HasEligibleMr11Page { get; private set; }
        private byte _mr11TriedMask;
        private bool _mr11WriteHalted;

        public PawnIoRamTemp(bool isDdr5 = false, int expectedModules = 0, bool allowMr11Reset = false)
        {
            IsDdr5 = isDdr5;
            ExpectedModules = expectedModules;
            AllowMr11Page0Reset = allowMr11Reset;
            byte[] fnBytes = Encoding.ASCII.GetBytes("ioctl_smbus_xfer");
            Buffer.BlockCopy(fnBytes, 0, _inBuf, 0, fnBytes.Length);

            DetectVendor();
            InitSmbusMutex();
            _lastAttachTicks = Stopwatch.GetTimestamp();
            TryInitialize();
        }

        // Strict exact manufacturer + model allowlist from WMI ComputerSystem/BaseBoard (never machine name).
        // Unverified DDR5 systems stay 100% read-only and surface MR0/MR1/MR11 diagnostics.
        internal static bool IsVerifiedMr11ResetHardware(string vendor, string model)
        {
            if (string.IsNullOrWhiteSpace(vendor) || string.IsNullOrWhiteSpace(model)) return false;
            string v = CollapseSpaces(vendor);
            bool isAsus =
                string.Equals(v, "ASUS", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(v, "ASUSTeK", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(v, "ASUSTeK COMPUTER INC.", StringComparison.OrdinalIgnoreCase);
            if (!isAsus) return false;
            string m = CollapseSpaces(model);
            return string.Equals(m, "ASUS TUF Gaming A15 FA506NC", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m, "TUF Gaming A15 FA506NC", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m, "FA506NC", StringComparison.OrdinalIgnoreCase);
        }

        // Local per-machine salt (never exported to HardwareReport or GitHub) so copying settings.ini
        // between two PCs of the exact same vendor/model never silently transfers an opt-in write permission.
        internal static string ReadLocalMachineSalt()
        {
            try
            {
                using (var lm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var key = lm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography"))
                {
                    if (key != null)
                    {
                        string mg = (key.GetValue("MachineGuid") ?? "").ToString().Trim();
                        if (mg.Length > 0) return mg;
                    }
                }
            }
            catch { }

            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vitals");
                string hostIdPath = Path.Combine(dir, "host.id");
                if (File.Exists(hostIdPath))
                {
                    string existing = (File.ReadAllText(hostIdPath) ?? "").Trim();
                    if (existing.Length > 0) return existing;
                }
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string generated = Guid.NewGuid().ToString("N");
                File.WriteAllText(hostIdPath, generated);
                return generated;
            }
            catch { }

            return null;
        }

        // Non-PII hardware fingerprint (vendor + model + RAM type + local machine salt) so an opt-in Enabled setting
        // never silently transfers if settings.ini is copied to a different computer (even the exact same model).
        internal static string ComputeHostFingerprint(string vendor, string model, string ramType)
        {
            return ComputeHostFingerprint(vendor, model, ramType, ReadLocalMachineSalt());
        }

        internal static string ComputeHostFingerprint(string vendor, string model, string ramType, string machineSalt)
        {
            if (string.IsNullOrWhiteSpace(machineSalt)) return "";
            string norm = CollapseSpaces(vendor ?? "").ToUpperInvariant() + "|" +
                CollapseSpaces(model ?? "").ToUpperInvariant() + "|" +
                CollapseSpaces(ramType ?? "").ToUpperInvariant() + "|" +
                machineSalt.Trim();
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(norm));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++) sb.Append(h[i].ToString("x2"));
                return sb.ToString();
            }
        }

        internal static bool ResolveMr11Page0Reset(Ddr5RamWakeMode mode, string vendor, string model)
        {
            return ResolveMr11Page0Reset(mode, null, vendor, model, "DDR5", null);
        }

        internal static bool ResolveMr11Page0Reset(Ddr5RamWakeMode mode, string savedHostId, string vendor, string model, string ramType, string machineSalt = null)
        {
            if (mode == Ddr5RamWakeMode.Disabled) return false;
            if (mode == Ddr5RamWakeMode.Enabled)
            {
                string effectiveSalt = machineSalt != null ? machineSalt : ReadLocalMachineSalt();
                string currentFp = ComputeHostFingerprint(vendor, model, ramType, effectiveSalt);
                if (!string.IsNullOrEmpty(savedHostId) && !string.IsNullOrEmpty(currentFp))
                    return string.Equals(savedHostId.Trim(), currentFp, StringComparison.OrdinalIgnoreCase);
                // Missing host fingerprint or unavailable local machine salt:
                // fail closed to read-only on unverified hosts until confirmed on this PC.
                return IsVerifiedMr11ResetHardware(vendor, model);
            }
            return IsVerifiedMr11ResetHardware(vendor, model);
        }

        private static string CollapseSpaces(string s)
        {
            var sb = new StringBuilder(s.Length);
            bool prevSpace = true;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c)) { if (!prevSpace) { sb.Append(' '); prevSpace = true; } }
                else { sb.Append(c); prevSpace = false; }
            }
            if (sb.Length > 0 && sb[sb.Length - 1] == ' ') sb.Length--;
            return sb.ToString();
        }

        private void DetectVendor()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    if (key != null)
                    {
                        string vendor = (key.GetValue("VendorIdentifier") ?? "").ToString();
                        _isIntel = vendor.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0;
                        _isAmd = vendor.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                }
            }
            catch
            {
                _isIntel = true;
            }
        }

        private void InitSmbusMutex()
        {
            const string mutexName = @"Global\Access_SMBUS.HTP.Method";
            try
            {
                _smbusMutex = Mutex.OpenExisting(mutexName);
                return;
            }
            catch { }

            try
            {
                var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
                var rule = new MutexAccessRule(everyone, MutexRights.FullControl, AccessControlType.Allow);
                var sec = new MutexSecurity();
                sec.AddAccessRule(rule);
                bool createdNew;
                _smbusMutex = new Mutex(false, mutexName, out createdNew, sec);
            }
            catch
            {
                try { _smbusMutex = new Mutex(false, mutexName); }
                catch { _smbusMutex = null; }
            }
        }

        private bool AcquireSmbusMutex()
        {
            if (_smbusMutex == null) return false;
            try
            {
                return _smbusMutex.WaitOne(80);
            }
            catch (AbandonedMutexException)
            {
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void ReleaseSmbusMutex()
        {
            if (_smbusMutex == null) return;
            try { _smbusMutex.ReleaseMutex(); } catch { }
        }

        public void TryAutoAttach()
        {
            if (_disposed) return;
            if (_handle != INVALID_HANDLE_VALUE)
            {
                // Retry a partially detected bank without discarding known good slots.
                if (_scanComplete && _slots.Count < ExpectedModules && _partialScans < 2 &&
                    Stopwatch.GetTimestamp() - _lastScanTicks >= Stopwatch.Frequency * (_partialScans == 0 ? 15 : 60))
                    ScanDimmsOnce(true);
                return;
            }
            int delay = RetrySeconds(_emptyScans);
            if (delay < 0) return;
            long now = Stopwatch.GetTimestamp();
            if (_lastAttachTicks != 0 && (now - _lastAttachTicks) < Stopwatch.Frequency * delay)
                return;
            _lastAttachTicks = now;
            _scanComplete = false;
            TryInitialize();
        }

        private void TryInitialize()
        {
            if (!_isIntel && !_isAmd) { Status = "unknown-vendor"; return; }

            IntPtr h = CreateFile(
                @"\\?\GLOBALROOT\Device\PawnIO",
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                IntPtr.Zero);

            if (h == IntPtr.Zero || h == INVALID_HANDLE_VALUE)
            {
                Status = "open-error-" + Marshal.GetLastWin32Error();
                return;
            }

            string resName = _isIntel ? "SmbusI801.bin" : "SmbusPIIX4.bin";
            byte[] moduleBytes = PawnIoRapl.LoadEmbeddedModule(resName);
            if (moduleBytes == null || moduleBytes.Length == 0)
            {
                Status = "missing-module";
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
                Status = "module-error-" + Marshal.GetLastWin32Error();
                CloseHandle(h);
                return;
            }

            Status = "attached";
            _handle = h;
            ScanDimmsOnce();
        }

        private void ScanDimmsOnce(bool partial = false)
        {
            if ((_scanComplete && !partial) || _handle == INVALID_HANDLE_VALUE) return;
            if (Stopwatch.GetTimestamp() < _retryBusAt) return;
            if (!AcquireSmbusMutex())
            {
                // Back off without spending a discovery attempt or waiting twice this poll.
                _lastScanTicks = Stopwatch.GetTimestamp();
                _retryBusAt = _lastScanTicks + Stopwatch.Frequency / 2;
                Status = "bus-busy";
                return;
            }

            bool scanException = false;
            bool eligibleMr11Found = false;
            int addrAckCount = 0;
            int lastIoError = 0;
            string probeNote = null;
            try
            {
                _lastScanTicks = Stopwatch.GetTimestamp();
                if (partial) _partialScans++;
                else
                {
                    _slots.Clear();
                    _lastMaxTemp = -1f;
                    ScanDetail = null;
                }

                // 1. Scan DDR5 SPD5118 hubs (7-bit addresses 0x50..0x57) — strictly read-only
                for (byte addr = 0x50; addr <= 0x57; addr++)
                {
                    if (partial && HasAddress(addr)) continue;
                    float t;
                    string note;
                    bool ack;
                    int ioErr;
                    if (ProbeSpd5118(addr, out t, out ack, out note, out ioErr))
                    {
                        _slots.Add(new DimmSlot { Address = addr, Temperature = t, IsDdr5 = true });
                        if (t > _lastMaxTemp) _lastMaxTemp = t;
                    }
                    else
                    {
                        if (ack) addrAckCount++;
                        if (probeNote == null && note != null) probeNote = note;
                        if (ioErr != 0) lastIoError = ioErr;
                        if (!AllowMr11Page0Reset && !_mr11WriteHalted && (_mr11TriedMask & (1 << (addr - 0x50))) == 0 &&
                            HardwareReport.IsEligibleMr11WakeupDetail(note))
                            eligibleMr11Found = true;
                    }
                }

                // 2. Scan DDR4/DDR3 JC-42.4 thermal sensors (7-bit addresses 0x18..0x1F)
                for (byte addr = 0x18; addr <= 0x1F; addr++)
                {
                    if (partial && HasAddress(addr)) continue;
                    float t;
                    if (ProbeJc42(addr, out t))
                    {
                        _slots.Add(new DimmSlot { Address = addr, Temperature = t, IsDdr5 = false });
                        if (t > _lastMaxTemp) _lastMaxTemp = t;
                    }
                }

                _scanComplete = true;
                HasEligibleMr11Page = eligibleMr11Found && !AllowMr11Page0Reset && !_mr11WriteHalted;
                if (partial) _lastReadTicks = 0;
                else if (_lastMaxTemp > 0f)
                    _lastGoodTicks = _lastReadTicks = Stopwatch.GetTimestamp();
            }
            catch
            {
                scanException = true;
                if (!partial) _slots.Clear();
                _scanComplete = true;
                HasEligibleMr11Page = false;
            }
            finally
            {
                ReleaseSmbusMutex();
            }

            if (scanException && _slots.Count == 0)
            {
                _emptyScans++;
                ScanDetail = "scan-exception";
                Disconnect("scan-error");
            }
            else if (_slots.Count == 0)
            {
                _emptyScans++;
                ScanDetail = FormatEmptyScanDetail(probeNote, addrAckCount, lastIoError);
                Disconnect("no-readable-dimm");
            }
            else
            {
                _emptyScans = 0;
                ScanDetail = null;
                Status = "detected";
            }
        }

        private bool HasAddress(byte address)
        {
            foreach (var slot in _slots)
                if ((slot.Address & 7) == (address & 7)) return true;
            return false;
        }

        private void Disconnect(string reason)
        {
            if (_handle != INVALID_HANDLE_VALUE && _handle != IntPtr.Zero)
                try { CloseHandle(_handle); } catch { }
            _handle = INVALID_HANDLE_VALUE;
            _slots.Clear();
            _lastMaxTemp = -1f;
            _lastGoodTicks = _lastReadTicks = 0;
            _lastAttachTicks = Stopwatch.GetTimestamp();
            _readFailStreak = 0;
            Status = reason;
        }

        public void ResetRateLimit()
        {
            Disconnect("resume");
            _retryBusAt = 0;
            _partialScans = 0;
            _scanComplete = false;
            _emptyScans = 0;
            _lastAttachTicks = 0;
            _mr11TriedMask = 0;
        }

        // Live toggle: never clears _mr11WriteHalted, StickyWriteError, or _mr11TriedMask.
        internal void SetAllowMr11Page0Reset(bool allow)
        {
            AllowMr11Page0Reset = allow;
            if (allow) HasEligibleMr11Page = false;
            if (!allow || _mr11WriteHalted || !IsDdr5) return;
            if (_slots.Count == 0)
            {
                _scanComplete = false;
                _emptyScans = 0;
                _lastAttachTicks = 0;
                _retryBusAt = 0;
            }
            else if (_slots.Count < ExpectedModules)
            {
                _partialScans = 0;
                _lastScanTicks = 0;
                _retryBusAt = 0;
            }
        }

        // Reuse this poll's samples, never issue extra SMBus requests for the UI.
        internal void CopyTemperatures(RamSamples samples)
        {
            foreach (DimmSlot slot in _slots)
                samples.Add(slot.Address & 7, slot.Temperature);
        }

        public bool TryReadMaxTempC(out float maxTempC)
        {
            maxTempC = _lastMaxTemp;
            if (_disposed) return false;
            if (_lastGoodTicks != 0 && Stopwatch.GetTimestamp() - _lastGoodTicks >= Stopwatch.Frequency * 3)
                maxTempC = _lastMaxTemp = -1f;

            if (!_scanComplete)
            {
                if (_handle != INVALID_HANDLE_VALUE)
                    ScanDimmsOnce();
                maxTempC = _lastMaxTemp;
                if (!_scanComplete)
                    return _lastMaxTemp > 0f;
            }

            if (_slots.Count == 0 || _handle == INVALID_HANDLE_VALUE)
                return false;

            long now = Stopwatch.GetTimestamp();
            if (_lastReadTicks != 0 && (now - _lastReadTicks) < (Stopwatch.Frequency * 85L / 100L))
            {
                maxTempC = _lastMaxTemp;
                return _lastMaxTemp > 0f;
            }

            if (now < _retryBusAt || !AcquireSmbusMutex())
            {
                Status = "bus-busy";
                return _lastMaxTemp > 0f;
            }

            try
            {
                float best = -1f;
                for (int i = 0; i < _slots.Count; i++)
                {
                    DimmSlot slot = _slots[i];
                    float t;
                    bool ok = slot.IsDdr5
                        ? ReadSpd5118Temp(slot.Address, out t)
                        : ReadJc42Temp(slot.Address, out t);
                    slot.Temperature = ok ? t : -1f;
                    if (ok && t > best)
                        best = t;
                }

                if (best > 0f)
                {
                    _readFailStreak = 0;
                    Status = "ok";
                    _lastGoodTicks = now;
                    _lastMaxTemp = best;
                    _lastReadTicks = now;
                    maxTempC = best;
                    return true;
                }

                _lastReadTicks = now;
                _readFailStreak++;
                if (_readFailStreak >= 3)
                {
                    _scanComplete = false;
                    Disconnect("read-failed");
                    maxTempC = -1f;
                }
            }
            finally
            {
                ReleaseSmbusMutex();
            }

            maxTempC = _lastMaxTemp;
            return _lastMaxTemp > 0f;
        }

        internal static string FormatEmptyScanDetail(string probeNote, int ackCount, int lastIoError)
        {
            if (!string.IsNullOrEmpty(probeNote)) return probeNote;
            if (ackCount > 0) return "ack=" + ackCount;
            if (lastIoError != 0) return "io-err-" + lastIoError;
            return "no-ack";
        }

        // Matches Linux drivers/hwmon/spd5118.c non-zero MR11 page quirk:
        // only consider page-0 reset on verified DDR5 hosts when MR0=0x00, MR1=0x00, and MR11 is page 1..7 (1-byte legacy mode).
        internal static bool ShouldTrySpd5118Page0Reset(bool isDdr5, byte mr0, byte mr1, byte mr11)
        {
            return isDdr5 && mr0 == 0x00 && mr1 == 0x00 && (mr11 & 0xF8) == 0 && (mr11 & 0x07) != 0;
        }

        // Attempts one-time MR11=0x00 page selection under SMBus mutex with read-back verified rollback.
        // Any initial write failure/exception or unverified rollback sets writeHalted=true so all further writes stop.
        internal static bool TryRecoverSpd5118Page0(
            bool allowWrite, bool isDdr5, byte addr, ref byte triedMask, ref bool writeHalted,
            byte mr0, byte mr1, byte mr11,
            Func<byte, byte?> readReg, Func<byte, byte, bool> writeReg, out string note)
        {
            note = null;
            if (!allowWrite || writeHalted || !ShouldTrySpd5118Page0Reset(isDdr5, mr0, mr1, mr11)) return false;
            int bitIdx = addr - 0x50;
            if (bitIdx < 0 || bitIdx > 7) return false;
            byte bit = (byte)(1 << bitIdx);
            if ((triedMask & bit) != 0)
            {
                note = "mr11-already-tried";
                return false;
            }
            triedMask |= bit;

            bool initialWriteOk = false;
            bool initialWriteThrew = false;
            try
            {
                initialWriteOk = writeReg(0x0B, 0x00);
            }
            catch
            {
                initialWriteOk = false;
                initialWriteThrew = true;
            }

            if (!initialWriteOk)
            {
                // Hardware state is uncertain after a failed/throwing write: halt all further writes and attempt verified restore.
                writeHalted = true;
                bool unchanged = false;
                bool restoredOk = false;
                try
                {
                    byte? cur = readReg(0x0B);
                    if (cur.HasValue && cur.Value == mr11)
                    {
                        unchanged = true;
                    }
                    else if (writeReg(0x0B, mr11))
                    {
                        byte? verify = readReg(0x0B);
                        restoredOk = verify.HasValue && verify.Value == mr11;
                    }
                }
                catch { }

                string prefix = initialWriteThrew ? "mr11-write-err" : "mr11-write-failed";
                note = unchanged ? (prefix + "-unchanged")
                    : restoredOk ? (prefix + "-rollback")
                    : (prefix + "-rollback-unverified");
                return false;
            }

            bool confirmed = false;
            bool readThrew = false;
            try
            {
                byte? newMr0 = readReg(0x00);
                byte? newMr1 = readReg(0x01);
                confirmed = newMr0.HasValue && newMr1.HasValue && newMr0.Value == 0x51 && newMr1.Value == 0x18;
            }
            catch
            {
                readThrew = true;
            }
            finally
            {
                if (!confirmed)
                {
                    bool writeOk = false;
                    bool readBackOk = false;
                    try
                    {
                        writeOk = writeReg(0x0B, mr11);
                        if (writeOk)
                        {
                            byte? verify = readReg(0x0B);
                            readBackOk = verify.HasValue && verify.Value == mr11;
                        }
                    }
                    catch
                    {
                        writeOk = false;
                        readBackOk = false;
                    }

                    if (writeOk && readBackOk)
                    {
                        note = readThrew ? "mr11-read-err-rollback" : "mr11-rollback";
                    }
                    else
                    {
                        writeHalted = true;
                        note = !writeOk
                            ? (readThrew ? "mr11-read-err-rollback-failed" : "mr11-rollback-failed")
                            : (readThrew ? "mr11-read-err-rollback-unverified" : "mr11-rollback-unverified");
                    }
                }
            }

            if (confirmed)
            {
                note = "mr11-reset-ok";
                return true;
            }
            return false;
        }

        private bool ProbeSpd5118(byte addr, out float tempC, out bool responded, out string rejectNote, out int ioErr)
        {
            tempC = 0f;
            responded = false;
            rejectNote = null;
            ioErr = 0;
            byte mr0, mr1 = 0, cap, cfg;
            bool readFirst = ReadByteData(addr, 0x00, out mr0);
            if (!readFirst) ioErr = _lastIoError;
            bool readSecond = readFirst && ReadByteData(addr, 0x01, out mr1);
            if (readFirst)
            {
                responded = true;
                if (mr0 != 0x51 || (readSecond && mr1 != 0x18))
                {
                    byte mr11;
                    bool hasMr11 = ReadByteData(addr, 0x0B, out mr11);
                    if (readSecond && hasMr11)
                    {
                        string resetNote;
                        bool prevHalted = _mr11WriteHalted;
                        bool recovered = TryRecoverSpd5118Page0(
                            AllowMr11Page0Reset, IsDdr5, addr, ref _mr11TriedMask, ref _mr11WriteHalted,
                            mr0, mr1, mr11,
                            reg => { byte v; return ReadByteData(addr, reg, out v) ? (byte?)v : null; },
                            (reg, val) => WriteByteData(addr, reg, val),
                            out resetNote);
                        if (!prevHalted && _mr11WriteHalted && StickyWriteError == null && resetNote != null)
                            StickyWriteError = string.Format("0x{0:X2}:{1}", addr, resetNote);
                        if (recovered)
                        {
                            mr0 = 0x51;
                            mr1 = 0x18;
                        }
                        else
                        {
                            if (IsDdr5)
                                rejectNote = string.Format("0x{0:X2}:mr0=0x{1:X2},mr1=0x{2:X2},mr11=0x{3:X2}{4}",
                                    addr, mr0, mr1, mr11, resetNote != null ? ("," + resetNote) : "");
                            return false;
                        }
                    }
                    else
                    {
                        if (IsDdr5)
                            rejectNote = string.Format("0x{0:X2}:mr0=0x{1:X2}{2}{3}", addr, mr0,
                                readSecond ? string.Format(",mr1=0x{0:X2}", mr1) : "",
                                hasMr11 ? string.Format(",mr11=0x{0:X2}", mr11) : "");
                        return false;
                    }
                }
            }
            if (!readFirst || !readSecond)
            {
                ushort id;
                if (!ReadWordSwapped(addr, 0x00, out id))
                {
                    if (_lastIoError != 0) ioErr = _lastIoError;
                    return false;
                }
                responded = true;
                if (id != 0x5118)
                {
                    byte mr11;
                    bool hasMr11 = ReadByteData(addr, 0x0B, out mr11);
                    rejectNote = string.Format("0x{0:X2}:id=0x{1:X4}{2}", addr, id,
                        hasMr11 ? string.Format(",mr11=0x{0:X2}", mr11) : "");
                    return false;
                }
            }
            if (!ReadByteData(addr, 0x05, out cap) || (cap & 0x02) == 0)
            {
                rejectNote = string.Format("0x{0:X2}:cap=0x{1:X2}", addr, cap);
                return false;
            }
            if (!ReadByteData(addr, 0x1A, out cfg) || (cfg & 0x01) != 0)
            {
                rejectNote = string.Format("0x{0:X2}:cfg=0x{1:X2}", addr, cfg);
                return false;
            }

            if (ReadSpd5118Temp(addr, out tempC)) return true;
            rejectNote = string.Format("0x{0:X2}:temp-invalid", addr);
            return false;
        }

        private bool ReadSpd5118Temp(byte addr, out float tempC)
        {
            tempC = 0f;
            // Keep the byte path on working hosts. MR49:MR50 can also be read as a little-endian word.
            byte lo, hi;
            if (ReadByteData(addr, 0x31, out lo) && ReadByteData(addr, 0x32, out hi) &&
                DecodeSpd5118((ushort)((hi << 8) | lo), out tempC)) return true;
            uint word;
            return SmbusXferRead(addr, 0x31, I2C_SMBUS_WORD_DATA, out word) &&
                DecodeSpd5118((ushort)word, out tempC);
        }

        internal static bool DecodeSpd5118(ushort reg, out float tempC)
        {
            tempC = 0f;
            int raw = (reg >> 2) & 0x7FF;
            if ((raw & 0x400) != 0) raw -= 0x800;
            float t = raw * 0.25f;
            if (t >= 5.0f && t <= 115.0f)
            {
                tempC = t;
                return true;
            }
            return false;
        }

        private bool ProbeJc42(byte addr, out float tempC)
        {
            tempC = 0f;
            ushort cap, cfg, manId, devId;
            if (!ReadWordSwapped(addr, 0x00, out cap) || (cap & 0xFF00) != 0) return false;
            if (!ReadWordSwapped(addr, 0x01, out cfg)) return false;
            if ((cfg & 0xF800) != 0 || (cfg & 0x0100) != 0) return false;
            if (!ReadWordSwapped(addr, 0x06, out manId) || manId == 0x0000 || manId == 0xFFFF) return false;
            if (!ReadWordSwapped(addr, 0x07, out devId) || devId == 0xFFFF) return false;

            return ReadJc42Temp(addr, out tempC);
        }

        private bool ReadJc42Temp(byte addr, out float tempC)
        {
            tempC = 0f;
            ushort reg;
            if (!ReadWordSwapped(addr, 0x05, out reg)) return false;

            int raw = reg & 0x1FFF;
            if ((raw & 0x1000) != 0) raw -= 0x2000;
            float t = raw * 0.0625f;
            if (t >= 5.0f && t <= 115.0f)
            {
                tempC = t;
                return true;
            }
            return false;
        }

        private bool ReadByteData(byte addr7, byte cmd, out byte value)
        {
            value = 0;
            uint raw;
            if (!SmbusXferRead(addr7, cmd, I2C_SMBUS_BYTE_DATA, out raw))
                return false;
            value = (byte)(raw & 0xFF);
            return true;
        }

        private bool ReadWordSwapped(byte addr7, byte cmd, out ushort value)
        {
            value = 0;
            uint raw;
            if (!SmbusXferRead(addr7, cmd, I2C_SMBUS_WORD_DATA, out raw))
                return false;
            ushort w = (ushort)(raw & 0xFFFF);
            value = (ushort)(((w & 0xFF) << 8) | ((w >> 8) & 0xFF));
            return true;
        }

        private void WriteArg64(int argIndex, ulong value)
        {
            int off = FN_NAME_LENGTH + argIndex * 8;
            for (int i = 0; i < 8; i++)
                _inBuf[off + i] = (byte)((value >> (i * 8)) & 0xFF);
        }

        private int _lastIoError;

        private bool WriteByteData(byte addr7, byte cmd, byte value)
        {
            _lastIoError = 0;
            if (_handle == INVALID_HANDLE_VALUE) return false;
            WriteArg64(0, addr7);
            WriteArg64(1, I2C_SMBUS_WRITE);
            WriteArg64(2, cmd);
            WriteArg64(3, I2C_SMBUS_BYTE_DATA);
            WriteArg64(4, value);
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
            if (!ok) _lastIoError = Marshal.GetLastWin32Error();
            return ok;
        }

        private bool SmbusXferRead(byte addr7, byte cmd, ulong protocol, out uint value)
        {
            value = 0;
            _lastIoError = 0;
            if (_handle == INVALID_HANDLE_VALUE) return false;

            WriteArg64(0, addr7);
            WriteArg64(1, I2C_SMBUS_READ);
            WriteArg64(2, cmd);
            WriteArg64(3, protocol);
            WriteArg64(4, 0);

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

            if (!ok || returned < 4)
            {
                if (!ok) _lastIoError = Marshal.GetLastWin32Error();
                return false;
            }

            value = (uint)(returned >= 8
                ? (BitConverter.ToUInt64(_outBuf, 0) & 0xFFFFFFFFUL)
                : BitConverter.ToUInt32(_outBuf, 0));
            return true;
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
            if (_smbusMutex != null)
            {
                try { _smbusMutex.Close(); } catch { }
                _smbusMutex = null;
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
