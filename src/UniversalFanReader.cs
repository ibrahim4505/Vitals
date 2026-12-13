using System;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace TempPulse
{
    /// <summary>
    /// Multi-vendor fallback fan speed reader covering:
    /// - ASUS WMI (AsusAtkWmi_WMNB) if ATKACPI IOCTL was unavailable
    /// - Dell / Alienware laptops via PawnIO DellSMM.bin
    /// - Lenovo laptops via root\WMI Lenovo thermal/fan tables
    /// - LibreHardwareMonitor / OpenHardwareMonitor / FanControl WMI namespaces
    /// - Generic ACPI/SMBIOS Win32_Fan DesiredSpeed
    /// Probes once at startup (plus lazy LHM/OHM WMI re-check every 15s only if idle) so
    /// unsupported systems incur zero runtime WMI overhead.
    /// </summary>
    public sealed class UniversalFanReader : IDisposable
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

        private enum BackendKind
        {
            None = 0,
            AsusWmi = 1,
            DellSmm = 2,
            LenovoWmi = 3,
            LhmWmi = 4,
            OhmWmi = 5,
            Win32Fan = 6,
            UniwillWmi = 7,
            HpWmi = 8,
            AcerWmi = 9
        }

        private BackendKind _backend = BackendKind.None;
        private IntPtr _dellHandle = INVALID_HANDLE_VALUE;
        private int _dellMult0 = -1;
        private int _dellMult1 = -1;
        private string _lenovoClass;
        private ManagementObject _lenovoDevice;
        private bool _lenovoFeature;
        private ManagementBaseObject _lenovoCpuArgs, _lenovoGpuArgs;
        private int _lenovoFailures;
        private int _lenovoGeneration;
        private string _lenovoProbe, _lenovoCpu, _lenovoGpu;

        internal string SourceLabel
        {
            get
            {
                switch (_backend)
                {
                    case BackendKind.AsusWmi: return "ASUS WMI";
                    case BackendKind.DellSmm: return "Dell SMM";
                    case BackendKind.LenovoWmi: return "Lenovo WMI";
                    case BackendKind.LhmWmi: return "LHM";
                    case BackendKind.OhmWmi: return "OHM";
                    case BackendKind.Win32Fan: return "Win32_Fan";
                    case BackendKind.UniwillWmi: return "Uniwill WMI";
                    case BackendKind.HpWmi: return "HP WMI";
                    case BackendKind.AcerWmi: return "Acer WMI";
                    default: return null;
                }
            }
        }

        internal string LenovoStatus
        {
            get
            {
                if (_lenovoProbe == null) return null;
                string profile = _lenovoGeneration > 0 ? "V" + _lenovoGeneration : "V?";
                return profile + "  " + _lenovoProbe + (_lenovoCpu == null ? "" :
                    "  CPU=" + _lenovoCpu + " GPU=" + _lenovoGpu);
            }
        }

        internal static string WmiReason(Exception error)
        {
            if (error is UnauthorizedAccessException) return "access-denied";
            var wmi = error as ManagementException;
            if (wmi != null)
            {
                if (wmi.ErrorCode == ManagementStatus.AccessDenied) return "access-denied";
                if (wmi.ErrorCode == ManagementStatus.InvalidClass) return "class-missing";
                if (wmi.ErrorCode == ManagementStatus.InvalidMethod) return "method-missing";
            }
            return "wmi-error";
        }
        private int _hpFanMode; // 0 = auto, 1 = classic 0x11, 2 = victus_s 0x2D
        private string _acerClass;
        private readonly string _deviceName;
        private readonly bool _asusIoctlActive;
        private readonly bool _isDesktop;
        private readonly bool _isDellBrand;
        private readonly bool _isHpBrand;
        private readonly bool _isAcerBrand;
        private bool _disposed;
        private long _lastReadTicks;
        private long _lastLateWmiProbeTicks;
        private int _cachedCpuRpm = -1;
        private int _cachedGpuRpm = -1;
        private int _cpuFailStreak;
        private int _gpuFailStreak;
        private readonly int[] _uwCpuHist = new int[3];
        private readonly int[] _uwGpuHist = new int[3];
        private int _uwCpuHistCount;
        private int _uwGpuHistCount;
        private int _uwCpuHistIdx;
        private int _uwGpuHistIdx;

        // DellSMM.bin ioctl_query_smm buffers: 6 x ulong in, 6 x ulong out
        private readonly byte[] _smmIn = new byte[FN_NAME_LENGTH + 48];
        private readonly byte[] _smmOut = new byte[48];

        public bool IsActive { get { return _backend != BackendKind.None && !_disposed; } }

        public UniversalFanReader(string deviceName, bool asusIoctlActive, bool isDesktop = false)
        {
            _deviceName = deviceName ?? "";
            _asusIoctlActive = asusIoctlActive;
            _isDesktop = isDesktop;
            _isDellBrand = _deviceName.IndexOf("Dell", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           _deviceName.IndexOf("Alienware", StringComparison.OrdinalIgnoreCase) >= 0;
            _isHpBrand = _deviceName.StartsWith("HP ", StringComparison.OrdinalIgnoreCase) ||
                         _deviceName.Equals("HP", StringComparison.OrdinalIgnoreCase) ||
                         _deviceName.IndexOf("Hewlett", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         _deviceName.IndexOf("OMEN", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         _deviceName.IndexOf("Victus", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         _deviceName.IndexOf("Pavilion", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         _deviceName.IndexOf("ZBook", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         _deviceName.IndexOf("EliteBook", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         _deviceName.IndexOf("Envy", StringComparison.OrdinalIgnoreCase) >= 0;
            _isAcerBrand = _deviceName.IndexOf("Acer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           _deviceName.IndexOf("Nitro", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           _deviceName.IndexOf("Predator", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           _deviceName.IndexOf("Helios", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           _deviceName.IndexOf("Triton", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           _deviceName.IndexOf("Aspire", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           _deviceName.IndexOf("Swift", StringComparison.OrdinalIgnoreCase) >= 0;

            byte[] fn = Encoding.ASCII.GetBytes("ioctl_query_smm");
            Buffer.BlockCopy(fn, 0, _smmIn, 0, fn.Length);

            Initialize(asusIoctlActive);
        }

        private void Initialize(bool asusIoctlActive)
        {
            int c, g;

            // 1. ASUS WMI fallback if \\.\ATKACPI handle wasn't opened
            if (!asusIoctlActive && _deviceName.IndexOf("ASUS", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (TryReadAsusWmi(out c, out g))
                {
                    _backend = BackendKind.AsusWmi;
                    _cachedCpuRpm = c;
                    _cachedGpuRpm = g;
                    return;
                }
            }

            // 2. Dell / Alienware SMM via official PawnIO DellSMM.bin
            if (_isDellBrand && TryInitDellSmm())
            {
                if (TryReadDellSmm(out c, out g))
                {
                    _backend = BackendKind.DellSmm;
                    _cachedCpuRpm = c;
                    _cachedGpuRpm = g;
                    return;
                }
                CloseDellHandle();
            }

            // 3. HP Omen / Victus / Envy WMI (hpqBIntM -> hpqBIOSInt4 / hpqBIOSInt128)
            if (_isHpBrand && TryReadHpWmi(out c, out g, true))
            {
                _backend = BackendKind.HpWmi;
                _cachedCpuRpm = c;
                _cachedGpuRpm = g;
                return;
            }

            // 4. Acer Nitro / Predator WMI (AcerGamingFunction -> GetGamingSysInfo)
            if (_isAcerBrand && TryInitAcerWmi(out c, out g))
            {
                _backend = BackendKind.AcerWmi;
                _cachedCpuRpm = c;
                _cachedGpuRpm = g;
                return;
            }

            // 5. TongFang / Uniwill WMI (GameGaraj Slayer/Tracer, Monster, XMG, Eluktronics)
            if (!_isDesktop && !asusIoctlActive && TryReadUniwillWmi(out c, out g, true))
            {
                _backend = BackendKind.UniwillWmi;
                _cachedCpuRpm = c;
                _cachedGpuRpm = g;
                return;
            }

            // 6. Lenovo WMI current fan speed (Legion / LOQ)
            if (_deviceName.IndexOf("Lenovo", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (TryInitLenovoWmi(out c, out g))
                {
                    _backend = BackendKind.LenovoWmi;
                    _cachedCpuRpm = c;
                    _cachedGpuRpm = g;
                    return;
                }
            }

            // 4. LibreHardwareMonitor / FanControl WMI namespace
            if (TryReadSensorNamespace(@"root\LibreHardwareMonitor", out c, out g))
            {
                _backend = BackendKind.LhmWmi;
                _cachedCpuRpm = c;
                _cachedGpuRpm = g;
                return;
            }

            // 5. OpenHardwareMonitor WMI namespace
            if (TryReadSensorNamespace(@"root\OpenHardwareMonitor", out c, out g))
            {
                _backend = BackendKind.OhmWmi;
                _cachedCpuRpm = c;
                _cachedGpuRpm = g;
                return;
            }

            // 6. Standard Win32_Fan DesiredSpeed
            // DesiredSpeed is a target, not actual tachometer data on these laptops.
            if (_deviceName.IndexOf("Lenovo", StringComparison.OrdinalIgnoreCase) < 0 &&
                _deviceName.IndexOf("Cyborg", StringComparison.OrdinalIgnoreCase) < 0 && TryReadWin32Fan(out c))
            {
                _backend = BackendKind.Win32Fan;
                _cachedCpuRpm = c;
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

            if (_disposed) return false;

            long now = Stopwatch.GetTimestamp();

            // Lazy re-attach if DellSMM PawnIO was installed later, or user opened FanControl/LHM later
            if (_backend == BackendKind.None)
            {
                if (_lastLateWmiProbeTicks == 0 || (now - _lastLateWmiProbeTicks) >= Stopwatch.Frequency * 60)
                {
                    _lastLateWmiProbeTicks = now;
                    int c, g;
                    if (_isDellBrand && TryInitDellSmm() && TryReadDellSmm(out c, out g))
                    {
                        _backend = BackendKind.DellSmm;
                        _cachedCpuRpm = c;
                        _cachedGpuRpm = g;
                    }
                    else
                    {
                        CloseDellHandle();
                        if (!_isDesktop && !_asusIoctlActive && TryReadUniwillWmi(out c, out g, true))
                        {
                            _backend = BackendKind.UniwillWmi;
                            _cachedCpuRpm = c;
                            _cachedGpuRpm = g;
                        }
                        else if (_deviceName.IndexOf("Lenovo", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                 TryInitLenovoWmi(out c, out g))
                        {
                            _backend = BackendKind.LenovoWmi;
                            _cachedCpuRpm = c;
                            _cachedGpuRpm = g;
                        }
                        else if (TryReadSensorNamespace(@"root\LibreHardwareMonitor", out c, out g))
                        {
                            _backend = BackendKind.LhmWmi;
                            _cachedCpuRpm = c;
                            _cachedGpuRpm = g;
                        }
                        else if (TryReadSensorNamespace(@"root\OpenHardwareMonitor", out c, out g))
                        {
                            _backend = BackendKind.OhmWmi;
                            _cachedCpuRpm = c;
                            _cachedGpuRpm = g;
                        }
                    }

                    if (_backend != BackendKind.None)
                        _lastReadTicks = now;

                    hasCpu = _cachedCpuRpm >= 0;
                    cpuRpm = _cachedCpuRpm;
                    hasGpu = _cachedGpuRpm >= 0;
                    gpuRpm = _cachedGpuRpm;
                }
                return hasCpu || hasGpu;
            }

            if (_lastReadTicks != 0 && (now - _lastReadTicks) < (Stopwatch.Frequency * 85L / 100L))
                return hasCpu || hasGpu;

            _lastReadTicks = now;

            int nc = -1;
            int ng = -1;
            bool ok = false;

            switch (_backend)
            {
                case BackendKind.AsusWmi:
                    ok = TryReadAsusWmi(out nc, out ng);
                    break;
                case BackendKind.DellSmm:
                    ok = TryReadDellSmm(out nc, out ng);
                    break;
                case BackendKind.LenovoWmi:
                    ok = TryReadLenovoWmi(out nc, out ng);
                    if (ok) _lenovoFailures = 0;
                    else if (++_lenovoFailures >= 3)
                    {
                        _lenovoFailures = 0;
                        CloseLenovo();
                        _backend = BackendKind.None;
                        _lastLateWmiProbeTicks = now;
                    }
                    break;
                case BackendKind.LhmWmi:
                    ok = TryReadSensorNamespace(@"root\LibreHardwareMonitor", out nc, out ng);
                    if (!ok)
                    {
                        _backend = BackendKind.None;
                        _cachedCpuRpm = -1; _cachedGpuRpm = -1;
                        hasCpu = false; cpuRpm = -1;
                        hasGpu = false; gpuRpm = -1;
                        return false;
                    }
                    break;
                case BackendKind.OhmWmi:
                    ok = TryReadSensorNamespace(@"root\OpenHardwareMonitor", out nc, out ng);
                    if (!ok)
                    {
                        _backend = BackendKind.None;
                        _cachedCpuRpm = -1; _cachedGpuRpm = -1;
                        hasCpu = false; cpuRpm = -1;
                        hasGpu = false; gpuRpm = -1;
                        return false;
                    }
                    break;
                case BackendKind.Win32Fan:
                    ok = TryReadWin32Fan(out nc);
                    break;
                case BackendKind.UniwillWmi:
                    ok = TryReadUniwillWmi(out nc, out ng, false);
                    if (ok)
                    {
                        if (nc >= 0) nc = FilterRpmSample(nc, _uwCpuHist, ref _uwCpuHistCount, ref _uwCpuHistIdx);
                        if (ng >= 0) ng = FilterRpmSample(ng, _uwGpuHist, ref _uwGpuHistCount, ref _uwGpuHistIdx);
                    }
                    break;
                case BackendKind.HpWmi:
                    ok = TryReadHpWmi(out nc, out ng, false);
                    if (ok)
                    {
                        if (nc >= 0) nc = FilterRpmSample(nc, _uwCpuHist, ref _uwCpuHistCount, ref _uwCpuHistIdx);
                        if (ng >= 0) ng = FilterRpmSample(ng, _uwGpuHist, ref _uwGpuHistCount, ref _uwGpuHistIdx);
                    }
                    break;
                case BackendKind.AcerWmi:
                    ok = TryReadAcerWmi(out nc, out ng, false);
                    if (ok)
                    {
                        if (nc >= 0) nc = FilterRpmSample(nc, _uwCpuHist, ref _uwCpuHistCount, ref _uwCpuHistIdx);
                        if (ng >= 0) ng = FilterRpmSample(ng, _uwGpuHist, ref _uwGpuHistCount, ref _uwGpuHistIdx);
                    }
                    break;
            }

            if (ok && nc >= 0)
            {
                _cpuFailStreak = 0;
                _cachedCpuRpm = nc; hasCpu = true; cpuRpm = nc;
            }
            else if (_cachedCpuRpm >= 0)
            {
                _cpuFailStreak++;
                if (_cpuFailStreak >= 3)
                {
                    _cachedCpuRpm = -1; hasCpu = false; cpuRpm = -1;
                }
            }

            if (ok && ng >= 0)
            {
                _gpuFailStreak = 0;
                _cachedGpuRpm = ng; hasGpu = true; gpuRpm = ng;
            }
            else if (_cachedGpuRpm >= 0)
            {
                _gpuFailStreak++;
                if (_gpuFailStreak >= 3)
                {
                    _cachedGpuRpm = -1; hasGpu = false; gpuRpm = -1;
                }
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

        #region TongFang / Uniwill WMI (AcpiTest_MULong)

        private static bool TryReadUniwillWmi(out int cpuRpm, out int gpuRpm, bool verifyLive)
        {
            cpuRpm = -1;
            gpuRpm = -1;
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM AcpiTest_MULong"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            int c;
                            if (TryReadUniwillEcUInt16(obj, 0x0464, out c) && c >= 0 && c <= 10000 && c != 0xFFFF)
                                cpuRpm = c;

                            int g;
                            if (TryReadUniwillEcUInt16(obj, 0x046C, out g) && g >= 0 && g <= 10000 && g != 0xFFFF)
                                gpuRpm = g;

                            if (verifyLive && cpuRpm <= 0 && gpuRpm <= 0)
                            {
                                // Confirm EC is live via CPU temp register 0x043E (prevents zero-stub false positives)
                                byte temp;
                                if (!TryReadUniwillEcByte(obj, 0x043E, out temp) || temp < 15 || temp > 115)
                                {
                                    cpuRpm = -1;
                                    gpuRpm = -1;
                                }
                            }
                            break;
                        }
                    }
                }
            }
            catch { }
            return cpuRpm >= 0 || gpuRpm >= 0;
        }

        private static bool TryReadUniwillEcUInt16(ManagementObject obj, ushort hiAddr, out int value)
        {
            value = -1;
            byte hi1, lo, hi2;
            if (!TryReadUniwillEcByte(obj, hiAddr, out hi1)) return false;
            if (!TryReadUniwillEcByte(obj, (ushort)(hiAddr + 1), out lo)) return false;
            if (!TryReadUniwillEcByte(obj, hiAddr, out hi2))
            {
                value = (hi1 << 8) | lo;
                return true;
            }
            if (hi1 != hi2)
            {
                // Byte boundary rollover happened mid-read -> re-read low byte atomically
                if (!TryReadUniwillEcByte(obj, (ushort)(hiAddr + 1), out lo)) return false;
            }
            value = (hi2 << 8) | lo;
            return true;
        }

        private static bool TryReadUniwillEcByte(ManagementObject obj, ushort ecAddr, out byte val)
        {
            val = 0;
            try
            {
                object rawObj = null;
                using (ManagementBaseObject inParams = obj.GetMethodParameters("GetSetULong"))
                {
                    if (inParams == null) return false;

                    string inProp = null;
                    foreach (PropertyData pd in inParams.Properties)
                    {
                        if (pd.Name.Equals("Data", StringComparison.OrdinalIgnoreCase))
                        {
                            inProp = pd.Name;
                            break;
                        }
                        if (inProp == null) inProp = pd.Name;
                    }
                    if (string.IsNullOrEmpty(inProp)) return false;

                    // Function 1 (Read EC RAM) in byte 5, 16-bit EC address in bytes 0..1
                    ulong payload = (1UL << 40) | (ulong)ecAddr;
                    inParams[inProp] = payload;

                    using (ManagementBaseObject outParams = obj.InvokeMethod("GetSetULong", inParams, null))
                    {
                        if (outParams == null) return false;

                        string[] preferredOut = { "Return", "Data", "ReturnValue" };
                        for (int i = 0; i < preferredOut.Length; i++)
                        {
                            try
                            {
                                object candidate = outParams[preferredOut[i]];
                                if (candidate != null) { rawObj = candidate; break; }
                            }
                            catch { }
                        }
                        if (rawObj == null)
                        {
                            foreach (PropertyData pd in outParams.Properties)
                            {
                                if (pd.Value != null) { rawObj = pd.Value; break; }
                            }
                        }
                    }
                }
                if (rawObj == null) return false;

                ulong raw;
                byte[] bytes = rawObj as byte[];
                if (bytes != null && bytes.Length > 0)
                {
                    if (bytes.Length >= 8)
                        raw = BitConverter.ToUInt64(bytes, 0);
                    else if (bytes.Length >= 4)
                        raw = BitConverter.ToUInt32(bytes, 0);
                    else
                        raw = bytes[0];
                }
                else
                {
                    raw = Convert.ToUInt64(rawObj);
                }

                if ((uint)(raw & 0xFFFFFFFFUL) == 0xFEFEFEFEu)
                    return false;

                val = (byte)(raw & 0xFFUL);
                return true;
            }
            catch
            {
                return false;
            }
        }

        #endregion

        #region HP Omen / Victus WMI (hpqBIntM)

        private bool TryReadHpWmi(out int cpuRpm, out int gpuRpm, bool verifyLive)
        {
            cpuRpm = -1;
            gpuRpm = -1;
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM hpqBIntM"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            // Mode 1: Classic Omen / Victus exact 1-RPM query (HPWMI_FAN_SPEED_GET_QUERY = 0x11)
                            if (_hpFanMode == 0 || _hpFanMode == 1)
                            {
                                int c1, g1;
                                if (TryReadHpClassicFans(obj, out c1, out g1))
                                {
                                    if (!verifyLive || c1 > 0 || g1 > 0)
                                    {
                                        _hpFanMode = 1;
                                        cpuRpm = c1;
                                        gpuRpm = g1;
                                        return true;
                                    }
                                }
                            }

                            // Mode 2: Victus S / Modern Omen 16 / 17 / Transcend (HPWMI_VICTUS_S_FAN_SPEED_GET_QUERY = 0x2D)
                            if (_hpFanMode == 0 || _hpFanMode == 2)
                            {
                                byte[] outData;
                                if (InvokeHpBiosWmi(obj, 0x2Du, new byte[] { 0 }, 128, out outData) &&
                                    outData != null && outData.Length >= 2)
                                {
                                    int c2 = (outData[0] != 0xFF && outData[0] <= 100) ? (outData[0] * 100) : -1;
                                    int g2 = (outData[1] != 0xFF && outData[1] <= 100) ? (outData[1] * 100) : -1;
                                    if (c2 >= 0 || g2 >= 0)
                                    {
                                        if (!verifyLive || c2 > 0 || g2 > 0)
                                        {
                                            _hpFanMode = 2;
                                            cpuRpm = c2;
                                            gpuRpm = g2;
                                            return true;
                                        }
                                    }
                                }
                            }

                            // If verifyLive saw valid 0 RPM fan-stop on classic 0x11, accept mode 1
                            if (verifyLive && _hpFanMode == 0)
                            {
                                int c0, g0;
                                if (TryReadHpClassicFans(obj, out c0, out g0))
                                {
                                    _hpFanMode = 1;
                                    cpuRpm = c0;
                                    gpuRpm = g0;
                                    return true;
                                }
                            }

                            break;
                        }
                    }
                }
            }
            catch { }
            return cpuRpm >= 0 || gpuRpm >= 0;
        }

        private static bool TryReadHpClassicFans(ManagementObject obj, out int cpuRpm, out int gpuRpm)
        {
            cpuRpm = -1;
            gpuRpm = -1;

            byte[] d0;
            if (InvokeHpBiosWmi(obj, 0x11u, new byte[] { 0, 0, 0, 0 }, 4, out d0) && d0 != null && d0.Length >= 4)
            {
                int r0 = (d0[2] << 8) | d0[3];
                if (r0 >= 0 && r0 <= 10000 && r0 != 0xFFFF)
                    cpuRpm = r0;
            }

            byte[] d1;
            if (InvokeHpBiosWmi(obj, 0x11u, new byte[] { 1, 0, 0, 0 }, 4, out d1) && d1 != null && d1.Length >= 4)
            {
                int r1 = (d1[2] << 8) | d1[3];
                if (r1 >= 0 && r1 <= 10000 && r1 != 0xFFFF)
                    gpuRpm = r1;
            }

            return cpuRpm >= 0 || gpuRpm >= 0;
        }

        private static bool InvokeHpBiosWmi(ManagementObject obj, uint commandType, byte[] payload, int outSize, out byte[] outBytes)
        {
            outBytes = null;
            try
            {
                string methodName = "hpqBIOSInt" + outSize.ToString();
                using (var inClass = new ManagementClass(@"root\WMI", "hpqBDataIn", null))
                using (var dataIn = inClass.CreateInstance())
                {
                    dataIn["Sign"] = new byte[] { 0x53, 0x45, 0x43, 0x55 }; // "SECU"
                    dataIn["Command"] = 0x20008u; // HPWMI_GM
                    dataIn["CommandType"] = commandType;
                    dataIn["Size"] = (uint)(payload != null ? payload.Length : 0);
                    if (payload != null)
                        dataIn["hpqBData"] = payload;

                    using (ManagementBaseObject inParams = obj.GetMethodParameters(methodName))
                    {
                        if (inParams == null) return false;

                        string inProp = null;
                        foreach (PropertyData pd in inParams.Properties)
                        {
                            if (pd.Name.Equals("InData", StringComparison.OrdinalIgnoreCase))
                            {
                                inProp = pd.Name;
                                break;
                            }
                            if (inProp == null) inProp = pd.Name;
                        }
                        if (string.IsNullOrEmpty(inProp)) return false;
                        inParams[inProp] = dataIn;

                        using (ManagementBaseObject outParams = obj.InvokeMethod(methodName, inParams, null))
                        {
                            if (outParams == null) return false;

                            ManagementBaseObject dataOut = null;
                            try { dataOut = outParams["OutData"] as ManagementBaseObject; } catch { }
                            if (dataOut == null)
                            {
                                foreach (PropertyData pd in outParams.Properties)
                                {
                                    dataOut = pd.Value as ManagementBaseObject;
                                    if (dataOut != null) break;
                                }
                            }
                            if (dataOut == null) return false;

                            using (dataOut)
                            {
                                uint retCode = 0;
                                try { retCode = Convert.ToUInt32(dataOut["rwReturnCode"]); } catch { }
                                if (retCode != 0) return false;

                                byte[] raw = dataOut["Data"] as byte[];
                                if (raw == null || raw.Length == 0) return false;
                                outBytes = raw;
                                return true;
                            }
                        }
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        #endregion

        #region Acer Nitro / Predator WMI (AcerGamingFunction)

        private bool TryInitAcerWmi(out int cpuRpm, out int gpuRpm)
        {
            cpuRpm = -1;
            gpuRpm = -1;
            string[] candidates = { "AcerGamingFunction", "WMIGaming" };
            for (int i = 0; i < candidates.Length; i++)
            {
                _acerClass = candidates[i];
                if (TryReadAcerWmi(out cpuRpm, out gpuRpm, true))
                    return true;
            }
            _acerClass = null;
            return false;
        }

        private bool TryReadAcerWmi(out int cpuRpm, out int gpuRpm, bool verifyLive)
        {
            cpuRpm = -1;
            gpuRpm = -1;
            if (string.IsNullOrEmpty(_acerClass)) return false;

            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM " + _acerClass))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            ulong supMask = 0;
                            ulong supOut;
                            if (InvokeAcerGetGamingSysInfo(obj, 0x0000UL, out supOut) && (supOut & 0xFFUL) == 0)
                                supMask = (supOut >> 24) & 0xFFFFUL;

                            bool wantCpu = (supMask == 0) || ((supMask & (1UL << (0x02 - 1))) != 0);
                            bool wantGpu = (supMask == 0) || ((supMask & (1UL << (0x06 - 1))) != 0);

                            if (wantCpu)
                            {
                                ulong outCpu;
                                if (InvokeAcerGetGamingSysInfo(obj, 0x0001UL | (0x02UL << 8), out outCpu) && (outCpu & 0xFFUL) == 0)
                                {
                                    int r = (int)((outCpu >> 8) & 0xFFFFUL);
                                    if (r >= 0 && r <= 10000 && r != 0xFFFF)
                                        cpuRpm = r;
                                }
                            }

                            if (wantGpu)
                            {
                                ulong outGpu;
                                if (InvokeAcerGetGamingSysInfo(obj, 0x0001UL | (0x06UL << 8), out outGpu) && (outGpu & 0xFFUL) == 0)
                                {
                                    int r = (int)((outGpu >> 8) & 0xFFFFUL);
                                    if (r >= 0 && r <= 10000 && r != 0xFFFF)
                                        gpuRpm = r;
                                }
                            }

                            if (verifyLive && supMask == 0 && cpuRpm <= 0 && gpuRpm <= 0)
                            {
                                // Reject unpopulated zero-stub when supported sensor bitmap was absent
                                cpuRpm = -1;
                                gpuRpm = -1;
                            }
                            break;
                        }
                    }
                }
            }
            catch { }

            return cpuRpm >= 0 || gpuRpm >= 0;
        }

        private static bool InvokeAcerGetGamingSysInfo(ManagementObject obj, ulong command, out ulong output)
        {
            output = 0;
            try
            {
                using (ManagementBaseObject inParams = obj.GetMethodParameters("GetGamingSysInfo"))
                {
                    if (inParams == null) return false;

                    PropertyData inProp = null;
                    foreach (PropertyData pd in inParams.Properties)
                    {
                        if (pd.Name.Equals("gmInput", StringComparison.OrdinalIgnoreCase) ||
                            pd.Name.Equals("Input", StringComparison.OrdinalIgnoreCase))
                        {
                            inProp = pd;
                            break;
                        }
                        if (inProp == null) inProp = pd;
                    }
                    if (inProp == null) return false;

                    if (inProp.Type == CimType.UInt32 || inProp.Type == CimType.SInt32)
                        inParams[inProp.Name] = (uint)(command & 0xFFFFFFFFUL);
                    else
                        inParams[inProp.Name] = command;

                    using (ManagementBaseObject outParams = obj.InvokeMethod("GetGamingSysInfo", inParams, null))
                    {
                        if (outParams == null) return false;

                        object rawObj = null;
                        string[] preferredOut = { "gmOutput", "Output", "Return", "ReturnValue" };
                        for (int i = 0; i < preferredOut.Length; i++)
                        {
                            try
                            {
                                object c = outParams[preferredOut[i]];
                                if (c != null) { rawObj = c; break; }
                            }
                            catch { }
                        }
                        if (rawObj == null)
                        {
                            foreach (PropertyData pd in outParams.Properties)
                            {
                                if (pd.Value != null) { rawObj = pd.Value; break; }
                            }
                        }
                        if (rawObj == null) return false;

                        byte[] bytes = rawObj as byte[];
                        if (bytes != null)
                        {
                            if (bytes.Length >= 8) output = BitConverter.ToUInt64(bytes, 0);
                            else if (bytes.Length >= 4) output = BitConverter.ToUInt32(bytes, 0);
                            else return false;
                        }
                        else
                        {
                            output = Convert.ToUInt64(rawObj);
                        }
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        #endregion

        #region ASUS WMI (AsusAtkWmi_WMNB)

        private static bool TryReadAsusWmi(out int cpuRpm, out int gpuRpm)
        {
            cpuRpm = -1;
            gpuRpm = -1;
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM AsusAtkWmi_WMNB"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            int c, g;
                            if (InvokeAsusDsts(obj, 0x00110013u, out c)) cpuRpm = c;
                            if (InvokeAsusDsts(obj, 0x00110014u, out g)) gpuRpm = g;
                            break;
                        }
                    }
                }
            }
            catch { }
            return cpuRpm >= 0 || gpuRpm >= 0;
        }

        private static bool InvokeAsusDsts(ManagementObject obj, uint devId, out int rpm)
        {
            rpm = -1;
            try
            {
                using (ManagementBaseObject inParams = obj.GetMethodParameters("DSTS"))
                {
                    if (inParams == null) return false;
                    inParams["Device_ID"] = devId;
                    using (ManagementBaseObject outParams = obj.InvokeMethod("DSTS", inParams, null))
                    {
                        if (outParams != null)
                        {
                            uint raw = Convert.ToUInt32(outParams["device_status"]);
                            if ((raw & 0xFFFF0000u) == 0x00010000u)
                            {
                                int v = (int)(raw & 0xFFFFu);
                                int parsed = (v > 0 && v <= 150) ? (v * 100) : v;
                                if (parsed >= 0 && parsed <= 12000)
                                {
                                    rpm = parsed;
                                    return true;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        #endregion

        #region Dell / Alienware SMM via PawnIO DellSMM.bin

        private bool TryInitDellSmm()
        {
            if (_dellHandle != INVALID_HANDLE_VALUE) return true;

            IntPtr h = CreateFile(
                @"\\?\GLOBALROOT\Device\PawnIO",
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                IntPtr.Zero);

            if (h == IntPtr.Zero || h == INVALID_HANDLE_VALUE)
                return false;

            byte[] mod = LoadEmbeddedModule("DellSMM.bin");
            if (mod == null || mod.Length == 0)
            {
                CloseHandle(h);
                return false;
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
                CloseHandle(h);
                return false;
            }

            _dellHandle = h;
            _dellMult0 = QueryDellMultiplier(0);
            _dellMult1 = QueryDellMultiplier(1);
            return true;
        }

        private int QueryDellMultiplier(int fanIdx)
        {
            ulong eax;
            // I8K_SMM_GET_NOM_SPEED = 0x04A3 (standard Dell SMM command)
            if (QueryDellSmm(0x04A3ul, (ulong)fanIdx, out eax))
            {
                int m = (int)(eax & 0xFFFFul);
                if (m >= 1 && m <= 100) return m;
            }
            return 30;
        }

        private bool TryReadDellSmm(out int cpuRpm, out int gpuRpm)
        {
            cpuRpm = -1;
            gpuRpm = -1;
            if (_dellHandle == INVALID_HANDLE_VALUE) return false;

            ulong r0;
            // I8K_SMM_GET_SPEED = 0x02A3 (standard Dell SMM command)
            if (QueryDellSmm(0x02A3ul, 0ul, out r0))
            {
                int raw = (int)(r0 & 0xFFFFul);
                if (raw != 0xFFFF)
                {
                    int m = (_dellMult0 > 0) ? _dellMult0 : 30;
                    int val = raw * m;
                    if (val > 12000 && raw <= 12000) val = raw;
                    if (val >= 0 && val <= 12000) cpuRpm = val;
                }
            }

            ulong r1;
            if (QueryDellSmm(0x02A3ul, 1ul, out r1))
            {
                int raw = (int)(r1 & 0xFFFFul);
                if (raw != 0xFFFF)
                {
                    int m = (_dellMult1 > 0) ? _dellMult1 : 30;
                    int val = raw * m;
                    if (val > 12000 && raw <= 12000) val = raw;
                    if (val >= 0 && val <= 12000) gpuRpm = val;
                }
            }

            return cpuRpm >= 0 || gpuRpm >= 0;
        }

        private bool QueryDellSmm(ulong eaxIn, ulong ebxIn, out ulong eaxOut)
        {
            eaxOut = 0;
            if (_dellHandle == INVALID_HANDLE_VALUE) return false;

            Array.Clear(_smmIn, FN_NAME_LENGTH, 48);
            WriteSmmArg(0, eaxIn);
            WriteSmmArg(3, ebxIn); // eax(0), ecx(1), edx(2), ebx(3), esi(4), edi(5)

            uint returned;
            bool ok = DeviceIoControl(
                _dellHandle,
                IOCTL_PIO_EXECUTE_FN,
                _smmIn,
                (uint)_smmIn.Length,
                _smmOut,
                (uint)_smmOut.Length,
                out returned,
                IntPtr.Zero);

            if (!ok || returned < 8) return false;
            eaxOut = BitConverter.ToUInt64(_smmOut, 0);
            if ((eaxOut & 0xFFFFul) == 0xFFFFul || eaxOut == eaxIn) return false;
            return true;
        }

        private void WriteSmmArg(int idx, ulong val)
        {
            int off = FN_NAME_LENGTH + idx * 8;
            for (int i = 0; i < 8; i++)
                _smmIn[off + i] = (byte)((val >> (i * 8)) & 0xFF);
        }

        private void CloseDellHandle()
        {
            if (_dellHandle != INVALID_HANDLE_VALUE && _dellHandle != IntPtr.Zero)
            {
                try { CloseHandle(_dellHandle); } catch { }
                _dellHandle = INVALID_HANDLE_VALUE;
            }
        }

        #endregion

        #region Lenovo WMI

        // Fan tables describe topology, not live speed. Match the known sensor/fan
        // pairs before selecting a read-only WMI method (Legion Toolkit V1/V2/V3).
        [Flags]
        internal enum FanMap { None = 0, OldCpu = 1, OldGpu = 2, Cpu = 4, Gpu = 8, NewCpu = 16, NewGpu = 32 }

        internal static FanMap MapLenovoFan(int sensor, int fan)
        {
            if (sensor == 0 && fan == 0) return FanMap.OldCpu;
            if (sensor == 0 && fan == 1) return FanMap.OldGpu;
            if (sensor == 3 && fan == 0) return FanMap.Cpu;
            if (sensor == 4 && fan == 1) return FanMap.Gpu | FanMap.NewCpu;
            if (sensor == 5 && fan == 2) return FanMap.NewGpu;
            return FanMap.None;
        }

        internal static int LenovoGeneration(FanMap map)
        {
            if ((map & (FanMap.NewCpu | FanMap.NewGpu)) == (FanMap.NewCpu | FanMap.NewGpu)) return 3;
            if ((map & (FanMap.Cpu | FanMap.Gpu)) == (FanMap.Cpu | FanMap.Gpu)) return 2;
            if ((map & (FanMap.OldCpu | FanMap.OldGpu)) == (FanMap.OldCpu | FanMap.OldGpu)) return 1;
            return 0;
        }

        internal static int LenovoRpm(object raw)
        {
            if (!(raw is int || raw is uint || raw is ushort || raw is short || raw is long ||
                raw is ulong || raw is byte)) return -1;
            long rpm;
            if (raw is ulong && (ulong)raw > 12000UL) return -1;
            rpm = Convert.ToInt64(raw);
            return rpm == 0 || (rpm >= 300 && rpm <= 12000) ? (int)rpm : -1;
        }

        internal static int LenovoField(string name)
        {
            if (name == null || name.IndexOf("fan", StringComparison.OrdinalIgnoreCase) < 0) return 0;
            switch (name.Replace("_", "").ToUpperInvariant())
            {
                case "CPUFANRPM": case "CPUFANSPEED": case "CPUCURRENTFANSPEED":
                case "CPUFANCURRENTSPEED": case "CPUFANSPEEDRPM": return 1;
                case "GPUFANRPM": case "GPUFANSPEED": case "GPUCURRENTFANSPEED":
                case "GPUFANCURRENTSPEED": case "GPUFANSPEEDRPM": return 2;
                default: return 0;
            }
        }

        private bool TryInitLenovoWmi(out int cpuRpm, out int gpuRpm)
        {
            cpuRpm = gpuRpm = -1;
            FanMap map = FanMap.None;
            _lenovoClass = "LENOVO_FAN_TABLE_DATA";
            _lenovoProbe = "layout-unknown";
            _lenovoCpu = _lenovoGpu = null;
            bool tableSpeeds = ReadLenovoFields(ref map, out cpuRpm, out gpuRpm);
            int generation = _lenovoGeneration = LenovoGeneration(map);
            if (generation != 0)
            {
                _lenovoProbe = "no-instance";
                _lenovoFeature = generation == 3;
                string cls = _lenovoFeature ? "LENOVO_OTHER_METHOD" : "LENOVO_FAN_METHOD";
                try
                {
                    using (var query = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM " + cls))
                    using (var rows = query.Get())
                    foreach (ManagementObject row in rows)
                    using (row)
                    {
                        _lenovoDevice = (ManagementObject)row.Clone();
                        int cpu, gpu;
                        if (TryReadLenovoWmi(out cpu, out gpu))
                        {
                            cpuRpm = cpu;
                            gpuRpm = gpu;
                            return true;
                        }
                        CloseLenovo();
                    }
                }
                catch (Exception ex) { _lenovoProbe = WmiReason(ex); CloseLenovo(); }
            }
            if (tableSpeeds)
            {
                _lenovoProbe = "fields";
                _lenovoCpu = cpuRpm >= 0 ? "ok" : "no-rpm";
                _lenovoGpu = gpuRpm >= 0 ? "ok" : "no-rpm";
                return true;
            }
            _lenovoClass = "LENOVO_GAMEZONE_DATA";
            if (ReadLenovoFields(ref map, out cpuRpm, out gpuRpm)) return true;
            _lenovoClass = "LENOVO_CAPABILITY_DATA_00";
            if (ReadLenovoFields(ref map, out cpuRpm, out gpuRpm)) return true;
            _lenovoClass = null;
            return false;
        }

        internal static int LenovoRequestId(bool feature, bool gpu)
        {
            return feature ? (gpu ? 0x04030002 : 0x04030001) : (gpu ? 1 : 0);
        }

        private int ReadLenovoSpeed(bool gpu, ref ManagementBaseObject args, out string status)
        {
            status = "no-result";
            string method = _lenovoFeature ? "GetFeatureValue" : "Fan_GetCurrentFanSpeed";
            try
            {
                if (args == null)
                {
                    args = _lenovoDevice.GetMethodParameters(method);
                    args[_lenovoFeature ? "IDs" : "FanID"] = LenovoRequestId(_lenovoFeature, gpu);
                }
                using (var result = _lenovoDevice.InvokeMethod(method, args, null))
                {
                    if (result == null) return -1;
                    foreach (PropertyData p in result.Properties)
                        if (p.Name.Equals("ReturnValue", StringComparison.OrdinalIgnoreCase) &&
                            p.Value != null && Convert.ToInt64(p.Value) != 0) { status = "method-failed"; return -1; }
                    object raw = result[_lenovoFeature ? "Value" : "CurrentFanSpeed"];
                    int rpm = LenovoRpm(raw);
                    status = raw == null ? "no-result" : rpm >= 0 ? "ok" : "invalid-sample";
                    return rpm;
                }
            }
            catch (Exception ex)
            {
                status = WmiReason(ex);
                if (args != null) args.Dispose();
                args = null;
                return -1;
            }
        }

        private bool TryReadLenovoWmi(out int cpuRpm, out int gpuRpm)
        {
            if (_lenovoDevice == null)
            {
                FanMap unused = FanMap.None;
                return ReadLenovoFields(ref unused, out cpuRpm, out gpuRpm);
            }
            _lenovoProbe = _lenovoFeature ? "feature" : "fan-method";
            cpuRpm = ReadLenovoSpeed(false, ref _lenovoCpuArgs, out _lenovoCpu);
            gpuRpm = ReadLenovoSpeed(true, ref _lenovoGpuArgs, out _lenovoGpu);
            return cpuRpm >= 0 || gpuRpm >= 0;
        }

        private bool ReadLenovoFields(ref FanMap map, out int cpu, out int gpu)
        {
            cpu = gpu = -1;
            string failure = null;
            bool cpuField = false, gpuField = false;
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM " + _lenovoClass))
                using (var results = searcher.Get())
                foreach (ManagementObject obj in results)
                using (obj)
                {
                    int sensor = -1, fan = -1;
                    foreach (PropertyData prop in obj.Properties)
                    {
                        if (prop.Name.Equals("Sensor_ID", StringComparison.OrdinalIgnoreCase))
                        {
                            if (prop.Value != null) sensor = Convert.ToInt32(prop.Value);
                        }
                        else if (prop.Name.Equals("Fan_Id", StringComparison.OrdinalIgnoreCase))
                        {
                            if (prop.Value != null) fan = Convert.ToInt32(prop.Value);
                        }
                        else
                        {
                            int field = LenovoField(prop.Name);
                            if (field == 1) cpuField = true;
                            if (field == 2) gpuField = true;
                            if (field == 1 && cpu < 0) cpu = LenovoRpm(prop.Value);
                            if (field == 2 && gpu < 0) gpu = LenovoRpm(prop.Value);
                        }
                    }
                    map |= MapLenovoFan(sensor, fan);
                }
            }
            catch (Exception ex) { failure = WmiReason(ex); }
            if (cpu >= 0 || gpu >= 0 || _backend == BackendKind.LenovoWmi)
            {
                _lenovoProbe = "fields";
                _lenovoCpu = cpu >= 0 ? "ok" : failure ?? (cpuField ? "invalid-sample" : "no-field");
                _lenovoGpu = gpu >= 0 ? "ok" : failure ?? (gpuField ? "invalid-sample" : "no-field");
            }
            else if (_lenovoClass == "LENOVO_FAN_TABLE_DATA" && failure != null)
                _lenovoProbe = failure;
            else if (_lenovoCpu == null && (cpuField || gpuField))
                _lenovoProbe = "invalid-sample";
            return cpu >= 0 || gpu >= 0;
        }

        private void CloseLenovo()
        {
            if (_lenovoCpuArgs != null) _lenovoCpuArgs.Dispose();
            if (_lenovoGpuArgs != null) _lenovoGpuArgs.Dispose();
            _lenovoCpuArgs = _lenovoGpuArgs = null;
            if (_lenovoDevice != null) _lenovoDevice.Dispose();
            _lenovoDevice = null;
        }

        #endregion

        #region LibreHardwareMonitor / OpenHardwareMonitor / Win32_Fan WMI

        internal static int WmiFanRpm(object raw)
        {
            // Convert.ToDouble(null) would otherwise invent a stopped fan.
            if (!(raw is double || raw is float || raw is int || raw is uint || raw is ushort ||
                raw is short || raw is byte || raw is long || raw is ulong || raw is decimal)) return -1;
            double rpm = Convert.ToDouble(raw);
            return NativeSensorEngine.ValidFanRpm(rpm) ? (int)Math.Round(rpm) : -1;
        }

        private static bool TryReadSensorNamespace(string ns, out int cpuRpm, out int gpuRpm)
        {
            cpuRpm = -1;
            gpuRpm = -1;
            try
            {
                using (var searcher = new ManagementObjectSearcher(ns, "SELECT Name, Value, Parent FROM Sensor WHERE SensorType='Fan'"))
                using (var results = searcher.Get())
                {
                    int firstFallback = -1;
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            string name = (obj["Name"] ?? "").ToString();
                            string parent = (obj["Parent"] ?? "").ToString();
                            int rpm;
                            try { rpm = WmiFanRpm(obj["Value"]); }
                            catch (ManagementException) { continue; }
                            if (rpm < 0) continue;

                            bool isGpu = parent.IndexOf("gpu", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         name.IndexOf("GPU", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         name.IndexOf("VGA", StringComparison.OrdinalIgnoreCase) >= 0;

                            if (isGpu)
                            {
                                if (rpm > gpuRpm) gpuRpm = rpm;
                            }
                            else
                            {
                                if (firstFallback < 0 || (firstFallback == 0 && rpm > 0))
                                    firstFallback = rpm;

                                if (name.IndexOf("CPU", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    name.IndexOf("AIO", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    name.IndexOf("Pump", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    name.IndexOf("#1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    name.IndexOf("Fan 1", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    if (cpuRpm < 0 || (cpuRpm == 0 && rpm > 0))
                                        cpuRpm = rpm;
                                }
                            }
                        }
                    }
                    if (cpuRpm < 0 && firstFallback >= 0)
                        cpuRpm = firstFallback;
                }
            }
            catch { }

            return cpuRpm >= 0 || gpuRpm >= 0;
        }

        private static bool TryReadWin32Fan(out int cpuRpm)
        {
            cpuRpm = -1;
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\CIMV2", "SELECT Name, DesiredSpeed FROM Win32_Fan"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            if (obj["DesiredSpeed"] == null) continue;
                            long spd = Convert.ToInt64(obj["DesiredSpeed"]);
                            if (spd > 0 && spd <= 12000)
                            {
                                cpuRpm = (int)spd;
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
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
            CloseLenovo();
            CloseDellHandle();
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
