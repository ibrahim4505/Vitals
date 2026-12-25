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
    /// Strictly read-only ACPI Embedded Controller (ports 0x62 / 0x66) fan RPM reader
    /// via the official WHQL-signed PawnIO driver and embedded LpcACPIEC.bin module.
    /// Supports GameGaraj Slayer / Blaster / Tracer laptops built on MSI ("EMS" EC signature)
    /// and Clevo OEM chassis, plus native MSI and Clevo gaming laptops.
    /// Synchronizes via Global\Access_EC so MSI Center / HWiNFO64 / ACPI never collide.
    /// </summary>
    public sealed class PawnIoLaptopEcFan : IDisposable
    {
        private const uint DEVICE_TYPE = 41394u << 16;
        private const uint IOCTL_PIO_LOAD_BINARY = DEVICE_TYPE | (0x821u << 2);
        private const uint IOCTL_PIO_EXECUTE_FN = DEVICE_TYPE | (0x841u << 2);
        private const int FN_NAME_LENGTH = 32;

        private const ushort EC_SC = 0x66;
        private const ushort EC_DATA = 0x62;
        private const byte EC_CMD_READ = 0x80; // Read-only RD_EC (never writes EC RAM)
        private const byte EC_STATUS_OBF = 0x01;
        private const byte EC_STATUS_IBF = 0x02;

        private const uint GENERIC_READ = 0x80000000u;
        private const uint GENERIC_WRITE = 0x40000000u;
        private const uint FILE_SHARE_READ = 0x00000001u;
        private const uint FILE_SHARE_WRITE = 0x00000002u;
        private const uint OPEN_EXISTING = 3u;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80u;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        private enum EcMode
        {
            None = 0,
            Msi = 1,
            Clevo = 2,
            ThinkPad = 3
        }

        private IntPtr _handle = INVALID_HANDLE_VALUE;
        private Mutex _ecMutex;
        private EcMode _mode = EcMode.None;
        private byte _msiCpuRegHi = 0xC8;
        private readonly bool _allowClevoHint;
        private readonly bool _allowThinkPadHint;
        private readonly bool _msiHost;
        private bool _cyborgProfile;
        private string _msiStatus, _firmware, _cpuResult, _gpuResult;
        internal string SourceLabel { get { return _mode == EcMode.Msi ? "MSI EC" : DetectedProfile; } }
        internal string MsiStatus
        {
            get { return !_msiHost ? null : (_firmware ?? "--") + "  " + (_msiStatus ??
                (_cpuResult == null ? "not-probed" : "CPU=" + _cpuResult + " GPU=" + _gpuResult)); }
        }

        // Only export the MSI firmware version format, never arbitrary printable EC bytes.
        internal static string FirmwareLabel(string value)
        {
            if (value == null || value.Length < 10 || value.Length > 12 || value[8] != '.' ||
                (value.Substring(4, 3) != "IMS" && value.Substring(4, 3) != "EMS")) return null;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (i != 8 && !(c >= 'A' && c <= 'Z') && !(c >= '0' && c <= '9')) return null;
            }
            return value;
        }

        private int _scanAttempts;
        private long _msiRetryAt;
        private bool _scanComplete;
        private readonly bool _probeAllowed;
        private bool _disposed;
        private long _lastAttachTicks;
        private long _lastReadTicks;
        private int _cachedCpuRpm = -1;
        private int _cachedGpuRpm = -1;
        private int _cpuFailStreak;
        private int _gpuFailStreak;
        private readonly int[] _cpuHist = new int[3];
        private readonly int[] _gpuHist = new int[3];
        private int _cpuHistCount;
        private int _gpuHistCount;
        private int _cpuHistIdx;
        private int _gpuHistIdx;

        private readonly byte[] _inBuf = new byte[FN_NAME_LENGTH + 16];
        private readonly byte[] _outBuf = new byte[8];

        public bool IsActive { get { return _handle != INVALID_HANDLE_VALUE && _mode != EcMode.None; } }
        public bool ScanCompleted { get { return _scanComplete; } }
        public string DetectedProfile { get; private set; }

        public PawnIoLaptopEcFan(bool skipProbe, string deviceName, string boardVendor)
        {
            DetectedProfile = "";
            string combined = (deviceName ?? "") + " " + (boardVendor ?? "");
            _msiHost = !skipProbe && (combined.IndexOf("MSI", StringComparison.OrdinalIgnoreCase) >= 0 ||
                combined.IndexOf("Micro-Star", StringComparison.OrdinalIgnoreCase) >= 0);
            _allowClevoHint = ClevoHint(deviceName, boardVendor);
            _allowThinkPadHint =
                combined.IndexOf("ThinkPad", StringComparison.OrdinalIgnoreCase) >= 0;

            _probeAllowed = !skipProbe;
            if (skipProbe)
            {
                _scanComplete = true;
                return;
            }

            InitEcMutex();
            TryInitialize();
        }

        private void InitEcMutex()
        {
            const string mutexName = @"Global\Access_EC";
            try
            {
                _ecMutex = Mutex.OpenExisting(mutexName);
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
                _ecMutex = new Mutex(false, mutexName, out createdNew, sec);
            }
            catch
            {
                try { _ecMutex = new Mutex(false, mutexName); }
                catch { _ecMutex = null; }
            }
        }

        private bool AcquireEcMutex()
        {
            if (_ecMutex == null) { _msiStatus = "mutex-unavailable"; return false; }
            try
            {
                bool acquired = _ecMutex.WaitOne(_msiHost ? 0 : 80);
                if (!acquired) _msiStatus = "mutex-busy";
                return acquired;
            }
            catch (AbandonedMutexException) { return true; }
            catch { _msiStatus = "mutex-error"; return false; }
        }

        private void ReleaseEcMutex()
        {
            if (_ecMutex == null) return;
            try { _ecMutex.ReleaseMutex(); } catch { }
        }

        public void TryAutoAttach()
        {
            if (_disposed || _scanComplete || IsActive) return;
            long now = Stopwatch.GetTimestamp();
            int delay = _scanAttempts >= 2 ? 30 : 5;
            if (_lastAttachTicks != 0 && (now - _lastAttachTicks) < Stopwatch.Frequency * delay)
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
            {
                if (_msiHost) _msiStatus = Marshal.GetLastWin32Error() == 5 ? "access-denied" : "open-failed";
                return;
            }

            byte[] mod = PawnIoRapl.LoadEmbeddedModule("LpcACPIEC.bin");
            if (mod == null || mod.Length == 0)
            {
                _msiStatus = "module-missing";
                CloseHandle(h);
                return;
            }

            uint returned;
            bool loaded = DeviceIoControl(
                h,
                IOCTL_PIO_LOAD_BINARY,
                mod,
                (uint)mod.Length,
                null,
                0,
                out returned,
                IntPtr.Zero);

            if (!loaded)
            {
                _msiStatus = "module-failed";
                CloseHandle(h);
                return;
            }

            _handle = h;
            ScanOnce();
        }

        // G2_1 in msi-ec lists 15K1IMS1.1. Never accept an arbitrary IMS substring.
        internal static bool CyborgFirmware(bool msiHost, string version)
        {
            return msiHost && version != null && version.StartsWith("15K1IMS1.1", StringComparison.Ordinal);
        }

        private bool RetriesScan { get { return _msiHost || _allowClevoHint; } }

        private void EndFailedScan()
        {
            // MSI and Clevo-hinted hosts get 3 attempts: one EC glitch or a fan crossing 0 RPM during the
            // probe must not end detection for the whole session.
            _scanComplete = !RetriesScan || _scanAttempts >= 3;
            if (_scanComplete && _handle != INVALID_HANDLE_VALUE)
            {
                CloseHandle(_handle);
                _handle = INVALID_HANDLE_VALUE;
            }
        }

        private void ScanOnce()
        {
            if (_scanComplete || _handle == INVALID_HANDLE_VALUE) return;
            if (RetriesScan)
            {
                _scanAttempts++;
                _lastAttachTicks = Stopwatch.GetTimestamp();
            }
            if (!AcquireEcMutex())
            {
                if (RetriesScan) EndFailedScan();
                return;
            }

            try
            {
                // 1. Strict MSI EC Firmware Signature Check at 0xA0..0xAB ("...EMS...")
                char[] fwChars = new char[12];
                int fwLen = 0;
                for (int i = 0; i < 12; i++)
                {
                    byte b;
                    if (!ReadEcByte((byte)(0xA0 + i), out b))
                        break;
                    if (b < 0x20 || b > 0x7E)
                    {
                        if (_msiHost) break;
                        continue;
                    }
                    fwChars[fwLen++] = (char)b;
                }
                string fwStr = fwLen > 0 ? new string(fwChars, 0, fwLen) : "";
                if (_msiHost)
                {
                    _firmware = FirmwareLabel(fwStr);
                    _msiStatus = fwLen < 10 ? "firmware-incomplete" : "unknown-profile";
                }
                _cyborgProfile = CyborgFirmware(_msiHost, fwStr);
                if (_cyborgProfile || fwStr.IndexOf("EMS", StringComparison.Ordinal) >= 0)
                {
                    _mode = EcMode.Msi;
                    DetectedProfile = "MSI EC (" + fwStr + ")";

                    string first, second;
                    int rC8 = ReadMsiFanRpm(0xC8, out first);
                    int rCC = ReadMsiFanRpm(0xCC, out second);
                    if ((rCC > 0 && (_cyborgProfile || rC8 <= 0)) || (rCC == 0 && rC8 < 0))
                        _msiCpuRegHi = 0xCC;
                    else
                        _msiCpuRegHi = 0xC8;

                    _cachedCpuRpm = (_msiCpuRegHi == 0xCC) ? rCC : rC8;
                    _cachedGpuRpm = ReadMsiGpuFan();
                    _cpuResult = _msiCpuRegHi == 0xCC ? second : first;
                    _msiStatus = null;
                    _lastReadTicks = Stopwatch.GetTimestamp();
                    _scanComplete = true;
                    return;
                }

                // 2. Clevo EC Fallback: chassis/brand hint, then both channels clean and steady over several samples.
                if (_allowClevoHint && !_msiHost)
                {
                    int[] cS = new int[ClevoProbeSamples], gS = new int[ClevoProbeSamples];
                    for (int i = 0; i < ClevoProbeSamples; i++)
                    {
                        if (i > 0) Thread.Sleep(40);
                        cS[i] = ReadClevoFanRpm(0xD0, true);
                        gS[i] = ReadClevoFanRpm(0xD2, true);
                    }
                    if (ClevoProbeAccept(cS, gS))
                    {
                        _mode = EcMode.Clevo;
                        DetectedProfile = "Clevo EC";
                        _cachedCpuRpm = cS[ClevoProbeSamples - 1];
                        _cachedGpuRpm = gS[ClevoProbeSamples - 1];
                        _scanComplete = true;
                        return;
                    }
                }

                // 3. Lenovo ThinkPad ACPI EC (0x78 CPU temp live check, 0x84:0x85 little-endian RPM)
                if (_allowThinkPadHint)
                {
                    byte tpTemp;
                    int tpRpm = ReadThinkPadFanRpm();
                    if (ReadEcByte(0x78, out tpTemp) && tpTemp >= 15 && tpTemp <= 115 &&
                        tpRpm >= 0 && tpRpm <= 10000)
                    {
                        _mode = EcMode.ThinkPad;
                        DetectedProfile = "ThinkPad EC";
                        _cachedCpuRpm = tpRpm;
                        _scanComplete = true;
                        return;
                    }
                }

            }
            catch
            {
                _msiStatus = "scan-error";
                _mode = EcMode.None;
            }
            finally
            {
                ReleaseEcMutex();
                if (_mode == EcMode.None) EndFailedScan();
            }
        }

        public void ResetRateLimit()
        {
            if (_probeAllowed && RetriesScan && !IsActive)
            {
                _scanComplete = false;
                _scanAttempts = 0;
                _firmware = _msiStatus = null;
                _lastAttachTicks = 0;
            }
            _msiRetryAt = 0;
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

            if (_disposed) return false;
            if (!_scanComplete)
            {
                TryAutoAttach();
                if (!_scanComplete)
                    return false;
                hasCpu = _cachedCpuRpm >= 0;
                cpuRpm = _cachedCpuRpm;
                hasGpu = _cachedGpuRpm >= 0;
                gpuRpm = _cachedGpuRpm;
            }
            if (!IsActive) return false;

            long now = Stopwatch.GetTimestamp();
            if (_lastReadTicks != 0 && (now - _lastReadTicks) < (Stopwatch.Frequency * 85L / 100L))
                return hasCpu || hasGpu;

            bool coolingDown = _msiHost && now < _msiRetryAt;
            if (coolingDown || !AcquireEcMutex())
            {
                if (_msiHost && !coolingDown) _msiRetryAt = now + Stopwatch.Frequency;
                if (_lastReadTicks == 0 || now - _lastReadTicks >= 3 * Stopwatch.Frequency)
                {
                    _cachedCpuRpm = cpuRpm = _cachedGpuRpm = gpuRpm = -1;
                    hasCpu = hasGpu = false;
                }
                return hasCpu || hasGpu;
            }

            try
            {
                int c = -1;
                int g = -1;
                if (_mode == EcMode.Msi)
                {
                    c = ReadMsiFanRpm(_msiCpuRegHi, out _cpuResult);
                    if (c <= 0 && _msiCpuRegHi == 0xC8)
                    {
                        string alternate;
                        int alt = ReadMsiFanRpm(0xCC, out alternate);
                        if (alt > 0)
                        {
                            _msiCpuRegHi = 0xCC;
                            c = alt;
                            _cpuResult = alternate;
                        }
                    }
                    g = ReadMsiGpuFan();
                    _msiStatus = null;
                    _lastReadTicks = now;
                }
                else if (_mode == EcMode.Clevo)
                {
                    c = ReadClevoFanRpm(0xD0, false);
                    g = ReadClevoFanRpm(0xD2, false);
                    _lastReadTicks = now;
                }
                else if (_mode == EcMode.ThinkPad)
                {
                    c = ReadThinkPadFanRpm();
                    _lastReadTicks = now;
                }

                if (c >= 0)
                {
                    _cpuFailStreak = 0;
                    c = FilterRpmSample(c, _cpuHist, ref _cpuHistCount, ref _cpuHistIdx);
                    _cachedCpuRpm = c; hasCpu = true; cpuRpm = c;
                }
                else
                {
                    _cpuFailStreak++;
                    if (_cpuFailStreak >= 3)
                    {
                        _cachedCpuRpm = -1; hasCpu = false; cpuRpm = -1;
                    }
                }

                if (_mode != EcMode.ThinkPad)
                {
                    if (g >= 0)
                    {
                        _gpuFailStreak = 0;
                        g = FilterRpmSample(g, _gpuHist, ref _gpuHistCount, ref _gpuHistIdx);
                        _cachedGpuRpm = g; hasGpu = true; gpuRpm = g;
                    }
                    else
                    {
                        _gpuFailStreak++;
                        if (_gpuFailStreak >= 3)
                        {
                            _cachedGpuRpm = -1; hasGpu = false; gpuRpm = -1;
                        }
                    }
                }
            }
            finally
            {
                ReleaseEcMutex();
            }

            return hasCpu || hasGpu;
        }

        private static int FilterRpmSample(int sample, int[] hist, ref int count, ref int idx)
        {
            if (sample <= 0)
            {
                count = 0;
                idx = 0;
                return 0;
            }
            if (count > 0)
            {
                int prev = hist[(idx - 1 + hist.Length) % hist.Length];
                if (Math.Abs(sample - prev) > 600)
                {
                    count = 0;
                    idx = 0;
                }
            }
            hist[idx] = sample;
            idx = (idx + 1) % hist.Length;
            if (count < hist.Length) count++;

            if (count == 1) return hist[0];
            if (count == 2) return (hist[0] + hist[1]) / 2;

            int a = hist[0], b = hist[1], c = hist[2];
            if (a > b) { int t = a; a = b; b = t; }
            if (b > c) { int t = b; b = c; c = t; }
            if (a > b) { int t = a; a = b; b = t; }
            return b;
        }

        private bool ReadEcWordAtomic(byte hiAddr, out int word)
        {
            word = -1;
            byte hi1, lo, hi2;
            if (!ReadEcByte(hiAddr, out hi1)) return false;
            if (!ReadEcByte((byte)(hiAddr + 1), out lo)) return false;
            if (!ReadEcByte(hiAddr, out hi2))
            {
                word = (hi1 << 8) | lo;
                return true;
            }
            if (hi1 != hi2)
            {
                if (!ReadEcByte((byte)(hiAddr + 1), out lo)) return false;
            }
            word = (hi2 << 8) | lo;
            return true;
        }

        private int ReadMsiGpuFan()
        {
            int value = ReadMsiFanRpm(0xCA, out _gpuResult);
            // A vacant second channel on a shared-fan chassis can read as zero.
            if (_cyborgProfile && value == 0) { _gpuResult = "zero-unconfirmed"; return -1; }
            return value;
        }

        private int ReadMsiFanRpm(byte hiAddr, out string reason)
        {
            int raw;
            reason = "read-failed";
            if (!ReadEcWordAtomic(hiAddr, out raw))
                return -1;
            int rpm = DecodeMsiRpm(raw);
            reason = rpm >= 0 ? "ok" : "invalid-period";
            return rpm;
        }

        internal static int DecodeMsiRpm(int raw)
        {
            if (raw == 0) return 0;
            if (raw < 48 || raw > 1600) return -1;
            int rpm = 480000 / raw;
            return (rpm >= 0 && rpm <= 10000) ? rpm : -1;
        }

        // Clevo barebones report "Notebook" as the board vendor (or as the first word of the name);
        // other brands use it inside model names ("HP ProBook 450 G8 Notebook PC"), so it counts only there.
        internal static bool ClevoHint(string deviceName, string boardVendor)
        {
            string name = (deviceName ?? "").Trim();
            string vendor = (boardVendor ?? "").Trim();
            string combined = name + " " + vendor;
            bool notebookVendor = string.Equals(vendor, "Notebook", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Notebook ", StringComparison.OrdinalIgnoreCase);
            if (HasHpToken(vendor)) return false; // the board vendor says HP: no name makes it a Clevo
            // A Clevo vendor wins before the HP scan of the name: model variant lists ("..._HP,...") must not exclude it.
            if (notebookVendor || combined.IndexOf("CLEVO", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (HasHpToken(name)) return false;
            return combined.IndexOf("KAPOK", StringComparison.OrdinalIgnoreCase) >= 0 ||
                combined.IndexOf("GameGaraj", StringComparison.OrdinalIgnoreCase) >= 0 ||
                combined.IndexOf("Blaster", StringComparison.OrdinalIgnoreCase) >= 0 ||
                combined.IndexOf("Tracer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                combined.IndexOf("Monster", StringComparison.OrdinalIgnoreCase) >= 0 ||
                combined.IndexOf("Excalibur", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool HasHpToken(string text)
        {
            foreach (string token in text.Split(new[] { ' ', '-', '_', ',', '.', '(', ')', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(token, "HP", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(token, "Hewlett", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        internal static int DecodeClevoRpm(int raw, bool strict)
        {
            if (raw == 0 || raw == 0xFFFF) return 0;
            if (raw < 200) return strict ? -1 : 0; // > 10 000 RPM is no fan period; at runtime it has long meant stopped
            int rpm = 2156220 / raw;
            return (rpm >= 0 && rpm <= 10000) ? rpm : -1;
        }

        internal const int ClevoProbeSamples = 3;

        // Attach only when both channels read cleanly in every sample (0 or 300..9000 RPM),
        // at least one fan spins in all of them, and a spinning fan holds steady.
        internal static bool ClevoProbeAccept(int[] cpu, int[] gpu)
        {
            if (cpu == null || gpu == null || cpu.Length < ClevoProbeSamples || gpu.Length != cpu.Length) return false;
            int cState = ClevoChannelState(cpu), gState = ClevoChannelState(gpu);
            if (cState < 0 || gState < 0) return false;
            return cState == 1 || gState == 1;
        }

        // -1 invalid, 0 stopped in every sample, 1 spinning steadily in every sample.
        private static int ClevoChannelState(int[] s)
        {
            int min = int.MaxValue, max = int.MinValue, zero = 0;
            long sum = 0;
            for (int i = 0; i < s.Length; i++)
            {
                int v = s[i];
                if (v == 0) { zero++; continue; }
                if (v < 300 || v > 9000) return -1;
                if (v < min) min = v;
                if (v > max) max = v;
                sum += v;
            }
            if (zero == s.Length) return 0;
            if (zero > 0) return -1;
            long mean = sum / s.Length;
            return (max - min) <= Math.Max(300L, mean / 5) ? 1 : -1;
        }

        private int ReadClevoFanRpm(byte hiAddr, bool strict)
        {
            int raw;
            if (!ReadEcWordAtomic(hiAddr, out raw))
                return -1;
            return DecodeClevoRpm(raw, strict);
        }

        private int ReadThinkPadFanRpm()
        {
            byte lo, hi1, hi2;
            if (!ReadEcByte(0x85, out hi1)) return -1;
            if (!ReadEcByte(0x84, out lo)) return -1;
            if (!ReadEcByte(0x85, out hi2))
            {
                int r = (hi1 << 8) | lo;
                return (r >= 0 && r <= 10000 && r != 0xFFFF) ? r : -1;
            }
            if (hi1 != hi2)
            {
                if (!ReadEcByte(0x84, out lo)) return -1;
            }
            int rpm = (hi2 << 8) | lo;
            return (rpm >= 0 && rpm <= 10000 && rpm != 0xFFFF) ? rpm : -1;
        }

        private bool ReadEcByte(byte addr, out byte val)
        {
            val = 0;
            // Abort if OBF is already set so we never steal a pending byte belonging to ACPI.sys
            byte initSt;
            if (!PioRead(EC_SC, out initSt) || (initSt & EC_STATUS_OBF) != 0) return false;
            if (!WaitEcClear(EC_STATUS_IBF)) return false;
            if (!PioWrite(EC_SC, EC_CMD_READ)) return false;
            if (!WaitEcClear(EC_STATUS_IBF)) return false;
            if (!PioWrite(EC_DATA, addr)) return false;
            if (!WaitEcSet(EC_STATUS_OBF)) return false;
            return PioRead(EC_DATA, out val);
        }

        private bool WaitEcClear(byte mask)
        {
            long deadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 30) / 1000;
            int spins = 0;
            while (true)
            {
                byte st;
                if (!PioRead(EC_SC, out st)) return false;
                if ((st & mask) == 0) return true;
                if (Stopwatch.GetTimestamp() >= deadline) return false;
                spins++;
                if (spins < 16) Thread.SpinWait(64);
                else Thread.Sleep(0);
            }
        }

        private bool WaitEcSet(byte mask)
        {
            long deadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 30) / 1000;
            int spins = 0;
            while (true)
            {
                byte st;
                if (!PioRead(EC_SC, out st)) return false;
                if ((st & mask) != 0) return true;
                if (Stopwatch.GetTimestamp() >= deadline) return false;
                spins++;
                if (spins < 16) Thread.SpinWait(64);
                else Thread.Sleep(0);
            }
        }

        private bool PioRead(ushort port, out byte val)
        {
            val = 0;
            if (_handle == INVALID_HANDLE_VALUE) return false;

            Array.Clear(_inBuf, 0, FN_NAME_LENGTH);
            byte[] fn = Encoding.ASCII.GetBytes("ioctl_pio_read");
            Buffer.BlockCopy(fn, 0, _inBuf, 0, fn.Length);
            WriteArg64(0, port);

            uint returned;
            bool ok = DeviceIoControl(
                _handle,
                IOCTL_PIO_EXECUTE_FN,
                _inBuf,
                (uint)(FN_NAME_LENGTH + 8),
                _outBuf,
                (uint)_outBuf.Length,
                out returned,
                IntPtr.Zero);

            if (!ok || returned < 4) return false;
            ulong raw = returned >= 8 ? BitConverter.ToUInt64(_outBuf, 0) : BitConverter.ToUInt32(_outBuf, 0);
            val = (byte)(raw & 0xFFUL);
            return true;
        }

        private bool PioWrite(ushort port, byte value)
        {
            if (_handle == INVALID_HANDLE_VALUE) return false;

            Array.Clear(_inBuf, 0, FN_NAME_LENGTH);
            byte[] fn = Encoding.ASCII.GetBytes("ioctl_pio_write");
            Buffer.BlockCopy(fn, 0, _inBuf, 0, fn.Length);
            WriteArg64(0, port);
            WriteArg64(1, value);

            uint returned;
            return DeviceIoControl(
                _handle,
                IOCTL_PIO_EXECUTE_FN,
                _inBuf,
                (uint)(FN_NAME_LENGTH + 16),
                null,
                0u,
                out returned,
                IntPtr.Zero);
        }

        private void WriteArg64(int idx, ulong value)
        {
            int off = FN_NAME_LENGTH + idx * 8;
            for (int i = 0; i < 8; i++)
                _inBuf[off + i] = (byte)((value >> (i * 8)) & 0xFF);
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
            if (_ecMutex != null)
            {
                try { _ecMutex.Close(); } catch { }
                _ecMutex = null;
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
