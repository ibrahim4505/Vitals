using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace TempPulse
{
    /// <summary>
    /// Reads desktop motherboard CPU / System Fan speeds (RPM) directly from Super I/O chips
    /// (Nuvoton NCT677x/NCT679x/NCT668x, ITE IT86xx/IT87xx, Fintek F718xx) via the official
    /// WHQL-signed PawnIO driver and embedded LpcIO.bin module.
    /// Synchronizes via Global\Access_ISABUS.HTP.Method so HWiNFO64 / FanControl / LHM never conflict.
    /// Permanently closes the driver handle if no desktop Super I/O chip exists (e.g., laptops).
    /// </summary>
    public sealed class PawnIoSuperIoFan : IDisposable
    {
        private const uint DEVICE_TYPE = 41394u << 16;
        private const uint IOCTL_PIO_LOAD_BINARY = DEVICE_TYPE | (0x821u << 2);
        private const uint IOCTL_PIO_EXECUTE_FN = DEVICE_TYPE | (0x841u << 2);
        private const int FN_NAME_LENGTH = 32;

        private const uint GENERIC_READ = 0x80000000u;
        private const uint GENERIC_WRITE = 0x40000000u;
        private const uint FILE_SHARE_READ = 0x00000001u;
        private const uint FILE_SHARE_WRITE = 0x00000002u;
        private const uint OPEN_EXISTING = 3u;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80u;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        private enum ChipKind
        {
            None = 0,
            Nct679x = 1,
            Nct677xLegacy = 2,
            Nct668x = 3,
            Ite = 4,
            Fintek = 5
        }

        private IntPtr _handle = INVALID_HANDLE_VALUE;
        private Mutex _isaMutex;
        private bool _scanComplete;
        private bool _disposed;
        private long _lastAttachTicks;
        private long _lastReadTicks;
        private int _cachedRpm = -1;
        private long _lastTempReadTicks;
        private float _cachedMbTemp = -1f;

        private ChipKind _chipKind = ChipKind.None;
        private ushort _baseAddr;
        private ushort _bankPort;
        private ushort _indexPort;
        private ushort _dataPort;
        private ushort[] _fanRegs;
        private byte[] _iteLoRegs;
        private byte[] _iteHiRegs;
        private int[] _preferredOrder;
        private int _activeChannel = -1;
        private int _zeroStreak;
        private int _fanFailStreak;
        private int _tempFailStreak;

        public string DetectedChipName { get; private set; }
        public bool IsActive { get { return _handle != INVALID_HANDLE_VALUE && _chipKind != ChipKind.None; } }
        public bool ScanCompleted { get { return _scanComplete; } }

        // Pre-allocated zero-GC IOCTL buffers
        private readonly byte[] _inBuf = new byte[FN_NAME_LENGTH + 24];
        private readonly byte[] _outBuf = new byte[8];

        private static readonly ushort[] IteLoDefaults = { 0x0D, 0x0E, 0x0F, 0x80, 0x82 };
        private static readonly ushort[] IteHiDefaults = { 0x18, 0x19, 0x1A, 0x81, 0x83 };
        private static readonly ushort[] KnownIteIds =
        {
            0x8613, 0x8620, 0x8625, 0x8628, 0x8655, 0x8665, 0x8686, 0x8688,
            0x8689, 0x8695, 0x8696, 0x8705, 0x8712, 0x8716, 0x8718, 0x8720,
            0x8721, 0x8726, 0x8728, 0x8771, 0x8772, 0x8790, 0x8792, 0x8795
        };

        public PawnIoSuperIoFan()
        {
            DetectedChipName = "";
            InitIsaMutex();
            TryInitialize();
        }

        private void InitIsaMutex()
        {
            const string mutexName = @"Global\Access_ISABUS.HTP.Method";
            try
            {
                _isaMutex = Mutex.OpenExisting(mutexName);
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
                _isaMutex = new Mutex(false, mutexName, out createdNew, sec);
            }
            catch
            {
                try { _isaMutex = new Mutex(false, mutexName); }
                catch { _isaMutex = null; }
            }
        }

        private bool AcquireIsaMutex()
        {
            if (_isaMutex == null) return false;
            try { return _isaMutex.WaitOne(80); }
            catch (AbandonedMutexException) { return true; }
            catch { return false; }
        }

        private void ReleaseIsaMutex()
        {
            if (_isaMutex == null) return;
            try { _isaMutex.ReleaseMutex(); } catch { }
        }

        public void TryAutoAttach()
        {
            if (_disposed || _scanComplete || IsActive) return;
            long now = Stopwatch.GetTimestamp();
            if (_lastAttachTicks != 0 && (now - _lastAttachTicks) < Stopwatch.Frequency * 5)
                return;
            _lastAttachTicks = now;
            TryInitialize();
        }

        private void TryInitialize()
        {
            if (_scanComplete) return;
            if (_handle != INVALID_HANDLE_VALUE)
            {
                ScanOnce();
                return;
            }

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

            byte[] moduleBytes = LoadEmbeddedModule("LpcIO.bin");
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
            ScanOnce();
        }

        private void ScanOnce()
        {
            if (_scanComplete || _handle == INVALID_HANDLE_VALUE) return;
            if (!AcquireIsaMutex())
                return; // Busy -> retry safely next poll

            try
            {
                for (int slot = 0; slot <= 1; slot++)
                {
                    if (!SelectSlot((ulong)slot))
                        continue;

                    ushort regPort = (slot == 0) ? (ushort)0x2E : (ushort)0x4E;
                    ushort valPort = (ushort)(regPort + 1);

                    if (TryDetectWinbondNuvotonFintek(regPort))
                        break;

                    if (TryDetectIte(regPort, valPort))
                        break;
                }

                _scanComplete = true;
            }
            catch
            {
                _chipKind = ChipKind.None;
                _scanComplete = true;
            }
            finally
            {
                ReleaseIsaMutex();
            }

            if (_chipKind == ChipKind.None && _handle != INVALID_HANDLE_VALUE && _handle != IntPtr.Zero)
            {
                try { CloseHandle(_handle); } catch { }
                _handle = INVALID_HANDLE_VALUE;
            }
        }

        private bool TryDetectWinbondNuvotonFintek(ushort regPort)
        {
            // Winbond / Nuvoton / Fintek config enter sequence: 0x87, 0x87
            if (!PioOutB(regPort, 0x87) || !PioOutB(regPort, 0x87))
                return false;

            byte chipId, rev;
            if (!SuperIoInB(0x20, out chipId) || !SuperIoInB(0x21, out rev))
            {
                PioOutB(regPort, 0xAA);
                return false;
            }

            if (chipId == 0x00 || chipId == 0xFF)
            {
                PioOutB(regPort, 0xAA);
                return false;
            }

            // 1. Check Fintek F718xx (Vendor ID 0x1934 at 0x23/0x24)
            ushort fintekVen;
            if (SuperIoInW(0x23, out fintekVen) && fintekVen == 0x1934)
            {
                byte ldn = (chipId == 0x05) ? (byte)0x02 : (byte)0x04;
                if (!FindBars())
                {
                    PioOutB(regPort, 0xAA);
                    return false;
                }
                SuperIoOutB(0x07, ldn);
                ushort addr, verify;
                SuperIoInW(0x60, out addr);
                Thread.Sleep(1);
                SuperIoInW(0x60, out verify);
                PioOutB(regPort, 0xAA);

                if (addr == verify && addr >= 0x100 && (addr & 0xF007) == 0)
                {
                    _chipKind = ChipKind.Fintek;
                    _baseAddr = addr;
                    _indexPort = (ushort)(addr + 0x05);
                    _dataPort = (ushort)(addr + 0x06);
                    _fanRegs = new ushort[] { 0xA0, 0xB0, 0xC0, 0xD0 };
                    _preferredOrder = new int[] { 0, 1, 2, 3 };
                    DetectedChipName = string.Format("Fintek F718xx (0x{0:X2})", chipId);
                    return true;
                }
                return false;
            }

            // 2. Check Nuvoton Super I/O / eSIO families
            ChipKind kind = ChipKind.None;
            int fanCount = 6;
            bool disableLock = false;
            bool skipVendorCheck = false;

            switch (chipId)
            {
                case 0xB4: // NCT6771F
                    kind = ChipKind.Nct677xLegacy;
                    fanCount = 4;
                    break;
                case 0xC3: // NCT6776F
                    kind = ChipKind.Nct677xLegacy;
                    fanCount = 5;
                    break;
                case 0xC5: // NCT6779D
                    kind = ChipKind.Nct679x;
                    fanCount = 5;
                    break;
                case 0xC7: // NCT6683D
                    kind = ChipKind.Nct668x;
                    fanCount = 8;
                    skipVendorCheck = true;
                    break;
                case 0xC8: // NCT6791D
                case 0xC9: // NCT6792D / DA
                case 0xD1: // NCT6793D
                case 0xD3: // NCT6795D
                    kind = ChipKind.Nct679x;
                    fanCount = 6;
                    disableLock = true;
                    break;
                case 0xD4:
                    if (rev == 0x40 || rev == 0x41)
                    {
                        kind = ChipKind.Nct668x;
                        fanCount = 8;
                        skipVendorCheck = true;
                    }
                    else
                    {
                        kind = ChipKind.Nct679x;
                        fanCount = (rev == 0x23 || rev == 0x28 || rev == 0x29 || rev == 0x51 || rev == 0x2A) ? 7 : 6;
                        disableLock = true;
                    }
                    break;
                case 0xD5:
                    if (rev == 0x92 || rev == 0x93)
                    {
                        kind = ChipKind.Nct668x;
                        fanCount = 8;
                        skipVendorCheck = true;
                    }
                    else
                    {
                        kind = ChipKind.Nct679x;
                        fanCount = 7;
                        disableLock = true;
                    }
                    break;
                case 0xD8: // NCT6799D / NCT6701D
                    kind = ChipKind.Nct679x;
                    fanCount = 7;
                    disableLock = true;
                    skipVendorCheck = (rev == 0x06);
                    break;
            }

            if (kind == ChipKind.None)
            {
                PioOutB(regPort, 0xAA);
                return false;
            }

            if (!FindBars())
            {
                PioOutB(regPort, 0xAA);
                return false;
            }

            SuperIoOutB(0x07, 0x0B); // WINBOND_NUVOTON_HARDWARE_MONITOR_LDN

            // Some NCT6701D boards leave hardware monitor logical device disabled
            if (chipId == 0xD8 && rev == 0x06)
            {
                byte act;
                if (SuperIoInB(0x30, out act) && act == 0x00)
                {
                    SuperIoOutB(0x30, 0x01);
                    FindBars(); // Re-whitelist newly enabled HWM BAR
                }
            }

            ushort baseWord, verifyWord;
            SuperIoInW(0x60, out baseWord);
            Thread.Sleep(1);
            SuperIoInW(0x60, out verifyWord);

            if (chipId == 0xD8 && rev == 0x06 && baseWord == verifyWord && IsInvalidRuntimeBase(baseWord))
            {
                SuperIoInW(0x64, out baseWord);
                Thread.Sleep(1);
                SuperIoInW(0x64, out verifyWord);
            }

            if (baseWord == verifyWord && disableLock)
            {
                ushort verifyId;
                if (SuperIoInW(0x20, out verifyId) && verifyId == (ushort)((chipId << 8) | rev))
                {
                    byte opt;
                    if (SuperIoInB(0x28, out opt) && (opt & 0x10) != 0)
                        SuperIoOutB(0x28, (byte)(opt & ~0x10));
                }
            }

            PioOutB(regPort, 0xAA);

            if (baseWord != verifyWord || IsInvalidRuntimeBase(baseWord))
                return false;

            _chipKind = kind;
            _baseAddr = baseWord;
            _indexPort = (ushort)(baseWord + 0x05);
            _dataPort = (ushort)(baseWord + 0x06);
            _bankPort = (kind == ChipKind.Nct668x) ? (ushort)(baseWord + 0x04) : _dataPort;

            if (!skipVendorCheck)
            {
                byte vidHi, vidLo;
                if (!ReadNuvotonBanked(0x80, 0x4F, out vidHi) ||
                    !ReadNuvotonBanked(0x00, 0x4F, out vidLo) ||
                    ((vidHi << 8) | vidLo) != 0x5CA3)
                {
                    _chipKind = ChipKind.None;
                    return false;
                }
            }

            if (kind == ChipKind.Nct668x)
            {
                _fanRegs = new ushort[] { 0x140, 0x142, 0x144, 0x146, 0x148, 0x14A, 0x14C, 0x14E };
                _preferredOrder = new int[] { 0, 1, 2, 3, 4, 5, 6, 7 };
                DetectedChipName = string.Format("Nuvoton NCT668x (0x{0:X2}{1:X2})", chipId, rev);
            }
            else if (kind == ChipKind.Nct677xLegacy)
            {
                _fanRegs = new ushort[fanCount];
                for (int i = 0; i < fanCount; i++)
                    _fanRegs[i] = (ushort)(0x656 + (i << 1));
                _preferredOrder = (fanCount >= 5) ? new int[] { 1, 0, 2, 3, 4 } : new int[] { 1, 0, 2, 3 };
                DetectedChipName = string.Format("Nuvoton NCT677x (0x{0:X2})", chipId);
            }
            else
            {
                ushort[] all7 = { 0x4B0, 0x4B2, 0x4B4, 0x4B6, 0x4B8, 0x4BA, 0x4CC };
                _fanRegs = new ushort[fanCount];
                for (int i = 0; i < fanCount; i++)
                    _fanRegs[i] = all7[i];
                _preferredOrder = (fanCount >= 7)
                    ? new int[] { 1, 0, 2, 3, 4, 5, 6 }
                    : (fanCount == 5 ? new int[] { 1, 0, 2, 3, 4 } : new int[] { 1, 0, 2, 3, 4, 5 });
                DetectedChipName = string.Format("Nuvoton NCT679x (0x{0:X2}{1:X2})", chipId, rev);
            }

            return true;
        }

        private bool TryDetectIte(ushort regPort, ushort valPort)
        {
            ushort chipId = 0xFFFF;
            bool entered = false;

            if (regPort == 0x4E)
            {
                SuperIoInW(0x20, out chipId);
            }

            bool known = false;
            for (int i = 0; i < KnownIteIds.Length; i++)
            {
                if (KnownIteIds[i] == chipId)
                {
                    known = true;
                    break;
                }
            }

            if (!known)
            {
                entered = true;
                PioOutB(regPort, 0x87);
                PioOutB(regPort, 0x01);
                PioOutB(regPort, 0x55);
                PioOutB(regPort, (regPort == 0x4E) ? (byte)0xAA : (byte)0x55);
                SuperIoInW(0x20, out chipId);

                for (int i = 0; i < KnownIteIds.Length; i++)
                {
                    if (KnownIteIds[i] == chipId)
                    {
                        known = true;
                        break;
                    }
                }
            }

            if (!known)
            {
                if (entered && regPort != 0x4E)
                {
                    PioOutB(regPort, 0x02);
                    PioOutB(valPort, 0x02);
                }
                return false;
            }

            if (!FindBars())
            {
                if (regPort != 0x4E)
                {
                    PioOutB(regPort, 0x02);
                    PioOutB(valPort, 0x02);
                }
                return false;
            }

            SuperIoOutB(0x07, 0x04); // IT87_ENVIRONMENT_CONTROLLER_LDN
            ushort baseAddr, verify;
            SuperIoInW(0x60, out baseAddr);
            Thread.Sleep(1);
            SuperIoInW(0x60, out verify);

            if (regPort != 0x4E)
            {
                PioOutB(regPort, 0x02);
                PioOutB(valPort, 0x02);
            }

            if (baseAddr != verify || IsInvalidRuntimeBase(baseAddr))
                return false;

            _chipKind = ChipKind.Ite;
            _baseAddr = baseAddr;
            _indexPort = (ushort)(baseAddr + 0x05);
            _dataPort = (ushort)(baseAddr + 0x06);

            byte vendor;
            if (!ReadIndexed((byte)0x58, out vendor) || (vendor != 0x90 && vendor != 0x7F))
            {
                _chipKind = ChipKind.None;
                return false;
            }

            _iteLoRegs = new byte[] { 0x0D, 0x0E, 0x0F, 0x80, 0x82 };
            _iteHiRegs = new byte[] { 0x18, 0x19, 0x1A, 0x81, 0x83 };
            _preferredOrder = new int[] { 0, 1, 2, 3, 4 };
            DetectedChipName = string.Format("ITE IT{0:X4}", chipId);
            return true;
        }

        private static bool IsInvalidRuntimeBase(ushort address)
        {
            return address < 0x100 || (address & 0xF007) != 0;
        }

        public void ResetRateLimit()
        {
            _lastReadTicks = 0;
            _lastTempReadTicks = 0;
            _fanFailStreak = 0;
            _tempFailStreak = 0;
        }

        public bool TryReadCpuFanRpm(out int rpm)
        {
            rpm = _cachedRpm;
            if (_disposed) return false;

            if (!_scanComplete)
            {
                if (_handle != INVALID_HANDLE_VALUE)
                    ScanOnce();
                if (!_scanComplete)
                    return false;
            }

            if (!IsActive || _preferredOrder == null)
                return false;

            long now = Stopwatch.GetTimestamp();
            if (_lastReadTicks != 0 && (now - _lastReadTicks) < (Stopwatch.Frequency * 85L / 100L))
                return _cachedRpm >= 0;

            if (!AcquireIsaMutex())
                return _cachedRpm >= 0;

            try
            {
                int found = -1;

                if (_activeChannel >= 0)
                {
                    int r;
                    if (ReadChannelRpm(_activeChannel, out r))
                    {
                        if (r >= 150 && r <= 10000)
                        {
                            _zeroStreak = 0;
                            found = r;
                        }
                        else if (r == 0)
                        {
                            _zeroStreak++;
                            if (_zeroStreak < 5)
                            {
                                found = 0;
                            }
                            else
                            {
                                // Check if another header is actively spinning
                                int altChan = FindFirstSpinningChannel(out r);
                                if (altChan >= 0)
                                {
                                    _activeChannel = altChan;
                                    _zeroStreak = 0;
                                    found = r;
                                }
                                else
                                {
                                    found = 0;
                                }
                            }
                        }
                    }
                }
                else
                {
                    int r;
                    int chan = FindFirstSpinningChannel(out r);
                    if (chan >= 0)
                    {
                        _activeChannel = chan;
                        _zeroStreak = 0;
                        found = r;
                    }
                    else if (_preferredOrder.Length > 0 && ReadChannelRpm(_preferredOrder[0], out r) && r == 0)
                    {
                        // Fan stop / 0 RPM on primary header
                        found = 0;
                    }
                }

                if (found >= 0)
                {
                    _fanFailStreak = 0;
                    _cachedRpm = found;
                    _lastReadTicks = now;
                    rpm = found;
                    return true;
                }

                _lastReadTicks = now;
                _fanFailStreak++;
                if (_fanFailStreak >= 3)
                {
                    _cachedRpm = -1;
                    rpm = -1;
                }
            }
            finally
            {
                ReleaseIsaMutex();
            }

            return _cachedRpm >= 0;
        }

        public bool TryReadMotherboardTempC(out float tempC)
        {
            tempC = _cachedMbTemp;
            if (_disposed) return false;

            if (!_scanComplete)
            {
                if (_handle != INVALID_HANDLE_VALUE)
                    ScanOnce();
                if (!_scanComplete)
                    return false;
            }

            if (!IsActive)
                return false;

            long now = Stopwatch.GetTimestamp();
            if (_lastTempReadTicks != 0 && (now - _lastTempReadTicks) < (Stopwatch.Frequency * 85L / 100L))
                return _cachedMbTemp >= 15f;

            if (!AcquireIsaMutex())
                return _cachedMbTemp >= 15f;

            try
            {
                float t;
                if (ReadSuperIoMotherboardTemp(out t))
                {
                    _tempFailStreak = 0;
                    _cachedMbTemp = t;
                    _lastTempReadTicks = now;
                    tempC = t;
                    return true;
                }
                _lastTempReadTicks = now;
                _tempFailStreak++;
                if (_tempFailStreak >= 3)
                {
                    _cachedMbTemp = -1f;
                    tempC = -1f;
                }
            }
            finally
            {
                ReleaseIsaMutex();
            }

            return _cachedMbTemp >= 15f;
        }

        private bool ReadSuperIoMotherboardTemp(out float tempC)
        {
            tempC = -1f;
            switch (_chipKind)
            {
                case ChipKind.Nct668x:
                    {
                        // Nuvoton eSIO (MSI AM4/AM5/Intel): 0x106 = PCH/Chipset, 0x102 = System/Motherboard
                        byte hi, lo;
                        if (ReadNuvotonEsioPair(0x01, 0x06, out hi, out lo))
                        {
                            float t = (sbyte)hi + 0.5f * (lo >> 7);
                            if (t >= 15f && t <= 95f) { tempC = t; return true; }
                        }
                        if (ReadNuvotonEsioPair(0x01, 0x02, out hi, out lo))
                        {
                            float t = (sbyte)hi + 0.5f * (lo >> 7);
                            if (t >= 15f && t <= 95f) { tempC = t; return true; }
                        }
                        return false;
                    }

                case ChipKind.Nct679x:
                    {
                        // Nuvoton NCT6779D / NCT6791D..NCT6799D / NCT6701D (ASUS / ASRock / Biostar):
                        // 0x490 = SYSTIN (Motherboard), 0x077/0x078 = SYSTIN hi-res, 0x401 = PCH_CHIP_TEMP
                        byte b, frac;
                        if (ReadNuvotonBanked(0x04, 0x90, out b) && b != 0x7F && b != 0x80 && b != 0xFF)
                        {
                            float t = (sbyte)b;
                            if (t >= 15f && t <= 95f) { tempC = t; return true; }
                        }
                        if (ReadNuvotonBanked(0x00, 0x77, out b) && b != 0x7F && b != 0x80 && b != 0xFF)
                        {
                            float t = (sbyte)b;
                            if (ReadNuvotonBanked(0x00, 0x78, out frac))
                                t += 0.5f * ((frac >> 7) & 1);
                            if (t >= 15f && t <= 95f) { tempC = t; return true; }
                        }
                        if (ReadNuvotonBanked(0x04, 0x01, out b) && b != 0x7F && b != 0x80 && b != 0xFF)
                        {
                            float t = (sbyte)b;
                            if (t >= 15f && t <= 95f) { tempC = t; return true; }
                        }
                        return false;
                    }

                case ChipKind.Nct677xLegacy:
                    {
                        byte b;
                        if (ReadNuvotonBanked(0x00, 0x27, out b) && b != 0x7F && b != 0x80 && b != 0xFF)
                        {
                            float t = (sbyte)b;
                            if (t >= 15f && t <= 95f) { tempC = t; return true; }
                        }
                        return false;
                    }

                case ChipKind.Ite:
                    {
                        // ITE IT86xx / IT87xx (Gigabyte / AORUS AM4/AM5/Intel): 0x29 = System/MB, 0x2A, 0x2B
                        byte[] regs = { 0x29, 0x2A, 0x2B };
                        for (int i = 0; i < regs.Length; i++)
                        {
                            byte b;
                            if (ReadIndexed(regs[i], out b) && b != 0x7F && b != 0x80 && b != 0xFF)
                            {
                                float t = (sbyte)b;
                                if (t >= 15f && t <= 95f) { tempC = t; return true; }
                            }
                        }
                        return false;
                    }

                case ChipKind.Fintek:
                    {
                        byte[] regs = { 0x72, 0x74 };
                        for (int i = 0; i < regs.Length; i++)
                        {
                            byte b;
                            if (ReadIndexed(regs[i], out b) && b != 0x7F && b != 0x80 && b != 0xFF)
                            {
                                float t = (sbyte)b;
                                if (t >= 15f && t <= 95f) { tempC = t; return true; }
                            }
                        }
                        return false;
                    }

                default:
                    return false;
            }
        }

        private int FindFirstSpinningChannel(out int spinningRpm)
        {
            spinningRpm = 0;
            for (int i = 0; i < _preferredOrder.Length; i++)
            {
                int ch = _preferredOrder[i];
                int r;
                if (ReadChannelRpm(ch, out r) && r >= 150 && r <= 10000)
                {
                    spinningRpm = r;
                    return ch;
                }
            }
            return -1;
        }

        private bool ReadChannelRpm(int channel, out int rpm)
        {
            rpm = -1;
            switch (_chipKind)
            {
                case ChipKind.Nct679x:
                    {
                        if (_fanRegs == null || channel < 0 || channel >= _fanRegs.Length) return false;
                        ushort reg = _fanRegs[channel];
                        byte bank = (byte)(reg >> 8);
                        byte idx = (byte)(reg & 0xFF);
                        byte hi, lo;
                        if (!ReadNuvotonBanked(bank, idx, out hi) || !ReadNuvotonBanked(bank, (byte)(idx + 1), out lo))
                            return false;
                        int count = (hi << 5) | (lo & 0x1F);
                        if (count >= 0x1FFF) { rpm = 0; return true; }
                        if (count < 0x15) return false;
                        int val = (int)Math.Round(1350000.0 / count);
                        if (val >= 0 && val <= 12000) { rpm = val; return true; }
                        return false;
                    }

                case ChipKind.Nct677xLegacy:
                    {
                        if (_fanRegs == null || channel < 0 || channel >= _fanRegs.Length) return false;
                        ushort reg = _fanRegs[channel];
                        byte bank = (byte)(reg >> 8);
                        byte idx = (byte)(reg & 0xFF);
                        byte hi, lo;
                        if (!ReadNuvotonBanked(bank, idx, out hi) || !ReadNuvotonBanked(bank, (byte)(idx + 1), out lo))
                            return false;
                        int val = (hi << 8) | lo;
                        if (val >= 0 && val <= 12000) { rpm = val; return true; }
                        return false;
                    }

                case ChipKind.Nct668x:
                    {
                        if (_fanRegs == null || channel < 0 || channel >= _fanRegs.Length) return false;
                        ushort reg = _fanRegs[channel];
                        byte page = (byte)(reg >> 8);
                        byte idx = (byte)(reg & 0xFF);
                        byte hi, lo;
                        if (!ReadNuvotonEsioPair(page, idx, out hi, out lo))
                            return false;
                        if (hi == 0xFF && lo == 0xF8) { rpm = 0; return true; }
                        int val = (hi << 8) | lo;
                        if (val >= 0 && val <= 12000) { rpm = val; return true; }
                        return false;
                    }

                case ChipKind.Ite:
                    {
                        if (_iteLoRegs == null || channel < 0 || channel >= _iteLoRegs.Length) return false;
                        byte lo, hi;
                        if (!ReadIndexed(_iteLoRegs[channel], out lo) || !ReadIndexed(_iteHiRegs[channel], out hi))
                            return false;
                        int raw = lo | (hi << 8);
                        if (raw <= 0x3F) return false;
                        if (raw >= 0xFFFF) { rpm = 0; return true; }
                        int val = (int)Math.Round(1350000.0 / (raw * 2.0));
                        if (val >= 0 && val <= 12000) { rpm = val; return true; }
                        return false;
                    }

                case ChipKind.Fintek:
                    {
                        if (_fanRegs == null || channel < 0 || channel >= _fanRegs.Length) return false;
                        byte reg = (byte)_fanRegs[channel];
                        byte hi, lo;
                        if (!ReadIndexed(reg, out hi) || !ReadIndexed((byte)(reg + 1), out lo))
                            return false;
                        int raw = (hi << 8) | lo;
                        if (raw <= 0) return false;
                        if (raw >= 0x0FFF) { rpm = 0; return true; }
                        int val = (int)Math.Round(1500000.0 / raw);
                        if (val >= 0 && val <= 12000) { rpm = val; return true; }
                        return false;
                    }

                default:
                    return false;
            }
        }

        private bool ReadNuvotonBanked(byte bank, byte reg, out byte value)
        {
            value = 0xFF;
            if (!PioOutB(_indexPort, 0x4E) || !PioOutB(_dataPort, bank))
                return false;
            if (!PioOutB(_indexPort, reg))
                return false;
            return PioInB(_dataPort, out value);
        }

        private bool ReadNuvotonEsioPair(byte page, byte reg, out byte high, out byte low)
        {
            high = 0xFF;
            low = 0xFF;

            long deadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 20) / 1000;
            while (true)
            {
                byte access;
                if (!PioInB(_bankPort, out access))
                    return false;
                if (access == 0xFF)
                    break;
                if (Stopwatch.GetTimestamp() >= deadline)
                    return false;
                Thread.Sleep(1);
            }

            if (!PioOutB(_bankPort, page))
                return false;

            try
            {
                if (!PioOutB(_indexPort, reg) || !PioInB(_dataPort, out high))
                    return false;
                if (!PioOutB(_indexPort, (byte)(reg + 1)) || !PioInB(_dataPort, out low))
                    return false;
                return true;
            }
            finally
            {
                PioOutB(_bankPort, 0xFF);
            }
        }

        private bool ReadIndexed(byte reg, out byte value)
        {
            value = 0xFF;
            if (!PioOutB(_indexPort, reg))
                return false;
            return PioInB(_dataPort, out value);
        }

        #region LpcIO.bin PawnIO Calls

        private bool SelectSlot(ulong slot)
        {
            ulong unused;
            return Execute("ioctl_select_slot", 1, slot, 0, false, out unused);
        }

        private bool FindBars()
        {
            ulong unused;
            return Execute("ioctl_find_bars", 0, 0, 0, false, out unused);
        }

        private bool PioInB(ushort port, out byte val)
        {
            ulong raw;
            if (!Execute("ioctl_pio_inb", 1, port, 0, true, out raw))
            {
                val = 0xFF;
                return false;
            }
            val = (byte)(raw & 0xFFUL);
            return true;
        }

        private bool PioOutB(ushort port, byte val)
        {
            ulong unused;
            return Execute("ioctl_pio_outb", 2, port, val, false, out unused);
        }

        private bool SuperIoInB(byte reg, out byte val)
        {
            ulong raw;
            if (!Execute("ioctl_superio_inb", 1, reg, 0, true, out raw))
            {
                val = 0xFF;
                return false;
            }
            val = (byte)(raw & 0xFFUL);
            return true;
        }

        private bool SuperIoInW(byte reg, out ushort val)
        {
            ulong raw;
            if (!Execute("ioctl_superio_inw", 1, reg, 0, true, out raw))
            {
                val = 0xFFFF;
                return false;
            }
            val = (ushort)(raw & 0xFFFFUL);
            return true;
        }

        private bool SuperIoOutB(byte reg, byte val)
        {
            ulong unused;
            return Execute("ioctl_superio_outb", 2, reg, val, false, out unused);
        }

        private bool Execute(string fnName, int argCount, ulong arg0, ulong arg1, bool hasOut, out ulong outVal)
        {
            outVal = 0;
            if (_handle == INVALID_HANDLE_VALUE) return false;

            Array.Clear(_inBuf, 0, FN_NAME_LENGTH);
            byte[] fnBytes = Encoding.ASCII.GetBytes(fnName);
            Buffer.BlockCopy(fnBytes, 0, _inBuf, 0, Math.Min(fnBytes.Length, FN_NAME_LENGTH - 1));

            if (argCount >= 1)
            {
                for (int i = 0; i < 8; i++)
                    _inBuf[FN_NAME_LENGTH + i] = (byte)((arg0 >> (i * 8)) & 0xFF);
            }
            if (argCount >= 2)
            {
                for (int i = 0; i < 8; i++)
                    _inBuf[FN_NAME_LENGTH + 8 + i] = (byte)((arg1 >> (i * 8)) & 0xFF);
            }

            uint inSize = (uint)(FN_NAME_LENGTH + argCount * 8);
            uint returned;
            bool ok = DeviceIoControl(
                _handle,
                IOCTL_PIO_EXECUTE_FN,
                _inBuf,
                inSize,
                hasOut ? _outBuf : null,
                hasOut ? (uint)_outBuf.Length : 0u,
                out returned,
                IntPtr.Zero);

            if (!ok) return false;
            if (hasOut)
            {
                if (returned < 4) return false;
                outVal = returned >= 8
                    ? BitConverter.ToUInt64(_outBuf, 0)
                    : BitConverter.ToUInt32(_outBuf, 0);
            }
            return true;
        }

        #endregion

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
            if (_isaMutex != null)
            {
                try { _isaMutex.Close(); } catch { }
                _isaMutex = null;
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
