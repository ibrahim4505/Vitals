using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace TempPulse
{
    public sealed class TempHistory
    {
        private readonly object _sync = new object();
        private readonly float[] _buffer;
        private int _head;
        private int _count;

        public TempHistory(int capacity = 60)
        {
            _buffer = new float[capacity];
        }

        public int Count { get { lock (_sync) return _count; } }
        public int Capacity { get { return _buffer.Length; } }

        public void Push(float value)
        {
            lock (_sync)
            {
                _buffer[_head] = value;
                _head = (_head + 1) % _buffer.Length;
                if (_count < _buffer.Length) _count++;
            }
        }

        public float GetAt(int index)
        {
            lock (_sync)
            {
                if (index < 0 || index >= _count) return 0f;
                int start = (_head - _count + _buffer.Length) % _buffer.Length;
                return _buffer[(start + index) % _buffer.Length];
            }
        }

        public int CopyTo(float[] dest)
        {
            if (dest == null || dest.Length == 0) return 0;
            lock (_sync)
            {
                int n = Math.Min(_count, dest.Length);
                int start = (_head - n + _buffer.Length) % _buffer.Length;
                for (int i = 0; i < n; i++)
                    dest[i] = _buffer[(start + i) % _buffer.Length];
                return n;
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                _head = 0;
                _count = 0;
            }
        }
    }

    public sealed class RunningStats
    {
        private readonly object _sync = new object();
        private double _sum;
        private long _count;
        private float _current;
        private float _min = float.MaxValue;
        private float _max = float.MinValue;

        public float Current { get { lock (_sync) return _current; } }
        public float Min { get { lock (_sync) return _min; } }
        public float Max { get { lock (_sync) return _max; } }
        public bool HasStats { get { lock (_sync) return _count > 0; } }
        public float Avg { get { lock (_sync) return _count > 0 ? (float)(_sum / _count) : _current; } }

        public RunningStats()
        {
        }

        public void Record(float val)
        {
            if (float.IsNaN(val) || float.IsInfinity(val) || val < 0.05f || val > 1500f)
                return;
            lock (_sync)
            {
                _current = val;
                if (val < _min) _min = val;
                if (val > _max) _max = val;
                _sum += val;
                _count++;
            }
        }

        public void Reset(bool keepCurrent = true)
        {
            lock (_sync)
            {
                if (keepCurrent && _count > 0)
                {
                    _min = _current;
                    _max = _current;
                    _sum = _current;
                    _count = 1;
                }
                else
                {
                    _current = 0f;
                    _min = float.MaxValue;
                    _max = float.MinValue;
                    _sum = 0.0;
                    _count = 0;
                }
            }
        }
    }

    internal enum DiskHealthSource
    {
        None = 0,
        NvmeSmart = 1,
        SataSmart202 = 2,
        WindowsWmi = 3,
        SataSmart177 = 4,
        SataSmart231 = 5,
        SataSmart233 = 6
    }

    internal enum SataWearProfile
    {
        None = 0,
        CrucialMx500_202 = 1,
        Samsung_177 = 2,
        Kingston_231 = 3,
        IntelSata_233 = 4
    }

    // Remaining rated endurance and controller warnings are independent of capacity and temperature.
    internal struct DiskHealth
    {
        public readonly bool Available;
        public readonly DiskHealthSource Source;
        public readonly int Used, Warning;
        public bool Nvme { get { return Source == DiskHealthSource.NvmeSmart; } }
        public int Remaining { get { return Math.Max(0, 100 - Used); } }

        internal DiskHealth(int used, int warning, bool nvme)
            : this(used, warning, nvme ? DiskHealthSource.NvmeSmart : DiskHealthSource.SataSmart202)
        {
        }

        internal DiskHealth(int used, int warning, DiskHealthSource source)
        {
            Available = source != DiskHealthSource.None;
            Source = source;
            Used = used;
            Warning = warning;
        }

        internal static DiskHealth FromWmiWear(object wearObj)
        {
            if (wearObj == null) return new DiskHealth();
            try
            {
                int used = Convert.ToInt32(wearObj);
                if (used >= 0 && used <= 100)
                    return new DiskHealth(used, 0, DiskHealthSource.WindowsWmi);
            }
            catch { }
            return new DiskHealth();
        }

        // Direct NVMe/ATA SMART (including critical warnings) always takes precedence over WMI fallback.
        internal static DiskHealth Merge(DiskHealth primary, DiskHealth fallback)
        {
            if (primary.Available && primary.Source != DiskHealthSource.WindowsWmi && primary.Source != DiskHealthSource.None)
                return primary;
            if (fallback.Available)
                return fallback;
            return primary;
        }

        internal string LifeText(bool en)
        {
            return (en ? "Est. life left " : "Tahmini ömür ") +
                (!Available ? "--" : en ? Remaining + "%" : "%" + Remaining);
        }

        internal string WarningText(bool en)
        {
            if (!Nvme) return "";
            if (Warning != 0) return en ? "SMART warning" : "SMART uyarısı";
            return en ? "No warning" : "Uyarı yok";
        }

        internal static bool IsMx500(string model)
        {
            return DetectSataProfile(model) == SataWearProfile.CrucialMx500_202;
        }

        // Strict smartmontools drivedb.h model matching. Never apply ATA wear attributes generically.
        internal static SataWearProfile DetectSataProfile(string model)
        {
            if (string.IsNullOrWhiteSpace(model)) return SataWearProfile.None;
            string m = CollapseSpaces(model);
            if (m.EndsWith(" ATA Device", StringComparison.OrdinalIgnoreCase))
                m = m.Substring(0, m.Length - 11).Trim();
            if (m.StartsWith("CT", StringComparison.OrdinalIgnoreCase) &&
                (m.EndsWith("MX500SSD1", StringComparison.OrdinalIgnoreCase) ||
                 m.EndsWith("MX500SSD4", StringComparison.OrdinalIgnoreCase)))
            {
                string size = m.Substring(2, m.Length - 11);
                if (size == "250" || size == "500" || size == "1000" || size == "2000" || size == "4000")
                    return SataWearProfile.CrucialMx500_202;
            }
            if (IsSamsungWearModel(m, "Samsung SSD 850 EVO ") ||
                IsSamsungWearModel(m, "Samsung SSD 850 PRO ") ||
                IsSamsungWearModel(m, "Samsung SSD 860 EVO ") ||
                IsSamsungWearModel(m, "Samsung SSD 860 PRO ") ||
                IsSamsungWearModel(m, "Samsung SSD 860 QVO ") ||
                IsSamsungWearModel(m, "Samsung SSD 870 EVO ") ||
                IsSamsungWearModel(m, "Samsung SSD 870 QVO "))
                return SataWearProfile.Samsung_177;

            if (IsKingstonWearModel(m, "KINGSTON SA400S37") ||
                IsKingstonWearModel(m, "KINGSTON SKC600") ||
                IsKingstonWearModel(m, "KINGSTON SUV500"))
                return SataWearProfile.Kingston_231;

            if (IsIntelSataWearModel(m, "INTEL SSDSC2BW") ||
                IsIntelSataWearModel(m, "INTEL SSDSC2KW") ||
                IsIntelSataWearModel(m, "INTEL SSDSC2BB") ||
                IsIntelSataWearModel(m, "INTEL SSDSC2BA") ||
                IsIntelSataWearModel(m, "INTEL SSDSC2KB") ||
                IsIntelSataWearModel(m, "INTEL SSDSC2KG"))
                return SataWearProfile.IntelSata_233;

            return SataWearProfile.None;
        }

        private static string CollapseSpaces(string s)
        {
            var sb = new System.Text.StringBuilder(s.Length);
            bool prevSpace = true;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c))
                {
                    if (!prevSpace) { sb.Append(' '); prevSpace = true; }
                }
                else
                {
                    sb.Append(c);
                    prevSpace = false;
                }
            }
            if (sb.Length > 0 && sb[sb.Length - 1] == ' ') sb.Length--;
            return sb.ToString();
        }

        private static bool IsSamsungWearModel(string model, string prefix)
        {
            if (!model.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            string rest = model.Substring(prefix.Length);
            if (rest.StartsWith("M.2 ", StringComparison.OrdinalIgnoreCase)) rest = rest.Substring(4);
            if (rest.StartsWith("mSATA ", StringComparison.OrdinalIgnoreCase)) rest = rest.Substring(6);
            int unitLen = rest.EndsWith("GB", StringComparison.OrdinalIgnoreCase) || rest.EndsWith("TB", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
            if (unitLen == 0 || rest.Length <= unitLen) return false;
            for (int i = 0; i < rest.Length - unitLen; i++)
                if (rest[i] < '0' || rest[i] > '9') return false;
            return true;
        }

        private static bool IsIntelSataWearModel(string model, string prefix)
        {
            if (!model.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            string rest = model.Substring(prefix.Length);
            return rest.Length >= 4 && char.IsDigit(rest[0]) && char.IsDigit(rest[1]) && char.IsDigit(rest[2]);
        }

        private static bool IsKingstonWearModel(string model, string prefix)
        {
            if (!model.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            string rest = model.Substring(prefix.Length);
            if (rest.StartsWith("/")) rest = rest.Substring(1);
            if (rest.Length < 4 || !rest.EndsWith("G", StringComparison.OrdinalIgnoreCase)) return false;
            for (int i = 0; i < rest.Length - 1; i++)
                if (rest[i] < '0' || rest[i] > '9') return false;
            return true;
        }

        internal static DiskHealth Ata(byte[] data, int start, uint returned)
        {
            return Ata(data, start, returned, SataWearProfile.CrucialMx500_202);
        }

        internal static DiskHealth Ata(byte[] data, int start, uint returned, SataWearProfile profile)
        {
            if (profile == SataWearProfile.None || data == null || start < 0 || returned > data.Length || (long)start + 512 > returned)
                return new DiskHealth();
            int sum = 0;
            for (int i = 0; i < 512; i++) sum += data[start + i];
            if ((sum & 255) != 0) return new DiskHealth();

            byte targetId = profile == SataWearProfile.CrucialMx500_202 ? (byte)202
                : profile == SataWearProfile.Samsung_177 ? (byte)177
                : profile == SataWearProfile.Kingston_231 ? (byte)231
                : (byte)233;
            DiskHealthSource source = profile == SataWearProfile.CrucialMx500_202 ? DiskHealthSource.SataSmart202
                : profile == SataWearProfile.Samsung_177 ? DiskHealthSource.SataSmart177
                : profile == SataWearProfile.Kingston_231 ? DiskHealthSource.SataSmart231
                : DiskHealthSource.SataSmart233;

            for (int i = start + 2; i < start + 362; i += 12)
            {
                if (data[i] != targetId) continue;
                int current = data[i + 3];
                int worst = data[i + 4];
                if (profile == SataWearProfile.CrucialMx500_202)
                {
                    int used = data[i + 5];
                    for (int j = 6; j <= 10; j++) if (data[i + j] != 0) return new DiskHealth();
                    if (current == Math.Max(0, 100 - used)) return new DiskHealth(used, 0, source);
                }
                else
                {
                    // Normalized remaining life (1..100, worst <= current) per smartmontools drivedb.h
                    if (current >= 1 && current <= 100 && worst >= 1 && worst <= current)
                        return new DiskHealth(100 - current, 0, source);
                }
            }
            return new DiskHealth();
        }
    }

    public enum CpuTempSource
    {
        None = 0,
        IntelPackage,   // PawnIO MSR 0x1B1 package DTS
        AmdPackage,     // PawnIO SMN Tctl
        HwInfo,         // HWiNFO shared memory
        Afterburner,    // MSI Afterburner shared memory
        ThermalZone,    // Windows "Thermal Zone Information" counter: ACPI zone, not the CPU die
        AcpiWmi         // MSAcpi_ThermalZoneTemperature: ACPI zone, not the CPU die
    }

    internal static class CpuTempSources
    {
        // ACPI thermal zones report a firmware value that often lags or sits near the chassis, not the CPU package.
        internal static bool IsApproximate(CpuTempSource source)
        {
            return source == CpuTempSource.ThermalZone || source == CpuTempSource.AcpiWmi;
        }

        // CPU temperature for display: "~" marks an approximate (ACPI thermal zone) value.
        internal static string Format(SystemSnapshot s, string format)
        {
            return (IsApproximate(s.CpuTempSource) ? "~" : "") + string.Format(format, s.Cpu.CurrentC);
        }

        // For draw helpers that format the temperature themselves: true when the value needs the "~" marker.
        internal static bool IsMarked(SystemSnapshot s)
        {
            return s.Cpu != null && s.Cpu.Available && IsApproximate(s.CpuTempSource);
        }

        // Fixed English labels for the hardware report.
        internal static string ReportLabel(CpuTempSource source)
        {
            switch (source)
            {
                case CpuTempSource.IntelPackage: return "PawnIO Intel package";
                case CpuTempSource.AmdPackage: return "PawnIO AMD Tctl";
                case CpuTempSource.HwInfo: return "HWiNFO";
                case CpuTempSource.Afterburner: return "MSI Afterburner";
                case CpuTempSource.ThermalZone: return "Windows thermal zone (approximate)";
                case CpuTempSource.AcpiWmi: return "ACPI thermal zone (approximate)";
                default: return "--";
            }
        }
    }

    // Decides which CPU temperature source owns the statistics (min/avg/max, history). Every reading is shown;
    // only readings from the committed source are recorded. Another source takes over once the committed one
    // has been absent for ConfirmSeconds while other sources answer, so a short glitch (a failed HWiNFO read
    // is retried only after 3 s) does not wipe the statistics.
    internal sealed class CpuTempSourceGate
    {
        internal const double ConfirmSeconds = 5.0;
        // The failed HWiNFO/Afterburner probe is retried after 3 s, and the retry lands on a poll tick.
        internal const double FallbackRetrySeconds = 3.0;
        private double _confirmSeconds = ConfirmSeconds;
        private CpuTempSource _committed;

        internal double ConfirmWindowSeconds { get { return _confirmSeconds; } }

        // Keeps the takeover window clear of the fallback retry at slow poll intervals.
        internal void SetPollInterval(int pollMs)
        {
            _confirmSeconds = Math.Max(ConfirmSeconds, FallbackRetrySeconds + 2.0 * Math.Max(0, pollMs) / 1000.0);
        }
        private bool _pending;
        private long _pendingSinceTicks;

        internal CpuTempSource Committed { get { return _committed; } }

        // Returns true when this reading belongs to the statistics.
        internal bool Accept(CpuTempSource source, long nowTicks, long ticksPerSecond)
        {
            if (_committed == CpuTempSource.None || source == _committed)
            {
                _committed = source;
                _pending = false;
                return true;
            }
            // Any reading from another source, whichever it is, continues the same takeover window.
            if (!_pending)
            {
                _pending = true;
                _pendingSinceTicks = nowTicks;
            }
            if (nowTicks - _pendingSinceTicks < (long)(_confirmSeconds * ticksPerSecond)) return false;
            _committed = source;
            _pending = false;
            return true;
        }

        private long _lastPollTicks;

        // The engine does not know the user's poll interval; the gap between polls (capped at the 2 s maximum
        // setting, so a sleep/resume stall does not stretch the window) stands in for it.
        internal void NotePoll(long nowTicks, long ticksPerSecond)
        {
            if (_lastPollTicks != 0 && ticksPerSecond > 0 && nowTicks > _lastPollTicks)
                SetPollInterval((int)Math.Min(2000L, (nowTicks - _lastPollTicks) * 1000L / ticksPerSecond));
            _lastPollTicks = nowTicks;
        }

        internal static void Apply(SystemSnapshot s, CpuTempSourceGate gate, bool ok, float tempC, CpuTempSource source,
            string subtitle, long nowTicks, long ticksPerSecond)
        {
            gate.NotePoll(nowTicks, ticksPerSecond);
            if (!ok)
            {
                // The committed source stays, so its statistics survive a gap with no reading at all.
                s.Cpu.SetUnavailable("Termal sensör okunamadı");
                s.CpuTempSource = CpuTempSource.None;
                return;
            }
            // The UI reads value and source without a shared lock; order the writes so that a frame caught in
            // between errs toward the "~" marker, never shows an approximate value unmarked.
            bool approx = CpuTempSources.IsApproximate(source);
            if (approx) s.CpuTempSource = source;
            if (gate.Accept(source, nowTicks, ticksPerSecond))
                s.Cpu.UpdateTemp(tempC, subtitle, (int)source);
            else
                s.Cpu.ShowTemp(tempC, subtitle);
            if (!approx) s.CpuTempSource = source;
        }
    }

    public sealed class SensorMetric
    {
        private readonly object _sync = new object();
        private double _tempSum;
        private long _tempCount;
        private float _currentC;
        private float _minC = float.MaxValue;
        private float _maxC = float.MinValue;
        private bool _available;
        private string _subtitle;
        private string _unavailableReason;
        private float _diskUsedGb;
        private float _diskTotalGb;
        private float _diskUsedPercent;
        private bool _hasDiskCapacity;
        private DiskHealth _health;
        internal DiskHealth Health
        {
            get { lock (_sync) return _health; }
            set { lock (_sync) _health = value; }
        }

        public string Id { get; set; }
        public string Category { get; set; }   // "CPU", "GPU", "SSD"
        public string Name { get; set; }
        public float CurrentC { get { lock (_sync) return _currentC; } set { lock (_sync) _currentC = value; } }
        public float MinC { get { lock (_sync) return _minC; } set { lock (_sync) _minC = value; } }
        public float MaxC { get { lock (_sync) return _maxC; } set { lock (_sync) _maxC = value; } }
        public float AvgC { get { lock (_sync) return _tempCount > 0 ? (float)(_tempSum / _tempCount) : _currentC; } }
        public bool HasStats { get { lock (_sync) return _tempCount > 0; } }
        public bool Available { get { lock (_sync) return _available; } set { lock (_sync) _available = value; } }
        public string Subtitle { get { lock (_sync) return _subtitle; } set { lock (_sync) _subtitle = value; } }
        public string UnavailableReason { get { lock (_sync) return _unavailableReason; } set { lock (_sync) _unavailableReason = value; } }
        public string DriveLetters { get; set; }
        public float DiskUsedGb { get { lock (_sync) return _diskUsedGb; } }
        public float DiskTotalGb { get { lock (_sync) return _diskTotalGb; } }
        public float DiskUsedPercent { get { lock (_sync) return _diskUsedPercent; } }
        public bool HasDiskCapacity { get { lock (_sync) return _hasDiskCapacity; } }
        public TempHistory History { get; private set; }

        public void UpdateDiskCapacity(float usedGb, float totalGb, float usedPercent)
        {
            lock (_sync)
            {
                _diskUsedGb = usedGb;
                _diskTotalGb = totalGb;
                _diskUsedPercent = usedPercent;
                _hasDiskCapacity = true;
            }
        }

        public void ClearDiskCapacity()
        {
            lock (_sync)
            {
                _diskUsedGb = 0f;
                _diskTotalGb = 0f;
                _diskUsedPercent = 0f;
                _hasDiskCapacity = false;
            }
        }

        public SensorMetric(string id, string category, string name)
        {
            Id = id;
            Category = category;
            Name = name;
            History = new TempHistory(60);
        }

        // sourceKey names where the value came from (0 = unspecified). Min/avg/max and history describe one source.
        public void UpdateTemp(float tempC, string subtitle, int sourceKey)
        {
            if (float.IsNaN(tempC) || float.IsInfinity(tempC) || tempC < 2f || tempC > 135f)
            {
                SetUnavailable("Termal sensör okunamadı");
                return;
            }
            bool sourceChanged;
            lock (_sync)
            {
                sourceChanged = _hasSourceKey && sourceKey != _sourceKey;
                _sourceKey = sourceKey;
                _hasSourceKey = true;
                if (sourceChanged)
                {
                    _minC = float.MaxValue;
                    _maxC = float.MinValue;
                    _tempSum = 0.0;
                    _tempCount = 0;
                    History.Clear();
                }
                _available = true;
                _unavailableReason = null;
                _currentC = tempC;
                if (tempC < _minC) _minC = tempC;
                if (tempC > _maxC) _maxC = tempC;
                _tempSum += tempC;
                _tempCount++;
                _subtitle = subtitle;
            }
            History.Push(tempC);
        }

        // Shows a reading without adding it to min/avg/max or history (a source that does not own the statistics).
        public void ShowTemp(float tempC, string subtitle)
        {
            if (float.IsNaN(tempC) || float.IsInfinity(tempC) || tempC < 2f || tempC > 135f)
            {
                SetUnavailable("Termal sensör okunamadı");
                return;
            }
            lock (_sync)
            {
                _available = true;
                _unavailableReason = null;
                _currentC = tempC;
                _subtitle = subtitle;
            }
        }

        private int _sourceKey;
        private bool _hasSourceKey;

        public void UpdateTemp(float tempC, string subtitle)
        {
            if (float.IsNaN(tempC) || float.IsInfinity(tempC) || tempC < 2f || tempC > 135f)
            {
                SetUnavailable("Termal sensör okunamadı");
                return;
            }
            lock (_sync)
            {
                _available = true;
                _unavailableReason = null;
                _currentC = tempC;
                if (tempC < _minC) _minC = tempC;
                if (tempC > _maxC) _maxC = tempC;
                _tempSum += tempC;
                _tempCount++;
                _subtitle = subtitle;
            }
            History.Push(tempC);
        }

        public void SetUnavailable(string reason)
        {
            lock (_sync)
            {
                _available = false;
                _unavailableReason = reason;
                _subtitle = string.Empty;
            }
        }

        public void ResetMinMax()
        {
            lock (_sync)
            {
                if (_available)
                {
                    _minC = _currentC;
                    _maxC = _currentC;
                    _tempSum = _currentC;
                    _tempCount = 1;
                }
                else
                {
                    _minC = float.MaxValue;
                    _maxC = float.MinValue;
                    _tempSum = 0.0;
                    _tempCount = 0;
                }
            }
        }
    }

    // Keys are stable within a single source, not physical motherboard slot labels.
    internal sealed class RamSamples
    {
        private readonly SortedList<int, float> _values = new SortedList<int, float>(8);
        public int Count { get { return _values.Count; } }
        public int ValidCount { get; private set; }

        public void Add(int key, float value)
        {
            float old;
            if (!(value >= 5 && value <= 115)) value = -1f;
            if (_values.TryGetValue(key, out old))
            {
                if (value <= old) return;
            }
            else if (Count >= 8) return;
            if (value > 0 && old <= 0) ValidCount++;
            _values[key] = value;
        }

        public void CopyFrom(RamSamples source)
        {
            if (source == this) return;
            _values.Clear();
            ValidCount = 0;
            foreach (var value in source._values) Add(value.Key, value.Value);
        }

        public string Format(bool detailed)
        {
            if (ValidCount == 0) return null;
            var text = new StringBuilder();
            for (int i = 0; i < Count; i++)
            {
                if (i > 0) text.Append(detailed ? "   ·   " : "/");
                if (detailed) text.Append("RAM ").Append(i + 1).Append("  ");
                float temperature = _values.Values[i];
                if (temperature > 0) text.Append(temperature.ToString("0")).Append(detailed ? "°C" : "°");
                else text.Append("--");
            }
            return text.ToString();
        }
    }

    public sealed class SystemSnapshot
    {
        public string DeviceName { get; set; }
        public string DeviceShortName { get; set; }
        public string CpuShortName { get; set; }
        public string GpuShortName { get; set; }
        // Cached at device discovery. Zero includes missing WMI data.
        internal uint GpuProblemCode { get; set; }
        internal string GpuProblemLabel
        {
            get { return (UiText.English ? "Code " : "Kod ") + GpuProblemCode; }
        }
        public bool IsDesktop { get; set; }
        public bool IsIntegratedGpu { get; set; }

        public SensorMetric Cpu { get; set; }
        // Where the CPU temperature on screen came from. None while no reading is available.
        public CpuTempSource CpuTempSource { get; set; }
        public SensorMetric Gpu { get; set; }
        public List<SensorMetric> Drives { get; set; }
        public float CpuLoadPercent { get; set; }
        public int CpuClockMhz { get; set; }
        public bool CpuClockAvailable { get; set; }
        public float CpuPowerWatts { get; set; }
        public bool CpuPowerAvailable { get; set; }
        public bool CpuPowerFromPawnIo { get; set; }
        public bool CpuPowerEstimated { get; set; }

        public string FormatCpuPower(string format)
        {
            return (CpuPowerEstimated ? "~" : "") + string.Format(format, CpuPowerWatts);
        }

        public RunningStats CpuPowerStats { get; set; }

        // GPU detailed metrics
        public float GpuLoadPercent { get; set; }
        public bool GpuLoadAvailable { get; set; }
        public int GpuClockMhz { get; set; }
        public bool GpuClockAvailable { get; set; }
        public float GpuPowerWatts { get; set; }
        public bool GpuPowerAvailable { get; set; }
        public RunningStats GpuPowerStats { get; set; }
        public int VramClockMhz { get; set; }
        public bool VramClockAvailable { get; set; }
        public float VramUsedGb { get; set; }
        public float VramTotalGb { get; set; }
        public float VramPercent { get; set; }
        public bool VramRatioAvailable { get { return VramAvailable && VramTotalGb > 0; } }

        internal static string MemoryText(float used, float total, bool compact = false)
        {
            if (total <= 0) return string.Format(compact ? "{0:0.0}G" : "{0:0.0} GB", used);
            return string.Format(compact ? "{0:0.0}/{1:0.0}G" : "{0:0.0} / {1:0.0} GB", used, total);
        }

        // NVML reports a dedicated capacity. WDDM shared counters use a separate policy.
        internal bool SetNvmlVram(ulong total, ulong used, ulong free)
        {
            VramAvailable = total > 0 && total != ulong.MaxValue && used <= total && free <= total - used;
            if (!VramAvailable)
            {
                VramUsedGb = VramTotalGb = VramPercent = 0;
                return false;
            }
            VramUsedGb = (float)(used / 1073741824.0);
            VramTotalGb = (float)(total / 1073741824.0);
            VramPercent = (float)(used * 100.0 / total);
            return true;
        }

        // NVML v2 separates firmware/driver reserved memory from app-used memory: total == used + free + reserved.
        // When the exact sum holds, use usable capacity (total - reserved) as denominator so 100% matches free == 0.
        internal bool SetNvmlVramV2(ulong total, ulong used, ulong free, ulong reserved)
        {
            if (total == 0 || total == ulong.MaxValue || used > total || reserved > total - used || free > total - used - reserved)
            {
                VramAvailable = false;
                VramUsedGb = VramTotalGb = VramPercent = 0;
                return false;
            }
            ulong denom = (free == total - used - reserved && reserved < total) ? (total - reserved) : total;
            return SetNvmlVram(denom, used, free);
        }

        internal void SetCounterVram(float used, float dedicatedCapacity, bool shared)
        {
            VramAvailable = used >= 0 && !float.IsInfinity(used);
            VramUsedGb = VramAvailable ? used : 0;
            VramTotalGb = VramAvailable && !shared && dedicatedCapacity >= used &&
                dedicatedCapacity > 0 && !float.IsInfinity(dedicatedCapacity) ? dedicatedCapacity : 0;
            VramPercent = VramRatioAvailable ? used / VramTotalGb * 100f : 0;
        }
        public bool VramAvailable { get; set; }

        // Motherboard / PCH temperature
        public float PchTempC { get; set; }
        public bool IsBoardTemperature { get; set; }
        public string ChipLabel { get { return IsBoardTemperature ? "MB" : "PCH"; } }
        public bool PchTempAvailable { get; set; }

        // RAM metrics
        public float RamUsedGb { get; set; }
        public float RamTotalGb { get; set; }
        public float RamPercent { get; set; }
        public float RamTempC { get; set; }
        public bool RamTempAvailable { get; set; }
        public string RamDegrees { get; private set; }
        public string RamDetails { get; private set; }
        public string RamUnitText { get; private set; }
        public bool MultipleRamTemps { get; private set; }
        public int RamDetectedCount { get; private set; }
        public int RamValidCount { get; private set; }

        internal void UpdateRamTemps(float maximum, RamSamples samples)
        {
            RamTempAvailable = maximum >= 5f && maximum <= 115f;
            RamTempC = RamTempAvailable ? maximum : 0f;
            RamDetectedCount = RamTempAvailable ? samples.Count : 0;
            RamValidCount = RamTempAvailable ? samples.ValidCount : 0;
            MultipleRamTemps = RamTempAvailable && samples.Count > 1 && samples.ValidCount > 0;
            RamDetails = RamTempAvailable ? samples.Format(true) : null;
            RamDegrees = !RamTempAvailable ? "--" : MultipleRamTemps && samples.Count <= 2
                ? samples.Format(false) : maximum.ToString("0") + "°";
            RamUnitText = RamTempAvailable && !MultipleRamTemps ? RamDegrees + "C" : RamDegrees;
        }
        public string RamType { get; set; }
        public int RamSpeedMhz { get; set; }
        public string RamSpecLabel { get; set; }

        // Fan Speed metrics (RPM / %)
        public int CpuFanRpm { get; set; }
        public bool CpuFanAvailable { get; set; }
        public int GpuFanRpm { get; set; }
        public int GpuFanPercent { get; set; }
        public bool GpuFanAvailable { get; set; }

        // Extended GPU thermal metrics (Hot Spot & VRAM Junction; hidden when unsupported)
        public bool GpuHotSpotAvailable { get; set; }
        public float GpuHotSpotC { get; set; }
        public string GpuHotSpotSource { get; set; }
        public bool GpuVramTempAvailable { get; set; }
        public float GpuVramTempC { get; set; }
        public string GpuVramTempSource { get; set; }

        // FPS & Frametime metrics (updated by FpsTracker)
        public int Fps { get; set; }
        public int FpsOnePercentLow { get; set; }
        public float FrameTimeMs { get; set; }
        public float[] FrameTimeHistory { get; set; }
        public int FrameTimeHistoryCount { get; set; }
        public bool FpsTrackingActive { get; set; }
        public bool FpsRequiresAdmin { get; set; }
        public string EtwFilterStatus { get; set; }
        public string LastFpsGap { get; set; }
        public string EtwLossStatus { get; set; }

        public bool IsAdmin { get; set; }
        public bool PawnIoActive { get; set; }
        public bool PawnIoInstalled { get; set; }

        public SystemSnapshot()
        {
            CpuFanRpm = -1;
            GpuFanRpm = -1;
            GpuFanPercent = -1;
        }
    }

    public sealed class NativeSensorEngine : IDisposable
    {
        private readonly object _pollDisposeLock = new object();
        private volatile bool _disposed;
        private volatile bool _resumePending;
        private readonly bool _isAdmin;
        private long _lastDriverCheckTicks;
        private bool _cachedPawnIoInstalled;

        // CPU, RAM, PCH & Fan hardware readers
        private readonly PawnIoRapl _pawnIo;
        private readonly PawnIoRamTemp _ramTempReader;
        private readonly PawnIoPchTemp _pchTempReader;
        private readonly AsusAcpiFanReader _asusFanReader;
        private readonly PawnIoSuperIoFan _superIoFan;
        private readonly PawnIoLaptopEcFan _laptopEcFan;
        private NvApiFanReader _nvApiFan; // Created with NVML (deferred while an Optimus dGPU sleeps); dropped before a PnP removal, rebuilt on reconnect.
        private readonly UniversalFanReader _universalFan;
        private int _installedDimms;
        private long _lastMemoryThermalTicks;
        private long _retrySharedThermalTicks;
        private readonly List<PerformanceCounter> _ramZones = new List<PerformanceCounter>();
        private readonly List<PerformanceCounter> _pchZones = new List<PerformanceCounter>();
        private long _lastHwInfoVramClkProbeTicks;
        private long _lastFanPollTicks;
        private long _lastHwInfoFanProbeTicks;
        private long _lastAcpiTempTicks;
        private long _acpiTempFailUntilTicks;
        private float _lastAcpiTempC = -1f;
        private readonly CpuTempSourceGate _cpuTempSourceGate = new CpuTempSourceGate();
        private bool _nvmlFanV2Unsupported;
        private bool _nvmlFanUnsupported;
        private bool _nvmlMemTempUnsupported;
        private readonly NvmlFieldValue[] _nvmlMemTempField = new NvmlFieldValue[1];
        private long _lastHwInfoGpuExtraProbeTicks;
        private bool _cachedFbHasHs;
        private float _cachedFbHsC;
        private string _cachedFbHsSource;
        private bool _cachedFbHasVramT;
        private float _cachedFbVramTC;
        private string _cachedFbVramTSource;
        private int _nvmlFanFailStreak;
        private int _nvmlFanPercent = -1;
        private bool _gpuFanPctFromNvml; // The published GPU fan percent came from the NVML cache (fan poll).
        private bool _nvmlGpuSleeping;
        private readonly GpuPollPolicy _gpuPoll = new GpuPollPolicy();
        private readonly WakeSettle _wakeSettle = new WakeSettle();
        private readonly byte[] _powerData = new byte[128];
        private string _nvidiaInstance;
        private uint _nvidiaNode;
        private bool _hasNvidiaNode;
        private long _lastGpuDiagnostic;
        private WakeTrace _wakeTrace;

        private long _lastNvmlReinitTicks;
        private int _adlFanRpm = -1;
        private int _adlFanPercent = -1;
        private int _igclFanRpm = -1;
        private string _cpuName = "İşlemci (CPU)";
        private PerformanceCounter _thermalCounter;
        private PerformanceCounter _cpuPerfCounter;
        private bool _thermalCounterTried;
        private ulong _prevIdle;
        private ulong _prevKernel;
        private ulong _prevUser;
        private bool _hasPrevCpuTimes;
        private float _cpuTdpWatts = 45f;
        private float _cpuIdleWatts = 3.8f;
        private int _cpuBaseMhz;
        private float _rawCpuLoad;
        private float _smoothedCpuLoad = -1f;
        private float _smoothedCpuWatts = -1f;
        private long _lastHwInfoProbeTicks;
        private long _lastAfterburnerProbeTicks;
        private readonly byte[] _hwInfoNameBuf = new byte[128];
        private readonly byte[] _mahmNameBuf = new byte[260];

        // NVIDIA NVML, AMD ADL2 & Intel IGCL
        private bool _nvmlInitialized;
        private int _nvmlAbandoned; // Poll thread. Inits dropped without nvmlShutdown while the adapter was going away.
        private Func<int> _nvmlShutdownHook; // Checks only: stands in for the driver call.
        private string _nvmlShutdownResult; // Outcome of the last balancing, for the GPU.Return log line.

        private int CallNvmlShutdown()
        {
            return _nvmlShutdownHook != null ? _nvmlShutdownHook() : nvmlShutdown();
        }
        private bool _nvmlWasActive;

        // Without a removal notification for the NVIDIA adapter, NVML and NVAPI run in a second process (NvidiaHelper.cs).
        // Decided before every driver start; once chosen it stays, so two processes never use the driver in turns.
        private volatile NvidiaHelperClient _helper;
        internal Func<NvidiaHelperClient> HelperFactory; // Checks only.
        private bool _helperOff;             // NVML cannot be used at all: the other GPU backends took over.
        private bool _helperGaveUpShown;
        private bool _helperOpened;          // A new session has not been asked yet.
        private bool _helperAdapterStarted;
        private long _helperPowerUnknownSince, _helperStoppedSince;
        private int _helperLeadMs;           // The request of this cycle went out this long before its poll; 0 = with the poll before.
        private NvidiaAsk _helperOnce;       // Resets to pass on with the next request.
        private bool _helperWantsFan;
        private NvidiaReading _nvReply;      // Set while a reading from the helper is being applied.
        private NvidiaReading _nvFan;        // Last helper reading with a fan value.
        private long _nvFanTicks;
        private volatile bool _nvidiaGone;   // An NVIDIA adapter interface was disabled (helper sessions only).
        private bool _nvidiaReturnExpected;  // The arrival that belongs to the last removal is still to come.
        private List<string> _nvidiaIds = new List<string>();
        // NVML/NVAPI start is postponed until the single Optimus dGPU reports D0 (see ShouldDeferNvidiaInit).
        private bool _nvidiaDeferred;
        private DeferredNvidiaGate _deferredGate;
        private bool _nvmlMemV2Unsupported;
        private IntPtr _nvmlDevice = IntPtr.Zero;
        private int _nvmlPciBusId = -1;
        private AmdAdlReader _amdAdl;
        private IntelIgclReader _intelIgcl;
        private string _gpuName = "GPU";
        private readonly float[] _gpuPowerHist = new float[3];
        private int _gpuPowerHistCount;
        private int _gpuPowerHistIdx;
        private float _smoothedGpuWatts = -1f;

        // Device / chassis identity
        private string _deviceName = "PC";
        private string _deviceShortName = "PC";
        private string _boardVendor = "";
        private string _wmiVendor = "";
        private string _wmiModel = "";
        private bool _isDesktop;
        private bool _isMobile;
        private bool _isIntegratedGpu;
        private long _lastHwInfoCpuTempProbeTicks;
        private long _lastHwInfoGpuProbeTicks;

        // AMD / Intel GPU Fallback (Windows 10/11 native GPU Performance Counters)
        private bool _gpuFallbackActive;
        private float _gpuFallbackTotalVramGb;
        private bool _sharedVramCounter;
        private int _videoAdapterCount;
        private PerformanceCounter _gpuVramUsedCounter;
        private string _gpuCounterKey;
        private readonly List<PerformanceCounter> _gpu3dLoadCounters = new List<PerformanceCounter>();
        private long _lastGpuCounterRefreshTicks;

        // Drives
        private readonly List<DriveInfoInternal> _driveList = new List<DriveInfoInternal>();
        private long _lastDrivePollTicks;

        // Metrics (reused objects -> zero GC churn)
        public SystemSnapshot Snapshot { get; private set; }

        private sealed class DriveInfoInternal
        {
            public int Index;
            public string Name;
            public SensorMetric Metric;
            public SataWearProfile SataProfile;
            public long NextHealth;
            public List<string> LogicalRoots = new List<string>();
        }

        public bool CanOfferDdr5RamSensorWake { get { return _ramTempReader != null && _ramTempReader.HasEligibleMr11Page; } }
        public string Ddr5HostFingerprint { get { return PawnIoRamTemp.ComputeHostFingerprint(_wmiVendor, _wmiModel, Snapshot != null ? Snapshot.RamType : ""); } }

        public NativeSensorEngine(Ddr5RamWakeMode ddr5RamWakeMode = Ddr5RamWakeMode.Auto, string savedDdr5HostId = null)
        {
            _isAdmin = CheckIsAdmin();
            _pawnIo = new PawnIoRapl();
            _pchTempReader = new PawnIoPchTemp();
            _asusFanReader = new AsusAcpiFanReader();
            _superIoFan = new PawnIoSuperIoFan();
            Snapshot = new SystemSnapshot
            {
                IsAdmin = _isAdmin,
                Drives = new List<SensorMetric>(),
                CpuPowerStats = new RunningStats(),
                GpuPowerStats = new RunningStats(),
                RamSpecLabel = "RAM · PCH",
                CpuFanRpm = -1,
                GpuFanRpm = -1,
                GpuFanPercent = -1,
                Fps = -1,
                FpsOnePercentLow = -1,
                FrameTimeMs = -1f,
                FrameTimeHistory = new float[FpsTracker.FrameTimeHistoryCapacity]
            };

            DetectDeviceName();
            DetectCpuName();
            DetectCpuTdpProfile();
            DetectRamSpec();
            bool isDdr5 = string.Equals(Snapshot.RamType, "DDR5", StringComparison.OrdinalIgnoreCase);
            bool allowMr11 = PawnIoRamTemp.ResolveMr11Page0Reset(ddr5RamWakeMode, savedDdr5HostId, _wmiVendor, _wmiModel, Snapshot.RamType);
            _ramTempReader = new PawnIoRamTemp(isDdr5, Math.Min(8, _installedDimms), allowMr11);
            Snapshot.Cpu = new SensorMetric("cpu", "CPU", _cpuName);

            InitThermalCounter();
            InitCpuPerfCounter();
            // Configuration Manager only: never wakes a sleeping dGPU (WMI Win32_VideoController and
            // nvmlInit_v2 both did on an FX506HM in D3).
            List<DisplayAdapter> adapters = EnumerateDisplayAdapters();
            // The removal watch starts inside: a removal has to wait for these driver calls too.
            lock (_pollDisposeLock) StartGpuBackends(adapters);
            _universalFan = new UniversalFanReader(_deviceName, _asusFanReader.IsAvailable, _isDesktop);
            _laptopEcFan = new PawnIoLaptopEcFan(_isDesktop || _asusFanReader.IsAvailable, _deviceName, _boardVendor);
            Snapshot.Gpu = new SensorMetric("gpu", "GPU", _gpuName);
            if (Snapshot.GpuProblemCode != 0)
                ClearGpuReadings("Windows GPU");
            else if (_nvidiaDeferred)
            {
                _nvmlGpuSleeping = true;
                ClearGpuReadings("Uyku modunda");
            }

            Snapshot.DeviceName = _deviceName;
            Snapshot.DeviceShortName = _deviceShortName;
            Snapshot.CpuShortName = FormatShortCpuName(_cpuName);
            Snapshot.GpuShortName = FormatShortGpuName(_gpuName);
            Snapshot.IsDesktop = _isDesktop;
            Snapshot.IsIntegratedGpu = _isIntegratedGpu;

            DetectDrives();

            // Prime CPU load baseline
            ReadCpuLoadPercent();
        }

        private void StartGpuBackends(List<DisplayAdapter> adapters)
        {
            _nvidiaDeferred = ShouldDeferNvidiaInit(_isDesktop, adapters);
            if (_nvidiaDeferred)
            {
                // Identify the sleeping Optimus dGPU without the driver. PollNvml starts NVML and NVAPI in D0.
                _gpuName = CleanNvidiaName(adapters[FindSingleNvidia(adapters)].Name);
                FindNvidiaNode(adapters);
                return;
            }
            if (!ChooseDirectNvml(adapters))
            {
                StartNvidiaHelper(adapters);
                return;
            }
            InitNvml();
            if (!_nvmlInitialized || _nvmlDevice == IntPtr.Zero)
            {
                InitNonNvmlGpuBackends(adapters);
                return;
            }
            if (!_isDesktop) FindNvidiaNode(adapters);
            if (Snapshot.GpuProblemCode == 0) _nvApiFan = new NvApiFanReader(_nvmlPciBusId);
        }

        public void Poll()
        {
            if (_disposed) return;

            lock (_pollDisposeLock)
            {
                if (_disposed) return;

                if (_resumePending)
                {
                    _resumePending = false;
                    ApplySystemResumeLocked();
                }

                _pawnIo.TryAutoAttach();
                if (_superIoFan != null)
                    _superIoFan.TryAutoAttach();
                if (_laptopEcFan != null)
                    _laptopEcFan.TryAutoAttach();
                Snapshot.PawnIoActive = _pawnIo.IsActive;
                if (_pawnIo.IsActive)
                {
                    _cachedPawnIoInstalled = true;
                }
                else
                {
                    long drvNow = Stopwatch.GetTimestamp();
                    if (_lastDriverCheckTicks == 0 || (drvNow - _lastDriverCheckTicks) >= Stopwatch.Frequency * 5)
                    {
                        _lastDriverCheckTicks = drvNow;
                        _cachedPawnIoInstalled = PawnIoRapl.IsDriverInstalled();
                    }
                }
                Snapshot.PawnIoInstalled = _cachedPawnIoInstalled;

                // 1. CPU Load, RAM & PCH
                Snapshot.CpuLoadPercent = ReadCpuLoadPercent();
                ReadRamUsage();
                PollMemoryAndChipset();

                // 2. GPU first so CPU Dynamic Boost knows GPU power draw
                PollNvml();


                // 2b. CPU & GPU Fan Speeds (rate-limited >= 1s)
                PollFanSpeeds();

                // 3. CPU Clock & Power (RAPL -> HWiNFO -> Afterburner -> estimate)
                bool wasEstimated = Snapshot.CpuPowerEstimated;
                ReadCpuClockAndPower();
                if (wasEstimated != Snapshot.CpuPowerEstimated)
                    Snapshot.CpuPowerStats = new RunningStats();
                if (Snapshot.CpuPowerAvailable)
                    Snapshot.CpuPowerStats.Record(Snapshot.CpuPowerWatts);

                // 4. CPU Temperature
                float cpuTemp;
                CpuTempSource cpuTempSource;
                bool cpuTempOk = ReadCpuTemperature(out cpuTemp, out cpuTempSource);
                string cpuSub = cpuTempOk ? string.Format("Yük: %{0:0}  •  RAM: {1:0.0}/{2:0.0} GB (%{3:0})",
                    Snapshot.CpuLoadPercent, Snapshot.RamUsedGb, Snapshot.RamTotalGb, Snapshot.RamPercent) : null;
                CpuTempSourceGate.Apply(Snapshot, _cpuTempSourceGate, cpuTempOk, cpuTemp, cpuTempSource, cpuSub,
                    Stopwatch.GetTimestamp(), Stopwatch.Frequency);

                // 5. SSD / NVMe Temperatures (poll at most once every 10 seconds to keep main loop <1ms)
                long nowTicks = Stopwatch.GetTimestamp();
                if (_lastDrivePollTicks == 0 || (nowTicks - _lastDrivePollTicks) >= Stopwatch.Frequency * 10)
                {
                    _lastDrivePollTicks = nowTicks;
                    PollDrives();
                }
            }
        }

        public void ResetMinMax()
        {
            Snapshot.Cpu.ResetMinMax();
            Snapshot.Gpu.ResetMinMax();
            if (Snapshot.CpuPowerStats != null) Snapshot.CpuPowerStats.Reset(Snapshot.CpuPowerAvailable);
            if (Snapshot.GpuPowerStats != null) Snapshot.GpuPowerStats.Reset(Snapshot.GpuPowerAvailable);
            for (int i = 0; i < Snapshot.Drives.Count; i++)
                Snapshot.Drives[i].ResetMinMax();
        }

        private void DetectRamSpec()
        {
            string detectedType = null;
            int detectedSpeed = 0;
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT SMBIOSMemoryType, MemoryType, ConfiguredClockSpeed, Speed FROM Win32_PhysicalMemory"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            _installedDimms++;
                            int smbios = 0;
                            int memType = 0;
                            int cfgSpd = 0;
                            int spd = 0;
                            try { smbios = Convert.ToInt32(obj["SMBIOSMemoryType"]); } catch { }
                            try { memType = Convert.ToInt32(obj["MemoryType"]); } catch { }
                            try { cfgSpd = Convert.ToInt32(obj["ConfiguredClockSpeed"]); } catch { }
                            try { spd = Convert.ToInt32(obj["Speed"]); } catch { }

                            int effSpd = (cfgSpd >= 400 && cfgSpd <= 16000) ? cfgSpd : ((spd >= 400 && spd <= 16000) ? spd : 0);
                            if (effSpd > detectedSpeed) detectedSpeed = effSpd;

                            string t = MapSmbiosRamType(smbios);
                            if (string.IsNullOrEmpty(t)) t = MapSmbiosRamType(memType);
                            if (!string.IsNullOrEmpty(t)) detectedType = t;
                        }
                    }
                }
            }
            catch { }

            Snapshot.RamType = detectedType ?? "";
            Snapshot.RamSpeedMhz = detectedSpeed;
            if (!string.IsNullOrEmpty(detectedType) && detectedSpeed > 0)
                Snapshot.RamSpecLabel = detectedType + " · " + detectedSpeed + " MT/s";
            else if (detectedSpeed > 0)
                Snapshot.RamSpecLabel = detectedSpeed + " MT/s";
            else if (!string.IsNullOrEmpty(detectedType))
                Snapshot.RamSpecLabel = detectedType + " · PCH";
            else
                Snapshot.RamSpecLabel = "RAM · PCH";
        }

        private static string MapSmbiosRamType(int code)
        {
            switch (code)
            {
                case 20: return "DDR";
                case 21: return "DDR2";
                case 24: return "DDR3";
                case 26: return "DDR4";
                case 27: return "LPDDR";
                case 28: return "LPDDR2";
                case 29: return "LPDDR3";
                case 30: return "LPDDR4";
                case 34: return "DDR5";
                case 35: return "LPDDR5";
                default: return null;
            }
        }

        public void OnSystemResume()
        {
            _resumePending = true;
        }

        private void ApplySystemResumeLocked()
        {
            _nvmlFanUnsupported = false;
            _nvmlFanFailStreak = 0;
            _nvmlMemV2Unsupported = false;
            _nvmlGpuSleeping = false;
            _wakeTrace = new WakeTrace();
            _gpuPowerHistCount = 0;
            _gpuPowerHistIdx = 0;
            _smoothedGpuWatts = -1f;
            _lastFanPollTicks = 0;
            _lastMemoryThermalTicks = _retrySharedThermalTicks = 0;
            CloseThermalCounters();
            _thermalCounterTried = false;
            InitThermalCounter();
            _lastDrivePollTicks = 0;
            foreach (var drive in _driveList) drive.NextHealth = 0;
            _lastAcpiTempTicks = 0;
            _acpiTempFailUntilTicks = 0;
            _lastGpuCounterRefreshTicks = 0;
            _lastNvmlReinitTicks = 0;
            _gpuPoll.Reset();
            LocateNvidiaNode();
            // Suspend is a D3 the poll never saw: the first D0 read after resume arms like a wake edge.
            if (DevicePower() == 0) _wakeSettle.Arm(Stopwatch.GetTimestamp(), false);
            else _wakeSettle.ObservePower(4, Stopwatch.GetTimestamp());
            if (_nvApiFan != null) _nvApiFan.ResetOnResume();
            _helperOnce |= NvidiaAsk.Resumed;
            if (_helper != null) { _helper.DiscardPending(false); _helper.OnSignal(); }
            if (_intelIgcl != null) _intelIgcl.ResetOnResume();
            if (_pawnIo != null) _pawnIo.ResetEnergyBaseline();
            if (_superIoFan != null) _superIoFan.ResetRateLimit();
            if (_laptopEcFan != null) _laptopEcFan.ResetRateLimit();
            if (_universalFan != null) _universalFan.ResetRateLimit();
            if (_asusFanReader != null) _asusFanReader.ResetRateLimit();
            if (_pchTempReader != null) _pchTempReader.ResetRateLimit();
            if (_ramTempReader != null) _ramTempReader.ResetRateLimit();
        }

        public float GetPrimaryTemperature(TrayDisplayMode mode, out string label)
        {
            bool cpuOk = Snapshot.Cpu.Available;
            bool gpuOk = Snapshot.Gpu.Available;

            if (mode == TrayDisplayMode.Cpu && cpuOk)
            {
                label = "CPU";
                return Snapshot.Cpu.CurrentC;
            }
            if (mode == TrayDisplayMode.Gpu && gpuOk)
            {
                label = "GPU";
                return Snapshot.Gpu.CurrentC;
            }

            // Highest mode (or fallback)
            float best = -1f;
            label = "SYS";
            if (cpuOk && Snapshot.Cpu.CurrentC > best)
            {
                best = Snapshot.Cpu.CurrentC;
                label = "CPU";
            }
            if (gpuOk && Snapshot.Gpu.CurrentC > best)
            {
                best = Snapshot.Gpu.CurrentC;
                label = "GPU";
            }
            for (int i = 0; i < Snapshot.Drives.Count; i++)
            {
                var d = Snapshot.Drives[i];
                if (d.Available && d.CurrentC > best)
                {
                    best = d.CurrentC;
                    label = "SSD";
                }
            }
            return best;
        }

        private static bool CheckIsAdmin()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                {
                    var principal = new WindowsPrincipal(id);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        public void SetDdr5RamWakeMode(Ddr5RamWakeMode mode, string savedDdr5HostId = null)
        {
            lock (_pollDisposeLock)
            {
                if (_disposed || _ramTempReader == null) return;
                _ramTempReader.SetAllowMr11Page0Reset(PawnIoRamTemp.ResolveMr11Page0Reset(mode, savedDdr5HostId, _wmiVendor, _wmiModel, Snapshot != null ? Snapshot.RamType : ""));
            }
        }

        private ReportState _report;

        internal static string SelectGpuDiag(string gpuName, string amdStatus, string intelStatus)
        {
            string g = gpuName ?? "";
            bool isAmd = g.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                g.IndexOf("Radeon", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isIntel = g.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0;
            bool amdErr = !string.IsNullOrEmpty(amdStatus) && amdStatus != "dll-missing" && amdStatus != "ok";
            bool intelErr = !string.IsNullOrEmpty(intelStatus) && intelStatus != "dll-missing" && intelStatus != "ok";
            if (isAmd && amdErr) return "ADL2=" + amdStatus;
            if (isIntel && intelErr) return "IGCL=" + intelStatus;
            return null;
        }

        // Never hold the polling lock during user interaction or file I/O.
        internal string CreateHardwareReport()
        {
            string windows = HardwareReport.WindowsVersion();
            // Never hold the sensor lock during an SCM call. Recheck the current readings
            // when formatting, as a retry may have succeeded while the report was opening.
            bool queryService;
            if (!System.Threading.Monitor.TryEnter(_pollDisposeLock, 1500)) return null;
            try
            {
                if (_disposed) return null;
                queryService = HardwareReport.NeedsPawnStatus(Snapshot, _ramTempReader.Status, _pchTempReader.Status);
            }
            finally { System.Threading.Monitor.Exit(_pollDisposeLock); }
            PawnService service = queryService ? PawnService.Read() : new PawnService();
            if (!System.Threading.Monitor.TryEnter(_pollDisposeLock, 1500)) return null;
            try
            {
                if (_disposed) return null;
                ReportState info = _report;
                info.Service = service;
                info.Modules = _installedDimms;
                info.Slots = _ramTempReader.DetectedSensorCount;
                info.Smbus = _ramTempReader.Status;
                info.SmbusDetail = _ramTempReader.StickyWriteError ?? _ramTempReader.ScanDetail;
                info.Pch = _pchTempReader.Status;
                if (_pawnIo != null) info.RaplStatus = _pawnIo.Status;
                info.GpuDiag = SelectGpuDiag(
                    Snapshot.Gpu == null ? null : Snapshot.Gpu.Name,
                    _amdAdl != null && !_amdAdl.IsActive ? _amdAdl.Status : null,
                    _intelIgcl != null && !_intelIgcl.IsActive ? _intelIgcl.Status : null);
                info.Asus = _asusFanReader.IsAvailable;
                if (_universalFan != null) info.LenovoStatus = _universalFan.LenovoStatus;
                if (_laptopEcFan != null) info.MsiStatus = _laptopEcFan.MsiStatus;
                if (_superIoFan != null && _superIoFan.IsActive && !string.IsNullOrEmpty(_superIoFan.DetectedChipName))
                    info.SuperIoChip = _superIoFan.DetectedChipName;
                // A deferred dGPU still has NVML as its selected source; it starts once the GPU is in D0.
                if (_nvmlInitialized || _nvmlWasActive || _nvidiaDeferred) info.Sources = ReportGpu.NVML;
                return HardwareReport.Format(Snapshot, info, windows);
            }
            finally { System.Threading.Monitor.Exit(_pollDisposeLock); }
        }

        private void DetectDeviceName()
        {
            string csVendor = "";
            string rawCsVendor = "";
            string csModel = "";
            int pcType = 0;
            string bbVendor = "";
            string rawBbVendor = "";
            string bbProduct = "";

            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT Manufacturer, Model, PCSystemType FROM Win32_ComputerSystem"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            rawCsVendor = (obj["Manufacturer"] ?? "").ToString().Trim();
                            csVendor = CleanVendorName(rawCsVendor);
                            csModel = (obj["Model"] ?? "").ToString().Trim();
                            try { pcType = Convert.ToInt32(obj["PCSystemType"]); } catch { }
                            break;
                        }
                    }
                }
            }
            catch { }

            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            rawBbVendor = (obj["Manufacturer"] ?? "").ToString().Trim();
                            bbVendor = CleanVendorName(rawBbVendor);
                            bbProduct = (obj["Product"] ?? "").ToString().Trim();
                            break;
                        }
                    }
                }
            }
            catch { }

            _isDesktop = (pcType == 1 || pcType == 3 || pcType == 6);
            _isMobile = pcType == 2;
            _boardVendor = bbVendor ?? "";
            _wmiVendor = !string.IsNullOrEmpty(rawCsVendor) ? rawCsVendor : rawBbVendor;
            _wmiModel = !IsPlaceholderHardwareString(csModel) ? CleanDuplicatedModelSuffix(csModel) : "";

            string chosen = "";
            bool hasModel = true;
            if (!IsPlaceholderHardwareString(csModel))
            {
                string cleanModel = CleanDuplicatedModelSuffix(csModel);
                if (!string.IsNullOrEmpty(csVendor) &&
                    cleanModel.IndexOf(csVendor, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    chosen = csVendor + " " + cleanModel;
                }
                else
                {
                    chosen = cleanModel;
                }
            }
            else if (!IsPlaceholderHardwareString(bbProduct))
            {
                string cleanBoard = CleanDuplicatedModelSuffix(bbProduct);
                if (!string.IsNullOrEmpty(bbVendor) &&
                    cleanBoard.IndexOf(bbVendor, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    chosen = bbVendor + " " + cleanBoard;
                }
                else
                {
                    chosen = cleanBoard;
                }
                if (pcType == 0) _isDesktop = true;
            }
            else
            {
                // This fallback is local UI only, never include it in exports.
                hasModel = false;
                chosen = Environment.MachineName;
            }

            while (chosen.Contains("  ")) chosen = chosen.Replace("  ", " ");
            _deviceName = chosen.Trim();
            if (string.IsNullOrEmpty(_deviceName)) _deviceName = "PC";

            if (hasModel) _report.Model = _deviceName;
            _deviceShortName = FormatShortDeviceName(_deviceName);
        }

        private static string CleanVendorName(string v)
        {
            if (string.IsNullOrEmpty(v)) return "";
            string s = v.Trim();
            if (s.IndexOf("ASUSTeK", StringComparison.OrdinalIgnoreCase) >= 0) return "ASUS";
            if (s.IndexOf("Micro-Star", StringComparison.OrdinalIgnoreCase) >= 0) return "MSI";
            if (s.IndexOf("Gigabyte", StringComparison.OrdinalIgnoreCase) >= 0) return "Gigabyte";
            if (s.IndexOf("ASRock", StringComparison.OrdinalIgnoreCase) >= 0) return "ASRock";
            if (s.IndexOf("Hewlett-Packard", StringComparison.OrdinalIgnoreCase) >= 0) return "HP";
            if (s.IndexOf("Dell", StringComparison.OrdinalIgnoreCase) >= 0) return "Dell";
            if (s.IndexOf("LENOVO", StringComparison.OrdinalIgnoreCase) >= 0) return "Lenovo";
            if (s.IndexOf("Acer", StringComparison.OrdinalIgnoreCase) >= 0) return "Acer";
            if (IsPlaceholderHardwareString(s)) return "";
            return s;
        }

        private static bool IsPlaceholderHardwareString(string s)
        {
            if (string.IsNullOrEmpty(s)) return true;
            string t = s.Trim();
            if (t.Length == 0) return true;
            return t.IndexOf("System Product Name", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   t.IndexOf("System Manufacturer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   t.IndexOf("To be filled", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   t.IndexOf("Default string", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   t.IndexOf("All Series", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   t.Equals("None", StringComparison.OrdinalIgnoreCase) ||
                   t.Equals("O.E.M.", StringComparison.OrdinalIgnoreCase);
        }

        private static string CleanDuplicatedModelSuffix(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            int us = s.IndexOf('_');
            if (us > 3 && us < s.Length - 1)
            {
                string left = s.Substring(0, us).Trim();
                string right = s.Substring(us + 1).Trim();
                if (left.EndsWith(right, StringComparison.OrdinalIgnoreCase))
                    return left;
            }
            return s.Trim();
        }

        private static string FormatShortDeviceName(string full)
        {
            if (string.IsNullOrEmpty(full)) return "PC";
            string s = full.Trim();
            if (s.Length <= 36) return s;
            int lastSpace = s.LastIndexOf(' ');
            if (lastSpace > 14 && lastSpace <= 36)
                return s.Substring(0, lastSpace).Trim();
            return s.Substring(0, 36).Trim();
        }

        public static string FormatShortCpuName(string full)
        {
            if (string.IsNullOrEmpty(full)) return "CPU";
            string s = full.Replace("(R)", "").Replace("(TM)", "").Replace("CPU", "").Trim();
            string[] prefixes = { "14th Gen ", "13th Gen ", "12th Gen ", "11th Gen ", "10th Gen ", "Intel Core ", "Intel ", "AMD " };
            for (int i = 0; i < prefixes.Length; i++)
            {
                int idx = s.IndexOf(prefixes[i], StringComparison.OrdinalIgnoreCase);
                if (idx >= 0) s = s.Remove(idx, prefixes[i].Length);
            }
            string[] suffixes =
            {
                "32-Core Processor", "24-Core Processor", "16-Core Processor",
                "12-Core Processor", "8-Core Processor", "6-Core Processor", "4-Core Processor",
                "with Radeon Vega Mobile Gfx", "with Radeon 780M Graphics", "with Radeon 680M Graphics",
                "with Radeon Graphics", "Processor"
            };
            for (int i = 0; i < suffixes.Length; i++)
            {
                int idx = s.IndexOf(suffixes[i], StringComparison.OrdinalIgnoreCase);
                if (idx >= 0) s = s.Remove(idx, suffixes[i].Length);
            }
            int at = s.IndexOf('@');
            if (at > 0) s = s.Substring(0, at);
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            s = s.Trim();
            if (s.Length == 0) return "CPU";
            return s.Length > 18 ? s.Substring(0, 18).Trim() : s;
        }

        public static string FormatShortGpuName(string full)
        {
            if (string.IsNullOrEmpty(full)) return "GPU";
            string s = full.Replace("(R)", "").Replace("(TM)", "").Trim();
            string[] strip = { "NVIDIA ", "GeForce ", "AMD ", "Radeon ", "Laptop GPU" };
            for (int i = 0; i < strip.Length; i++)
            {
                int idx = s.IndexOf(strip[i], StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string candidate = s.Remove(idx, strip[i].Length).Trim();
                    if (candidate.Length >= 4) s = candidate;
                }
            }
            int gfxIdx = s.IndexOf("Graphics", StringComparison.OrdinalIgnoreCase);
            if (gfxIdx > 0)
            {
                string before = s.Substring(0, gfxIdx).Trim();
                if (before.Length >= 5 &&
                    (before.IndexOf("UHD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     before.IndexOf("Iris", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     before.IndexOf("HD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     before.IndexOf("Arc", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    s = before;
                }
            }
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            s = s.Trim();
            if (s.Length == 0) return "GPU";
            return s.Length > 16 ? s.Substring(0, 16).Trim() : s;
        }

        private void DetectCpuName()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("ProcessorNameString");
                        if (val != null)
                        {
                            string raw = val.ToString().Trim();
                            raw = raw.Replace("(R)", "").Replace("(TM)", "").Replace("CPU ", "");
                            int atIdx = raw.IndexOf('@');
                            if (atIdx > 0) raw = raw.Substring(0, atIdx).Trim();
                            while (raw.Contains("  ")) raw = raw.Replace("  ", " ");
                            if (raw.Length > 0) _cpuName = raw;
                        }
                        object mhzVal = key.GetValue("~MHz");
                        if (mhzVal != null)
                        {
                            int mhz;
                            if (int.TryParse(mhzVal.ToString(), out mhz) && mhz > 500 && mhz < 8000)
                                _cpuBaseMhz = mhz;
                        }
                    }
                }
            }
            catch
            {
                // Keep default
            }
        }

        private void DetectCpuTdpProfile()
        {
            CpuTdpProfile(_cpuName, _isMobile, out _cpuTdpWatts, out _cpuIdleWatts);
        }

        // Watts for the load model when no measured CPU power exists. isMobile: PCSystemType reports a laptop.
        internal static void CpuTdpProfile(string cpuName, bool isMobile, out float tdpWatts, out float idleWatts)
        {
            float _cpuTdpWatts, _cpuIdleWatts;
            string up = (cpuName ?? "").ToUpperInvariant();
            // Extract actual CPU model token (e.g. "I5-11400H", "I9-13900K", "7700X", "7840HS", "258V")
            // so words like "11TH", "12TH", "13TH", "14TH", "WITH", or "8-CORE PROCESSOR" never trigger false matches.
            string[] tokens = up.Split(new[] { ' ', '\t', '(', ')' }, StringSplitOptions.RemoveEmptyEntries);
            bool tokHx = false, tokHs = false, tokH = false, tokP = false, tokU = false, tokV = false;
            bool tokK = false, tokX3d = false, tokX = false, tokY = false, tokLow = false;
            for (int i = 0; i < tokens.Length; i++)
            {
                string tk = tokens[i];
                // Ryzen AI names put the class in a token of its own: "Ryzen AI 9 HX 370".
                if (tk == "HX") { tokHx = true; continue; }
                if (tk == "HS") { tokHs = true; continue; }
                if (tk.EndsWith("TH") || tk.EndsWith("-CORE") || tk == "CORE" || tk == "GEN" || tk == "WITH")
                    continue;
                bool hasDigit = false;
                for (int c = 0; c < tk.Length; c++)
                {
                    if (tk[c] >= '0' && tk[c] <= '9') { hasDigit = true; break; }
                }
                if (!hasDigit) continue;
                // Core m (m3-7Y30, m3-8100Y) and the N/J low-power families (N100, i3-N305, N4020, J4125).
                if (tk.StartsWith("M3-") || tk.StartsWith("M5-") || tk.StartsWith("M7-")) { tokY = true; continue; }
                if (LowPowerFamilyToken(tk)) { tokLow = true; continue; }

                if (tk.EndsWith("HX")) tokHx = true;
                else if (tk.EndsWith("HS")) tokHs = true;
                else if (tk.EndsWith("HK") || tk.EndsWith("HQ") || tk.EndsWith("MQ") || tk.EndsWith("H")) tokH = true;
                else if (tk.EndsWith("Y")) tokY = true;
                else if (tk.EndsWith("P")) tokP = true;
                else if (tk.EndsWith("U") || tk.EndsWith("G7") || tk.EndsWith("G4") || tk.EndsWith("G1")) tokU = true;
                else if (tk.EndsWith("V")) tokV = true;
                else if (tk.EndsWith("X3D")) tokX3d = true;
                else if (tk.EndsWith("KF") || tk.EndsWith("KS") || tk.EndsWith("K")) tokK = true;
                else if (tk.EndsWith("X")) tokX = true;
            }

            if (tokHx)
            {
                _cpuTdpWatts = 55f; _cpuIdleWatts = 5.0f;
            }
            else if (tokHs || tokH)
            {
                _cpuTdpWatts = 45f; _cpuIdleWatts = 3.8f;
            }
            else if (tokY)
            {
                _cpuTdpWatts = 7f; _cpuIdleWatts = 2.0f;
            }
            else if (tokLow || up.Contains("ATOM") || (up.Contains("PENTIUM") && up.Contains("SILVER")))
            {
                _cpuTdpWatts = 10f; _cpuIdleWatts = 2.0f;
            }
            else if (up.Contains("RYZEN AI MAX"))
            {
                // Strix Halo: 55 W default (45-120 W configurable).
                _cpuTdpWatts = 55f; _cpuIdleWatts = 5.0f;
            }
            else if (up.Contains("RYZEN AI"))
            {
                // Ryzen AI 300 without HX/HS: 28 W default (15-54 W configurable).
                _cpuTdpWatts = 28f; _cpuIdleWatts = 4.5f;
            }
            else if (tokP)
            {
                _cpuTdpWatts = 28f; _cpuIdleWatts = 4.5f;
            }
            else if (tokU)
            {
                _cpuTdpWatts = 15f; _cpuIdleWatts = 3.5f;
            }
            else if (up.Contains("ULTRA") && tokV)
            {
                _cpuTdpWatts = 17f; _cpuIdleWatts = 3.2f;
            }
            else if ((up.Contains("CELERON") || up.Contains("PENTIUM")) && (isMobile || HasPlainModelNumber(tokens)))
            {
                _cpuTdpWatts = 15f; _cpuIdleWatts = 3.5f;
            }
            else if (up.Contains("RYZEN 9") || up.Contains("I9-") || up.Contains("ULTRA 9"))
            {
                _cpuTdpWatts = 150f; _cpuIdleWatts = 18f;
            }
            else if (tokK || tokX3d || tokX)
            {
                _cpuTdpWatts = 115f; _cpuIdleWatts = 14f;
            }
            else
            {
                _cpuTdpWatts = 65f; _cpuIdleWatts = 9f;
            }
            // A laptop never runs a desktop power class, whatever its CPU name says: fall back to H class.
            if (isMobile && _cpuTdpWatts > 55f)
            {
                _cpuTdpWatts = 45f; _cpuIdleWatts = 3.8f;
            }
            tdpWatts = _cpuTdpWatts; idleWatts = _cpuIdleWatts;
        }

        // Mobile Celeron/Pentium carry an all-digit model of 4+ digits (7505, 7305, 6405U is caught as U);
        // desktop ones always have a G/J/N prefix (G6900, G7400).
        private static bool HasPlainModelNumber(string[] tokens)
        {
            for (int i = 0; i < tokens.Length; i++)
            {
                string tk = tokens[i];
                if (tk.Length < 4) continue;
                bool digits = true;
                for (int c = 0; c < tk.Length && digits; c++) digits = tk[c] >= '0' && tk[c] <= '9';
                if (digits) return true;
            }
            return false;
        }

        private static bool LowPowerFamilyToken(string tk)
        {
            int at = tk.StartsWith("N") || tk.StartsWith("J") ? 0 : -1;
            if (at < 0)
            {
                int dash = tk.IndexOf("-N", StringComparison.Ordinal);
                if (dash >= 0) at = dash + 1;
            }
            return at >= 0 && at + 1 < tk.Length && tk[at + 1] >= '0' && tk[at + 1] <= '9';
        }

        private void InitCpuPerfCounter()
        {
            PerformanceCounter pc = null;
            try
            {
                // English PDH counter name works on all Windows locales (gives real Turbo Boost %, e.g. 135%)
                pc = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", true);
                pc.NextValue();
                _cpuPerfCounter = pc;
            }
            catch
            {
                if (pc != null) { try { pc.Dispose(); } catch { } }
                _cpuPerfCounter = null;
            }
        }

        internal static bool IsHwInfoLimitOrNonReadingLabel(string label)
        {
            if (string.IsNullOrEmpty(label)) return true;
            return label.IndexOf("Limit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("Target", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("Threshold", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("Throttle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("Distance", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("Critical", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("Warning", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("Shutdown", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("Offset", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("Margin", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static bool IsHwInfoCpuPowerLabel(string label)
        {
            if (IsHwInfoLimitOrNonReadingLabel(label)) return false;
            // Reject GPU / memory / battery / board power labels (e.g. "GPU PPT")
            if (label.IndexOf("GPU", StringComparison.OrdinalIgnoreCase) >= 0 ||
                label.IndexOf("VRAM", StringComparison.OrdinalIgnoreCase) >= 0 ||
                label.IndexOf("DRAM", StringComparison.OrdinalIgnoreCase) >= 0 ||
                label.IndexOf("DIMM", StringComparison.OrdinalIgnoreCase) >= 0 ||
                label.IndexOf("DDR", StringComparison.OrdinalIgnoreCase) >= 0 ||
                label.IndexOf("Battery", StringComparison.OrdinalIgnoreCase) >= 0 ||
                label.IndexOf("Charge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                label.IndexOf("PCIe", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;

            return label.IndexOf("CPU Package Power", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("CPU Package", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("Package Power", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("CPU PPT", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.Equals("PPT", StringComparison.OrdinalIgnoreCase);
        }

        private static readonly DateTime UnixEpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        internal static bool IsHwInfoFresh(long pollTimeUnixSec, long nowUnixSec)
        {
            // Accept 0 for synthetic/legacy tables without a timestamp; reject frozen HWiNFO (>15s stale or >60s future skew).
            if (pollTimeUnixSec <= 0) return true;
            long age = nowUnixSec - pollTimeUnixSec;
            return age >= -60 && age <= 15;
        }

        private static bool IsHwInfoHeaderValid(MemoryMappedViewAccessor acc)
        {
            if (acc == null || acc.Capacity < 44 || acc.ReadUInt32(0) != 0x53695748) return false;
            long pollTime = acc.ReadInt64(12);
            long nowSec = (long)(DateTime.UtcNow - UnixEpochUtc).TotalSeconds;
            return IsHwInfoFresh(pollTime, nowSec);
        }

        private bool TryReadHwInfoCpuPower(out float watts)
        {
            watts = 0f;
            // Probe HWiNFO shared memory only if available (read-only, zero lock/driver interference)
            long now = Stopwatch.GetTimestamp();
            if (_lastHwInfoProbeTicks != 0 && (now - _lastHwInfoProbeTicks) < Stopwatch.Frequency * 3)
            {
                // Throttle failed probes to once every 3s
                return false;
            }

            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read))
                using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    if (!IsHwInfoHeaderValid(acc)) // "HWiS" + fresh poll_time
                    {
                        _lastHwInfoProbeTicks = now;
                        return false;
                    }

                    uint offReadings = acc.ReadUInt32(32);
                    uint szReading = acc.ReadUInt32(36);
                    uint numReadings = acc.ReadUInt32(40);
                    if (!FitsHwInfo(acc.Capacity, offReadings, szReading, numReadings))
                    {
                        _lastHwInfoProbeTicks = now;
                        return false;
                    }

                    for (uint i = 0; i < numReadings; i++)
                    {
                        long baseOff = offReadings + (long)i * szReading;
                        int type = acc.ReadInt32(baseOff); // 5 = SENSOR_TYPE_POWER
                        if (type != 5) continue;

                        acc.ReadArray(baseOff + 12, _hwInfoNameBuf, 0, 128);
                        int len = Array.IndexOf<byte>(_hwInfoNameBuf, 0);
                        if (len < 0) len = 128;
                        string label = Encoding.ASCII.GetString(_hwInfoNameBuf, 0, len);

                        if (IsHwInfoCpuPowerLabel(label))
                        {
                            double val = acc.ReadDouble(baseOff + 284);
                            if (val > 0.5 && val < 500.0)
                            {
                                _lastHwInfoProbeTicks = 0; // Active! Keep reading every tick
                                watts = (float)val;
                                return true;
                            }
                        }
                    }
                }
            }
            catch
            {
                // HWiNFO not running or Shared Memory disabled
            }

            _lastHwInfoProbeTicks = now;
            return false;
        }

        private bool TryReadAfterburnerCpuPower(out float watts)
        {
            watts = 0f;
            long now = Stopwatch.GetTimestamp();
            if (_lastAfterburnerProbeTicks != 0 && (now - _lastAfterburnerProbeTicks) < Stopwatch.Frequency * 3)
                return false;

            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting("MAHMSharedMemory", MemoryMappedFileRights.Read))
                using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    uint sig = acc.Capacity >= 4 ? acc.ReadUInt32(0) : 0u;
                    if (acc.Capacity < 24 || sig != 0x4D41484D) // "MAHM"
                    {
                        _lastAfterburnerProbeTicks = now;
                        return false;
                    }

                    uint headerSize = acc.ReadUInt32(8);
                    uint entryCount = acc.ReadUInt32(12);
                    uint entrySize = acc.ReadUInt32(16);
                    if (!FitsAfterburner(acc.Capacity, headerSize, entrySize, entryCount))
                    {
                        _lastAfterburnerProbeTicks = now;
                        return false;
                    }

                    for (uint i = 0; i < entryCount; i++)
                    {
                        long baseOff = headerSize + (long)i * entrySize;
                        acc.ReadArray(baseOff, _mahmNameBuf, 0, 260);
                        int len = Array.IndexOf<byte>(_mahmNameBuf, 0);
                        if (len < 0) len = 260;
                        string name = Encoding.ASCII.GetString(_mahmNameBuf, 0, len);

                        if (name.Equals("CPU power", StringComparison.OrdinalIgnoreCase) ||
                            name.IndexOf("CPU package power", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            // MAHM_SHARED_MEMORY_ENTRY: 5 x char[260] = 1300 bytes, followed by float data @ +1300
                            float val = acc.ReadSingle(baseOff + 1300);
                            if (!float.IsNaN(val) && !float.IsInfinity(val) && val > 0.5f && val < 500f)
                            {
                                _lastAfterburnerProbeTicks = 0; // Active! Keep reading every tick
                                watts = val;
                                return true;
                            }
                        }
                    }
                }
            }
            catch
            {
                // MSI Afterburner not running
            }

            _lastAfterburnerProbeTicks = now;
            return false;
        }

        // The fallback runs on the sensor thread, under _pollDisposeLock.
        // Reuse the blittable output instead of allocating and boxing a struct per core.
        private PROCESSOR_POWER_INFORMATION[] _processorPower;
        private static readonly int ProcessorPowerSize = Marshal.SizeOf(typeof(PROCESSOR_POWER_INFORMATION));

        private bool TryReadNtPowerMhz(out int mhz)
        {
            mhz = 0;
            try
            {
                int count = Math.Max(1, Environment.ProcessorCount);
                if (_processorPower == null || _processorPower.Length != count)
                    _processorPower = new PROCESSOR_POWER_INFORMATION[count];
                if (CallNtPowerInformation(11, IntPtr.Zero, 0, _processorPower,
                        checked((uint)(count * ProcessorPowerSize))) != 0)
                    return false;

                for (int i = 0; i < count; i++)
                {
                    uint current = _processorPower[i].CurrentMhz;
                    if (current > 200 && current < 8000 && current > mhz)
                        mhz = (int)current;
                }
                return mhz > 0;
            }
            catch { return false; }
        }

        private void ReadCpuClockAndPower()
        {
            // Always read live Turbo Boost % (% Processor Performance) for exact real-time CPU Clock MHz
            double perfRatio = 1.0;
            bool hasPerf = false;
            if (_cpuPerfCounter != null)
            {
                try
                {
                    float perfPct = _cpuPerfCounter.NextValue();
                    if (perfPct > 10f && perfPct < 600f)
                    {
                        perfRatio = perfPct / 100.0;
                        hasPerf = true;
                    }
                }
                catch
                {
                    perfRatio = 1.0;
                }
            }

            if (hasPerf && _cpuBaseMhz > 0)
            {
                int calcMhz = (int)Math.Round(_cpuBaseMhz * perfRatio);
                if (calcMhz >= 200 && calcMhz <= 9000)
                {
                    Snapshot.CpuClockMhz = calcMhz;
                    Snapshot.CpuClockAvailable = true;
                }
            }
            else
            {
                int ntMhz;
                if (TryReadNtPowerMhz(out ntMhz))
                {
                    Snapshot.CpuClockMhz = ntMhz;
                    Snapshot.CpuClockAvailable = true;
                    if (_cpuBaseMhz > 0)
                        perfRatio = (double)ntMhz / _cpuBaseMhz;
                }
                else if (_cpuBaseMhz > 0)
                {
                    Snapshot.CpuClockMhz = _cpuBaseMhz;
                    Snapshot.CpuClockAvailable = true;
                }
            }

            Snapshot.CpuPowerFromPawnIo = false;
            // 1. Exact hardware RAPL via PawnIO (Intel MSR 0x611 / AMD MSR 0xC001029B)
            float hwWatts;
            if (_pawnIo != null && _pawnIo.TryReadPackageWatts(out hwWatts))
            {
                Snapshot.CpuPowerFromPawnIo = true;
                Snapshot.CpuPowerWatts = hwWatts;
                Snapshot.CpuPowerAvailable = true;
                Snapshot.CpuPowerEstimated = false;
                return;
            }

            // 2. Exact hardware RAPL from HWiNFO64 Shared Memory (if enabled in HWiNFO)
            if (TryReadHwInfoCpuPower(out hwWatts))
            {
                _report.CpuSource = "HWiNFO";
                Snapshot.CpuPowerWatts = hwWatts;
                Snapshot.CpuPowerAvailable = true;
                Snapshot.CpuPowerEstimated = false;
                return;
            }

            // 3. Exact hardware RAPL from MSI Afterburner Shared Memory (if Afterburner is open)
            if (TryReadAfterburnerCpuPower(out hwWatts))
            {
                _report.CpuSource = "Afterburner";
                Snapshot.CpuPowerWatts = hwWatts;
                Snapshot.CpuPowerAvailable = true;
                Snapshot.CpuPowerEstimated = false;
                return;
            }

            // Windows Power Meter may report whole-system power, not CPU package power.
            // 4. Standalone calibrated Turbo % + GPU Dynamic Boost model (zero Ring-0 driver required)
            double loadNorm = Math.Max(0.0, Math.Min(1.0, _rawCpuLoad / 100.0));
            double idleW = _cpuIdleWatts * (0.75 + 0.25 * Math.Min(perfRatio, 1.30));
            double perfScale = Math.Max(0.45, Math.Min(1.45, perfRatio / 1.25));

            double gpuShareFactor = 1.0;
            if (!_isDesktop && _cpuTdpWatts <= 55f && Snapshot.GpuPowerAvailable && Snapshot.GpuPowerWatts >= 45f)
            {
                double t = Math.Min(1.0, (Snapshot.GpuPowerWatts - 45.0) / 40.0);
                gpuShareFactor = 1.0 - 0.18 * t;
            }

            double dynamicW = _cpuTdpWatts * loadNorm * perfScale * gpuShareFactor;
            double maxCap = _cpuTdpWatts * 1.85;
            float rawWatts = (float)Math.Min(maxCap, idleW + dynamicW);

            if (_smoothedCpuWatts < 0f)
                _smoothedCpuWatts = rawWatts;
            else
                _smoothedCpuWatts = _smoothedCpuWatts * 0.65f + rawWatts * 0.35f;

            Snapshot.CpuPowerWatts = _smoothedCpuWatts;
            Snapshot.CpuPowerAvailable = true;
            Snapshot.CpuPowerEstimated = true;
        }

        private void InitThermalCounter()
        {
            if (_thermalCounterTried) return;
            _thermalCounterTried = true;
            try
            {
                var cat = new PerformanceCounterCategory("Thermal Zone Information");
                string[] instances = cat.GetInstanceNames();
                if (instances != null && instances.Length > 0)
                {
                    // Probe all thermal zones and pick the hottest realistic zone (avoids stuck 27.8C dummy TZ00)
                    string chosen = null;
                    float bestScore = -1f;
                    for (int i = 0; i < instances.Length; i++)
                    {
                        try
                        {
                            string kind = ZoneKind(instances[i]);
                            if (kind != null)
                            {
                                var zone = new PerformanceCounter("Thermal Zone Information", "Temperature", instances[i], true);
                                (kind == "RAM" ? _ramZones : _pchZones).Add(zone);
                                continue;
                            }
                            using (var probe = new PerformanceCounter("Thermal Zone Information", "Temperature", instances[i], true))
                            {
                                float k = probe.NextValue();
                                if (k > 200f && k < 420f)
                                {
                                    float c = k - 273.15f;
                                    // Penalize classic static ACPI dummy values (~27.8C) so real CPU zone wins
                                    bool looksDummy = Math.Abs(c - 27.85f) < 0.35f;
                                    string up = instances[i].ToUpperInvariant();
                                    float bonus = (up.Contains("CPU") || up.Contains("THRM")) ? 8f : 0f;
                                    float score = (looksDummy ? (c - 30f) : c) + bonus;
                                    if (c >= 15f && c <= 115f && score > bestScore)
                                    {
                                        bestScore = score;
                                        chosen = instances[i];
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                    if (chosen == null) return;
                    PerformanceCounter tc = null;
                    try
                    {
                        tc = new PerformanceCounter("Thermal Zone Information", "Temperature", chosen, true);
                        tc.NextValue();
                        _thermalCounter = tc;
                    }
                    catch
                    {
                        if (tc != null) { try { tc.Dispose(); } catch { } }
                        _thermalCounter = null;
                    }
                }
            }
            catch
            {
                _thermalCounter = null;
            }
        }

        private bool ReadCpuTemperature(out float tempC, out CpuTempSource source)
        {
            tempC = 0f;
            source = CpuTempSource.None;

            // Priority 1: Direct Intel Package Digital Thermal Sensor via PawnIO MSR 0x1B1
            if (_pawnIo != null && _pawnIo.TryReadIntelPackageTempC(out tempC))
            {
                source = CpuTempSource.IntelPackage;
                return true;
            }

            // Priority 2: Direct AMD Ryzen Package Temperature via PawnIO SMN 0x00059800
            if (_pawnIo != null && _pawnIo.TryReadAmdPackageTempC(out tempC))
            {
                source = CpuTempSource.AmdPackage;
                return true;
            }

            // Priority 3: Desktop/AMD HWiNFO SM2 or MSI Afterburner Shared Memory
            if (TryReadFallbackCpuTemp(out tempC, out source))
                return true;
            source = CpuTempSource.None;

            // Priority 4: Windows Thermal Zone PerformanceCounter (works without Admin on many systems)
            if (_thermalCounter != null)
            {
                try
                {
                    float kelvin = _thermalCounter.NextValue();
                    if (kelvin > 200f && kelvin < 420f)
                    {
                        float c = kelvin - 273.15f;
                        if (c >= 2f && c <= 135f)
                        {
                            tempC = c;
                            source = CpuTempSource.ThermalZone;
                            return true;
                        }
                    }
                }
                catch
                {
                    // Fall through
                }
            }

            // Admin fallback: MSAcpi_ThermalZoneTemperature (rate-limited to >=1s, 30s backoff on failure)
            if (_isAdmin)
            {
                long now = Stopwatch.GetTimestamp();
                if (_acpiTempFailUntilTicks != 0 && now < _acpiTempFailUntilTicks)
                    return false;

                if (_lastAcpiTempTicks != 0 && (now - _lastAcpiTempTicks) < Stopwatch.Frequency)
                {
                    if (_lastAcpiTempC > 0f)
                    {
                        tempC = _lastAcpiTempC;
                        source = CpuTempSource.AcpiWmi;
                        return true;
                    }
                    return false;
                }

                _lastAcpiTempTicks = now;
                try
                {
                    using (var searcher = new ManagementObjectSearcher(
                        @"root\WMI", "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"))
                    using (var results = searcher.Get())
                    {
                        float maxT = -1f;
                        foreach (ManagementObject obj in results)
                        {
                            using (obj)
                            {
                                if (ZoneKind(Convert.ToString(obj["InstanceName"])) != null) continue;
                                double raw = Convert.ToDouble(obj["CurrentTemperature"]);
                                float c = (float)((raw - 2732.0) / 10.0);
                                if (c > 0f && c < 130f && c > maxT) maxT = c;
                            }
                        }
                        if (maxT > 0f)
                        {
                            _lastAcpiTempC = maxT;
                            tempC = maxT;
                            source = CpuTempSource.AcpiWmi;
                            return true;
                        }
                    }
                    _acpiTempFailUntilTicks = now + Stopwatch.Frequency * 30;
                }
                catch
                {
                    _acpiTempFailUntilTicks = now + Stopwatch.Frequency * 30;
                }
            }

            return false;
        }

        private bool TryReadFallbackCpuTemp(out float tempC, out CpuTempSource source)
        {
            tempC = 0f;
            source = CpuTempSource.None;
            long now = Stopwatch.GetTimestamp();
            if (_lastHwInfoCpuTempProbeTicks != 0 && (now - _lastHwInfoCpuTempProbeTicks) < Stopwatch.Frequency * 3)
                return false;

            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read))
                using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    if (IsHwInfoHeaderValid(acc))
                    {
                        uint offReadings = acc.ReadUInt32(32);
                        uint szReading = acc.ReadUInt32(36);
                        uint numReadings = acc.ReadUInt32(40);
                        if (FitsHwInfo(acc.Capacity, offReadings, szReading, numReadings))
                        {
                            float best = -1f;
                            for (uint i = 0; i < numReadings; i++)
                            {
                                long baseOff = offReadings + (long)i * szReading;
                                if (acc.ReadInt32(baseOff) != 1) continue; // SENSOR_TYPE_TEMP
                                acc.ReadArray(baseOff + 12, _hwInfoNameBuf, 0, 128);
                                int len = Array.IndexOf<byte>(_hwInfoNameBuf, 0);
                                if (len < 0) len = 128;
                                string label = Encoding.ASCII.GetString(_hwInfoNameBuf, 0, len);

                                if (label.IndexOf("GPU", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                                if (label.IndexOf("CPU Package", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    label.IndexOf("Tctl/Tdie", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    label.IndexOf("CPU (Tdie)", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    label.IndexOf("Core Max", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    double val = SharedCelsius(acc, baseOff);
                                    if (val > 5.0 && val < 130.0 && (float)val > best)
                                        best = (float)val;
                                }
                            }
                            if (best > 0f)
                            {
                                _lastHwInfoCpuTempProbeTicks = 0;
                                tempC = best;
                                source = CpuTempSource.HwInfo;
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }

            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting("MAHMSharedMemory", MemoryMappedFileRights.Read))
                using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    if (acc.Capacity >= 24 && acc.ReadUInt32(0) == 0x4D41484D)
                    {
                        uint headerSize = acc.ReadUInt32(8);
                        uint entryCount = acc.ReadUInt32(12);
                        uint entrySize = acc.ReadUInt32(16);
                        if (FitsAfterburner(acc.Capacity, headerSize, entrySize, entryCount))
                        {
                            for (uint i = 0; i < entryCount; i++)
                            {
                                long baseOff = headerSize + (long)i * entrySize;
                                acc.ReadArray(baseOff, _mahmNameBuf, 0, 260);
                                int len = Array.IndexOf<byte>(_mahmNameBuf, 0);
                                if (len < 0) len = 260;
                                string name = Encoding.ASCII.GetString(_mahmNameBuf, 0, len);

                                if (name.Equals("CPU temperature", StringComparison.OrdinalIgnoreCase))
                                {
                                    float val = acc.ReadSingle(baseOff + 1300);
                                    if (!float.IsNaN(val) && !float.IsInfinity(val) && val > 5f && val < 130f)
                                    {
                                        _lastHwInfoCpuTempProbeTicks = 0;
                                        tempC = val;
                                        source = CpuTempSource.Afterburner;
                                        return true;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            _lastHwInfoCpuTempProbeTicks = now;
            return false;
        }

        private float ReadCpuLoadPercent()
        {
            FILETIME idle, kernel, user;
            if (!GetSystemTimes(out idle, out kernel, out user))
                return Snapshot.CpuLoadPercent;

            ulong idleT = FileTimeToUInt64(idle);
            ulong kernelT = FileTimeToUInt64(kernel);
            ulong userT = FileTimeToUInt64(user);

            if (!_hasPrevCpuTimes)
            {
                _prevIdle = idleT;
                _prevKernel = kernelT;
                _prevUser = userT;
                _hasPrevCpuTimes = true;
                return 0f;
            }

            if (idleT < _prevIdle || kernelT < _prevKernel || userT < _prevUser)
            {
                _prevIdle = idleT;
                _prevKernel = kernelT;
                _prevUser = userT;
                return Snapshot.CpuLoadPercent;
            }

            ulong idleDiff = idleT - _prevIdle;
            ulong kernelDiff = kernelT - _prevKernel;
            ulong userDiff = userT - _prevUser;

            _prevIdle = idleT;
            _prevKernel = kernelT;
            _prevUser = userT;

            ulong total = kernelDiff + userDiff;
            if (total == 0) return Snapshot.CpuLoadPercent;

            float busy = (idleDiff >= total) ? 0f : (float)(total - idleDiff) * 100f / (float)total;
            if (busy < 0f) busy = 0f;
            if (busy > 100f) busy = 100f;
            _rawCpuLoad = busy;

            // Light EMA smoothing so 100ms CPU% feels snappy without single-tick spikes
            if (_smoothedCpuLoad < 0f)
                _smoothedCpuLoad = busy;
            else
                _smoothedCpuLoad = _smoothedCpuLoad * 0.55f + busy * 0.45f;

            return _smoothedCpuLoad;
        }

        private void ReadRamUsage()
        {
            MEMORYSTATUSEX mem = new MEMORYSTATUSEX();
            mem.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            if (GlobalMemoryStatusEx(ref mem))
            {
                double totalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                ulong usedBytes = mem.ullTotalPhys > mem.ullAvailPhys ? (mem.ullTotalPhys - mem.ullAvailPhys) : 0UL;
                double usedGb = usedBytes / (1024.0 * 1024.0 * 1024.0);
                Snapshot.RamTotalGb = (float)totalGb;
                Snapshot.RamUsedGb = (float)usedGb;
                Snapshot.RamPercent = mem.dwMemoryLoad;
            }
        }

        // Use only explicit zone names. Generic TZ00/THRM cannot identify a component.
        internal static string ZoneKind(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            int start = Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('.')) + 1;
            string id = name.Substring(start).ToUpperInvariant().TrimEnd('_', '0','1','2','3','4','5','6','7','8','9');
            if (id == "PCH" || id == "PCHZ" || id == "TPCH") return "PCH";
            if (id == "DIMM" || id == "DRAM" || id == "RAM" || id == "TSOD") return "RAM";
            return null;
        }

        private void CloseThermalCounters()
        {
            if (_thermalCounter != null)
            {
                try { _thermalCounter.Dispose(); } catch { }
                _thermalCounter = null;
            }
            foreach (var counter in _ramZones) try { counter.Dispose(); } catch { }
            foreach (var counter in _pchZones) try { counter.Dispose(); } catch { }
            _ramZones.Clear();
            _pchZones.Clear();
        }

        private static float ReadNamedZones(List<PerformanceCounter> zones, float min, float max, RamSamples samples = null)
        {
            float best = -1f;
            int zoneIndex = 0;
            foreach (var counter in zones)
            {
                int index = zoneIndex++;
                try
                {
                    float value = counter.NextValue() - 273.15f;
                    if (samples != null && counter.InstanceName.IndexOf("DIMM", StringComparison.OrdinalIgnoreCase) >= 0)
                        samples.Add(index, value);
                    if (value >= min && value <= max && value > best) best = value;
                }
                catch { }
            }
            return best;
        }

        internal static bool NeedsRamFallback(int installed, RamSamples samples)
        {
            return installed > 1 && samples.ValidCount < Math.Min(8, installed);
        }

        private void PollMemoryAndChipset()
        {
            long now = Stopwatch.GetTimestamp();
            if (_lastMemoryThermalTicks != 0 && now - _lastMemoryThermalTicks < Stopwatch.Frequency) return;
            _lastMemoryThermalTicks = now;
            _ramTempReader.TryAutoAttach();
            _pchTempReader.TryAutoAttach();
            var samples = new RamSamples();
            float ram, chip;
            string rs = "PawnIO", ps = "PawnIO";
            if (!_ramTempReader.TryReadMaxTempC(out ram))
            {
                ram = ReadNamedZones(_ramZones, 5, 115, samples);
                rs = ram > 0 ? "Windows" : "none";
            }
            else _ramTempReader.CopyTemperatures(samples);
            if (!_pchTempReader.TryReadTempC(out chip))
            {
                chip = ReadNamedZones(_pchZones, 10, 125);
                ps = chip > 0 ? "Windows" : "none";
            }

            float board = -1f;
            bool missingModule = NeedsRamFallback(_installedDimms, samples);
            if (missingModule && rs == "PawnIO" && _ramZones.Count > samples.ValidCount)
            {
                var windows = new RamSamples();
                float alternative = ReadNamedZones(_ramZones, 5, 115, windows);
                if (windows.ValidCount > samples.ValidCount)
                {
                    samples = windows;
                    ram = alternative;
                    rs = "Windows";
                    missingModule = NeedsRamFallback(_installedDimms, samples);
                }
            }
            if ((ram <= 0 || chip <= 0 || missingModule) && now >= _retrySharedThermalTicks)
            {
                var sharedSamples = new RamSamples();
                float sharedRam = -1f, sharedChip = -1f;
                try
                {
                    using (var file = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read))
                    using (var view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                        ReadSharedThermals(view, _hwInfoNameBuf, out sharedRam, out sharedChip, out board, sharedSamples);
                }
                catch (System.IO.FileNotFoundException) { }
                catch (Exception ex)
                {
                    sharedRam = sharedChip = board = -1f;
                    AppSettings.LogError("Thermal.Shared", ex);
                }
                // Never merge sources: a single stick may be reported by all three.
                if (sharedRam > 0 && (ram <= 0 || (missingModule && sharedSamples.ValidCount > samples.ValidCount)))
                {
                    ram = sharedRam;
                    samples = sharedSamples;
                    rs = "HWiNFO";
                }
                if (chip <= 0 && sharedChip > 0) { chip = sharedChip; ps = "HWiNFO"; }
                _retrySharedThermalTicks = rs == "HWiNFO" || ps == "HWiNFO" || board > 0
                    ? 0 : now + Stopwatch.Frequency * 3;
            }

            bool useBoard = chip <= 0;
            if (useBoard)
            {
                if (board > 0) { chip = board; ps = "HWiNFO-MB"; }
                else if (_superIoFan != null && _superIoFan.TryReadMotherboardTempC(out board))
                { chip = board; ps = "SuperIO-MB"; }
            }
            _report.RamSource = rs;
            _report.ChipSource = ps;
            Snapshot.UpdateRamTemps(ram, samples);
            Snapshot.IsBoardTemperature = useBoard && chip > 0;
            Snapshot.PchTempC = Math.Max(0, chip);
            Snapshot.PchTempAvailable = chip > 0;
            if (AppSettings.DiagnosticsEnabled)
                AppSettings.LogThermal("Thermal", "admin=" + _isAdmin + " driver=" + Snapshot.PawnIoInstalled +
                    " ram=" + rs + " modules=" + samples.ValidCount + " smbus=" + _ramTempReader.Status + " slots=" + _ramTempReader.DetectedSensorCount +
                    " chip=" + ps + " pch=" + _pchTempReader.Status);
        }

        private static string SharedName(MemoryMappedViewAccessor view, long pos, byte[] buffer)
        {
            view.ReadArray(pos, buffer, 0, 128);
            int len = Array.IndexOf<byte>(buffer, 0, 0, 128);
            return Encoding.ASCII.GetString(buffer, 0, len < 0 ? 128 : len).Trim().ToUpperInvariant();
        }

        // Some motherboard groups expose separate numbered DIMM readings instead.
        private static int NamedDimm(string label)
        {
            int start = label.IndexOf("DIMM", StringComparison.Ordinal);
            if (start < 0) return -1;
            start += 4;
            while (start < label.Length && (label[start] == ' ' || label[start] == '#')) start++;
            if (start >= label.Length || label[start] < '0' || label[start] > '9') return -1;
            return label[start] - '0';
        }

        // Validate the entire declared table before accepting even its first sample.
        // Bound count before multiplication, and promote the stride to 64 bits.
        internal static bool FitsHwInfo(long capacity, uint offset, uint stride, uint count)
        {
            return offset >= 44 && stride >= 292 && count > 0 && count <= 4096 &&
                offset + (long)stride * count <= capacity;
        }

        // HWiNFO sensor section elements are 264 bytes (ID + Inst + 128 orig + 128 user name).
        internal static bool FitsHwInfoSensors(long capacity, uint offset, uint stride, uint count)
        {
            return offset >= 44 && stride >= 264 && count > 0 && count <= 4096 &&
                offset + (long)stride * count <= capacity;
        }

        internal static bool FitsAfterburner(long capacity, uint header, uint stride, uint count)
        {
            return header >= 24 && stride >= 1304 && count > 0 && count <= 2048 &&
                header + (long)stride * count <= capacity;
        }

        // SM2 units are NUL-terminated ANSI or UTF-8. Empty means the default Celsius.
        internal static double SharedCelsius(MemoryMappedViewAccessor view, long row)
        {
            double value = view.ReadDouble(row + 284);
            for (int i = 0; i < 16; i++)
            {
                byte unit = view.ReadByte(row + 268 + i);
                if (unit == 0 || unit == 'C' || unit == 'c') return value;
                if (unit == 'F' || unit == 'f') return (value - 32.0) / 1.8;
                if (unit == 'K' || unit == 'k') return value - 273.15;
                if (unit < 128 && unit != ' ') return double.NaN;
            }
            return double.NaN;
        }

        // SM2 sensor groups and readings have independent, version-dependent strides.
        internal static void ReadSharedThermals(MemoryMappedViewAccessor view, byte[] buffer,
            out float ram, out float chip, out float board, RamSamples samples = null)
        {
            ram = chip = board = -1f;
            if (!IsHwInfoHeaderValid(view)) return;
            long groups = view.ReadUInt32(20), groupSize = view.ReadUInt32(24), groupCount = view.ReadUInt32(28);
            long rows = view.ReadUInt32(32), size = view.ReadUInt32(36), count = view.ReadUInt32(40);
            if (size < 292 || rows < 44 || count > 4096 || count > (view.Capacity - rows) / size ||
                groupCount > 4096 || groups < 44 || groupSize < 136 || groups > rows ||
                groupCount > (rows - groups) / groupSize) return;
            RamSamples named = null;
            long lastGroup = -1;
            string group = "";
            for (int i = 0; i < count; i++)
            {
                long pos = rows + i * size;
                if (view.ReadInt32(pos) != 1) continue;
                long index = view.ReadUInt32(pos + 4);
                if (index >= groupCount) continue;
                double c = SharedCelsius(view, pos);
                bool valid = c >= 5 && c <= 125;
                if (index != lastGroup)
                {
                    group = SharedName(view, groups + index * groupSize + 8, buffer);
                    lastGroup = index;
                }
                string label = SharedName(view, pos + 12, buffer);
                if (group.Contains("GPU") || group.Contains("NVIDIA") || group.Contains("RADEON") ||
                    group.Contains("NVME") || group.Contains("S.M.A.R.T.") || group.Contains("SSD") ||
                    label.Contains("GPU") || label.Contains("VRAM") || label.Contains("GDDR") ||
                    label.Contains("HBM") || label.Contains("JUNCTION") || label.Contains("HOT SPOT") ||
                    label.Contains("LIMIT") || label.Contains("CRITICAL") || label.Contains("MAXIMUM")) continue;
                bool generic = label == "TEMPERATURE" || label == "TEMP" || label == "MODULE TEMPERATURE";
                if (label.Contains("PCH") || label.Contains("CHIPSET") ||
                    (generic && (group.Contains("PCH") || group.Contains("CHIPSET"))))
                {
                    if (valid && c >= 10) chip = Math.Max(chip, (float)c);
                }
                else if (label.Contains("DIMM") || label.Contains("SPD HUB") || label.Contains("SPD5118") ||
                    label.Contains("TSOD") || label.Contains("RAM TEMP") || label.Contains("MEMORY TEMP") ||
                    (generic && (group.Contains("DIMM") || group.Contains("DDR5") || group.Contains("DDR4") ||
                    group.Contains("SPD HUB") || group.Contains("TSOD"))))
                {
                    if (valid && c <= 115) ram = Math.Max(ram, (float)c);
                    // One module can expose several channels, e.g. SPD hub and TSOD.
                    bool moduleGroup = group.Contains("DIMM") || group.Contains("DDR5") ||
                        group.Contains("DDR4") || group.Contains("SPD HUB") || group.Contains("TSOD");
                    if (samples != null && moduleGroup)
                        samples.Add((int)index, valid ? (float)c : -1f);
                    else if (samples != null && NamedDimm(label) >= 0)
                    {
                        if (named == null) named = new RamSamples();
                        named.Add(NamedDimm(label), valid ? (float)c : -1f);
                    }
                }
                else if (valid && c >= 10 && (label == "MOTHERBOARD" || label == "MOTHERBOARD TEMPERATURE"))
                    board = Math.Max(board, (float)c);
            }
            if (named != null && named.ValidCount > samples.ValidCount) samples.CopyFrom(named);
        }

        private bool TryReadFallbackVramClock(out int clockMhz)
        {
            clockMhz = 0;
            long now = Stopwatch.GetTimestamp();
            if (_lastHwInfoVramClkProbeTicks != 0 && (now - _lastHwInfoVramClkProbeTicks) < Stopwatch.Frequency * 3)
                return false;

            // HWiNFO memory clocks are already read with the selected GPU.
            // Legacy MAHM entries here have no verified adapter identity.
            if (_videoAdapterCount != 1) return false;

            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting("MAHMSharedMemory", MemoryMappedFileRights.Read))
                using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    uint sig = acc.Capacity >= 4 ? acc.ReadUInt32(0) : 0u;
                    if (acc.Capacity >= 24 && sig == 0x4D41484D)
                    {
                        uint headerSize = acc.ReadUInt32(8);
                        uint entryCount = acc.ReadUInt32(12);
                        uint entrySize = acc.ReadUInt32(16);
                        if (FitsAfterburner(acc.Capacity, headerSize, entrySize, entryCount))
                        {
                            for (uint i = 0; i < entryCount; i++)
                            {
                                long baseOff = headerSize + (long)i * entrySize;
                                acc.ReadArray(baseOff, _mahmNameBuf, 0, 260);
                                int len = Array.IndexOf<byte>(_mahmNameBuf, 0);
                                if (len < 0) len = 260;
                                string name = Encoding.ASCII.GetString(_mahmNameBuf, 0, len);

                                if (name.Equals("Memory clock", StringComparison.OrdinalIgnoreCase))
                                {
                                    float val = acc.ReadSingle(baseOff + 1300);
                                    if (!float.IsNaN(val) && !float.IsInfinity(val) && val > 50f && val < 25000f)
                                    {
                                        _lastHwInfoVramClkProbeTicks = 0;
                                        clockMhz = (int)Math.Round(val);
                                        return true;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            _lastHwInfoVramClkProbeTicks = now;
            return false;
        }

        #region NVIDIA NVML (Direct P/Invoke - zero subprocesses, <0.05ms)

        private void InitNvml()
        {
            // Before the first driver call, or a removal during nvmlInit would not wait for it.
            if (EnumerateNvidiaAdapterInterfaces().Count > 0) EnsureNvidiaRemovalWatch();
            try
            {
                int res;
                try
                {
                    res = nvmlInit_v2();
                }
                catch (DllNotFoundException)
                {
                    string nvsmiPath = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        @"NVIDIA Corporation\NVSMI\nvml.dll");
                    if (System.IO.File.Exists(nvsmiPath))
                        LoadLibrary(nvsmiPath);
                    else
                        LoadLibrary(@"C:\Program Files\NVIDIA Corporation\NVSMI\nvml.dll");
                    res = nvmlInit_v2();
                }

                if (res != 0) return;

                _nvmlInitialized = true;
                for (uint idx = 0; idx < 4; idx++)
                {
                    IntPtr dev;
                    if (nvmlDeviceGetHandleByIndex_v2(idx, out dev) == 0 && dev != IntPtr.Zero)
                    {
                        _nvmlDevice = dev;
                        byte[] nameBuf = new byte[96];
                        if (nvmlDeviceGetName(_nvmlDevice, nameBuf, (uint)nameBuf.Length) == 0)
                        {
                            int len = Array.IndexOf<byte>(nameBuf, 0);
                            if (len < 0) len = nameBuf.Length;
                            string n = System.Text.Encoding.ASCII.GetString(nameBuf, 0, len).Trim();
                            if (n.Length > 0) _gpuName = n.Replace("NVIDIA ", "");
                        }
                        try
                        {
                            NvmlPciInfo pci;
                            if (nvmlDeviceGetPciInfo_v3(_nvmlDevice, out pci) == 0)
                                _nvmlPciBusId = (int)pci.bus;
                        }
                        catch { _nvmlPciBusId = -1; }
                        break;
                    }
                }

                if (_nvmlDevice == IntPtr.Zero)
                {
                    try { nvmlShutdown(); } catch { }
                    _nvmlInitialized = false;
                }
                else
                {
                    _nvmlWasActive = true;
                    if (DevicePower() == 0) _wakeSettle.Arm(Stopwatch.GetTimestamp(), false); // unknown power state: the first read may be the snapshot
                    _nvmlFanV2Unsupported = false;
                    _nvmlFanUnsupported = false;
                    _nvmlFanFailStreak = 0;
                    EnsureNvidiaRemovalWatch();
                }
            }
            catch (Exception ex)
            {
                if (_nvmlWasActive) AppSettings.LogError("NVML.Init", ex);
                ReleaseNvml();
            }
        }

        private void ReleaseNvml()
        {
            if (_nvmlInitialized)
            {
                try { CallNvmlShutdown(); } catch { }
            }
            _nvmlInitialized = false;
            _nvmlDevice = IntPtr.Zero;
        }

        internal static void ClearGpuFanPercentIfNoRpm(SystemSnapshot snap)
        {
            if (snap == null) return;
            snap.GpuFanPercent = -1;
            if (!ValidFanRpm(snap.GpuFanRpm))
                snap.GpuFanAvailable = false;
        }

        private void ClearGpuPower()
        {
            Snapshot.GpuPowerWatts = 0f;
            Snapshot.GpuPowerAvailable = false;
            _gpuPowerHistCount = 0;
            _gpuPowerHistIdx = 0;
            _smoothedGpuWatts = -1f;
        }

        // The snapshot pair came back in D0: this reading is not shown, and no NVML-derived value from an earlier poll
        // is left standing as if it were current. After 40 C/20 W -> 41 C/85 W -> 40 C/20 W it showed 85 W, then
        // 100 % load, 1800 MHz, 4 GB VRAM and the NVML fan cache for a GPU that may be idle (Astra, ea102fb/a8bd7c1).
        // Kept: the last live GPU temperature (temperature moves slowly between ~1 s polls, and in the stale-snapshot case the last live value is the right one), its history and the power statistics (no sample is
        // added), and fan values from other sources such as ASUS ACPI/EC. No hardware is queried here; the next valid
        // poll sets every field again.
        private void ApplySnapshotPairSkip()
        {
            ClearGpuPower();
            Snapshot.GpuLoadPercent = 0f;
            Snapshot.GpuLoadAvailable = false;
            Snapshot.GpuClockMhz = Snapshot.VramClockMhz = 0;
            Snapshot.GpuClockAvailable = Snapshot.VramClockAvailable = false;
            Snapshot.VramUsedGb = Snapshot.VramPercent = Snapshot.VramTotalGb = 0;
            Snapshot.VramAvailable = false;
            Snapshot.GpuHotSpotAvailable = Snapshot.GpuVramTempAvailable = false;
            Snapshot.GpuHotSpotC = Snapshot.GpuVramTempC = 0f;
            Snapshot.GpuHotSpotSource = Snapshot.GpuVramTempSource = "";
            // The NVAPI (850 ms) and HWiNFO/Afterburner temperature caches would hand the pre-skip values back on the
            // first valid read (Astra, ecf4994: 60/65 C republished over a real 49/52 C at 100 ms polls). Only the
            // values go: channel discovery, retry counters and the query rate limits stay, so no extra query results.
            if (_nvApiFan != null) _nvApiFan.ClearCachedTemps();
            _helperOnce |= NvidiaAsk.ClearTemps;
            _cachedFbHasHs = _cachedFbHasVramT = false;
            _cachedFbHsC = _cachedFbVramTC = 0f;
            _cachedFbHsSource = _cachedFbVramTSource = "";
            _nvmlFanPercent = -1;
            if (_gpuFanPctFromNvml)
            {
                _gpuFanPctFromNvml = false;
                ClearGpuFanPercentIfNoRpm(Snapshot);
            }
            if (Snapshot.Gpu != null) Snapshot.Gpu.Subtitle = "";
        }

        /// <summary>Grows each time shown GPU values are withdrawn. The windows then repaint at once.</summary>
        public int GpuClears { get { return _gpuClears; } }
        private volatile int _gpuClears;

        private void ClearGpuReadings(string reason)
        {
            bool shown = Snapshot.Gpu.Available || Snapshot.GpuLoadAvailable || Snapshot.GpuPowerAvailable ||
                         Snapshot.GpuClockAvailable || Snapshot.VramAvailable;
            Snapshot.GpuLoadPercent = Snapshot.GpuPowerWatts = 0f;
            Snapshot.GpuClockMhz = Snapshot.VramClockMhz = 0;
            Snapshot.VramUsedGb = Snapshot.VramPercent = Snapshot.VramTotalGb = 0;
            if (Snapshot.Gpu.Available) Snapshot.Gpu.History.Clear();
            Snapshot.GpuLoadAvailable = Snapshot.GpuPowerAvailable = false;
            Snapshot.GpuClockAvailable = Snapshot.VramAvailable = Snapshot.VramClockAvailable = false;
            Snapshot.GpuHotSpotAvailable = Snapshot.GpuVramTempAvailable = false;
            Snapshot.GpuHotSpotC = Snapshot.GpuVramTempC = 0f;
            Snapshot.GpuHotSpotSource = Snapshot.GpuVramTempSource = "";
            if (_nvApiFan != null) _nvApiFan.ResetThermalProbe();
            _helperOnce |= NvidiaAsk.ResetProbe;
            _nvFan = null;
            _cachedFbHasHs = _cachedFbHasVramT = false;
            _cachedFbHsC = _cachedFbVramTC = 0f;
            _cachedFbHsSource = _cachedFbVramTSource = "";
            _lastHwInfoGpuExtraProbeTicks = 0;
            _gpuPowerHistCount = _gpuPowerHistIdx = 0;
            _smoothedGpuWatts = -1f;
            _nvmlFanPercent = -1;
            ClearGpuFanPercentIfNoRpm(Snapshot);
            Snapshot.Gpu.SetUnavailable(reason);
            if (shown) _gpuClears++; // last: a repaint that sees the count sees the empty values
        }

        private void ReconnectNvml()
        {
            if (_helper != null)
            {
                ClearGpuReadings("GPU yeniden bağlanıyor");
                _helper.Drop("lost", true);
                return;
            }
            _nvmlGpuSleeping = true; // Suppress NVAPI fan probes until a successful poll.
            ClearGpuReadings("GPU yeniden bağlanıyor");
            ReleaseNvml();
            long now = Stopwatch.GetTimestamp();
            if (_lastNvmlReinitTicks != 0 && now - _lastNvmlReinitTicks < Stopwatch.Frequency * 5)
                return;
            _lastNvmlReinitTicks = now;
            List<DisplayAdapter> adapters = EnumerateDisplayAdapters();
            if (!ChooseDirectNvml(adapters))
            {
                StartNvidiaHelper(adapters);
                return;
            }
            InitNvml();
            // The NVAPI reader is dropped before a PnP removal; its GPU handle does not survive a restart.
            if (_nvmlInitialized && _nvmlDevice != IntPtr.Zero && _nvApiFan == null && Snapshot.GpuProblemCode == 0)
                _nvApiFan = new NvApiFanReader(_nvmlPciBusId);
        }

        // ---- NVIDIA adapter removal (driver restart, driver update, disable in Device Manager) ----
        // Measured on an FX506HM (f90ff10 and later): an NVML call while PnP stops the dGPU faults inside nvml.dll
        // (AccessViolationException, not catchable, process exit). Interface and instance notifications arrive
        // ~170 ms after that fault. A QUERYREMOVE on an open handle to the adapter interface arrives before it, and
        // PnP waits for the callback. Opening, holding and closing that handle did not wake an Optimus dGPU (3/3).
        private delegate uint CmNotifyCallback(IntPtr notify, IntPtr context, int action, IntPtr eventData, uint eventDataSize);

        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern uint CM_Register_Notification(byte[] filter, IntPtr context, CmNotifyCallback callback, out IntPtr notify);

        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern uint CM_Unregister_Notification(IntPtr notify);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid interfaceClass, string deviceId, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint CM_Get_Device_Interface_ListW(ref Guid interfaceClass, string deviceId, [Out] char[] buffer, uint length, uint flags);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr OpenDeviceInterface(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", EntryPoint = "CloseHandle", ExactSpelling = true)]
        private static extern bool CloseDeviceInterface(IntPtr handle);

        internal const string DisplayAdapterInterfaceGuid = "5B45201D-F2F2-4F3B-85BB-30FF1F953599"; // GUID_DEVINTERFACE_DISPLAY_ADAPTER
        internal const int CmNotifyFilterSize = 416; // sizeof(CM_NOTIFY_FILTER) on x64
        internal const int CmActionInterfaceArrival = 0, CmActionInterfaceRemoval = 1, CmActionQueryRemove = 2, CmActionQueryRemoveFailed = 3,
            CmActionRemovePending = 4, CmActionRemoveComplete = 5;
        private int _removalLockWaitMs = 10000; // Not a constant: checks shorten it.

        internal enum RemovalStep { None, Release, Reopen }

        internal static RemovalStep ClassifyHandleEvent(int action, bool knownWatch)
        {
            if (!knownWatch) return RemovalStep.None;
            switch (action)
            {
                case CmActionQueryRemove:
                case CmActionRemovePending:   // also after a surprise removal without QUERYREMOVE
                case CmActionRemoveComplete:
                    return RemovalStep.Release;
                case CmActionQueryRemoveFailed: // another component vetoed: the adapter stays
                    return RemovalStep.Reopen;
                default:
                    return RemovalStep.None;
            }
        }

        // CM_NOTIFY_FILTER: cbSize, Flags, FilterType, Reserved, then the union at offset 16.
        internal static byte[] BuildInterfaceClassFilter(Guid interfaceClass)
        {
            var f = new byte[CmNotifyFilterSize];
            BitConverter.GetBytes(CmNotifyFilterSize).CopyTo(f, 0);
            BitConverter.GetBytes(0).CopyTo(f, 8); // CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE
            interfaceClass.ToByteArray().CopyTo(f, 16);
            return f;
        }

        internal static byte[] BuildDeviceHandleFilter(IntPtr handle)
        {
            var f = new byte[CmNotifyFilterSize];
            BitConverter.GetBytes(CmNotifyFilterSize).CopyTo(f, 0);
            BitConverter.GetBytes(1).CopyTo(f, 8); // CM_NOTIFY_FILTER_TYPE_DEVICEHANDLE
            BitConverter.GetBytes(handle.ToInt64()).CopyTo(f, 16);
            return f;
        }

        // CM_NOTIFY_EVENT_DATA for an interface: FilterType, Reserved, ClassGuid, then SymbolicLink at offset 24.
        internal static string ReadInterfaceEventPath(IntPtr data, uint size)
        {
            if (data == IntPtr.Zero || size <= 26) return null;
            int maxChars = (int)Math.Min((size - 24) / 2, 4096u);
            string s = Marshal.PtrToStringUni(new IntPtr(data.ToInt64() + 24), maxChars);
            int nul = s.IndexOf('\0');
            return nul >= 0 ? s.Substring(0, nul) : s;
        }

        internal static bool IsNvidiaInterface(string path)
        {
            return !string.IsNullOrEmpty(path) && path.IndexOf("VEN_10DE", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static List<string> SplitMultiSz(char[] buffer)
        {
            var list = new List<string>();
            if (buffer == null) return list;
            int start = 0;
            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i] != '\0') continue;
                if (i == start) break;
                list.Add(new string(buffer, start, i - start));
                start = i + 1;
            }
            return list;
        }

        private sealed class NvidiaHandleWatch
        {
            public IntPtr File = IntPtr.Zero;
            public IntPtr Notify = IntPtr.Zero;
            public string Path;
        }

        private readonly object _nvidiaWatchLock = new object();
        private readonly Dictionary<int, NvidiaHandleWatch> _nvidiaWatches = new Dictionary<int, NvidiaHandleWatch>();
        private int _nvidiaWatchSeq;
        private CmNotifyCallback _cmCallback; // Kept alive for the native callbacks.
        private IntPtr _adapterArrivalNotify = IntPtr.Zero;
        private volatile bool _nvidiaRemoved; // NVML released for a PnP removal; no NVML/NVAPI calls until the adapter returns.
        private volatile bool _nvidiaArrived; // An NVIDIA adapter interface arrived, or a removal was vetoed.
        private volatile bool _watchStopping;  // Dispose started.
        private volatile bool _watchUnavailable; // CM notifications missing (before Windows 8) or failed: no watches.
        private long _nvidiaRemovedTicks, _nvidiaRecheckTicks; // Poll thread only.
        internal const int RemovalRecheckSeconds = 5;

        // Wait out the removal itself, then look again at most every RemovalRecheckSeconds.
        internal static bool ShouldRecheckAfterRemoval(long now, long removedAt, long lastCheck, long frequency)
        {
            long gap = frequency * RemovalRecheckSeconds;
            return now - removedAt >= gap && (lastCheck == 0 || now - lastCheck >= gap);
        }

        private long _watchRetryTicks; // Poll thread only.

        // NVML connected but no adapter handle open: opening or registering it failed earlier.
        internal static bool ShouldRetryRemovalWatch(bool connected, bool watching, long now, long lastTry, long frequency)
        {
            return connected && !watching && (lastTry == 0 || now - lastTry >= frequency * RemovalRecheckSeconds);
        }

        private bool HasOpenNvidiaWatch()
        {
            lock (_nvidiaWatchLock)
                foreach (NvidiaHandleWatch w in _nvidiaWatches.Values)
                    if (w.File != IntPtr.Zero) return true;
            return false;
        }

        private static List<string> EnumerateNvidiaAdapterInterfaces()
        {
            var result = new List<string>();
            Guid g = new Guid(DisplayAdapterInterfaceGuid);
            uint len;
            if (CM_Get_Device_Interface_List_SizeW(out len, ref g, null, 0) != 0 || len < 2) return result;
            var buf = new char[len];
            if (CM_Get_Device_Interface_ListW(ref g, null, buf, len, 0) != 0) return result;
            foreach (string path in SplitMultiSz(buf))
                if (IsNvidiaInterface(path)) result.Add(path);
            return result;
        }

        // Poll thread or constructor only, after NVML is up. No polling: everything after this is event driven.
        private void EnsureNvidiaRemovalWatch()
        {
            if (_disposed || _watchStopping || _watchUnavailable) return;
            try
            {
                if (_cmCallback == null)
                {
                    _cmCallback = OnNvidiaAdapterEvent;
                    IntPtr n;
                    if (CM_Register_Notification(BuildInterfaceClassFilter(new Guid(DisplayAdapterInterfaceGuid)), IntPtr.Zero, _cmCallback, out n) == 0)
                    {
                        // Full fence: either Dispose's Exchange sees n, or this thread sees _watchStopping.
                        System.Threading.Interlocked.Exchange(ref _adapterArrivalNotify, n);
                        // Backstop: Dispose lets a running poll finish before it stops the watch. If it ever took the (still
                        // empty) registration while this call was in flight, nobody else would unregister this one. The class
                        // callback never takes the poll lock, so unregistering here cannot wait on this thread.
                        if (_watchStopping)
                        {
                            IntPtr late = System.Threading.Interlocked.Exchange(ref _adapterArrivalNotify, IntPtr.Zero);
                            if (late != IntPtr.Zero)
                            {
                                try { CM_Unregister_Notification(late); } catch { }
                            }
                            return;
                        }
                    }
                }
                if (!HasOpenNvidiaWatch()) RefreshNvidiaHandleWatches();
            }
            catch (Exception ex)
            {
                // EntryPointNotFoundException before Windows 8: keep the previous behaviour, and never leave
                // an adapter handle open without a notification (it would veto driver updates).
                _watchUnavailable = true;
                AppSettings.LogError("GPU.Watch", ex);
                try { StopNvidiaRemovalWatch(false); } catch { }
            }
        }

        // Poll thread. Old notifications are unregistered on a pool thread: a Release callback for one of them
        // may be waiting for the poll lock this thread holds, and unregistering waits for that callback.
        private void RefreshNvidiaHandleWatches()
        {
            DropNvidiaHandleWatches(true);
            if (_watchStopping || _watchUnavailable) return;
            foreach (string path in EnumerateNvidiaAdapterInterfaces())
            {
                IntPtr file = OpenDeviceInterface(path, 0, 3 /* share read|write */, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
                if (file == IntPtr.Zero || file == new IntPtr(-1)) continue;
                var watch = new NvidiaHandleWatch { File = file, Path = path };
                int id;
                lock (_nvidiaWatchLock)
                {
                    id = ++_nvidiaWatchSeq;
                    _nvidiaWatches[id] = watch;
                }
                IntPtr n = IntPtr.Zero;
                uint rc;
                try { rc = CM_Register_Notification(BuildDeviceHandleFilter(file), new IntPtr(id), _cmCallback, out n); }
                catch { rc = uint.MaxValue; }
                bool registered = rc == 0;
                if (registered)
                    lock (_nvidiaWatchLock) watch.Notify = n;
                if (!registered || _watchStopping)
                {
                    lock (_nvidiaWatchLock) _nvidiaWatches.Remove(id);
                    if (registered) UnregisterWatches(new List<IntPtr> { n }, true); // Poll thread holds the poll lock.
                    CloseWatchFile(watch);
                }
            }
        }

        // Never from a CM callback: CM_Unregister_Notification waits for running callbacks.
        private void DropNvidiaHandleWatches(bool onPollThread)
        {
            List<NvidiaHandleWatch> old;
            var notifies = new List<IntPtr>();
            lock (_nvidiaWatchLock)
            {
                old = new List<NvidiaHandleWatch>(_nvidiaWatches.Values);
                _nvidiaWatches.Clear(); // Late events for these watches are ignored from here on.
                foreach (NvidiaHandleWatch w in old)
                {
                    if (w.Notify != IntPtr.Zero) notifies.Add(w.Notify);
                    w.Notify = IntPtr.Zero;
                }
            }
            foreach (NvidiaHandleWatch w in old) CloseWatchFile(w);
            UnregisterWatches(notifies, onPollThread);
        }

        private static void UnregisterWatches(List<IntPtr> notifies, bool deferred)
        {
            if (notifies.Count == 0) return;
            System.Threading.WaitCallback work = delegate
            {
                foreach (IntPtr n in notifies)
                {
                    try { CM_Unregister_Notification(n); } catch { }
                }
            };
            if (!deferred || !System.Threading.ThreadPool.QueueUserWorkItem(work)) work(null);
        }

        private void CloseWatchFile(NvidiaHandleWatch w)
        {
            if (w == null) return;
            IntPtr file;
            lock (_nvidiaWatchLock)
            {
                file = w.File;
                w.File = IntPtr.Zero;
            }
            if (file != IntPtr.Zero) CloseDeviceInterface(file);
        }

        private void StopNvidiaRemovalWatch(bool stopping)
        {
            if (stopping) _watchStopping = true; // A poll still running after the 1 s join must not add new watches.
            IntPtr classNotify = System.Threading.Interlocked.Exchange(ref _adapterArrivalNotify, IntPtr.Zero);
            if (classNotify != IntPtr.Zero)
            {
                try { CM_Unregister_Notification(classNotify); } catch { }
            }
            DropNvidiaHandleWatches(!stopping); // Not stopping = poll thread holding the poll lock.
        }

        private const uint CmVeto = 1223; // ERROR_CANCELLED: the documented way to refuse a QUERYREMOVE.

        private uint OnNvidiaAdapterEvent(IntPtr notify, IntPtr context, int action, IntPtr data, uint size)
        {
            bool query = context != IntPtr.Zero && action == CmActionQueryRemove;
            try
            {
                if (context == IntPtr.Zero)
                {
                    if (action == CmActionInterfaceArrival && IsNvidiaInterface(ReadInterfaceEventPath(data, size)))
                        _nvidiaArrived = true;
                    // Too late to hold back a call that is running, but the session is over: nothing may use it when
                    // the adapter comes back. With a handle watch the session was released before this point.
                    else if (action == CmActionInterfaceRemoval && IsNvidiaInterface(ReadInterfaceEventPath(data, size)))
                        _nvidiaGone = true;
                    NvidiaHelperClient helper = _helper;
                    if (helper != null && (_nvidiaGone || _nvidiaArrived)) helper.Attention.Set();
                    return 0;
                }

                NvidiaHandleWatch watch;
                lock (_nvidiaWatchLock) _nvidiaWatches.TryGetValue(context.ToInt32(), out watch);
                // A late event for a dropped watch must not release an NVML session that already reconnected.
                RemovalStep step = ClassifyHandleEvent(action, watch != null);
                if (step == RemovalStep.Release || query)
                {
                    // Refused: the handle stays open and the session goes on. Windows reports the removal as failed.
                    if (!ReleaseNvidiaForRemoval(context.ToInt32(), query) && query) return CmVeto;
                    CloseWatchFile(watch); // Required for the removal to proceed.
                }
                else if (step == RemovalStep.Reopen)
                {
                    // Our own refusal: nothing was released, and this watch still works.
                    bool intact;
                    lock (_nvidiaWatchLock) intact = watch.File != IntPtr.Zero && !_nvidiaRemoved;
                    if (intact) return 0;
                    CloseWatchFile(watch);
                    _nvidiaArrived = true;
                }
            }
            catch { if (query) return CmVeto; }
            return 0;
        }

        // CM callback thread. Waits for an in-flight poll so no NVML or NVAPI call overlaps the removal.
        // False: a driver call may still be running, or NVML is connected again. Nothing was changed, and a
        // QUERYREMOVE must be refused. The events after it cannot be refused; polling stops as soon as it can.
        private bool ReleaseNvidiaForRemoval(int watchId, bool queryRemove)
        {
            bool locked = false;
            try
            {
                System.Threading.Monitor.TryEnter(_pollDisposeLock, _removalLockWaitMs, ref locked);
                if (locked)
                {
                    // The poll that held the lock may have dropped this watch and reconnected NVML already.
                    bool known;
                    lock (_nvidiaWatchLock) known = _nvidiaWatches.ContainsKey(watchId);
                    if (!known)
                    {
                        bool live = _nvmlInitialized || _nvApiFan != null;
                        // A late event for a dropped watch changes nothing. A query without a session goes on below:
                        // it is allowed, and the poll must not connect during the removal.
                        if (live || !queryRemove) return !live;
                    }
                }
                else if (queryRemove)
                {
                    AppSettings.LogThermal("GPU.Removal", "PnP removal refused: a sensor poll is still running");
                    return false;
                }
                // QUERYREMOVE starts a removal: an older arrival or veto must not reconnect in the middle of it.
                // Later events of the same removal keep the flag; it may be the adapter coming back.
                if (queryRemove) _nvidiaArrived = false;
                _nvidiaRemoved = true;
                if (locked && !_disposed && (_nvmlInitialized || _nvApiFan != null))
                {
                    _nvmlGpuSleeping = true;
                    ReleaseNvml();
                    if (_nvApiFan != null)
                    {
                        try { _nvApiFan.Dispose(); } catch { }
                        _nvApiFan = null;
                    }
                    AppSettings.LogThermal("GPU.Removal", "NVML released before PnP removal");
                }
                return true;
            }
            finally
            {
                if (locked) System.Threading.Monitor.Exit(_pollDisposeLock);
            }
        }

        // Poll thread. Returns true while the adapter is away and no NVIDIA call may run.
        private bool ServiceNvidiaRemoval()
        {
            if (_nvidiaArrived)
            {
                _nvidiaArrived = false;
                RefreshNvidiaHandleWatches();
                if (_nvidiaRemoved)
                {
                    AbandonUnreleasedNvidiaSession();
                    // Not even nvmlShutdown without a notification in place: the helper takes over from here.
                    if (_nvmlAbandoned > 0 && !NvidiaTargetsCovered(RunningNvidiaTargets(EnumerateDisplayAdapters()), WatchedNvidiaPaths())) _nvmlAbandoned = 0;
                    ResetForNvidiaReturn();
                    LocateNvidiaNode();
                    AppSettings.LogThermal("GPU.Return", "NVIDIA adapter back; reconnecting NVML"
                        + (_nvmlShutdownResult != null ? " (abandoned NVML shutdown: " + _nvmlShutdownResult + ")" : ""));
                }
            }
            long now = Stopwatch.GetTimestamp();
            if (!_nvidiaRemoved)
            {
                if (ShouldRetryRemovalWatch(_nvmlInitialized, HasOpenNvidiaWatch(), now, _watchRetryTicks, Stopwatch.Frequency))
                {
                    _watchRetryTicks = now;
                    EnsureNvidiaRemovalWatch();
                }
                return false;
            }
            if (_nvidiaRemovedTicks == 0) _nvidiaRemovedTicks = now;
            if (ShouldRecheckAfterRemoval(now, _nvidiaRemovedTicks, _nvidiaRecheckTicks, Stopwatch.Frequency))
            {
                // Another NVIDIA adapter may still be present (multi-GPU, one disabled for good): no arrival will come.
                _nvidiaRecheckTicks = now;
                if (EnumerateNvidiaAdapterInterfaces().Count > 0) _nvidiaArrived = true;
            }
            // NVML never ran, so another GPU is shown. That path makes no NVIDIA call and must keep working.
            if (!_nvmlWasActive && !_nvidiaDeferred) return false;
            AbandonUnreleasedNvidiaSession();
            _nvmlGpuSleeping = true;
            ClearGpuReadings("GPU yeniden bağlanıyor");
            return true;
        }

        // Poll thread, adapter back after a removal: reconnect from scratch at the next allowed poll (D0 on Optimus laptops).
        private void ResetForNvidiaReturn()
        {
            // A timed-out removal callback left the old session in place, and the return arrived before a poll
            // could drop it: its handle belongs to the adapter instance that went away.
            AbandonUnreleasedNvidiaSession();
            // The driver is back: balance every init that was abandoned (reviewer round 1). NVML counts inits, and
            // nvmlInit_v2 with a non-zero count keeps the state of the adapter instance that went away.
            // Each call is checked (Astra, ea102fb): success balances one init; NVML_ERROR_UNINITIALIZED (1) means the
            // count is already zero; any other result or exception stops here and is reported in the GPU.Return line.
            // The count is cleared either way, so a failing driver is not called again at every return.
            _nvmlShutdownResult = null;
            int balanced = 0;
            while (_nvmlAbandoned > 0)
            {
                int rc;
                try { rc = CallNvmlShutdown(); }
                catch (Exception ex) { _nvmlShutdownResult = ex.GetType().Name + " left=" + _nvmlAbandoned + " ok=" + balanced; _nvmlAbandoned = 0; break; }
                if (rc == 0) { _nvmlAbandoned--; balanced++; continue; }
                _nvmlShutdownResult = rc == 1
                    ? "uninitialized after " + balanced
                    : "rc=" + rc.ToString(System.Globalization.CultureInfo.InvariantCulture) + " left=" + _nvmlAbandoned + " ok=" + balanced;
                _nvmlAbandoned = 0;
            }
            if (_nvmlShutdownResult == null && balanced > 0) _nvmlShutdownResult = "ok=" + balanced;
            _nvidiaRemoved = false;
            _nvidiaRemovedTicks = _nvidiaRecheckTicks = 0;
            _lastNvmlReinitTicks = 0;
            _gpuPoll.Reset();
        }

        // Poll thread. The removal callback could not take the poll lock in time, so NVML/NVAPI were not
        // released: drop the handles without calling into a driver that is going (or has gone) away.
        private void AbandonUnreleasedNvidiaSession()
        {
            if (_nvmlInitialized || _nvmlDevice != IntPtr.Zero)
            {
                if (_nvmlInitialized) _nvmlAbandoned++;
                _nvmlInitialized = false;
                _nvmlDevice = IntPtr.Zero;
            }
            if (_nvApiFan != null)
            {
                try { _nvApiFan.Dispose(); } catch { }
                _nvApiFan = null;
            }
        }

        #region NVIDIA helper process (KI-14)

        // True when every running NVIDIA adapter has a working removal notification, or there is none to protect.
        // Which of several adapters NVML will open is not known before the first driver call, so one gap is enough
        // for the helper. Administrator rights are not the question: the registered notification is.
        private bool ChooseDirectNvml(List<DisplayAdapter> adapters)
        {
            if (_helper != null) return false;
            EnsureNvidiaRemovalWatch();
            List<List<string>> targets = RunningNvidiaTargets(adapters);
            // No adapter list at all is an unknown target. A list without a running NVIDIA adapter has nothing NVML could
            // open; it still goes through the helper when a stopped one could start in the middle of the attempt.
            bool present = adapters.Count == 0 || adapters.Exists(a => a.IsNvidia);
            bool direct = !present || NvidiaTargetsCovered(targets, WatchedNvidiaPaths());
            if (direct) _guardCount = 0; // counted again from the notifications of this session
            if (present) AppSettings.LogEvent("GPU.Helper", "path=" + (direct ? "direct" : "helper") + " adapters=" + targets.Count + " watches=" + WatchedNvidiaPaths().Count);
            return direct;
        }

        private static List<List<string>> RunningNvidiaTargets(List<DisplayAdapter> adapters)
        {
            var targets = new List<List<string>>();
            foreach (DisplayAdapter a in adapters)
                if (a.IsNvidia && a.Problem == 0) targets.Add(EnumerateAdapterInterfaces(a.InstanceId));
            return targets;
        }

        // Each adapter needs at least one interface, and each of its interfaces a notification. No adapter: not covered.
        internal static bool NvidiaTargetsCovered(List<List<string>> targets, List<string> watched)
        {
            if (targets.Count == 0) return false;
            foreach (List<string> paths in targets)
            {
                if (paths.Count == 0) return false;
                foreach (string p in paths)
                    if (!watched.Exists(w => string.Equals(w, p, StringComparison.OrdinalIgnoreCase))) return false;
            }
            return true;
        }

        private List<string> WatchedNvidiaPaths()
        {
            var list = new List<string>();
            lock (_nvidiaWatchLock)
                foreach (NvidiaHandleWatch w in _nvidiaWatches.Values)
                    if (w.File != IntPtr.Zero && w.Notify != IntPtr.Zero && w.Path != null) list.Add(w.Path);
            return list;
        }

        private int _guardCount; // Notifications in place when NVML was connected in this process.

        private bool NvidiaGuardAlive()
        {
            int alive = WatchedNvidiaPaths().Count;
            if (alive > _guardCount) _guardCount = alive;
            return alive > 0 && alive >= _guardCount;
        }

        private static List<string> EnumerateAdapterInterfaces(string instanceId)
        {
            var result = new List<string>();
            Guid g = new Guid(DisplayAdapterInterfaceGuid);
            uint len;
            if (CM_Get_Device_Interface_List_SizeW(out len, ref g, instanceId, 0) != 0 || len < 2) return result;
            var buf = new char[len];
            if (CM_Get_Device_Interface_ListW(ref g, instanceId, buf, len, 0) != 0) return result;
            return SplitMultiSz(buf);
        }

        private void StartNvidiaHelper(List<DisplayAdapter> adapters)
        {
            bool running = SetNvidiaIds(adapters) || adapters.Count == 0;
            if (_helper == null)
            {
                // From here on only the interface notifications and the adapter state count. An open handle on part of the
                // adapters would only stand in the way of a removal, and older signals belong to the direct session.
                DropNvidiaHandleWatches(true);
                _nvidiaGone = _nvidiaArrived = _nvidiaRemoved = _nvidiaReturnExpected = false;
                _helper = HelperFactory != null ? HelperFactory() : new NvidiaHelperClient(null);
                _helper.Asleep = HelperGpuAsleep;
            }
            if (!running && !_nvmlWasActive)
            {
                // Every NVIDIA adapter is stopped: NVML has nothing to open, as with a failed start before.
                UseOtherGpuBackends(adapters);
                return;
            }
            int single = FindSingleNvidia(adapters);
            if (!_nvmlWasActive && single >= 0) _gpuName = CleanNvidiaName(adapters[single].Name);
            if (!_isDesktop && !_nvidiaDeferred && !_nvmlWasActive) FindNvidiaNode(adapters);
            _helperAdapterStarted = running;
            if (running && !NvidiaAsleep(DevicePower())) _helper.TryStart();
        }

        private bool SetNvidiaIds(List<DisplayAdapter> adapters)
        {
            bool running = false;
            _nvidiaIds.Clear();
            foreach (DisplayAdapter a in adapters)
            {
                if (!a.IsNvidia) continue;
                _nvidiaIds.Add(a.InstanceId);
                running |= a.Problem == 0;
            }
            return running;
        }

        private void UseOtherGpuBackends(List<DisplayAdapter> adapters)
        {
            _helperOff = true;
            _nvidiaDeferred = false;
            InitNonNvmlGpuBackends(adapters);
            PublishGpuIdentity();
        }

        private void PublishGpuIdentity()
        {
            if (Snapshot.Gpu == null) return; // still in the constructor, which does this itself
            Snapshot.Gpu.Name = _gpuName;
            Snapshot.GpuShortName = FormatShortGpuName(_gpuName);
            Snapshot.IsIntegratedGpu = _isIntegratedGpu;
        }

        private static bool NvidiaAsleep(int power) { return power >= 2 && power <= 4; }

        // DevicePower for the thread of the helper client: no field of the sensor thread is written. Configuration Manager only.
        private bool HelperGpuAsleep()
        {
            if (_isDesktop) return false;
            if (DevicePowerHook != null) return NvidiaAsleep(DevicePowerHook());
            if (!_hasNvidiaNode) return false;
            try
            {
                var data = new byte[128];
                uint size = (uint)data.Length, type;
                uint rc = CM_Get_DevNode_Registry_PropertyW(_nvidiaNode, CM_DRP_DEVICE_POWER_DATA, out type, data, ref size, 0);
                return NvidiaAsleep(PowerStateFromData(data, rc, type, size));
            }
            catch (Exception ex) { AppSettings.LogError("GPU.PowerState", ex); return false; }
        }

        // Windows reports an NVIDIA adapter as started and without a problem. Configuration Manager only.
        private bool NvidiaAdapterStarted()
        {
            if (_nvidiaIds.Count == 0) return true; // no adapter list: only the helper can tell
            foreach (string id in _nvidiaIds)
            {
                uint node, status, problem;
                if (CM_Locate_DevNodeW(out node, id, 0) == 0 && CM_Get_DevNode_Status(out status, out problem, node, 0) == 0 &&
                    (status & DN_STARTED) != 0 && (status & DN_HAS_PROBLEM) == 0) return true;
            }
            return false;
        }

        /// <summary>How long before a poll BeginGpuRead should run; 0 when the reading is asked for by the poll before.</summary>
        public int GpuReadLeadMs(int intervalMs) { return _helper != null && !_helperOff && intervalMs >= 500 ? 100 : 0; } // measured answers take up to 20 ms

        /// <summary>Set when ServiceGpu should run before the next poll. null without a helper.</summary>
        public System.Threading.WaitHandle GpuAttention
        {
            get { NvidiaHelperClient h = _helper; return h != null ? h.Attention : null; }
        }

        /// <summary>Asks for the reading of the poll that follows leadMs later, so slow intervals do not show an old one.</summary>
        public void BeginGpuRead(int leadMs)
        {
            lock (_pollDisposeLock)
            {
                if (_disposed || _helper == null || _helperOff) return;
                long now = Stopwatch.GetTimestamp();
                _helperLeadMs = leadMs;
                int power;
                if (GateNvidiaHelper(now, out power)) AskNvidiaHelper(now + leadMs * Stopwatch.Frequency / 1000, power, leadMs);
            }
        }

        /// <summary>Applies a loss or a late answer between two polls.</summary>
        public void ServiceGpu()
        {
            lock (_pollDisposeLock)
            {
                if (!_disposed && _helper != null) PollNvidiaHelper(true);
            }
        }

        private void PollNvidiaHelper(bool betweenPolls)
        {
            long now = Stopwatch.GetTimestamp();
            if (_helperOff)
            {
                if (betweenPolls || Snapshot.GpuProblemCode != 0) return;
                PollOtherGpu();
                return;
            }
            int power;
            bool open = GateNvidiaHelper(now, out power);
            if (_helperOff || !open) return;
            long askedAt;
            NvidiaReading reply = _helper.TakeReply(out askedAt);
            if (reply != null)
            {
                if (reply.FanKnown) { _nvFan = reply; _nvFanTicks = now; }
                _nvReply = reply;
                try { ApplyNvidiaReading(askedAt, power); } // the wake-up waiting times count from the read, not from now
                finally { _nvReply = null; }
            }
            if (betweenPolls)
            {
                // A new session does not wait for the next poll: its answer comes back through GpuAttention.
                if (_helperOpened) AskNvidiaHelper(now, power, 1);
            }
            else
            {
                if (_helperLeadMs == 0) AskNvidiaHelper(now, power, 0);
                _helperLeadMs = 0;
            }
        }

        // Signals, losses, adapter and power state. True when requests may be sent and answers used. Never waits.
        private bool GateNvidiaHelper(long now, out int power)
        {
            power = 0;
            if (_nvidiaGone || _nvidiaArrived)
            {
                // Cleared only when seen: a signal that comes in between stays for the next look.
                bool gone = _nvidiaGone, arrived = _nvidiaArrived;
                if (gone) _nvidiaGone = false;
                if (arrived) _nvidiaArrived = false;
                if (gone) _nvidiaReturnExpected = true;
                // An arrival without its removal: that one was missed, and the session is from before it.
                if (gone || !_nvidiaReturnExpected) _helper.Drop("adapter", false);
                if (arrived)
                {
                    _nvidiaReturnExpected = false;
                    SetNvidiaIds(EnumerateDisplayAdapters());
                    LocateNvidiaNode();
                    _helper.OnSignal();
                }
            }
            bool started = NvidiaAdapterStarted();
            if (_helperAdapterStarted && !started) _helper.Drop("adapter", false);
            _helperAdapterStarted = started;

            string loss = _helper.TakeLoss();
            if (loss != null)
            {
                _nvmlGpuSleeping = true;
                ClearGpuReadings("GPU yeniden bağlanıyor");
            }
            if (Snapshot.GpuProblemCode != 0) return false;
            if (!started)
            {
                if (_helperStoppedSince == 0) _helperStoppedSince = now;
                // A card that was never opened: after as long as the direct path keeps trying, the other GPU takes over.
                if (!_nvmlWasActive && now - _helperStoppedSince >= DeferredNvidiaGate.MaxInitAttempts * DeferredNvidiaGate.RetrySeconds * Stopwatch.Frequency)
                {
                    UseOtherGpuBackends(EnumerateDisplayAdapters());
                    return false;
                }
                _nvmlGpuSleeping = true;
                ClearGpuReadings("GPU yeniden bağlanıyor");
                return false;
            }
            _helperStoppedSince = 0;

            if (!_isDesktop) power = DevicePower();
            if (HelperStopsAsleep(now, power)) return false;
            if (power == 0 && (_hasNvidiaNode || DevicePowerHook != null))
            {
                // One failed read must not wake a GPU that was asleep a moment ago.
                if (_helperPowerUnknownSince == 0) { _helperPowerUnknownSince = now; LocateNvidiaNode(); }
                if (now - _helperPowerUnknownSince < DeferredNvidiaGate.UnknownGraceSeconds * Stopwatch.Frequency)
                {
                    bool gone = now - _helperPowerUnknownSince >= Stopwatch.Frequency;
                    _helper.DiscardPending(!gone); // watched only while values may still be shown
                    if (gone)
                    {
                        _nvmlGpuSleeping = true;
                        ClearGpuReadings("GPU sensör okuma hatası");
                    }
                    return false;
                }
            }
            else _helperPowerUnknownSince = 0;

            if (_helper.State == NvidiaHelperState.Ready)
            {
                NvidiaFrame hello = _helper.TakeHello();
                if (hello != null && !AcceptNvidiaHelper(hello, now)) return false;
                _helper.Watch();
                return true;
            }
            _helper.TryStart();
            if (_helper.GaveUp)
            {
                // Never back into this process: the calls that ended the helper would end Vitals.
                if (!_nvmlWasActive) UseOtherGpuBackends(EnumerateDisplayAdapters());
                else if (!_helperGaveUpShown) ClearGpuReadings("GPU sensör okuma hatası");
                _helperGaveUpShown = true;
            }
            else _helperGaveUpShown = false;
            return false;
        }

        // No request and no start while it sleeps; an answer on its way belongs to the time before.
        private bool HelperStopsAsleep(long now, int power)
        {
            _report.PowerState = power;
            _wakeSettle.ObservePower(power, now);
            if (!NvidiaAsleep(power)) return false;
            _helperPowerUnknownSince = 0;
            _helper.DiscardPending(false);
            _gpuPoll.Reset();
            _nvmlGpuSleeping = true;
            ClearGpuReadings("Uyku modunda");
            LogGpu(now, power, GpuState.Sleeping, -1, -1);
            return true;
        }

        private bool AcceptNvidiaHelper(NvidiaFrame hello, long now)
        {
            if (hello.OpenRc != 0)
            {
                AppSettings.LogEvent("GPU.Helper", "nvml rc=" + hello.OpenRc);
                _helper.Drop("nvml", true);
                // As before: an awake GPU without NVML goes to the other backends at once, one that was asleep gets retries.
                if (!_nvmlWasActive && (!_nvidiaDeferred || hello.OpenRc == NvidiaReading.Missing))
                    UseOtherGpuBackends(EnumerateDisplayAdapters());
                return false;
            }
            bool first = !_nvmlWasActive;
            _nvmlWasActive = _helperOpened = true;
            _nvidiaDeferred = false;
            _gpuName = hello.Name;
            _nvmlPciBusId = hello.Bus;
            _nvmlFanV2Unsupported = _nvmlFanUnsupported = false;
            _nvmlFanFailStreak = 0;
            _nvFan = null;
            _gpuPoll.Reset();
            if (first && !_isDesktop && _nvidiaInstance == null) FindNvidiaNode(EnumerateDisplayAdapters());
            int power = DevicePower();
            if (power == 0) _wakeSettle.Arm(Stopwatch.GetTimestamp(), false); // unknown power state: the first read may be the snapshot
            PublishGpuIdentity();
            // Asleep since the look at the start of this gate, or the node was found only now.
            return Snapshot.GpuProblemCode == 0 && !HelperStopsAsleep(now, power);
        }

        private void AskNvidiaHelper(long pollAt, int power, int leadMs)
        {
            if (!_isDesktop && !_gpuPoll.ShouldRead(pollAt, power)) return;
            NvidiaAsk ask = NvidiaAsk.ExtraTemps | _helperOnce;
            if (!_isDesktop && _wakeSettle.MayNeedCross(pollAt, Stopwatch.Frequency)) ask |= NvidiaAsk.Core;
            if (!_nvmlMemV2Unsupported) ask |= NvidiaAsk.MemoryV2;
            if (!_nvmlFanUnsupported) ask |= NvidiaAsk.FanPercent;
            if (!_nvmlFanV2Unsupported) ask |= NvidiaAsk.FanV2;
            if (!_nvmlMemTempUnsupported) ask |= NvidiaAsk.MemoryTemp;
            if (_helperWantsFan) ask |= NvidiaAsk.FanRpm;
            if (_helper.TryAsk(ask, leadMs)) { _helperOnce = 0; _helperOpened = false; }
        }

        private int Nv(int rc)
        {
            if (rc == NvidiaReading.Missing) throw new EntryPointNotFoundException();
            return rc;
        }

        private int NvTemperature(out uint v)
        {
            if (_nvReply == null) return nvmlDeviceGetTemperature(_nvmlDevice, 0 /* NVML_TEMPERATURE_GPU */, out v);
            v = _nvReply.Temp;
            return _nvReply.TempRc;
        }

        private int NvPowerState(out uint v)
        {
            if (_nvReply == null) return nvmlDeviceGetPowerState(_nvmlDevice, out v);
            v = _nvReply.Pstate;
            return Nv(_nvReply.PstateRc);
        }

        private int NvPowerUsage(out uint v)
        {
            if (_nvReply == null) return nvmlDeviceGetPowerUsage(_nvmlDevice, out v);
            v = _nvReply.PowerMw;
            return _nvReply.PowerRc;
        }

        private bool NvCoreTemp(out float c)
        {
            c = 0f;
            if (_nvReply == null) return _nvApiFan != null && _nvApiFan.TryReadCoreTemp(_gpuName, out c);
            c = _nvReply.CoreC;
            return _nvReply.HasCore;
        }

        private int NvUtilization(out NvmlUtilization v)
        {
            if (_nvReply == null) return nvmlDeviceGetUtilizationRates(_nvmlDevice, out v);
            v = new NvmlUtilization { gpu = _nvReply.Util };
            return _nvReply.UtilRc;
        }

        private int NvClock(uint type, out uint v)
        {
            if (_nvReply == null) return nvmlDeviceGetClockInfo(_nvmlDevice, type, out v);
            v = type == 0 ? _nvReply.Clock : _nvReply.MemClock;
            return type == 0 ? _nvReply.ClockRc : _nvReply.MemClockRc;
        }

        private int NvFanSpeedV2(out uint v)
        {
            if (_nvReply == null) return nvmlDeviceGetFanSpeed_v2(_nvmlDevice, 0, out v);
            v = _nvReply.FanPercent;
            return Nv(_nvReply.FanV2Rc);
        }

        private int NvFanSpeed(out uint v)
        {
            if (_nvReply == null) return nvmlDeviceGetFanSpeed(_nvmlDevice, out v);
            v = _nvReply.FanPercent;
            return Nv(_nvReply.FanRc);
        }

        private int NvMemoryV2(ref NvmlMemoryV2 m)
        {
            if (_nvReply == null) return nvmlDeviceGetMemoryInfo_v2(_nvmlDevice, ref m);
            m.total = _nvReply.MemTotal; m.used = _nvReply.MemUsed; m.free = _nvReply.MemFree; m.reserved = _nvReply.MemReserved;
            return Nv(_nvReply.MemoryV2Rc);
        }

        private int NvMemory(out NvmlMemory m)
        {
            if (_nvReply == null) return nvmlDeviceGetMemoryInfo(_nvmlDevice, out m);
            m = new NvmlMemory { total = _nvReply.MemTotal, used = _nvReply.MemUsed, free = _nvReply.MemFree };
            return _nvReply.MemoryRc;
        }

        private int NvMemoryTemp()
        {
            if (_nvReply == null) return nvmlDeviceGetFieldValues(_nvmlDevice, 1, _nvmlMemTempField);
            _nvmlMemTempField[0].nvmlReturn = _nvReply.MemTempFieldRc;
            _nvmlMemTempField[0].value = _nvReply.MemTemp;
            return Nv(_nvReply.MemTempRc);
        }

        private bool NvExtraTemps(out bool hasHotSpot, out float hotSpotC, out bool hasVram, out float vramC)
        {
            if (_nvReply == null) return _nvApiFan.TryReadExtraTemps(_gpuName, out hasHotSpot, out hotSpotC, out hasVram, out vramC);
            hasHotSpot = _nvReply.HasHotSpot; hotSpotC = _nvReply.HotSpotC;
            hasVram = _nvReply.HasVram; vramC = _nvReply.VramC;
            return hasHotSpot || hasVram;
        }

        #endregion

        internal enum GpuState { Ready, Sleeping, Lost, Unknown }

        internal static GpuState ClassifyNvml(bool desktop, int rt, uint temp, int rps)
        {
            // 1 = UNINITIALIZED, 15 = GPU_IS_LOST, 16 = RESET_REQUIRED
            if (rt == 15 || rt == 16 || rt == 1 || rps == 15 || rps == 16 || rps == 1) return GpuState.Lost;
            if (rt == 0 && temp >= 5 && temp <= 130 && (rps == 0 || rps == 3))
                return GpuState.Ready;
            // A zero reading on Optimus is a hint. NVML error 999 alone is ambiguous.
            if (!desktop && rt == 0 && temp == 0) return GpuState.Sleeping;
            return GpuState.Unknown;
        }

        // Configuration Manager exposes the last device power state without
        // needing a graphics context or polling the NVIDIA driver for clocks.
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint CM_Locate_DevNodeW(out uint node, string instance, uint flags);

        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern uint CM_Get_DevNode_Registry_PropertyW(uint node, uint property,
            out uint type, [Out] byte[] data, ref uint size, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint length, uint flags);

        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);

        private const string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";
        private const uint CM_GETIDLIST_FILTER_PRESENT = 0x100, CM_GETIDLIST_FILTER_CLASS = 0x200;
        private const uint CM_DRP_DEVICEDESC = 0x1, CM_DRP_DRIVER = 0xA, CM_DRP_FRIENDLYNAME = 0xD, CM_DRP_BUSNUMBER = 0x16;
        private const uint CM_DRP_DEVICE_POWER_DATA = 0x1F;
        private const uint DN_HAS_PROBLEM = 0x400, DN_STARTED = 0x8;

        // One present display-class device node, read from Configuration Manager only.
        // These reads come from the PnP database and never enter the display driver.
        internal struct DisplayAdapter
        {
            internal string InstanceId;
            internal string Name;       // Same text as Win32_VideoController.Name (DeviceDesc).
            internal uint Problem;      // Same value as ConfigManagerErrorCode.
            internal int Bus;           // PCI bus number, -1 if unknown.
            internal int Power;         // 0 unknown, 1 = D0 ... 4 = D3 (CM_POWER_DATA).
            internal string DriverKey;  // "{class}\\0000" below Control\Class.

            internal bool IsNvidia
            {
                get { return InstanceId != null && InstanceId.StartsWith(@"PCI\VEN_10DE&", StringComparison.OrdinalIgnoreCase); }
            }
        }

        // Index of the only NVIDIA adapter, or -1 when there are none or several (never guess the NVML index).
        internal static int FindSingleNvidia(IList<DisplayAdapter> adapters)
        {
            int found = -1;
            if (adapters == null) return -1;
            for (int i = 0; i < adapters.Count; i++)
            {
                if (!adapters[i].IsNvidia) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        // Defer NVML/NVAPI only when Windows already reports the single laptop dGPU in D1..D3.
        // Desktops, D0, unknown power data, several NVIDIA GPUs or a stopped adapter keep the
        // previous immediate start, so their detection and fallbacks stay unchanged.
        internal static bool ShouldDeferNvidiaInit(bool desktop, IList<DisplayAdapter> adapters)
        {
            if (desktop) return false;
            int i = FindSingleNvidia(adapters);
            if (i < 0) return false;
            DisplayAdapter a = adapters[i];
            return a.Problem == 0 && a.Power >= 2 && a.Power <= 4;
        }

        internal static string CleanNvidiaName(string name)
        {
            string n = (name ?? "").Trim();
            return n.Length > 0 ? n.Replace("NVIDIA ", "") : "GPU";
        }

        // DeviceDesc can be stored as "@oem12.inf,%key%;Readable name". Keep the readable part.
        internal static string CleanDeviceDescription(string raw)
        {
            if (raw == null) return "";
            string s = raw.TrimEnd('\0').Trim();
            if (s.StartsWith("@", StringComparison.Ordinal))
            {
                int semi = s.LastIndexOf(';');
                s = semi >= 0 ? s.Substring(semi + 1).Trim() : "";
            }
            return s;
        }

        internal static uint ProblemFromStatus(uint configRet, uint status, uint problem)
        {
            return configRet == 0 && (status & DN_HAS_PROBLEM) != 0 && problem < 65536 ? problem : 0;
        }

        // CM_POWER_DATA starts with PD_Size and PD_MostRecentPowerState (1 = D0 ... 4 = D3).
        internal static int PowerStateFromData(byte[] data, uint configRet, uint type, uint size)
        {
            if (configRet != 0 || type != 3 || data == null || size < 8 || data.Length < 8) return 0;
            int state = BitConverter.ToInt32(data, 4);
            return state >= 1 && state <= 4 ? state : 0;
        }

        private static string ReadDevNodeString(uint node, uint property)
        {
            byte[] buf = new byte[512];
            uint size = (uint)buf.Length, type;
            uint rc = CM_Get_DevNode_Registry_PropertyW(node, property, out type, buf, ref size, 0);
            if (rc == 0x1A /* CR_BUFFER_SMALL */ && size > (uint)buf.Length && size <= 65536)
            {
                buf = new byte[size];
                rc = CM_Get_DevNode_Registry_PropertyW(node, property, out type, buf, ref size, 0);
            }
            if (rc != 0 || size < 2) return null;
            return Encoding.Unicode.GetString(buf, 0, (int)Math.Min(size, (uint)buf.Length)).TrimEnd('\0');
        }

        private static int ReadDevNodePower(uint node)
        {
            byte[] buf = new byte[64];
            uint size = (uint)buf.Length, type;
            uint rc = CM_Get_DevNode_Registry_PropertyW(node, CM_DRP_DEVICE_POWER_DATA, out type, buf, ref size, 0);
            return PowerStateFromData(buf, rc, type, size);
        }

        private static List<DisplayAdapter> EnumerateDisplayAdapters()
        {
            var list = new List<DisplayAdapter>();
            try
            {
                const uint flags = CM_GETIDLIST_FILTER_CLASS | CM_GETIDLIST_FILTER_PRESENT;
                uint len;
                if (CM_Get_Device_ID_List_SizeW(out len, DisplayClassGuid, flags) != 0 || len == 0) return list;
                char[] ids = new char[len];
                if (CM_Get_Device_ID_ListW(DisplayClassGuid, ids, len, flags) != 0) return list;
                foreach (string id in new string(ids).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    uint node;
                    if (CM_Locate_DevNodeW(out node, id, 0) != 0) continue;
                    uint status, problem;
                    uint statusRc = CM_Get_DevNode_Status(out status, out problem, node, 0);
                    string name = CleanDeviceDescription(ReadDevNodeString(node, CM_DRP_FRIENDLYNAME));
                    if (name.Length == 0) name = CleanDeviceDescription(ReadDevNodeString(node, CM_DRP_DEVICEDESC));
                    int bus = -1;
                    byte[] busBuf = new byte[4];
                    uint busSize = 4, busType;
                    if (CM_Get_DevNode_Registry_PropertyW(node, CM_DRP_BUSNUMBER, out busType, busBuf, ref busSize, 0) == 0 && busSize >= 4)
                        bus = (int)BitConverter.ToUInt32(busBuf, 0);
                    list.Add(new DisplayAdapter
                    {
                        InstanceId = id,
                        Name = name,
                        Problem = ProblemFromStatus(statusRc, status, problem),
                        Bus = bus,
                        Power = ReadDevNodePower(node),
                        DriverKey = ReadDevNodeString(node, CM_DRP_DRIVER)
                    });
                }
            }
            catch (Exception ex) { AppSettings.LogError("GPU.Discovery", ex); }
            return list;
        }

        // WMI Win32_VideoController.AdapterRAM is this driver-key value.
        private static ulong ReadDriverMemorySize(string driverKey)
        {
            if (string.IsNullOrEmpty(driverKey)) return 0;
            try
            {
                using (var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64))
                using (var key = root.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + driverKey))
                {
                    if (key == null) return 0;
                    ulong v = ParseRegistryQword(key.GetValue("HardwareInformation.MemorySize"));
                    return v <= uint.MaxValue ? v : 0;
                }
            }
            catch { return 0; }
        }

        private void FindNvidiaNode(IList<DisplayAdapter> adapters)
        {
            int nvidia = 0;
            for (int i = 0; i < adapters.Count; i++) if (adapters[i].IsNvidia) nvidia++;
            if (nvidia > 1) return; // Multiple NVIDIA adapters: do not guess the NVML index.
            int idx = FindSingleNvidia(adapters);
            Snapshot.GpuProblemCode = idx >= 0 ? adapters[idx].Problem : 0;
            _nvidiaInstance = idx >= 0 ? adapters[idx].InstanceId : null;
            LocateNvidiaNode();
        }

        private void InitNonNvmlGpuBackends(IList<DisplayAdapter> adapters)
        {
            _amdAdl = new AmdAdlReader();
            _intelIgcl = new IntelIgclReader();
            // Prefer discrete Intel Arc dGPU over integrated AMD Radeon APU (e.g. Ryzen + Arc desktop)
            if (_intelIgcl.IsActive && _intelIgcl.IsDiscrete && (!_amdAdl.IsActive || !_amdAdl.IsDiscrete))
            {
                try { _amdAdl.Dispose(); } catch { }
                _amdAdl = null;
            }
            else if (_amdAdl.IsActive)
            {
                try { _intelIgcl.Dispose(); } catch { }
                _intelIgcl = null;
            }
            InitGenericGpuFallback(adapters);
        }

        // Decides when a deferred NVIDIA start may run. Pure state, no hardware access.
        // power: 0 = unknown, 1 = D0, 2..4 = D1..D3 (same encoding as DevicePower).
        internal struct DeferredNvidiaGate
        {
            internal const int MaxInitAttempts = 3;
            internal const int UnknownGraceSeconds = 10;
            internal const int RetrySeconds = 5;
            private bool _unknown;
            private long _unknownSince, _retryAt;
            private int _failures;

            public int Failures { get { return _failures; } }

            // True on the first unknown reading of a run, so the caller can re-locate the device node once.
            public bool Observe(long now, int power, out bool start)
            {
                bool firstUnknown = false;
                start = false;
                if (power >= 2 && power <= 4) { _unknown = false; return false; }
                if (power == 0)
                {
                    // A dGPU already seen in D1..D3 must not be woken by one failed CM read.
                    // Only a persistent loss of power data falls back to the previous immediate start.
                    if (!_unknown) { _unknown = true; _unknownSince = now; firstUnknown = true; }
                    if (now - _unknownSince < UnknownGraceSeconds * Stopwatch.Frequency) return firstUnknown;
                }
                else _unknown = false;
                start = _failures == 0 || now >= _retryAt;
                return firstUnknown;
            }

            // Returns true when NVML should be given up for this session (same as a startup failure).
            public bool InitFailed(long now)
            {
                _failures++;
                _retryAt = now + RetrySeconds * Stopwatch.Frequency;
                return _failures >= MaxInitAttempts;
            }
        }

        // Runs while _nvidiaDeferred. Returns true when this poll should continue on the normal path.
        private bool CompleteDeferredNvidiaInit(long nowTicks)
        {
            int power = DevicePower();
            _report.PowerState = power;
            _wakeSettle.ObservePower(power, nowTicks); // the deferred start happens at a D3->D0 edge
            bool start;
            if (_deferredGate.Observe(nowTicks, power, out start))
                LocateNvidiaNode(); // One CM re-lookup per unknown run; never wakes the dGPU.
            if (!start)
            {
                if (power >= 2 && power <= 4 || _nvmlGpuSleeping)
                {
                    _nvmlGpuSleeping = true;
                    ClearGpuReadings("Uyku modunda");
                }
                LogGpu(nowTicks, power, power >= 2 && power <= 4 ? GpuState.Sleeping : GpuState.Unknown, -1, -1);
                return false;
            }

            // D0 (or power data lost for UnknownGraceSeconds): start as the immediate startup path did.
            List<DisplayAdapter> present = EnumerateDisplayAdapters();
            if (!ChooseDirectNvml(present))
            {
                StartNvidiaHelper(present);
                return false;
            }
            InitNvml();
            if (_nvmlInitialized && _nvmlDevice != IntPtr.Zero)
            {
                _nvidiaDeferred = false;
                if (Snapshot.GpuProblemCode == 0 && _nvApiFan == null)
                    _nvApiFan = new NvApiFanReader(_nvmlPciBusId);
            }
            else if (!_deferredGate.InitFailed(nowTicks))
            {
                // A failure right at the D3->D0 edge may be transient; retry on a later D0 poll.
                LogGpu(nowTicks, power, GpuState.Unknown, -1, -1);
                return false;
            }
            else
            {
                // Same backends as an NVML failure at startup.
                _nvidiaDeferred = false;
                InitNonNvmlGpuBackends(EnumerateDisplayAdapters());
            }
            Snapshot.Gpu.Name = _gpuName;
            Snapshot.GpuShortName = FormatShortGpuName(_gpuName);
            Snapshot.IsIntegratedGpu = _isIntegratedGpu;
            return true;
        }

        private void LocateNvidiaNode()
        {
            _hasNvidiaNode = false;
            if (_nvidiaInstance == null) return;
            try { _hasNvidiaNode = CM_Locate_DevNodeW(out _nvidiaNode, _nvidiaInstance, 0) == 0; }
            catch (Exception ex) { AppSettings.LogError("GPU.Locate", ex); }
        }

        internal Func<int> DevicePowerHook; // Checks only.

        private int DevicePower()
        {
            if (DevicePowerHook != null) return DevicePowerHook();
            if (!_hasNvidiaNode) return 0;
            try
            {
                uint size = (uint)_powerData.Length, type;
                uint rc = CM_Get_DevNode_Registry_PropertyW(_nvidiaNode, CM_DRP_DEVICE_POWER_DATA,
                    out type, _powerData, ref size, 0);
                return PowerStateFromData(_powerData, rc, type, size);
            }
            catch (Exception ex)
            {
                _hasNvidiaNode = false;
                AppSettings.LogError("GPU.PowerState", ex);
            }
            return 0;
        }

        internal sealed class GpuPollPolicy
        {
            private long _idleSince = -1, _nextProbe;
            public bool Quiet { get { return _nextProbe != 0; } }
            public void Reset() { _idleSince = -1; _nextProbe = 0; }

            // 0 = unknown, 1 = D0, 2..4 = D1..D3. D0 at zero load is legitimate.
            public bool ShouldRead(long now, int power)
            {
                if (power >= 2 && power <= 4)
                {
                    Reset();
                    return false;
                }
                return now >= _nextProbe;
            }

            public void Observe(long now, bool idle)
            {
                if (!idle) { Reset(); return; }
                if (_idleSince < 0) _idleSince = now;
                // Give Optimus a quiet interval even when Windows exposes no power data.
                if (now - _idleSince >= Stopwatch.Frequency)
                    _nextProbe = now + 2 * Stopwatch.Frequency;
            }
        }

        // Capture consecutive observations before the two-second log throttle.
        // No extra driver queries, no suppression of real short-lived loads.
        internal struct WakeTrace
        {
            private bool _wasD3, _pending;
            private long _first;
            private float _c, _w, _load;
            private int _mhz;
            private string _pair;

            public void Observe(long now, int power, GpuState state, SystemSnapshot s)
            {
                if (_pending)
                {
                    _pending = false;
                    if (now - _first <= 5 * Stopwatch.Frequency)
                        _pair = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            " wake=D3-D0 firstC={0} firstW={1} firstLoad={2} firstMHz={3} nextMs={4} nextState={5} nextC={6} nextW={7}",
                            _c, _w, _load, _mhz, (now - _first) * 1000 / Stopwatch.Frequency, state,
                            s.Gpu.Available ? s.Gpu.CurrentC : -1, s.GpuPowerAvailable ? s.GpuPowerWatts : -1);
                }
                if (_wasD3 && power == 1 && state == GpuState.Ready && _pair == null)
                {
                    _pending = true;
                    _first = now;
                    _c = s.Gpu.CurrentC;
                    _w = s.GpuPowerAvailable ? s.GpuPowerWatts : -1;
                    _load = s.GpuLoadAvailable ? s.GpuLoadPercent : -1;
                    _mhz = s.GpuClockAvailable ? s.GpuClockMhz : -1;
                }
                _wasD3 = power == 4;
            }

            public string Take()
            {
                string result = _pair;
                _pair = null;
                return result;
            }
        }

        // Measured on an FX506HM (RTX 3060 Laptop): while the Optimus dGPU is in a light sleep, NVML returns a
        // cached idle snapshot instead of a sensor reading: a temperature that can be minutes or hours old with a
        // fixed power value (6.100/6.104 W; ~13.5-14 W in the first half second of a wake). Seen in 21/21 wakes;
        // a fresh reading followed within ~110 ms. The snapshot was 75 C on a ~35 C GPU and reached Min/Avg/Max.
        // The power value is not a freshness signal: the stale temperature was also paired with a moving ~13.5-14 W.
        // Not a threshold, only equality: after a wake, an NVML start or a resume the first temperature is taken as
        // the possible snapshot, and readings are held until the temperature differs from it (bounded). Later, a
        // reading equal to the whole snapshot pair (temperature and exact mW) is skipped without clearing anything.
        // Cross-check (h2, hot sleep, 9/9 wakes): NVAPI's core sensor read the live temperature at the same moment
        // (51.3 while NVML said 40, next NVML 51). A reading within one degree of the rounded NVAPI core value is
        // real and is published at once, so a steady temperature is not hidden until the bound. Two degrees or more
        // apart holds it past the bound while that NVAPI value is fresh, up to ContradictedCapSeconds.
        internal enum SettleVerdict { Publish, Blank, Skip }

        internal sealed class WakeSettle
        {
            internal const int MaxHoldSeconds = 10, SkipWindowSeconds = 30;
            // NVML gives whole degrees and crossC is NVAPI rounded: one degree apart is the same reading
            // (quantization), two or more is a contradiction. A cross value older than this is not evidence.
            internal const int ContradictC = 2, CrossFreshSeconds = 2, ContradictedCapSeconds = 120;
            private bool _armed, _hasSnapshot, _snapshotHasPower, _powerMoved, _fromWake, _hasCross;
            private long _since, _crossTicks;
            private int _snapshotTemp, _held, _lastKnownPower, _lastCrossC, _firstCrossC = -1;
            private uint _snapshotMw;

            public bool Armed { get { return _armed; } }
            public bool FromWake { get { return _fromWake; } }
            // Set when a hold window ends; the caller logs and clears it.
            public string Note;
            // Raw NVAPI core value behind crossC, for the note only (NaN when none).
            public float CrossRaw = float.NaN;

            public void Arm(long now, bool fromWake)
            {
                _armed = true;
                _fromWake = fromWake;
                _since = now;
                _hasSnapshot = false;
                _powerMoved = false;
                _hasCross = false;
                _crossTicks = 0;
                _firstCrossC = -1;
                _held = 0;
            }

            private static bool CrossAgrees(int temp, int crossC)
            {
                return crossC >= 0 && Math.Abs(crossC - temp) < ContradictC;
            }

            private void ObserveCross(long now, int crossC)
            {
                if (crossC < 0) return;
                if (_firstCrossC < 0) _firstCrossC = crossC;
                _hasCross = true;
                _crossTicks = now;
                _lastCrossC = crossC;
            }

            // The latest NVAPI value is fresh and two degrees or more from this temperature (checked against the
            // current NVML value, so a move of NVML alone does not end the contradiction).
            private bool Contradicted(long now, long freq, int temp)
            {
                return _hasCross && now - _crossTicks <= CrossFreshSeconds * freq
                    && Math.Abs(_lastCrossC - temp) >= ContradictC;
            }

            // 1 = D0, 2..4 = D1..D3, 0 = unknown (same encoding as DevicePower). Unknown is skipped, so
            // D3 -> unknown -> D0 still counts as a wake.
            public void ObservePower(int current, long now)
            {
                if (current == 0) return;
                if (current == 1 && _lastKnownPower >= 2 && _lastKnownPower <= 4) Arm(now, true);
                _lastKnownPower = current;
            }

            // True when Decide would hold or skip this reading, so the caller fetches the cross-check value only then.
            public bool MayHold(long now, long freq, int temp, bool powerOk, uint mw)
            {
                return _armed || SkipPair(now, freq, temp, powerOk, mw);
            }

            // Whether MayHold could become true for a reading taken now; its values are not known yet.
            public bool MayNeedCross(long now, long freq)
            {
                return _armed || _hasSnapshot && now - _since <= SkipWindowSeconds * freq;
            }

            // The stale power value comes with the snapshot temperature (B4: confirmed 40 C, 6.100 W); a live reading
            // at another temperature that happens to hit the same mW is real power (Astra P1-2).
            public bool IsSnapshotPower(long now, long freq, int temp, bool powerOk, uint mw)
            {
                return SkipPair(now, freq, temp, powerOk, mw);
            }

            private bool SkipPair(long now, long freq, int temp, bool powerOk, uint mw)
            {
                return _hasSnapshot && _snapshotHasPower && powerOk && temp == _snapshotTemp && mw == _snapshotMw
                    && now - _since <= SkipWindowSeconds * freq;
            }

            // crossC: rounded independent core temperature, or -1 when none.
            public SettleVerdict Decide(long now, long freq, int temp, bool powerOk, uint mw, int crossC)
            {
                if (_armed)
                {
                    if (!_hasSnapshot)
                    {
                        _hasSnapshot = true;
                        _since = now; // the bound counts from the first read, not from Arm
                        _snapshotTemp = temp;
                        _snapshotHasPower = powerOk;
                        _snapshotMw = mw;
                        _held = 1;
                        if (CrossAgrees(temp, crossC)) return Settle("cross", 0);
                        ObserveCross(now, crossC);
                        return SettleVerdict.Blank;
                    }
                    if (powerOk && (!_snapshotHasPower || mw != _snapshotMw)) _powerMoved = true;
                    long ms = (now - _since) * 1000 / freq;
                    if (CrossAgrees(temp, crossC)) return Settle("cross", ms);
                    ObserveCross(now, crossC);
                    bool contradicted = Contradicted(now, freq, temp);
                    // A moved temperature proves NVML is live unless NVAPI contradicts it and stayed put or moved the
                    // other way (Astra, ea102fb: 75 -> 76 C with NVAPI at 35 C published 76 C). Both sensors moving the
                    // same way since the first NVAPI value is live data: a GPU whose NVAPI core channel reads a fixed
                    // offset publishes at once instead of waiting for the cap (reviewer round 7).
                    // NVAPI must move at least ContradictC (a 1 C change is rounding jitter) and the two moves must match in
                    // size (reviewer round 8: 75/35 -> 76/36 and 75/35 -> 90/36 published).
                    int nvmlMove = temp - _snapshotTemp, crossMove = _lastCrossC - _firstCrossC;
                    bool movedTogether = _firstCrossC >= 0 && _hasCross && Math.Abs(crossMove) >= ContradictC
                        && Math.Sign(crossMove) == Math.Sign(nvmlMove) && Math.Abs(nvmlMove - crossMove) < ContradictC;
                    if (temp != _snapshotTemp && (!contradicted || movedTogether)) return Settle("temp", ms);
                    // The bound only stands in for a missing cross-check. While the latest fresh NVAPI value contradicts
                    // this temperature it stays held until NVAPI agrees or both sensors move together (Astra P1-3), up to a hard cap far
                    // above the measured snapshot lifetime (<= 6 s): without one, a GPU whose NVAPI core channel reads a
                    // fixed offset (unverified mapping) would show no temperature, load, clock, power or VRAM at all.
                    if (ms <= MaxHoldSeconds * 1000L || (contradicted && ms <= ContradictedCapSeconds * 1000L))
                    {
                        _held++;
                        return SettleVerdict.Blank;
                    }
                    // Temperature never moved within the bound: it is the real one. Keep the pair rule only
                    // if the power value was live, so a constant GPU is not skipped later.
                    _armed = false;
                    if (!_powerMoved) _hasSnapshot = false;
                    Note = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "settle={4} ms={5} first={0}C/{1}mW held={2} powerMoved={3}", _snapshotTemp, _snapshotMw, _held, _powerMoved,
                        contradicted ? "cap-contradicted" : "bound", ms);
                }
                // The snapshot came back while the device still reported D0 (measured, up to 6 s after an edge).
                // Only near the wake, so a power value frozen at the snapshot mW cannot freeze the display.
                if (!CrossAgrees(temp, crossC) && SkipPair(now, freq, temp, powerOk, mw)) return SettleVerdict.Skip;
                return SettleVerdict.Publish;
            }

            private SettleVerdict Settle(string reason, long ms)
            {
                _armed = false;
                Note = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "settle={0} first={1}C/{2}mW held={3} ms={4} nvapi={5:0.00}", reason, _snapshotTemp, _snapshotMw, _held, ms, CrossRaw);
                return SettleVerdict.Publish;
            }
        }

        private void LogGpu(long now, int power, GpuState state, int rt, int rps)
        {
            if (!AppSettings.DiagnosticsEnabled) { _wakeTrace = new WakeTrace(); return; }
            _wakeTrace.Observe(now, power, state, Snapshot);
            if (now - _lastGpuDiagnostic < Stopwatch.Frequency * 2) return;
            AppSettings.LogGpu(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "power={0} state={1} tempRC={2} pstateRC={3} C={4} W={5} load={6} MHz={7}{8}",
                power == 0 ? "?" : "D" + (power - 1), state, rt, rps,
                Snapshot.Gpu.Available ? Snapshot.Gpu.CurrentC : -1,
                Snapshot.GpuPowerAvailable ? Snapshot.GpuPowerWatts : -1,
                Snapshot.GpuLoadAvailable ? Snapshot.GpuLoadPercent : -1,
                Snapshot.GpuClockAvailable ? Snapshot.GpuClockMhz : -1, _wakeTrace.Take()));
            _lastGpuDiagnostic = Stopwatch.GetTimestamp();
        }

        private void PollNvml()
        {
            if (_helper != null) { PollNvidiaHelper(false); return; }
            if (ServiceNvidiaRemoval()) return;
            if (_nvmlInitialized && !NvidiaGuardAlive())
            {
                // The notification is gone while NVML is connected: no further call from this process.
                AppSettings.LogEvent("GPU.Helper", "guard lost");
                AbandonUnreleasedNvidiaSession();
                _nvmlGpuSleeping = true;
                ClearGpuReadings("GPU yeniden bağlanıyor");
                StartNvidiaHelper(EnumerateDisplayAdapters());
                return;
            }
            // A stopped adapter must not inherit activity from the working iGPU.
            if (Snapshot.GpuProblemCode != 0) return;
            long nowTicks = Stopwatch.GetTimestamp();
            if (_nvidiaDeferred && !CompleteDeferredNvidiaInit(nowTicks)) return;
            int devicePower = 0;
            if (!_isDesktop && _nvmlWasActive)
            {
                devicePower = DevicePower();
                _report.PowerState = devicePower;
                _wakeSettle.ObservePower(devicePower, nowTicks);
                if (!_gpuPoll.ShouldRead(nowTicks, devicePower))
                {
                    if (devicePower >= 2)
                    {
                        _nvmlGpuSleeping = true;
                        ClearGpuReadings("Uyku modunda");
                        LogGpu(nowTicks, devicePower, GpuState.Sleeping, -1, -1);
                    }
                    return;
                }
            }
            if (!_nvmlInitialized || _nvmlDevice == IntPtr.Zero)
            {
                if (_nvmlWasActive)
                {
                    ReconnectNvml();
                    return;
                }

                PollOtherGpu();
                return;
            }

            ApplyNvidiaReading(nowTicks, devicePower);
        }

        private void PollOtherGpu()
        {
            _nvmlFanPercent = -1;
            if (_gpuFallbackActive)
            {
                PollGenericGpuFallback();
                if (Snapshot.GpuPowerAvailable)
                    Snapshot.GpuPowerStats.Record(Snapshot.GpuPowerWatts);
            }
            else
            {
                Snapshot.GpuLoadAvailable = Snapshot.GpuClockAvailable = false;
                Snapshot.GpuPowerAvailable = Snapshot.VramAvailable = Snapshot.VramClockAvailable = false;
                Snapshot.Gpu.SetUnavailable("GPU algılanmadı");
            }
        }

        // Direct calls, or the results of the same calls from the helper (_nvReply).
        private void ApplyNvidiaReading(long nowTicks, int devicePower)
        {
            try
            {
                // Avoid additional clock and power probes when the dGPU may be asleep.
                uint temp = 0;
                int rt = NvTemperature(out temp);
                bool tempValid = (rt == 0 && temp >= 5u && temp <= 130u);

                uint pstate = 0;
                int rps = 0;
                if (tempValid)
                {
                    try { rps = NvPowerState(out pstate); }
                    catch (EntryPointNotFoundException) { rps = 3; }
                }

                GpuState state = ClassifyNvml(_isDesktop, rt, temp, rps);
                if (state != GpuState.Ready)
                {
                    _nvmlGpuSleeping = true;
                    if (state == GpuState.Lost)
                    {
                        _gpuPoll.Reset();
                        ReconnectNvml();
                    }
                    else
                    {
                        if (!_isDesktop) _gpuPoll.Observe(nowTicks, true);
                        ClearGpuReadings(state == GpuState.Sleeping ? "Uyku modunda" : "GPU sensör okuma hatası");
                    }
                    LogGpu(nowTicks, devicePower, state, rt, rps);
                    return;
                }

                uint powerMw;
                int powerRc = NvPowerUsage(out powerMw);
                bool powerOk = powerRc == 0 && powerMw > 0u && powerMw < 1500000u;
                if (!_isDesktop)
                {
                    int crossC = -1;
                    float coreC;
                    _wakeSettle.CrossRaw = float.NaN;
                    if (_wakeSettle.MayHold(nowTicks, Stopwatch.Frequency, (int)temp, powerOk, powerMw)
                        && NvCoreTemp(out coreC))
                    {
                        crossC = (int)Math.Round(coreC, MidpointRounding.AwayFromZero);
                        _wakeSettle.CrossRaw = coreC;
                    }
                    SettleVerdict verdict = _wakeSettle.Decide(nowTicks, Stopwatch.Frequency, (int)temp, powerOk, powerMw, crossC);
                    if (_wakeSettle.Note != null)
                    {
                        AppSettings.LogGpuSettle(_wakeSettle.Note);
                        _wakeSettle.Note = null;
                    }
                    if (verdict == SettleVerdict.Blank)
                    {
                        // Still the possible snapshot: show nothing. The device is in D0, so not "asleep" (Astra audit).
                        _nvmlGpuSleeping = true;
                        if (Snapshot.Gpu.Available) ClearGpuReadings("GPU uyanıyor");
                        else Snapshot.Gpu.SetUnavailable("GPU uyanıyor");
                        _gpuPoll.Observe(nowTicks, true);
                        LogGpu(nowTicks, devicePower, GpuState.Sleeping, rt, rps);
                        return;
                    }
                    if (verdict == SettleVerdict.Skip)
                    {
                        ApplySnapshotPairSkip();
                        LogGpu(nowTicks, devicePower, state, rt, rps);
                        return;
                    }
                }

                _nvmlGpuSleeping = false;

                string sub = "";
                NvmlUtilization util;
                if (NvUtilization(out util) == 0 && util.gpu <= 100u)
                {
                    Snapshot.GpuLoadPercent = util.gpu;
                    Snapshot.GpuLoadAvailable = true;
                }
                else
                {
                    Snapshot.GpuLoadPercent = 0f;
                    Snapshot.GpuLoadAvailable = false;
                }
                if (Snapshot.GpuLoadAvailable)
                {
                    sub = string.Format("Yük: %{0:0}", Snapshot.GpuLoadPercent);
                }

                uint clockMhz;
                if (NvClock(0 /* NVML_CLOCK_GRAPHICS */, out clockMhz) == 0 && clockMhz > 0 && clockMhz <= 6000u)
                {
                    Snapshot.GpuClockMhz = (int)clockMhz;
                    Snapshot.GpuClockAvailable = true;
                }
                else
                {
                    Snapshot.GpuClockMhz = 0;
                    Snapshot.GpuClockAvailable = false;
                }

                uint memClockMhz;
                if (NvClock(2 /* NVML_CLOCK_MEM */, out memClockMhz) == 0 && memClockMhz > 0 && memClockMhz <= 30000u)
                {
                    Snapshot.VramClockMhz = (int)memClockMhz;
                    Snapshot.VramClockAvailable = true;
                }
                else
                {
                    Snapshot.VramClockMhz = 0;
                    Snapshot.VramClockAvailable = false;
                }

                // A temperature confirmed by NVAPI can come with the snapshot power value (B4: 40 C real, 6.100 W stale):
                // that power value is neither shown nor recorded, and an older value is not left standing in its place.
                bool snapshotPower = !_isDesktop && _wakeSettle.IsSnapshotPower(nowTicks, Stopwatch.Frequency, (int)temp, powerOk, powerMw);
                if (powerOk && !snapshotPower)
                {
                    float watts = powerMw / 1000f;
                    Snapshot.GpuPowerWatts = watts;
                    Snapshot.GpuPowerStats.Record(watts);
                    Snapshot.GpuPowerAvailable = true;
                    sub += (sub.Length > 0 ? "  •  " : "") + string.Format("{0:0.0} W", watts);
                }
                else ClearGpuPower();

                if (!_nvmlFanUnsupported)
                {
                    uint nvFanPct = 0;
                    bool gotNvmlFan = false;
                    if (!_nvmlFanV2Unsupported)
                    {
                        try
                        {
                            if (NvFanSpeedV2(out nvFanPct) == 0 && nvFanPct <= 100)
                                gotNvmlFan = true;
                        }
                        catch (EntryPointNotFoundException)
                        {
                            _nvmlFanV2Unsupported = true;
                        }
                        catch { }
                    }
                    if (!gotNvmlFan)
                    {
                        try
                        {
                            if (NvFanSpeed(out nvFanPct) == 0 && nvFanPct <= 100)
                                gotNvmlFan = true;
                        }
                        catch { }
                    }
                    if (gotNvmlFan)
                    {
                        _nvmlFanFailStreak = 0;
                        _nvmlFanPercent = (int)nvFanPct;
                    }
                    else
                    {
                        _nvmlFanPercent = -1;
                        _nvmlFanFailStreak++;
                        if (_nvmlFanFailStreak >= 3)
                            _nvmlFanUnsupported = true;
                    }
                }

                bool vramOk = false;
                bool triedV2Ok = false;
                if (!_nvmlMemV2Unsupported)
                {
                    try
                    {
                        var memV2 = new NvmlMemoryV2 { version = NvmlMemoryV2Version };
                        int mv2 = NvMemoryV2(ref memV2);
                        if (mv2 == 0)
                        {
                            triedV2Ok = true;
                            vramOk = Snapshot.SetNvmlVramV2(memV2.total, memV2.used, memV2.free, memV2.reserved);
                        }
                        else if (mv2 == 2 || mv2 == 3 || mv2 == 25)
                        {
                            // 2=INVALID_ARGUMENT, 3=NOT_SUPPORTED, 25=ARGUMENT_VERSION_MISMATCH
                            _nvmlMemV2Unsupported = true;
                        }
                    }
                    catch (EntryPointNotFoundException)
                    {
                        _nvmlMemV2Unsupported = true;
                    }
                }
                if (!triedV2Ok)
                {
                    NvmlMemory mem;
                    if (NvMemory(out mem) != 0)
                        mem = new NvmlMemory();
                    vramOk = Snapshot.SetNvmlVram(mem.total, mem.used, mem.free);
                }
                if (vramOk)
                    sub += (sub.Length > 0 ? "  •  " : "") +
                           "VRAM: " + SystemSnapshot.MemoryText(Snapshot.VramUsedGb, Snapshot.VramTotalGb);

                PollNvidiaExtraTemps();

                Snapshot.Gpu.UpdateTemp((float)temp, sub);
                if (!_isDesktop)
                    _gpuPoll.Observe(nowTicks, Snapshot.GpuLoadAvailable && Snapshot.GpuLoadPercent == 0);
                LogGpu(nowTicks, devicePower, state, rt, rps);
            }
            catch (Exception ex)
            {
                AppSettings.LogError("NVML.Poll", ex);
                _nvmlGpuSleeping = true;
                ClearGpuReadings("GPU sensör okuma hatası");
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct NvmlUtilization
        {
            public uint gpu;
            public uint memory;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct NvmlMemory
        {
            public ulong total;
            public ulong free;
            public ulong used;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct NvmlMemoryV2
        {
            public uint version;
            public ulong total;
            public ulong reserved;
            public ulong free;
            public ulong used;
        }

        internal static readonly uint NvmlMemoryV2Version = (uint)Marshal.SizeOf(typeof(NvmlMemoryV2)) | (2u << 24);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlInit_v2();

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlShutdown();

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

        [StructLayout(LayoutKind.Sequential)]
        internal struct NvmlPciInfo
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] busIdLegacy;
            public uint domain;
            public uint bus;
            public uint device;
            public uint pciDeviceId;
            public uint pciSubSystemId;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] busId;
        }

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlDeviceGetPciInfo_v3(IntPtr device, out NvmlPciInfo pci);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlDeviceGetName(IntPtr device, byte[] name, uint length);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlDeviceGetTemperature(IntPtr device, uint sensorType, out uint temp);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlDeviceGetPowerState(IntPtr device, out uint pstate);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlDeviceGetClockInfo(IntPtr device, uint clockType, out uint clockMhz);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint powerMilliwatts);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlDeviceGetMemoryInfo_v2(IntPtr device, ref NvmlMemoryV2 memory);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint speedPercent);

        internal const uint NVML_FI_DEV_MEMORY_TEMP = 82u;

        [StructLayout(LayoutKind.Sequential)]
        internal struct NvmlFieldValue
        {
            public uint fieldId;
            public uint scopeId;
            public long timestamp;
            public long latencyUsec;
            public int valueType;
            public int nvmlReturn;
            public ulong value;
        }

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlDeviceGetFieldValues(IntPtr device, int valuesCount, [In, Out] NvmlFieldValue[] values);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int nvmlDeviceGetFanSpeed_v2(IntPtr device, uint fan, out uint speedPercent);

        internal static bool ShouldQueryNvidiaExtraTemps(bool gpuSleeping, uint problemCode)
        {
            // Called only from the already-gated NVML D0 poll path:
            // - D3 sleeping or Windows device error -> NEVER query NVAPI/fallback (zero wakeups)
            // - D0 awake (even at 0% idle / Quiet cadence) -> allowed inside the existing sparse NVML poll
            return !gpuSleeping && problemCode == 0u;
        }

        private void PollNvidiaExtraTemps()
        {
            bool hasHs = false, hasVram = false;
            float hsC = 0f, vramC = 0f;
            string hsSrc = "", vramSrc = "";
            bool canQueryExtra = ShouldQueryNvidiaExtraTemps(_nvmlGpuSleeping, Snapshot.GpuProblemCode);

            // 1. Official NVML Field 82 (NVML_FI_DEV_MEMORY_TEMP) for GDDR6X / GDDR7 VRAM temperature
            if (canQueryExtra && !_nvmlMemTempUnsupported && (_nvmlDevice != IntPtr.Zero || _nvReply != null))
            {
                try
                {
                    _nvmlMemTempField[0].fieldId = NVML_FI_DEV_MEMORY_TEMP;
                    _nvmlMemTempField[0].scopeId = 0;
                    _nvmlMemTempField[0].nvmlReturn = 0;
                    _nvmlMemTempField[0].value = 0;
                    int rc = NvMemoryTemp();
                    if (rc == 0)
                    {
                        int frc = _nvmlMemTempField[0].nvmlReturn;
                        if (frc == 0)
                        {
                            uint raw = (uint)_nvmlMemTempField[0].value;
                            if (raw >= 5u && raw <= 130u)
                            {
                                hasVram = true;
                                vramC = raw;
                                vramSrc = "NVML";
                            }
                        }
                        else if (frc == 2 || frc == 3)
                        {
                            // 2=INVALID_ARGUMENT, 3=NOT_SUPPORTED
                            _nvmlMemTempUnsupported = true;
                        }
                    }
                    else if (rc == 2 || rc == 3)
                    {
                        _nvmlMemTempUnsupported = true;
                    }
                }
                catch (EntryPointNotFoundException)
                {
                    _nvmlMemTempUnsupported = true;
                }
                catch { }
            }

            // 2. Generation-aware NVAPI 0x65FE3AAD (runs inside the already-gated D0 NVML poll;
            //    reads Hot Spot / VRAM temp even at 0% D0 idle, while strictly blocked during D3 sleep)
            if (canQueryExtra && (_nvReply != null || _nvApiFan != null && _nvApiFan.IsThermalActive))
            {
                bool nvHs, nvVram;
                float nvHsC, nvVramC;
                if (NvExtraTemps(out nvHs, out nvHsC, out nvVram, out nvVramC))
                {
                    if (!hasHs && nvHs) { hasHs = true; hsC = nvHsC; hsSrc = "NVAPI"; }
                    if (!hasVram && nvVram) { hasVram = true; vramC = nvVramC; vramSrc = "NVAPI"; }
                }
            }

            // 3. HWiNFO64 SM2 / Afterburner MAHM fallback (only when GPU is awake in D0 and a metric is still missing)
            if ((!hasHs || !hasVram) && canQueryExtra)
            {
                TryReadFallbackGpuExtraTemps(ref hasHs, ref hsC, ref hsSrc, ref hasVram, ref vramC, ref vramSrc);
            }

            Snapshot.GpuHotSpotAvailable = hasHs;
            Snapshot.GpuHotSpotC = hsC;
            Snapshot.GpuHotSpotSource = hsSrc;
            Snapshot.GpuVramTempAvailable = hasVram;
            Snapshot.GpuVramTempC = vramC;
            Snapshot.GpuVramTempSource = vramSrc;
        }

        private static string NormalizeGpuModelKey(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw.ToUpperInvariant();
            // Strip HWiNFO section prefix like "GPU [#0]:" or "GPU #0:"
            int colon = s.IndexOf(':');
            if (colon >= 0 && colon < 16 && s.IndexOf("GPU", 0, colon, StringComparison.Ordinal) >= 0)
                s = s.Substring(colon + 1);
            s = s.Replace("(TM)", " ").Replace("(R)", " ").Replace("™", " ").Replace("®", " ");
            string[] rawTokens = s.Split(new[] { ' ', '-', '_', '/', '(', ')', '[', ']', ',', ':' }, StringSplitOptions.RemoveEmptyEntries);
            var kept = new List<string>(rawTokens.Length);
            for (int i = 0; i < rawTokens.Length; i++)
            {
                string t = rawTokens[i];
                if (t == "NVIDIA" || t == "GEFORCE" || t == "AMD" || t == "INTEL" ||
                    t == "CORPORATION" || t == "CORP" || t == "GPU" ||
                    t == "SERIES" || t == "EDITION" || t == "FAMILY")
                    continue;
                kept.Add(t);
            }
            return string.Join(" ", kept.ToArray());
        }

        internal static bool HwInfoGpuSectionMatches(string activeGpuName, string sectionName)
        {
            if (string.IsNullOrEmpty(activeGpuName) || string.IsNullOrEmpty(sectionName)) return false;
            string gpu = activeGpuName.ToUpperInvariant();
            string sec = sectionName.ToUpperInvariant();

            bool gpuNv = gpu.Contains("NVIDIA") || gpu.Contains("GEFORCE") || gpu.Contains("RTX") || gpu.Contains("GTX") || gpu.Contains("QUADRO");
            bool gpuAmd = !gpuNv && (gpu.Contains("AMD") || gpu.Contains("RADEON"));
            bool gpuIntel = !gpuNv && !gpuAmd && (gpu.Contains("INTEL") || gpu.Contains("ARC") || gpu.Contains("IRIS") || gpu.Contains("UHD"));

            bool secNv = sec.Contains("NVIDIA") || sec.Contains("GEFORCE") || sec.Contains("RTX") || sec.Contains("GTX") || sec.Contains("QUADRO");
            bool secAmd = sec.Contains("AMD") || sec.Contains("RADEON");
            bool secIntel = sec.Contains("INTEL") || sec.Contains("ARC") || sec.Contains("IRIS") || sec.Contains("UHD");

            if (gpuNv && (!secNv || secAmd || secIntel)) return false;
            if (gpuAmd && (!secAmd || secNv || secIntel)) return false;
            if (gpuIntel && (!secIntel || secNv || secAmd)) return false;
            if (!gpuNv && !gpuAmd && !gpuIntel) return false;

            string gpuKey = NormalizeGpuModelKey(activeGpuName);
            string secKey = NormalizeGpuModelKey(sectionName);
            if (gpuKey.Length == 0 || secKey.Length == 0) return false;
            return string.Equals(gpuKey, secKey, StringComparison.Ordinal);
        }

        internal static int ResolveUniqueHwInfoGpuSensorIndex(string activeGpuName, string[] sectionNames)
        {
            if (string.IsNullOrEmpty(activeGpuName) || sectionNames == null) return -1;
            int foundIdx = -1;
            for (int i = 0; i < sectionNames.Length; i++)
            {
                if (!HwInfoGpuSectionMatches(activeGpuName, sectionNames[i])) continue;
                if (foundIdx >= 0) return -1; // Ambiguous duplicate GPU models (e.g. dual identical GPUs) -> omit
                foundIdx = i;
            }
            return foundIdx;
        }

        internal static bool IsAfterburnerHotSpotLabel(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.IndexOf("CPU", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (name.IndexOf("GPU", StringComparison.OrdinalIgnoreCase) < 0) return false;
            return name.IndexOf("Hot Spot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("Hotspot", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static bool IsAfterburnerVramTempLabel(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.IndexOf("CPU", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("DIMM", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            return name.IndexOf("VRAM temperature", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("GPU memory temperature", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.Equals("Memory temperature", StringComparison.OrdinalIgnoreCase);
        }

        private void TryReadFallbackGpuExtraTemps(
            ref bool hasHs, ref float hsC, ref string hsSrc,
            ref bool hasVram, ref float vramC, ref string vramSrc)
        {
            long now = Stopwatch.GetTimestamp();
            long minWait = (_cachedFbHasHs || _cachedFbHasVramT) ? Stopwatch.Frequency : (Stopwatch.Frequency * 3);
            if (_lastHwInfoGpuExtraProbeTicks != 0 && (now - _lastHwInfoGpuExtraProbeTicks) < minWait)
            {
                if (!hasHs && _cachedFbHasHs) { hasHs = true; hsC = _cachedFbHsC; hsSrc = _cachedFbHsSource; }
                if (!hasVram && _cachedFbHasVramT) { hasVram = true; vramC = _cachedFbVramTC; vramSrc = _cachedFbVramTSource; }
                return;
            }
            _lastHwInfoGpuExtraProbeTicks = now;

            bool foundHs = false, foundVram = false;
            float fHs = 0f, fVram = 0f;
            string fHsSrc = "", fVramSrc = "";

            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read))
                using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    if (IsHwInfoHeaderValid(acc))
                    {
                        uint offSensors = acc.ReadUInt32(20);
                        uint szSensor = acc.ReadUInt32(24);
                        uint numSensors = acc.ReadUInt32(28);
                        uint offReadings = acc.ReadUInt32(32);
                        uint szReading = acc.ReadUInt32(36);
                        uint numReadings = acc.ReadUInt32(40);
                        if (FitsHwInfoSensors(acc.Capacity, offSensors, szSensor, numSensors) &&
                            FitsHwInfo(acc.Capacity, offReadings, szReading, numReadings) &&
                            szSensor >= 136 && numSensors <= 256)
                        {
                            string[] secNames = new string[numSensors];
                            for (uint si = 0; si < numSensors; si++)
                            {
                                long secOff = offSensors + (long)si * szSensor;
                                acc.ReadArray(secOff + 8, _hwInfoNameBuf, 0, 128);
                                int sLen = Array.IndexOf<byte>(_hwInfoNameBuf, 0);
                                if (sLen < 0) sLen = 128;
                                secNames[si] = Encoding.ASCII.GetString(_hwInfoNameBuf, 0, sLen);
                            }
                            int uniqueSensorIdx = ResolveUniqueHwInfoGpuSensorIndex(_gpuName, secNames);
                            if (uniqueSensorIdx >= 0)
                            {
                                for (uint i = 0; i < numReadings; i++)
                                {
                                    long baseOff = offReadings + (long)i * szReading;
                                    if (acc.ReadInt32(baseOff) != 1) continue; // SENSOR_TYPE_TEMP
                                    if (acc.ReadUInt32(baseOff + 4) != (uint)uniqueSensorIdx) continue;

                                    acc.ReadArray(baseOff + 12, _hwInfoNameBuf, 0, 128);
                                    int len = Array.IndexOf<byte>(_hwInfoNameBuf, 0);
                                    if (len < 0) len = 128;
                                    string label = Encoding.ASCII.GetString(_hwInfoNameBuf, 0, len);

                                    if (IsHwInfoLimitOrNonReadingLabel(label)) continue;

                                    if (!foundHs && (label.IndexOf("GPU Hot Spot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                     label.IndexOf("GPU Hotspot", StringComparison.OrdinalIgnoreCase) >= 0))
                                    {
                                        double val = SharedCelsius(acc, baseOff);
                                        if (val >= 5.0 && val <= 130.0) { foundHs = true; fHs = (float)val; fHsSrc = "HWiNFO"; }
                                    }
                                    else if (!foundVram && (label.IndexOf("GPU Memory Junction", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                            label.IndexOf("GPU Memory Temp", StringComparison.OrdinalIgnoreCase) >= 0))
                                    {
                                        double val = SharedCelsius(acc, baseOff);
                                        if (val >= 5.0 && val <= 130.0) { foundVram = true; fVram = (float)val; fVramSrc = "HWiNFO"; }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            // Legacy MAHM entries have no adapter identity; only use on verified single-GPU systems.
            if (_videoAdapterCount == 1 && (!foundHs || !foundVram))
            {
                try
                {
                    using (var mmf = MemoryMappedFile.OpenExisting("MAHMSharedMemory", MemoryMappedFileRights.Read))
                    using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                    {
                        if (acc.Capacity >= 24 && acc.ReadUInt32(0) == 0x4D41484D)
                        {
                            uint headerSize = acc.ReadUInt32(8);
                            uint entryCount = acc.ReadUInt32(12);
                            uint entrySize = acc.ReadUInt32(16);
                            if (FitsAfterburner(acc.Capacity, headerSize, entrySize, entryCount))
                            {
                                for (uint i = 0; i < entryCount; i++)
                                {
                                    long baseOff = headerSize + (long)i * entrySize;
                                    acc.ReadArray(baseOff, _mahmNameBuf, 0, 260);
                                    int len = Array.IndexOf<byte>(_mahmNameBuf, 0);
                                    if (len < 0) len = 260;
                                    string name = Encoding.ASCII.GetString(_mahmNameBuf, 0, len);

                                    // Reject ambiguous "GPU temperature 2" and non-GPU labels like "CPU Hot Spot"
                                    if (!foundHs && IsAfterburnerHotSpotLabel(name))
                                    {
                                        float val = acc.ReadSingle(baseOff + 1300);
                                        if (!float.IsNaN(val) && !float.IsInfinity(val) && val >= 5f && val <= 130f)
                                        { foundHs = true; fHs = val; fHsSrc = "Afterburner"; }
                                    }
                                    else if (!foundVram && IsAfterburnerVramTempLabel(name))
                                    {
                                        float val = acc.ReadSingle(baseOff + 1300);
                                        if (!float.IsNaN(val) && !float.IsInfinity(val) && val >= 5f && val <= 130f)
                                        { foundVram = true; fVram = val; fVramSrc = "Afterburner"; }
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            _cachedFbHasHs = foundHs;
            _cachedFbHsC = fHs;
            _cachedFbHsSource = fHsSrc;
            _cachedFbHasVramT = foundVram;
            _cachedFbVramTC = fVram;
            _cachedFbVramTSource = fVramSrc;

            if (!hasHs && foundHs) { hasHs = true; hsC = fHs; hsSrc = fHsSrc; }
            if (!hasVram && foundVram) { hasVram = true; vramC = fVram; vramSrc = fVramSrc; }
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        #endregion

        #region AMD / Intel Native GPU Fallback (Zero extra drivers)

        internal static ulong DedicatedBytes(ulong registry, ulong wmi)
        {
            // WDDM caps 32-bit AdapterRAM / MemorySize at 0xFFF00000 (4095 MiB) for >=4 GiB GPUs.
            if (registry > 0 && registry != 0xFFF00000UL && registry != uint.MaxValue && registry != ulong.MaxValue) return registry;
            return wmi < 0xFFF00000UL ? wmi : 0;
        }

        // Keep the problem code on the same row as the name and memory, regardless of enumeration order.
        internal struct GpuCandidate
        {
            internal string Name;
            internal ulong Capacity;
            internal uint Problem;
            private bool _discrete;

            internal void Consider(string name, ulong effRam, uint problem)
            {
                float ramGb = (float)(effRam / (1024.0 * 1024.0 * 1024.0));

                bool integrated = IsLikelyIntegratedGpu(name, ramGb);
                bool isDiscrete = !integrated &&
                                  (name.IndexOf("Radeon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   name.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   name.IndexOf("Arc", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   name.IndexOf("RTX", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   name.IndexOf("GTX", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   name.IndexOf("GeForce", StringComparison.OrdinalIgnoreCase) >= 0);

                if (Name != null && (_discrete && !isDiscrete ||
                    _discrete == isDiscrete && effRam <= Capacity)) return;
                Name = name;
                Capacity = effRam;
                _discrete = isDiscrete;
                Problem = problem;
            }
        }

        private void InitGenericGpuFallback(IList<DisplayAdapter> adapters)
        {
            try
            {
                string intelName = _intelIgcl != null && _intelIgcl.IsActive ? _intelIgcl.DeviceName : null;
                int intelMatches = 0;
                uint intelProblem = 0;
                // Detect primary discrete/integrated GPU name & VRAM from Configuration Manager and the
                // driver key (one-time). Same values as WMI Win32_VideoController, without waking a hybrid dGPU.
                {
                    var best = new GpuCandidate();
                    foreach (DisplayAdapter adapter in adapters)
                    {
                        string name = (adapter.Name ?? "").Trim();
                        if (name.Length == 0 || name.IndexOf("Basic Display", StringComparison.OrdinalIgnoreCase) >= 0)
                            continue;

                        _videoAdapterCount++;
                        ulong ram = ReadDriverMemorySize(adapter.DriverKey);
                        ulong regVramBytes = TryReadRegistryVramBytes(name);
                        // AdapterRAM is a DWORD. A saturated value is not a measured 4 GiB capacity.
                        ulong effRam = DedicatedBytes(regVramBytes, ram);
                        uint problem = adapter.Problem;
                        best.Consider(name, effRam, problem);
                        if (string.Equals(name, intelName, StringComparison.OrdinalIgnoreCase))
                        {
                            intelMatches++;
                            intelProblem = problem;
                        }
                    }

                    string bestName = best.Name;
                    ulong bestRam = best.Capacity;
                    if (!string.IsNullOrEmpty(bestName))
                    {
                        Snapshot.GpuProblemCode = best.Problem;
                        _gpuName = bestName.Replace("(R)", "").Replace("(TM)", "").Trim();
                        if (bestRam > 0)
                            _gpuFallbackTotalVramGb = (float)(bestRam / (1024.0 * 1024.0 * 1024.0));
                        _isIntegratedGpu = IsLikelyIntegratedGpu(bestName, _gpuFallbackTotalVramGb);
                        _gpuFallbackActive = true;
                    }
                }

                // Finalize AMD ADL / Intel IGCL discrete/integrated identity BEFORE selecting Dedicated vs Shared VRAM counter
                if (_amdAdl != null && _amdAdl.IsActive)
                {
                    _gpuFallbackActive = true;
                }
                if (_intelIgcl != null && _intelIgcl.IsActive)
                {
                    if (!string.IsNullOrEmpty(_intelIgcl.DeviceName) &&
                        (_gpuName == "GPU" || (_intelIgcl.IsDiscrete && _isIntegratedGpu)))
                    {
                        _gpuFallbackTotalVramGb = 0;
                        string selected = intelName.Replace("(R)", "").Replace("(TM)", "").Trim();
                        // Never transfer an error from a different GPU to an IGCL override.
                        if (!string.Equals(_gpuName, selected, StringComparison.OrdinalIgnoreCase))
                            Snapshot.GpuProblemCode = intelMatches == 1 ? intelProblem : 0;
                        _gpuName = selected;
                        _isIntegratedGpu = !_intelIgcl.IsDiscrete;
                    }
                    _gpuFallbackActive = true;
                }

                if (_intelIgcl != null && _intelIgcl.IsActive &&
                    _gpuName.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _isIntegratedGpu = !_intelIgcl.IsDiscrete;
                    _gpuCounterKey = AdapterKey(_intelIgcl.AdapterLuid);
                }

                if (Snapshot.GpuProblemCode != 0) return;

                // Windows 10/11 native GPU Adapter Memory counter (Dedicated for dGPU, Shared for iGPU)
                if (PerformanceCounterCategory.Exists("GPU Adapter Memory"))
                {
                    var cat = new PerformanceCounterCategory("GPU Adapter Memory");
                    string[] insts = cat.GetInstanceNames();
                    if (insts != null && insts.Length > 0)
                    {
                        string primaryCounter = _isIntegratedGpu ? "Shared Usage" : "Dedicated Usage";
                        string secondaryCounter = _isIntegratedGpu ? "Dedicated Usage" : "Shared Usage";
                        string counterToUse = cat.CounterExists(primaryCounter) ? primaryCounter : secondaryCounter;

                        string chosen = null;
                        float maxUsed = -1f;
                        for (int i = 0; i < insts.Length; i++)
                        {
                            if (!MatchesAdapter(insts[i], _gpuCounterKey)) continue;
                            try
                            {
                                using (var probe = new PerformanceCounter("GPU Adapter Memory", counterToUse, insts[i], true))
                                {
                                    float v = probe.NextValue();
                                    if (v > maxUsed) { maxUsed = v; chosen = insts[i]; }
                                }
                            }
                            catch { }
                        }
                        if (chosen != null)
                        {
                            _sharedVramCounter = counterToUse == "Shared Usage";
                            _gpuVramUsedCounter = new PerformanceCounter("GPU Adapter Memory", counterToUse, chosen, true);
                            _gpuVramUsedCounter.NextValue();
                            // Bind the engine fallback to the same adapter as memory.
                            if (_gpuCounterKey == null) _gpuCounterKey = InstanceAdapterKey(chosen);
                        }
                    }
                }

                RefreshGenericGpu3dCounters();
                _lastGpuCounterRefreshTicks = Stopwatch.GetTimestamp();
            }
            catch
            {
                // Non-fatal
            }
        }

        internal static string AdapterKey(ulong luid)
        {
            return luid == 0 ? null : string.Format("luid_0x{0:x8}_0x{1:x8}_", luid >> 32, (uint)luid);
        }

        internal static string InstanceAdapterKey(string instance)
        {
            int start = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
            if (start < 0) return null;
            int end = instance.IndexOf("_phys_", start, StringComparison.OrdinalIgnoreCase);
            return end <= start ? null : instance.Substring(start, end + 1 - start);
        }

        internal static bool MatchesAdapter(string instance, string key)
        {
            return key == null || instance.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // Do not publish iGPU telemetry under a different vendor's discrete GPU name.
        internal static bool AcceptsVendor(string name, bool intel)
        {
            if (string.IsNullOrEmpty(name)) return true;
            if (name.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("GeForce", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (name.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0) return intel;
            if (name.IndexOf("Radeon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0) return !intel;
            return true;
        }

        internal static bool IsLikelyIntegratedGpu(string name, float dedicatedVramGb)
        {
            if (string.IsNullOrEmpty(name)) return dedicatedVramGb < 0.6f;
            // Mobile GeForce GTX 680M/780M and Radeon RX Vega are discrete.
            if (name.IndexOf("GeForce", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Radeon RX Vega", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (name.IndexOf("UHD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Iris", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("HD Graphics", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Radeon Graphics", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Vega", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Intel(R) Graphics", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Intel Graphics", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Arc(TM) Graphics", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Arc Graphics", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (name.IndexOf("Radeon", StringComparison.OrdinalIgnoreCase) >= 0 &&
                 name.IndexOf("RX ", StringComparison.OrdinalIgnoreCase) < 0 &&
                 (name.IndexOf("M Graphics", StringComparison.OrdinalIgnoreCase) >= 0 ||
                  name.EndsWith("M", StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
            return dedicatedVramGb > 0f && dedicatedVramGb < 0.6f;
        }

        private static ulong TryReadRegistryVramBytes(string adapterName)
        {
            ulong best = 0;
            try
            {
                const string videoClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
                using (var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64))
                using (var cls = root.OpenSubKey(videoClass))
                {
                    if (cls == null) return 0;
                    string[] subNames = cls.GetSubKeyNames();
                    for (int i = 0; i < subNames.Length; i++)
                    {
                        if (!subNames[i].StartsWith("00")) continue;
                        try
                        {
                            using (var sub = cls.OpenSubKey(subNames[i]))
                            {
                                if (sub == null) continue;
                                string desc = (sub.GetValue("DriverDesc") ?? "").ToString();
                                if (!string.IsNullOrEmpty(adapterName) && !string.IsNullOrEmpty(desc) &&
                                    desc.IndexOf("Microsoft Basic", StringComparison.OrdinalIgnoreCase) < 0 &&
                                    desc.Trim().Equals(adapterName, StringComparison.OrdinalIgnoreCase))
                                {
                                    object qw = sub.GetValue("HardwareInformation.qwMemorySize");
                                    ulong parsed = ParseRegistryQword(qw);
                                    if (parsed > best) best = parsed;
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return best;
        }

        private static ulong ParseRegistryQword(object val)
        {
            if (val == null) return 0;
            if (val is long) return unchecked((ulong)(long)val);
            if (val is ulong) return (ulong)val;
            if (val is int) return unchecked((uint)(int)val);
            byte[] bytes = val as byte[];
            if (bytes != null)
            {
                if (bytes.Length >= 8) return BitConverter.ToUInt64(bytes, 0);
                if (bytes.Length >= 4) return BitConverter.ToUInt32(bytes, 0);
            }
            return 0;
        }

        private void RefreshGenericGpu3dCounters()
        {
            for (int i = 0; i < _gpu3dLoadCounters.Count; i++)
            {
                try { _gpu3dLoadCounters[i].Dispose(); } catch { }
            }
            _gpu3dLoadCounters.Clear();

            try
            {
                if (!PerformanceCounterCategory.Exists("GPU Engine")) return;
                var cat = new PerformanceCounterCategory("GPU Engine");
                string[] insts = cat.GetInstanceNames();
                if (insts == null) return;

                for (int i = 0; i < insts.Length && _gpu3dLoadCounters.Count < 48; i++)
                {
                    if (MatchesAdapter(insts[i], _gpuCounterKey) && insts[i].IndexOf("engtype_3D", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        PerformanceCounter pc = null;
                        try
                        {
                            pc = new PerformanceCounter("GPU Engine", "Utilization Percentage", insts[i], true);
                            pc.NextValue();
                            _gpu3dLoadCounters.Add(pc);
                        }
                        catch
                        {
                            if (pc != null) { try { pc.Dispose(); } catch { } }
                        }
                    }
                }
            }
            catch
            {
                // Ignore
            }
        }

        private void PollGenericGpuFallback()
        {
            bool adlTemp = false, adlLoad = false, adlGClk = false, adlVClk = false, adlPower = false;
            bool adlFanRpmOk = false, adlFanPctOk = false;
            float adlTempC = 0f, adlLoadPct = 0f, adlPowerW = 0f;
            int adlGClkMhz = 0, adlVClkMhz = 0, adlFanRpmVal = 0, adlFanPctVal = 0;

            if (_amdAdl != null && _amdAdl.IsActive && AcceptsVendor(_gpuName, false))
            {
                _amdAdl.TryReadTelemetry(
                    out adlTemp, out adlTempC,
                    out adlLoad, out adlLoadPct,
                    out adlGClk, out adlGClkMhz,
                    out adlVClk, out adlVClkMhz,
                    out adlPower, out adlPowerW,
                    out adlFanRpmOk, out adlFanRpmVal,
                    out adlFanPctOk, out adlFanPctVal);
            }
            ReportGpu sources = adlTemp || adlLoad || adlGClk || adlVClk || adlPower ? ReportGpu.ADL2 : ReportGpu.None;
            _adlFanRpm = adlFanRpmOk ? adlFanRpmVal : -1;
            _adlFanPercent = adlFanPctOk ? adlFanPctVal : -1;
            _igclFanRpm = -1;

            if (_intelIgcl != null && _intelIgcl.IsActive && AcceptsVendor(_gpuName, true))
            {
                bool igTemp, igLoad, igGClk, igVClk, igPower, igFan;
                float igTempC, igLoadPct, igPowerW;
                int igGClkMhz, igVClkMhz, igFanRpm;
                if (_intelIgcl.TryReadTelemetry(
                    out igTemp, out igTempC,
                    out igLoad, out igLoadPct,
                    out igGClk, out igGClkMhz,
                    out igVClk, out igVClkMhz,
                    out igPower, out igPowerW,
                    out igFan, out igFanRpm))
                {
                    if ((!adlTemp && igTemp) || (!adlLoad && igLoad) || (!adlGClk && igGClk) ||
                        (!adlVClk && igVClk) || (!adlPower && igPower)) sources |= ReportGpu.IGCL;
                    if (!adlTemp && igTemp) { adlTemp = true; adlTempC = igTempC; }
                    if (!adlLoad && igLoad) { adlLoad = true; adlLoadPct = igLoadPct; }
                    if (!adlGClk && igGClk) { adlGClk = true; adlGClkMhz = igGClkMhz; }
                    if (!adlVClk && igVClk) { adlVClk = true; adlVClkMhz = igVClkMhz; }
                    if (!adlPower && igPower) { adlPower = true; adlPowerW = igPowerW; }
                    if (igFan) _igclFanRpm = igFanRpm;
                }
            }

            // Extended GPU temps for AMD (ADL2 PMLog 27 / 9), Intel (IGCL vramCurrentTemperature), and HWiNFO/Afterburner fallback
            bool nonNvHs = false, nonNvVram = false;
            float nonNvHsC = 0f, nonNvVramC = 0f;
            string nonNvHsSrc = "", nonNvVramSrc = "";
            if (_amdAdl != null && _amdAdl.IsActive && AcceptsVendor(_gpuName, false))
            {
                if (_amdAdl.LastHasHotSpot) { nonNvHs = true; nonNvHsC = _amdAdl.LastHotSpotC; nonNvHsSrc = "ADL2"; }
                if (_amdAdl.LastHasVramTemp) { nonNvVram = true; nonNvVramC = _amdAdl.LastVramTempC; nonNvVramSrc = "ADL2"; }
            }
            if (!nonNvVram && _intelIgcl != null && _intelIgcl.IsActive && AcceptsVendor(_gpuName, true) && _intelIgcl.LastHasVramTemp)
            {
                nonNvVram = true; nonNvVramC = _intelIgcl.LastVramTempC; nonNvVramSrc = "IGCL";
            }
            if ((!nonNvHs || !nonNvVram) && Snapshot.GpuProblemCode == 0)
            {
                TryReadFallbackGpuExtraTemps(ref nonNvHs, ref nonNvHsC, ref nonNvHsSrc, ref nonNvVram, ref nonNvVramC, ref nonNvVramSrc);
            }
            Snapshot.GpuHotSpotAvailable = nonNvHs;
            Snapshot.GpuHotSpotC = nonNvHsC;
            Snapshot.GpuHotSpotSource = nonNvHsSrc;
            Snapshot.GpuVramTempAvailable = nonNvVram;
            Snapshot.GpuVramTempC = nonNvVramC;
            Snapshot.GpuVramTempSource = nonNvVramSrc;

            if (adlLoad)
            {
                Snapshot.GpuLoadPercent = adlLoadPct;
                Snapshot.GpuLoadAvailable = true;
            }
            else
            {
                long now = Stopwatch.GetTimestamp();
                // Finish the previous interval before priming the next set of counters.
                float totalLoad = 0f;
                bool anyLoad = false;
                for (int i = 0; i < _gpu3dLoadCounters.Count; i++)
                {
                    try
                    {
                        float value = _gpu3dLoadCounters[i].NextValue();
                        if (value >= 0f && value <= 100f) { totalLoad += value; anyLoad = true; }
                    }
                    catch { }
                }
                if (totalLoad > 100f) totalLoad = 100f;
                Snapshot.GpuLoadPercent = totalLoad;
                Snapshot.GpuLoadAvailable = anyLoad;
                if (_lastGpuCounterRefreshTicks == 0 || (now - _lastGpuCounterRefreshTicks) >= Stopwatch.Frequency * 15)
                {
                    _lastGpuCounterRefreshTicks = now;
                    RefreshGenericGpu3dCounters();
                }
            }

            float usedGb = -1;
            if (_gpuVramUsedCounter != null)
            {
                try { usedGb = _gpuVramUsedCounter.NextValue() / 1073741824f; }
                catch { }
            }
            Snapshot.SetCounterVram(usedGb, _gpuFallbackTotalVramGb, _sharedVramCounter);

            if (Snapshot.VramAvailable || (!adlLoad && Snapshot.GpuLoadAvailable)) sources |= ReportGpu.Counters;
            // Fill remaining AMD/Intel metrics via ADL2 or HWiNFO/Afterburner shared memory
            float fbTemp = 0f, fbPower = 0f;
            int fbGClk = 0, fbVClk = 0;
            bool hasFbTemp = false, hasFbGClk = false, hasFbVClk = false, hasFbPower = false;
            if (!adlTemp || !adlGClk || !adlVClk || !adlPower)
            {
                TryReadHwInfoGpu(out hasFbTemp, out fbTemp, out hasFbGClk, out fbGClk, out hasFbVClk, out fbVClk, out hasFbPower, out fbPower);
            }

            if ((!adlTemp && hasFbTemp) || (!adlPower && hasFbPower) || (!adlGClk && hasFbGClk) ||
                (!adlVClk && hasFbVClk)) sources |= ReportGpu.HWiNFO;
            if (adlGClk) { Snapshot.GpuClockMhz = adlGClkMhz; Snapshot.GpuClockAvailable = true; }
            else if (hasFbGClk) { Snapshot.GpuClockMhz = fbGClk; Snapshot.GpuClockAvailable = true; }
            else { Snapshot.GpuClockAvailable = false; }

            if (adlVClk) { Snapshot.VramClockMhz = adlVClkMhz; Snapshot.VramClockAvailable = true; }
            else if (hasFbVClk) { Snapshot.VramClockMhz = fbVClk; Snapshot.VramClockAvailable = true; }
            else
            {
                int fbMemClk;
                if (TryReadFallbackVramClock(out fbMemClk)) { sources |= ReportGpu.Afterburner; Snapshot.VramClockMhz = fbMemClk; Snapshot.VramClockAvailable = true; }
                else Snapshot.VramClockAvailable = false;
            }

            if (adlPower) { Snapshot.GpuPowerWatts = StabilizeGpuPowerWatts(adlPowerW, Snapshot.GpuLoadPercent, Snapshot.GpuLoadAvailable); Snapshot.GpuPowerAvailable = true; }
            else if (hasFbPower) { Snapshot.GpuPowerWatts = StabilizeGpuPowerWatts(fbPower, Snapshot.GpuLoadPercent, Snapshot.GpuLoadAvailable); Snapshot.GpuPowerAvailable = true; }
            else
            {
                Snapshot.GpuPowerAvailable = false;
                Snapshot.GpuPowerWatts = 0f;
                _gpuPowerHistCount = 0;
                _gpuPowerHistIdx = 0;
                _smoothedGpuWatts = -1f;
            }

            _report.Sources = sources;
            float finalTemp = adlTemp ? adlTempC : (hasFbTemp ? fbTemp : -1f);
            if (finalTemp > 0f)
            {
                string sub = Snapshot.GpuLoadAvailable ? string.Format("Yük: %{0:0}", Snapshot.GpuLoadPercent) : "";
                if (Snapshot.GpuPowerAvailable)
                    sub += (sub.Length > 0 ? "  •  " : "") + string.Format("{0:0.0} W", Snapshot.GpuPowerWatts);
                if (Snapshot.VramAvailable)
                    sub += (sub.Length > 0 ? "  •  " : "") + "VRAM: " + SystemSnapshot.MemoryText(Snapshot.VramUsedGb, Snapshot.VramTotalGb);
                Snapshot.Gpu.UpdateTemp(finalTemp, sub);
            }
            else
            {
                Snapshot.Gpu.SetUnavailable(_isIntegratedGpu ? "Dahili GPU" : "GPU sensör desteği yok");
            }
        }

        private float StabilizeGpuPowerWatts(float rawWatts, float gpuLoadPct, bool hasLoad)
        {
            if (rawWatts <= 0f || float.IsNaN(rawWatts) || float.IsInfinity(rawWatts))
                return _smoothedGpuWatts > 0f ? _smoothedGpuWatts : 0f;

            // Active load (>= 1%), elevated power (>= 14W), or any real step (>= 2W):
            // track instantaneously so GPU Watt NEVER lags or gets stuck!
            bool isTrueIdleFloor = hasLoad && gpuLoadPct < 1f && rawWatts < 14f &&
                                   (_smoothedGpuWatts < 0f || Math.Abs(rawWatts - _smoothedGpuWatts) < 2.0f);
            if (!isTrueIdleFloor)
            {
                _gpuPowerHistCount = 0;
                _gpuPowerHistIdx = 0;
                if (_smoothedGpuWatts < 0f || Math.Abs(rawWatts - _smoothedGpuWatts) >= 4.0f)
                    _smoothedGpuWatts = rawWatts;
                else
                    _smoothedGpuWatts = _smoothedGpuWatts * 0.20f + rawWatts * 0.80f;
                return _smoothedGpuWatts;
            }

            // True P8 idle floor (0% load, < 14W, tiny < 2W fluctuation):
            // 3-sample median + tight 0.35W deadband eliminates 1-watt +/- idle bounce without ever locking!
            _gpuPowerHist[_gpuPowerHistIdx] = rawWatts;
            _gpuPowerHistIdx = (_gpuPowerHistIdx + 1) % _gpuPowerHist.Length;
            if (_gpuPowerHistCount < _gpuPowerHist.Length)
                _gpuPowerHistCount++;

            float target;
            if (_gpuPowerHistCount < 3)
            {
                target = rawWatts;
            }
            else
            {
                float a = _gpuPowerHist[0], b = _gpuPowerHist[1], c = _gpuPowerHist[2];
                // Branchless 3-element median
                if (a > b) { float t = a; a = b; b = t; }
                if (b > c) { float t = b; b = c; c = t; }
                if (a > b) { float t = a; a = b; b = t; }
                target = b;
            }

            if (_smoothedGpuWatts < 0f)
            {
                _smoothedGpuWatts = target;
            }
            else
            {
                float diff = target - _smoothedGpuWatts;
                if (Math.Abs(diff) < 0.35f)
                    return _smoothedGpuWatts;
                _smoothedGpuWatts += diff * 0.65f;
            }

            return _smoothedGpuWatts;
        }

        private static string GpuModel(string name)
        {
            string model = (name ?? "").ToUpperInvariant().Replace("(R)", "").Replace("(TM)", "").Trim();
            if (model.StartsWith("GPU", StringComparison.Ordinal))
            {
                int colon = model.IndexOf(':');
                if (colon >= 0) model = model.Substring(colon + 1).Trim();
            }
            return model.Replace(" ", "");
        }

        // All fields must originate from one unambiguous SM2 group.
        internal static void ReadGpuGroup(MemoryMappedViewAccessor acc, byte[] buffer, string name, int adapters,
            out bool hasTemp, out float tempC, out bool hasClk, out int clkMhz,
            out bool hasMemClk, out int memClkMhz, out bool hasPower, out float powerW)
        {
            hasTemp = hasClk = hasMemClk = hasPower = false;
            tempC = powerW = 0;
            clkMhz = memClkMhz = 0;
            if (!IsHwInfoHeaderValid(acc)) return;
            long groups = acc.ReadUInt32(20), stride = acc.ReadUInt32(24), count = acc.ReadUInt32(28);
            long offReadings = acc.ReadUInt32(32), szReading = acc.ReadUInt32(36), numReadings = acc.ReadUInt32(40);
            if (groups < 44 || stride < 136 || count > 4096 || groups + stride * count > offReadings ||
                szReading < 292 || numReadings > 4096 || offReadings + szReading * numReadings > acc.Capacity) return;

            string target = GpuModel(name);
            int selected = -1, generic = -1, candidates = 0;
            for (int g = 0; g < count; g++)
            {
                long pos = groups + g * stride + 8;
                // Most groups are unrelated. Avoid decoding their 128-byte labels.
                int first = acc.ReadByte(pos) | 32;
                if (first != 'g' && (target.Length == 0 || first != (target[0] | 32))) continue;
                string group = SharedName(acc, pos, buffer);
                string model = GpuModel(group);
                if (!group.StartsWith("GPU", StringComparison.Ordinal) && model != target) continue;
                candidates++;
                if (model == "GPU" || (model.StartsWith("GPU[#", StringComparison.Ordinal) && model.EndsWith("]")))
                    generic = g;
                else if (model == target && target.Length > 0)
                {
                    if (selected >= 0) return;
                    selected = g;
                }
            }
            if (selected < 0 && adapters == 1 && candidates == 1) selected = generic;
            if (selected < 0) return;
            for (uint i = 0; i < numReadings; i++)
            {
                long baseOff = offReadings + (long)i * szReading;
                if (hasTemp && hasPower && hasClk && hasMemClk) break;
                if (acc.ReadUInt32(baseOff + 4) != selected) continue;
                int type = acc.ReadInt32(baseOff);
                if (type != 1 && type != 5 && type != 6) continue;
                acc.ReadArray(baseOff + 12, buffer, 0, 128);
                int len = Array.IndexOf<byte>(buffer, 0);
                if (len < 0) len = 128;
                string label = Encoding.ASCII.GetString(buffer, 0, len);
                if (IsHwInfoLimitOrNonReadingLabel(label)) continue;
                double val = type == 1 ? SharedCelsius(acc, baseOff) : acc.ReadDouble(baseOff + 284);
                if (type == 1 && !hasTemp &&
                    (label.IndexOf("GPU Temperature", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     label.IndexOf("GPU Core", StringComparison.OrdinalIgnoreCase) >= 0) &&
                    val > 5.0 && val < 130.0)
                {
                    hasTemp = true; tempC = (float)val;
                }
                else if (type == 6 && !hasClk &&
                    (label.IndexOf("GPU Clock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     label.IndexOf("GPU Core Clock", StringComparison.OrdinalIgnoreCase) >= 0) &&
                    val > 50.0 && val < 6000.0)
                {
                    hasClk = true; clkMhz = (int)Math.Round(val);
                }
                else if (type == 6 && !hasMemClk &&
                    (label.IndexOf("GPU Memory Clock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     label.IndexOf("VRAM Clock", StringComparison.OrdinalIgnoreCase) >= 0) &&
                    val > 50.0 && val < 25000.0)
                {
                    hasMemClk = true; memClkMhz = (int)Math.Round(val);
                }
                else if (type == 5 && !hasPower &&
                    (label.IndexOf("GPU Power", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     label.IndexOf("GPU ASIC Power", StringComparison.OrdinalIgnoreCase) >= 0) &&
                    val > 0.5 && val < 1000.0)
                {
                    hasPower = true; powerW = (float)val;
                }
            }
        }

        private void TryReadHwInfoGpu(
            out bool hasTemp, out float tempC,
            out bool hasClk, out int clkMhz,
            out bool hasMemClk, out int memClkMhz,
            out bool hasPower, out float powerW)
        {
            hasTemp = false; tempC = 0f;
            hasClk = false; clkMhz = 0;
            hasMemClk = false; memClkMhz = 0;
            hasPower = false; powerW = 0f;

            long now = Stopwatch.GetTimestamp();
            if (_lastHwInfoGpuProbeTicks != 0 && (now - _lastHwInfoGpuProbeTicks) < Stopwatch.Frequency * 3)
                return;

            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read))
                using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    ReadGpuGroup(acc, _hwInfoNameBuf, _gpuName, _videoAdapterCount,
                        out hasTemp, out tempC, out hasClk, out clkMhz, out hasMemClk, out memClkMhz, out hasPower, out powerW);
                }
            }
            catch { }

            if (hasTemp || hasClk || hasMemClk || hasPower)
            {
                _lastHwInfoGpuProbeTicks = 0;
                return;
            }
            _lastHwInfoGpuProbeTicks = now;
        }

        // Reject status codes and percentage-sized values before selecting a source.
        // 0 is a measured stop. Keep low-speed desktop fans below the Lenovo 300 RPM limit.
        internal static bool ValidFanRpm(double rpm)
        {
            return rpm == 0 || (rpm >= 100 && rpm <= 12000);
        }

        private void PollFanSpeeds()
        {
            long now = Stopwatch.GetTimestamp();
            if (_lastFanPollTicks != 0 && (now - _lastFanPollTicks) < Stopwatch.Frequency)
                return;
            _lastFanPollTicks = now;

            int cpuRpm = -1;
            int gpuRpm = -1;
            int gpuPct = -1;
            string cpuSource = null, rpmSource = null, pctSource = null;

            // Priority 1: Direct ASUS ATKACPI DSTS fan RPM (ASUS laptops, zero WMI/admin overhead)
            if (_asusFanReader != null && _asusFanReader.IsAvailable)
            {
                bool hasAcpiCpu, hasAcpiGpu;
                int acpiCpuRpm, acpiGpuRpm;
                if (_asusFanReader.TryReadFans(out hasAcpiCpu, out acpiCpuRpm, out hasAcpiGpu, out acpiGpuRpm))
                {
                    if (hasAcpiCpu && ValidFanRpm(acpiCpuRpm)) { cpuRpm = acpiCpuRpm; cpuSource = "ASUS ACPI"; }
                    if (hasAcpiGpu && ValidFanRpm(acpiGpuRpm)) { gpuRpm = acpiGpuRpm; rpmSource = "ASUS ACPI"; }
                }
            }

            // Priority 2 (Laptop OEM EC first so TongFang/GameGaraj/MSI/Clevo/Dell EC takes precedence over any VBIOS offset)
            if (!_isDesktop)
            {
                if ((cpuRpm < 0 || gpuRpm < 0) && _universalFan != null)
                {
                    bool uniHasCpu, uniHasGpu;
                    int uniCpuRpm, uniGpuRpm;
                    if (_universalFan.TryReadFans(out uniHasCpu, out uniCpuRpm, out uniHasGpu, out uniGpuRpm))
                    {
                        if (cpuRpm < 0 && uniHasCpu && ValidFanRpm(uniCpuRpm)) { cpuRpm = uniCpuRpm; cpuSource = _universalFan.SourceLabel; }
                        if (gpuRpm < 0 && uniHasGpu && ValidFanRpm(uniGpuRpm)) { gpuRpm = uniGpuRpm; rpmSource = _universalFan.SourceLabel; }
                    }
                }

                if ((cpuRpm < 0 || gpuRpm < 0) && _laptopEcFan != null && _laptopEcFan.IsActive)
                {
                    bool ecHasCpu, ecHasGpu;
                    int ecCpuRpm, ecGpuRpm;
                    if (_laptopEcFan.TryReadFans(out ecHasCpu, out ecCpuRpm, out ecHasGpu, out ecGpuRpm))
                    {
                        if (cpuRpm < 0 && ecHasCpu && ValidFanRpm(ecCpuRpm)) { cpuRpm = ecCpuRpm; cpuSource = _laptopEcFan.SourceLabel; }
                        if (gpuRpm < 0 && ecHasGpu && ValidFanRpm(ecGpuRpm)) { gpuRpm = ecGpuRpm; rpmSource = _laptopEcFan.SourceLabel; }
                    }
                }
            }

            // Priority 2/3 (Desktop CPU): Desktop motherboard Super I/O via PawnIO LpcIO.bin (Nuvoton / ITE / Fintek)
            if (cpuRpm < 0 && _superIoFan != null)
            {
                int superIoRpm;
                if (_superIoFan.TryReadCpuFanRpm(out superIoRpm) && ValidFanRpm(superIoRpm))
                    { cpuRpm = superIoRpm; cpuSource = "Super I/O"; }
            }

            // Priority 2/3 (GPU): NVIDIA NVAPI (RPM & %) + AMD ADL2 (RPM & %)
            // Skip NVAPI if exact GPU RPM is already known from laptop OEM EC/ACPI OR if Optimus dGPU is sleeping (prevents 500ms D3 wakeup stall!)
            if (_helper != null)
            {
                _helperWantsFan = gpuRpm < 0 && !_nvmlGpuSleeping && !_gpuPoll.Quiet;
                NvidiaReading fan = _nvFan;
                if (_helperWantsFan && fan != null && Stopwatch.GetTimestamp() - _nvFanTicks <= 3 * Stopwatch.Frequency)
                {
                    if (fan.HasRpm && ValidFanRpm(fan.Rpm)) { gpuRpm = fan.Rpm; rpmSource = "NVAPI"; }
                    if (gpuPct < 0 && fan.HasPercent && fan.Percent >= 0 && fan.Percent <= 100) { gpuPct = fan.Percent; pctSource = "NVAPI"; }
                }
            }
            else if (gpuRpm < 0 && !_nvmlGpuSleeping && !_gpuPoll.Quiet && _nvApiFan != null && _nvApiFan.IsActive)
            {
                bool nvHasRpm, nvHasPct;
                int nvRpm, nvPct;
                if (_nvApiFan.TryReadGpuFan(out nvHasRpm, out nvRpm, out nvHasPct, out nvPct))
                {
                    if (gpuRpm < 0 && nvHasRpm && ValidFanRpm(nvRpm)) { gpuRpm = nvRpm; rpmSource = "NVAPI"; }
                    if (gpuPct < 0 && nvHasPct && nvPct >= 0 && nvPct <= 100) { gpuPct = nvPct; pctSource = "NVAPI"; }
                }
            }
            if (gpuRpm < 0 && ValidFanRpm(_adlFanRpm))
                { gpuRpm = _adlFanRpm; rpmSource = "ADL2"; }
            if (gpuRpm < 0 && ValidFanRpm(_igclFanRpm))
                { gpuRpm = _igclFanRpm; rpmSource = "IGCL"; }
            if (gpuPct < 0 && _adlFanPercent >= 0 && _adlFanPercent <= 100)
                { gpuPct = _adlFanPercent; pctSource = "ADL2"; }

            // Priority 3 (Desktop WMI/LHM fallback): DellSMM, LHM/FanControl WMI, Win32_Fan
            if (_isDesktop && (cpuRpm < 0 || gpuRpm < 0) && _universalFan != null)
            {
                bool uniHasCpu, uniHasGpu;
                int uniCpuRpm, uniGpuRpm;
                if (_universalFan.TryReadFans(out uniHasCpu, out uniCpuRpm, out uniHasGpu, out uniGpuRpm))
                {
                    if (cpuRpm < 0 && uniHasCpu && ValidFanRpm(uniCpuRpm)) { cpuRpm = uniCpuRpm; cpuSource = _universalFan.SourceLabel; }
                    if (gpuRpm < 0 && uniHasGpu && ValidFanRpm(uniGpuRpm)) { gpuRpm = uniGpuRpm; rpmSource = _universalFan.SourceLabel; }
                }
            }

            // Priority 4 (GPU %): NVIDIA NVML fan % fallback
            if (gpuPct < 0 && _nvmlFanPercent >= 0 && _nvmlFanPercent <= 100)
                { gpuPct = _nvmlFanPercent; pctSource = "NVML"; }

            // Priority 5: HWiNFO SM2 / Afterburner MAHM Shared Memory fallback (throttled on miss)
            bool allowSharedGpu = Snapshot.GpuProblemCode == 0;
            if (cpuRpm < 0 || (allowSharedGpu && gpuRpm < 0 && gpuPct < 0))
            {
                int fbCpuRpm, fbGpuRpm, fbGpuPct;
                string fbRpmSource, fbPctSource;
                TryReadFallbackFans(out fbCpuRpm, out fbGpuRpm, out fbGpuPct, out fbRpmSource, out fbPctSource);
                if (cpuRpm < 0 && ValidFanRpm(fbCpuRpm)) { cpuRpm = fbCpuRpm; cpuSource = "HWiNFO"; }
                if (allowSharedGpu && gpuRpm < 0 && ValidFanRpm(fbGpuRpm)) { gpuRpm = fbGpuRpm; rpmSource = fbRpmSource; }
                if (allowSharedGpu && gpuPct < 0 && fbGpuPct >= 0 && fbGpuPct <= 100) { gpuPct = fbGpuPct; pctSource = fbPctSource; }
            }

            _report.CpuFanSource = cpuSource;
            _report.GpuFanSource = gpuRpm >= 0 ? rpmSource : pctSource;
            Snapshot.CpuFanRpm = cpuRpm;
            Snapshot.CpuFanAvailable = (cpuRpm >= 0);
            Snapshot.GpuFanRpm = gpuRpm;
            Snapshot.GpuFanPercent = gpuPct;
            Snapshot.GpuFanAvailable = (gpuRpm >= 0 || gpuPct >= 0);
            _gpuFanPctFromNvml = gpuPct >= 0 && pctSource == "NVML";
        }

        private void TryReadFallbackFans(out int cpuRpm, out int gpuRpm, out int gpuPct,
            out string rpmSource, out string pctSource)
        {
            rpmSource = pctSource = "HWiNFO";
            cpuRpm = -1;
            gpuRpm = -1;
            gpuPct = -1;

            long now = Stopwatch.GetTimestamp();
            if (_lastHwInfoFanProbeTicks != 0 && (now - _lastHwInfoFanProbeTicks) < Stopwatch.Frequency * 3)
                return;

            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read))
                using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    if (IsHwInfoHeaderValid(acc))
                    {
                        uint offReadings = acc.ReadUInt32(32);
                        uint szReading = acc.ReadUInt32(36);
                        uint numReadings = acc.ReadUInt32(40);
                        if (FitsHwInfo(acc.Capacity, offReadings, szReading, numReadings))
                        {
                            int exactCpuRpm = -1;
                            int aioRpm = -1;
                            int sysFanRpm = -1;
                            int anySpinningRpm = -1;

                            for (uint i = 0; i < numReadings; i++)
                            {
                                long baseOff = offReadings + (long)i * szReading;
                                int type = acc.ReadInt32(baseOff);

                                if (type == 3) // SENSOR_TYPE_FAN
                                {
                                    acc.ReadArray(baseOff + 12, _hwInfoNameBuf, 0, 128);
                                    int len = Array.IndexOf<byte>(_hwInfoNameBuf, 0);
                                    if (len < 0) len = 128;
                                    string label = Encoding.ASCII.GetString(_hwInfoNameBuf, 0, len);
                                    double val = acc.ReadDouble(baseOff + 284);
                                    if (!ValidFanRpm(val)) continue;
                                    int rpmVal = (int)Math.Round(val);

                                    if (label.IndexOf("GPU", StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        if (gpuRpm < 0 || rpmVal > gpuRpm)
                                            gpuRpm = rpmVal;
                                    }
                                    else if (label.IndexOf("CPU", StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        if (exactCpuRpm < 0 || rpmVal > exactCpuRpm)
                                            exactCpuRpm = rpmVal;
                                    }
                                    else if (label.IndexOf("AIO", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                             label.IndexOf("Pump", StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        if (aioRpm < 0 || rpmVal > aioRpm)
                                            aioRpm = rpmVal;
                                    }
                                    else if (label.IndexOf("Fan1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                             label.IndexOf("Fan 1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                             label.IndexOf("OPT", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                             label.IndexOf("System 1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                             label.IndexOf("Chassis1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                             label.IndexOf("Chassis 1", StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        if (sysFanRpm < 0 || rpmVal > sysFanRpm)
                                            sysFanRpm = rpmVal;
                                    }
                                    else if (rpmVal > 0 && (anySpinningRpm < 0 || rpmVal > anySpinningRpm))
                                    {
                                        anySpinningRpm = rpmVal;
                                    }
                                }
                                else if ((type == 7 || type == 8) && gpuPct < 0)
                                {
                                    acc.ReadArray(baseOff + 12, _hwInfoNameBuf, 0, 128);
                                    int len = Array.IndexOf<byte>(_hwInfoNameBuf, 0);
                                    if (len < 0) len = 128;
                                    string label = Encoding.ASCII.GetString(_hwInfoNameBuf, 0, len);
                                    if (label.IndexOf("GPU Fan", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                        label.IndexOf("RPM", StringComparison.OrdinalIgnoreCase) < 0)
                                    {
                                        double val = acc.ReadDouble(baseOff + 284);
                                        if (!double.IsNaN(val) && !double.IsInfinity(val) && val >= 0.0 && val <= 100.0)
                                            gpuPct = (int)Math.Round(val);
                                    }
                                }
                            }

                            if (exactCpuRpm >= 0) cpuRpm = exactCpuRpm;
                            else if (aioRpm >= 0) cpuRpm = aioRpm;
                            else if (sysFanRpm >= 0) cpuRpm = sysFanRpm;
                            else if (anySpinningRpm >= 0) cpuRpm = anySpinningRpm;
                        }
                    }
                }
            }
            catch { }

            if (gpuRpm < 0 || gpuPct < 0)
            {
                try
                {
                    using (var mmf = MemoryMappedFile.OpenExisting("MAHMSharedMemory", MemoryMappedFileRights.Read))
                    using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                    {
                        if (acc.Capacity >= 24 && acc.ReadUInt32(0) == 0x4D41484D)
                        {
                            uint headerSize = acc.ReadUInt32(8);
                            uint entryCount = acc.ReadUInt32(12);
                            uint entrySize = acc.ReadUInt32(16);
                            if (FitsAfterburner(acc.Capacity, headerSize, entrySize, entryCount))
                            {
                                for (uint i = 0; i < entryCount; i++)
                                {
                                    long baseOff = headerSize + (long)i * entrySize;
                                    acc.ReadArray(baseOff, _mahmNameBuf, 0, 260);
                                    int len = Array.IndexOf<byte>(_mahmNameBuf, 0);
                                    if (len < 0) len = 260;
                                    string name = Encoding.ASCII.GetString(_mahmNameBuf, 0, len);

                                    if (gpuRpm < 0 &&
                                        (name.Equals("Fan tachometer", StringComparison.OrdinalIgnoreCase) ||
                                         name.Equals("Fan tachometer 1", StringComparison.OrdinalIgnoreCase)))
                                    {
                                        float val = acc.ReadSingle(baseOff + 1300);
                                        if (ValidFanRpm(val))
                                            { gpuRpm = (int)Math.Round(val); rpmSource = "Afterburner"; }
                                    }
                                    else if (gpuPct < 0 &&
                                        (name.Equals("Fan speed", StringComparison.OrdinalIgnoreCase) ||
                                         name.Equals("Fan speed 1", StringComparison.OrdinalIgnoreCase)))
                                    {
                                        float val = acc.ReadSingle(baseOff + 1300);
                                        if (!float.IsNaN(val) && !float.IsInfinity(val) && val >= 0f && val <= 100f)
                                            { gpuPct = (int)Math.Round(val); pctSource = "Afterburner"; }
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            if (cpuRpm >= 0 || gpuRpm >= 0 || gpuPct >= 0)
                _lastHwInfoFanProbeTicks = 0;
            else
                _lastHwInfoFanProbeTicks = now;
        }

        #endregion

        #region NVMe / SSD Native IOCTL Temperature

        private void DetectDrives()
        {
            try
            {
                // One-time startup map: PhysicalDiskIndex -> Logical drive roots ("C:\", "D:\") via single fast query
                var diskToRoots = new Dictionary<int, List<string>>();
                try
                {
                    using (var mapS = new ManagementObjectSearcher("SELECT Antecedent, Dependent FROM Win32_LogicalDiskToPartition"))
                    using (var mapRes = mapS.Get())
                    {
                        foreach (ManagementObject rel in mapRes)
                        {
                            using (rel)
                            {
                                string ant = (rel["Antecedent"] ?? "").ToString();
                                string dep = (rel["Dependent"] ?? "").ToString();

                                // Antecedent contains: Disk #0, Partition #1
                                int diskPos = ant.IndexOf("Disk #", StringComparison.OrdinalIgnoreCase);
                                int depPos = dep.IndexOf("DeviceID=\"", StringComparison.OrdinalIgnoreCase);
                                if (diskPos < 0 || depPos < 0) continue;

                                int numStart = diskPos + 6;
                                int numEnd = numStart;
                                while (numEnd < ant.Length && ant[numEnd] >= '0' && ant[numEnd] <= '9') numEnd++;
                                int diskIdx;
                                if (numEnd <= numStart || !int.TryParse(ant.Substring(numStart, numEnd - numStart), out diskIdx))
                                    continue;

                                int letStart = depPos + 10;
                                if (letStart + 2 > dep.Length || dep[letStart + 1] != ':') continue;
                                string root = dep.Substring(letStart, 2) + @"\";

                                List<string> roots;
                                if (!diskToRoots.TryGetValue(diskIdx, out roots))
                                {
                                    roots = new List<string>();
                                    diskToRoots[diskIdx] = roots;
                                }
                                if (!roots.Contains(root))
                                    roots.Add(root);
                            }
                        }
                    }
                }
                catch { }

                // One-time startup enumeration only (never polled via WMI)
                using (var searcher = new ManagementObjectSearcher("SELECT Index, Model, MediaType FROM Win32_DiskDrive"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            string mediaType = (obj["MediaType"] ?? "").ToString();
                            if (mediaType.IndexOf("Removable", StringComparison.OrdinalIgnoreCase) >= 0)
                                continue; // Skip removable USB flash sticks / SD card readers

                            int idx = Convert.ToInt32(obj["Index"]);
                            string model = (obj["Model"] ?? ("Disk " + idx)).ToString().Trim();
                            var metric = new SensorMetric("ssd_" + idx, "SSD", model);
                            var entry = new DriveInfoInternal { Index = idx, Name = model, Metric = metric, SataProfile = DiskHealth.DetectSataProfile(model) };

                            List<string> roots;
                            if (diskToRoots.TryGetValue(idx, out roots) && roots.Count > 0)
                            {
                                roots.Sort(StringComparer.OrdinalIgnoreCase);
                                entry.LogicalRoots.AddRange(roots);
                                var sb = new StringBuilder();
                                for (int r = 0; r < entry.LogicalRoots.Count; r++)
                                {
                                    if (r > 0) sb.Append(", ");
                                    sb.Append(entry.LogicalRoots[r].Substring(0, 2));
                                }
                                metric.DriveLetters = sb.ToString();
                            }

                            _driveList.Add(entry);
                        }
                    }
                }

                // Prefer system drive (C:) first so the primary OS SSD is shown first by default
                _driveList.Sort((a, b) =>
                {
                    bool aSys = a.LogicalRoots.Exists(r => r.StartsWith("C:", StringComparison.OrdinalIgnoreCase));
                    bool bSys = b.LogicalRoots.Exists(r => r.StartsWith("C:", StringComparison.OrdinalIgnoreCase));
                    if (aSys != bSys) return aSys ? -1 : 1;
                    return a.Index.CompareTo(b.Index);
                });

                for (int i = 0; i < _driveList.Count; i++)
                    Snapshot.Drives.Add(_driveList[i].Metric);
            }
            catch
            {
                // Non-fatal
            }
        }

        private void PollDrives()
        {
            for (int i = 0; i < _driveList.Count; i++)
            {
                var d = _driveList[i];
                float tempC;
                if (ReadDriveTempIoctl(d, out tempC) || TryReadHwInfoDriveTemp(d.Name, out tempC))
                {
                    d.Metric.UpdateTemp(tempC, "NVMe / SMART sensörü");
                }
                else
                {
                    d.Metric.SetUnavailable(_isAdmin
                        ? "Sensör desteklenmiyor"
                        : "SSD sıcaklığı için Yönetici izni gerekir");
                }

                // Refresh logical volume capacity (0ms native Win32 DriveInfo, zero WMI)
                if (d.LogicalRoots.Count > 0)
                {
                    long totalBytes = 0;
                    long freeBytes = 0;
                    for (int r = 0; r < d.LogicalRoots.Count; r++)
                    {
                        try
                        {
                            var di = new System.IO.DriveInfo(d.LogicalRoots[r]);
                            if (di.IsReady && di.TotalSize > 0)
                            {
                                totalBytes += di.TotalSize;
                                freeBytes += di.AvailableFreeSpace;
                            }
                        }
                        catch { }
                    }
                    if (totalBytes > 0)
                    {
                        long usedBytes = Math.Max(0L, totalBytes - freeBytes);
                        double gb = 1024.0 * 1024.0 * 1024.0;
                        d.Metric.UpdateDiskCapacity(
                            (float)(usedBytes / gb),
                            (float)(totalBytes / gb),
                            (float)(usedBytes * 100.0 / totalBytes));
                    }
                    else
                    {
                        d.Metric.ClearDiskCapacity();
                    }
                }
            }
        }

        private static bool ReadDriveTempIoctl(DriveInfoInternal drive, out float tempC)
        {
            int physicalDriveIndex = drive.Index;
            long now = Stopwatch.GetTimestamp();
            DiskHealth health = new DiskHealth();
            tempC = 0f;
            string path = @"\\.\PhysicalDrive" + physicalDriveIndex;
            IntPtr hDevice = CreateFile(
                path,
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (hDevice == IntPtr.Zero || hDevice == INVALID_HANDLE_VALUE)
            {
                // Try read-only / metadata-only handle
                hDevice = CreateFile(
                    path,
                    0,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero);
            }

            if (hDevice != IntPtr.Zero && hDevice != INVALID_HANDLE_VALUE)
            {
                try
                {
                    // Tier 1: Windows StorageDeviceTemperatureProperty (52) & StorageAdapterTemperatureProperty (51)
                    // Scan ALL STORAGE_TEMPERATURE_INFO entries (not just [0]) because some NVMe drives put temp in [1]
                    try
                    {
                        uint[] propIds = { 52u, 51u };
                        byte[] outBuffer = new byte[512];
                        for (int p = 0; p < propIds.Length; p++)
                        {
                            STORAGE_PROPERTY_QUERY query = new STORAGE_PROPERTY_QUERY
                            {
                                PropertyId = propIds[p],
                                QueryType = 0 // PropertyStandardQuery
                            };

                            uint bytesReturned;
                            bool ok = DeviceIoControl(
                                hDevice,
                                IOCTL_STORAGE_QUERY_PROPERTY,
                                ref query,
                                (uint)Marshal.SizeOf(typeof(STORAGE_PROPERTY_QUERY)),
                                outBuffer,
                                (uint)outBuffer.Length,
                                out bytesReturned,
                                IntPtr.Zero);

                            if (ok && bytesReturned >= 28)
                            {
                                ushort infoCount = BitConverter.ToUInt16(outBuffer, 12);
                                int maxEntries = Math.Min((int)infoCount, 16);
                                for (int i = 0; i < maxEntries; i++)
                                {
                                    int entryOff = 24 + i * 16;
                                    if (entryOff + 4 > (int)bytesReturned) break;
                                    short t = BitConverter.ToInt16(outBuffer, entryOff + 2);
                                    if (t > 0 && t < 120)
                                    {
                                        tempC = t;
                                        // This fast temperature path normally skips SMART. Reuse its handle
                                        // for one health request at most every five minutes, even on failure.
                                        if (now >= drive.NextHealth)
                                        {
                                            float ignored;
                                            try
                                            {
                                                if (drive.SataProfile != SataWearProfile.None)
                                                    TryReadAtaSmartTemp(hDevice, physicalDriveIndex, out ignored, drive.SataProfile, ref health);
                                                else
                                                    TryReadNvmeHealthLogTemp(hDevice, out ignored, ref health, true);
                                            }
                                            catch { /* A failed health request must never discard temperature. */ }
                                            drive.Metric.Health = health;
                                            drive.NextHealth = now + Stopwatch.Frequency * 300;
                                        }
                                        return true;
                                    }
                                }
                            }
                        }
                    }
                    catch { }

                    // Tier 2 and ATA fallbacks already read SMART. Reuse those buffers.
                    drive.NextHealth = 0;
                    // Works on Crucial E100 / Phison / SMI NVMe SSDs where StorageDeviceTemperatureProperty returns 0
                    try
                    {
                        if (TryReadNvmeHealthLogTemp(hDevice, out tempC, ref health, false))
                            return true;
                    }
                    catch { }

                    // Tier 3a: Native ATA SMART (SMART_RCV_DRIVE_DATA) for SATA SSDs / HDDs
                    try
                    {
                        if (TryReadAtaSmartTemp(hDevice, physicalDriveIndex, out tempC, drive.SataProfile, ref health))
                            return true;
                    }
                    catch { }

                    // Tier 3b: Modern Windows 10/11 AHCI IOCTL_ATA_PASS_THROUGH (0x0004D02C) for SATA SSDs
                    try
                    {
                        if (TryReadAtaPassThroughTemp(hDevice, out tempC, drive.SataProfile, ref health))
                            return true;
                    }
                    catch { }
                }
                finally
                {
                    CloseHandle(hDevice);
                    if (drive.NextHealth == 0) drive.Metric.Health = health;
                }
            }
            else
            {
                drive.NextHealth = 0;
                drive.Metric.Health = new DiskHealth();
            }

            // Tier 4: Windows Storage WMI (MSFT_StorageReliabilityCounter) — handles Intel VMD / RST / RAID
            // Temperature and Wear are evaluated independently; valid direct SMART health is never overwritten.
            DiskHealth wmiHealth = new DiskHealth();
            bool wmiTempOk = TryReadStorageReliabilityTempWmi(physicalDriveIndex, out tempC, ref wmiHealth);
            drive.Metric.Health = DiskHealth.Merge(health, wmiHealth);
            if (wmiTempOk)
                return true;

            return false;
        }

        // STORAGE_PROPERTY_ID in winioctl.h (48 is StorageDeviceIoCapabilityProperty).
        internal const uint StorageDeviceProtocol = 50;
        internal const uint StorageAdapterProtocol = 49;

        private static bool TryReadNvmeHealthLogTemp(IntPtr hDevice, out float tempC, ref DiskHealth health, bool singleProbe)
        {
            tempC = 0f;
            // Buffer: STORAGE_PROPERTY_QUERY header (8B) + STORAGE_PROTOCOL_SPECIFIC_DATA (40B) + NVME_HEALTH_INFO_LOG (512B) = 560B
            uint[] protoProps = { StorageDeviceProtocol, StorageAdapterProtocol };
            uint[] subVals = { 0u, 0xFFFFFFFFu }; // Log page offset zero first
            byte[] buf = new byte[560];

            for (int p = 0; p < (singleProbe ? 1 : protoProps.Length); p++)
            {
                for (int sv = 0; sv < (singleProbe ? 1 : subVals.Length); sv++)
                {
                    Array.Clear(buf, 0, buf.Length);
                    BitConverter.GetBytes(protoProps[p]).CopyTo(buf, 0);   // PropertyId
                    BitConverter.GetBytes(0u).CopyTo(buf, 4);              // QueryType = PropertyStandardQuery
                    BitConverter.GetBytes(3u).CopyTo(buf, 8);              // ProtocolType = ProtocolTypeNvme
                    BitConverter.GetBytes(2u).CopyTo(buf, 12);             // DataType = NVMeDataTypeLogPage
                    BitConverter.GetBytes(2u).CopyTo(buf, 16);             // ProtocolDataRequestValue = 0x02 (Health Info)
                    BitConverter.GetBytes(subVals[sv]).CopyTo(buf, 20);    // ProtocolDataRequestSubValue
                    BitConverter.GetBytes(40u).CopyTo(buf, 24);            // ProtocolDataOffset = sizeof(STORAGE_PROTOCOL_SPECIFIC_DATA)
                    BitConverter.GetBytes(512u).CopyTo(buf, 28);           // ProtocolDataLength = 512

                    uint returned;
                    if (!DeviceIoControlBytes(hDevice, IOCTL_STORAGE_QUERY_PROPERTY, buf, (uint)buf.Length, buf, (uint)buf.Length, out returned, IntPtr.Zero))
                        continue;
                    DiskHealth sample;
                    bool gotTemp = DecodeNvmeHealth(buf, returned, out tempC, out sample);
                    if (sample.Available && !health.Available) health = sample;
                    if (gotTemp) return true;
                }
            }
            return false;
        }

        internal static bool DecodeNvmeHealth(byte[] buf, uint returned, out float tempC)
        {
            DiskHealth ignored;
            return DecodeNvmeHealth(buf, returned, out tempC, out ignored);
        }

        internal static bool DecodeNvmeHealth(byte[] buf, uint returned, out float tempC, out DiskHealth health)
        {
            health = new DiskHealth();
            tempC = 0;
            if (buf == null || returned < 51 || returned > buf.Length ||
                BitConverter.ToUInt32(buf, 8) != 3 || BitConverter.ToUInt32(buf, 12) != 2) return false;
            ulong offset = 8UL + BitConverter.ToUInt32(buf, 24);
            uint length = BitConverter.ToUInt32(buf, 28);
            if (offset < 48 || length < 3 || offset + 3 > returned) return false;
            int available = (int)Math.Min((ulong)length, returned - offset);
            // NVME_HEALTH_INFO_LOG, bytes 0 and 5. PercentageUsed can exceed 100.
            // Require a complete log and plausible spare fields to reject zero-filled replies.
            int pos = (int)offset;
            if (available == 512 && length == 512 && buf[pos + 3] <= 100 && buf[pos + 4] <= 100 &&
                (buf[pos + 3] != 0 || buf[pos + 4] != 0 || buf[pos] != 0 || buf[pos + 5] != 0))
                health = new DiskHealth(buf[pos + 5], buf[pos], true);
            for (int i = 0; i <= 8; i++)
            {
                int field = i == 0 ? 1 : 200 + (i - 1) * 2;
                if (field + 2 > available) break;
                ushort kelvin = BitConverter.ToUInt16(buf, (int)offset + field);
                if (kelvin >= 274 && kelvin <= 395)
                {
                    tempC = kelvin - 273;
                    return true;
                }
            }
            return false;
        }

        private static bool TryReadAtaSmartTemp(IntPtr hDevice, int driveIndex, out float tempC, SataWearProfile sataProfile, ref DiskHealth health)
        {
            tempC = 0f;
            const uint SMART_RCV_DRIVE_DATA = 0x0007C088u;
            byte[] inBuf = new byte[36];
            BitConverter.GetBytes(512u).CopyTo(inBuf, 0); // cBufferSize
            inBuf[4] = 0xD0;                              // READ_ATTRIBUTES
            inBuf[5] = 1;                                 // bSectorCountReg
            inBuf[6] = 1;                                 // bSectorNumberReg
            inBuf[7] = 0x4F;                              // SMART_CYL_LOW
            inBuf[8] = 0xC2;                              // SMART_CYL_HI
            inBuf[9] = 0xA0;                              // bDriveHeadReg
            inBuf[10] = 0xB0;                             // SMART_CMD
            inBuf[11] = 0;                                // IDEREGS.bReserved
            inBuf[12] = (byte)(driveIndex & 0xFF);        // SENDCMDINPARAMS.bDriveNumber

            byte[] outBuf = new byte[528];
            uint returned;
            if (!DeviceIoControlBytes(hDevice, SMART_RCV_DRIVE_DATA, inBuf, (uint)inBuf.Length, outBuf, (uint)outBuf.Length, out returned, IntPtr.Zero))
                return false;
            if (returned < 380)
                return false;

            if (sataProfile != SataWearProfile.None && !health.Available) health = DiskHealth.Ata(outBuf, 16, returned, sataProfile);
            int fallbackTemp = -1;
            // 30 SMART attributes starting at offset 18 (16B header + 2B version), 12 bytes per attribute
            for (int i = 0; i < 30; i++)
            {
                int off = 18 + i * 12;
                if (off + 7 > (int)returned) break;
                byte id = outBuf[off];
                byte rawTemp = outBuf[off + 5];
                if (id == 0xC2 && rawTemp > 0 && rawTemp < 120) // 194 = Temperature
                {
                    tempC = rawTemp;
                    return true;
                }
                if (id == 0xBE && rawTemp > 0 && rawTemp < 120 && fallbackTemp < 0) // 190 = Airflow Temperature
                {
                    fallbackTemp = rawTemp;
                }
            }
            if (fallbackTemp > 0)
            {
                tempC = fallbackTemp;
                return true;
            }
            return false;
        }

        private static bool TryReadAtaPassThroughTemp(IntPtr hDevice, out float tempC, SataWearProfile sataProfile, ref DiskHealth health)
        {
            tempC = 0f;
            const uint IOCTL_ATA_PASS_THROUGH = 0x0004D02Cu;
            // ATA_PASS_THROUGH_EX size/offsets depend on ULONG_PTR width: 48B on x64, 40B on x86
            bool is64 = IntPtr.Size == 8;
            int headerLen = is64 ? 48 : 40;
            int dataBufOffPos = is64 ? 24 : 20;
            int taskFileOff = is64 ? 40 : 32;
            byte[] buf = new byte[headerLen + 512];
            BitConverter.GetBytes((ushort)headerLen).CopyTo(buf, 0); // Length
            BitConverter.GetBytes((ushort)0x02).CopyTo(buf, 2);      // AtaFlags = ATA_FLAGS_DATA_IN
            BitConverter.GetBytes(512u).CopyTo(buf, 8);              // DataTransferLength
            BitConverter.GetBytes(2u).CopyTo(buf, 12);               // TimeOutValue (2s)
            if (is64) BitConverter.GetBytes((ulong)headerLen).CopyTo(buf, dataBufOffPos);
            else BitConverter.GetBytes((uint)headerLen).CopyTo(buf, dataBufOffPos);
            // CurrentTaskFile (8 bytes): Features, SectorCount, SectorNum, CylLow, CylHigh, DeviceHead, Command, Reserved
            buf[taskFileOff + 0] = 0xD0; // SMART READ DATA
            buf[taskFileOff + 1] = 1;    // SectorCount
            buf[taskFileOff + 2] = 1;    // SectorNumber
            buf[taskFileOff + 3] = 0x4F; // SMART_CYL_LOW
            buf[taskFileOff + 4] = 0xC2; // SMART_CYL_HI
            buf[taskFileOff + 5] = 0xA0; // DeviceHead
            buf[taskFileOff + 6] = 0xB0; // ATA SMART_CMD

            uint returned;
            if (!DeviceIoControlBytes(hDevice, IOCTL_ATA_PASS_THROUGH, buf, (uint)buf.Length, buf, (uint)buf.Length, out returned, IntPtr.Zero))
                return false;
            if (returned < (uint)(headerLen + 362))
                return false;

            if (sataProfile != SataWearProfile.None && !health.Available) health = DiskHealth.Ata(buf, headerLen, returned, sataProfile);
            int fallbackTemp = -1;
            // 30 SMART attributes start at offset headerLen + 2, 12 bytes per attribute
            for (int i = 0; i < 30; i++)
            {
                int off = headerLen + 2 + i * 12;
                if (off + 7 > (int)returned) break;
                byte id = buf[off];
                byte rawTemp = buf[off + 5];
                if (id == 0xC2 && rawTemp > 0 && rawTemp < 120)
                {
                    tempC = rawTemp;
                    return true;
                }
                if (id == 0xBE && rawTemp > 0 && rawTemp < 120 && fallbackTemp < 0) // 190 = Airflow Temperature
                {
                    fallbackTemp = rawTemp;
                }
            }
            if (fallbackTemp > 0)
            {
                tempC = fallbackTemp;
                return true;
            }
            return false;
        }

        private static bool IsGenericDriveVendorWord(string word)
        {
            switch (word.ToUpperInvariant())
            {
                case "SAMSUNG": case "KINGSTON": case "CRUCIAL": case "WESTERN": case "DIGITAL":
                case "WD": case "WDC": case "SANDISK": case "MICRON": case "INTEL": case "CORSAIR":
                case "SABRENT": case "SEAGATE": case "TOSHIBA": case "KIOXIA": case "HYNIX":
                case "SK": case "ADATA": case "LEXAR": case "PATRIOT": case "TRANSCEND":
                case "TEAM": case "TEAMGROUP": case "GIGABYTE": case "ASUS": case "MSI": case "PNY":
                case "NVME": case "SATA": case "SSD": case "HDD": case "DRIVE": case "DISK":
                case "PRO": case "EVO": case "PLUS": case "ULTRA": case "BLACK": case "BLUE":
                case "GREEN": case "RED": case "GOLD": case "GEN3": case "GEN4": case "GEN5":
                case "PCIE": case "SOLID": case "STATE":
                    return true;
                default:
                    return false;
            }
        }

        internal static int MatchHwInfoDiskSensorIndex(string driveModel, string[] sectionNames)
        {
            if (string.IsNullOrEmpty(driveModel) || sectionNames == null || sectionNames.Length == 0)
                return -1;

            string model = driveModel.Trim();
            string[] words = model.Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
            string keyToken = "";
            bool keyHasDigit = false;
            for (int w = 0; w < words.Length; w++)
            {
                string tok = words[w];
                if (tok.Length < 3 || IsGenericDriveVendorWord(tok)) continue;
                bool hasDigit = false;
                for (int c = 0; c < tok.Length; c++)
                    if (char.IsDigit(tok[c])) { hasDigit = true; break; }
                // Prefer distinctive model identifiers containing digits (e.g., "980", "SN850X", "CT1000E100SSD8")
                if ((hasDigit && !keyHasDigit) || (hasDigit == keyHasDigit && tok.Length > keyToken.Length))
                {
                    keyToken = tok;
                    keyHasDigit = hasDigit;
                }
            }

            int matchedSensorIdx = -1;
            int bestScore = 0;
            for (int s = 0; s < sectionNames.Length; s++)
            {
                string sName = sectionNames[s] ?? "";
                int score = 0;
                if (sName.IndexOf(model, StringComparison.OrdinalIgnoreCase) >= 0)
                    score = 2;
                else if (keyToken.Length >= 3 && sName.IndexOf(keyToken, StringComparison.OrdinalIgnoreCase) >= 0)
                    score = 1;

                if (score > bestScore) { bestScore = score; matchedSensorIdx = s; }
                else if (score > 0 && score == bestScore) matchedSensorIdx = -1; // ambiguous disk
            }
            return matchedSensorIdx;
        }

        internal static int ClassifyHwInfoDiskTempPriority(string label)
        {
            if (IsHwInfoLimitOrNonReadingLabel(label)) return 0;
            string u = label.ToUpperInvariant();
            bool isSecondary = u.Contains("TEMPERATURE 2") || u.Contains("TEMPERATURE 3") || u.Contains("TEMPERATURE 4") ||
                               u.Contains("TEMP 2") || u.Contains("TEMP 3") || u.Contains("TEMP 4") ||
                               u.Contains("CONTROLLER") || u.Contains("ASIC") || u.Contains("NAND") ||
                               u.Contains("AUX") || u.Contains("SENSOR 2") || u.Contains("SENSOR 3");
            if (isSecondary) return 1;
            if (u.Contains("DRIVE TEMPERATURE") || u.Contains("COMPOSITE") || u.Contains("TEMPERATURE 1") || u.Contains("TEMPERATURE"))
                return 2;
            return 1;
        }

        private bool TryReadHwInfoDriveTemp(string driveModel, out float tempC)
        {
            tempC = 0f;
            if (string.IsNullOrEmpty(driveModel)) return false;
            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting("Global\\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read))
                using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    if (!IsHwInfoHeaderValid(acc)) return false;
                    uint offSensors = acc.ReadUInt32(20);
                    uint szSensor = acc.ReadUInt32(24);
                    uint numSensors = acc.ReadUInt32(28);
                    uint offReadings = acc.ReadUInt32(32);
                    uint szReading = acc.ReadUInt32(36);
                    uint numReadings = acc.ReadUInt32(40);
                    if (offSensors < 44 || szSensor < 136 || numSensors == 0 || numSensors > 512 ||
                        offSensors + (long)szSensor * numSensors > offReadings ||
                        !FitsHwInfo(acc.Capacity, offReadings, szReading, numReadings))
                        return false;

                    string[] sectionNames = new string[numSensors];
                    for (uint s = 0; s < numSensors; s++)
                    {
                        long sOff = offSensors + (long)s * szSensor;
                        acc.ReadArray(sOff + 8, _hwInfoNameBuf, 0, 128);
                        int slen = Array.IndexOf<byte>(_hwInfoNameBuf, 0);
                        if (slen < 0) slen = 128;
                        sectionNames[s] = Encoding.ASCII.GetString(_hwInfoNameBuf, 0, slen);
                    }
                    int matchedSensorIdx = MatchHwInfoDiskSensorIndex(driveModel, sectionNames);
                    if (matchedSensorIdx < 0) return false;

                    int bestPriority = 0;
                    float bestTemp = 0f;
                    for (uint i = 0; i < numReadings; i++)
                    {
                        long baseOff = offReadings + (long)i * szReading;
                        int type = acc.ReadInt32(baseOff);
                        if (type != 1) continue; // SENSOR_TYPE_TEMP
                        uint sensorIdx = acc.ReadUInt32(baseOff + 4);
                        if ((int)sensorIdx != matchedSensorIdx) continue;

                        acc.ReadArray(baseOff + 12, _hwInfoNameBuf, 0, 128);
                        int rlen = Array.IndexOf<byte>(_hwInfoNameBuf, 0);
                        if (rlen < 0) rlen = 128;
                        string rLabel = Encoding.ASCII.GetString(_hwInfoNameBuf, 0, rlen);
                        int prio = ClassifyHwInfoDiskTempPriority(rLabel);
                        if (prio <= bestPriority) continue;

                        double val = SharedCelsius(acc, baseOff);
                        if (!double.IsNaN(val) && !double.IsInfinity(val) && val > 5.0 && val < 115.0)
                        {
                            bestPriority = prio;
                            bestTemp = (float)val;
                            if (bestPriority >= 2) break; // Primary drive temperature found
                        }
                    }
                    if (bestPriority > 0)
                    {
                        tempC = bestTemp;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool TryReadStorageReliabilityTempWmi(int physicalDriveIndex, out float tempC, ref DiskHealth health)
        {
            tempC = 0f;
            try
            {
                string[] queries =
                {
                    "ASSOCIATORS OF {MSFT_PhysicalDisk.DeviceId='" + physicalDriveIndex + "'} WHERE ResultClass=MSFT_StorageReliabilityCounter",
                    "SELECT Temperature, Wear FROM MSFT_StorageReliabilityCounter WHERE DeviceId='" + physicalDriveIndex + "'"
                };
                for (int q = 0; q < queries.Length; q++)
                {
                    try
                    {
                        using (var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", queries[q]))
                        using (var results = searcher.Get())
                        {
                            foreach (ManagementObject obj in results)
                            {
                                using (obj)
                                {
                                    bool gotTemp = false;
                                    try
                                    {
                                        DiskHealth candidate = DiskHealth.FromWmiWear(obj["Wear"]);
                                        health = DiskHealth.Merge(health, candidate);
                                    }
                                    catch { }

                                    object tObj = obj["Temperature"];
                                    if (tObj != null)
                                    {
                                        int t = Convert.ToInt32(tObj);
                                        if (t > 0 && t < 120)
                                        {
                                            tempC = t;
                                            gotTemp = true;
                                        }
                                    }
                                    if (gotTemp) return true;
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct STORAGE_PROPERTY_QUERY
        {
            public uint PropertyId;
            public uint QueryType;
            public uint AdditionalParameters;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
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
            ref STORAGE_PROPERTY_QUERY lpInBuffer,
            uint nInBufferSize,
            byte[] lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
        private static extern bool DeviceIoControlBytes(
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

        #endregion

        #region Kernel32 CPU & RAM P/Invoke

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        private static ulong FileTimeToUInt64(FILETIME ft)
        {
            return ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESSOR_POWER_INFORMATION
        {
            public uint Number;
            public uint MaxMhz;
            public uint CurrentMhz;
            public uint MhzLimit;
            public uint MaxIdleState;
            public uint CurrentIdleState;
        }

        [DllImport("powrprof.dll")]
        private static extern uint CallNtPowerInformation(
            int informationLevel,
            IntPtr lpInputBuffer,
            uint nInputBufferSize,
            [Out] PROCESSOR_POWER_INFORMATION[] lpOutputBuffer,
            uint nOutputBufferSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        #endregion

        public void Dispose()
        {
            if (_disposed) return;
            // The driver goes first, while the watch can still hold a removal back. No poll runs after this block.
            lock (_pollDisposeLock)
            {
                if (_disposed) return;
                _disposed = true;
                if (_nvApiFan != null)
                {
                    try { _nvApiFan.Dispose(); } catch { }
                    _nvApiFan = null;
                }
                ReleaseNvml();
            }
            // Outside the poll lock: unregistering waits for a running CM callback, which may wait for that lock.
            StopNvidiaRemovalWatch(true);
            // It runs from our EXE: gone before Vitals is, so an update or a restart as administrator finds the file free.
            if (_helper != null)
            {
                try { _helper.Dispose(); } catch { }
            }
            lock (_pollDisposeLock)
            {
                if (_pawnIo != null)
                {
                    try { _pawnIo.Dispose(); } catch { }
                }

                if (_ramTempReader != null)
                {
                    try { _ramTempReader.Dispose(); } catch { }
                }

                if (_pchTempReader != null)
                {
                    try { _pchTempReader.Dispose(); } catch { }
                }

                if (_asusFanReader != null)
                {
                    try { _asusFanReader.Dispose(); } catch { }
                }

                if (_superIoFan != null)
                {
                    try { _superIoFan.Dispose(); } catch { }
                }

                if (_laptopEcFan != null)
                {
                    try { _laptopEcFan.Dispose(); } catch { }
                }

                if (_universalFan != null)
                {
                    try { _universalFan.Dispose(); } catch { }
                }

                CloseThermalCounters();

                if (_cpuPerfCounter != null)
                {
                    try { _cpuPerfCounter.Dispose(); } catch { }
                    _cpuPerfCounter = null;
                }

                if (_gpuVramUsedCounter != null)
                {
                    try { _gpuVramUsedCounter.Dispose(); } catch { }
                    _gpuVramUsedCounter = null;
                }

                for (int i = 0; i < _gpu3dLoadCounters.Count; i++)
                {
                    try { _gpu3dLoadCounters[i].Dispose(); } catch { }
                }
                _gpu3dLoadCounters.Clear();

                if (_amdAdl != null)
                {
                    try { _amdAdl.Dispose(); } catch { }
                }

                if (_intelIgcl != null)
                {
                    try { _intelIgcl.Dispose(); } catch { }
                }
            }
        }
    }

    /// <summary>
    /// Safe, zero-dependency Windows native memory optimizer (equivalent to Sysinternals RAMMap / ISLC / Mem Reduct).
    /// Purges unused Windows Standby List &amp; trims idle process working sets without disrupting active games or apps.
    /// </summary>
    public static class RamCleaner
    {
        private const int SystemMemoryListInformation = 80;
        private const int MemoryFlushModifiedList = 3;
        private const int MemoryPurgeStandbyList = 4;
        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint TOKEN_QUERY = 0x0008;
        private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        private const uint PROCESS_SET_QUOTA = 0x0100;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX_CLEAN
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX_CLEAN lpBuffer);

        [DllImport("ntdll.dll")]
        private static extern int NtSetSystemInformation(int infoClass, ref int info, int infoLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValue(string lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, [MarshalAs(UnmanagedType.Bool)] bool disableAll, ref TOKEN_PRIVILEGES newState, uint bufferLength, IntPtr prevState, IntPtr returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        private static bool TryEnablePrivilege(string privName)
        {
            IntPtr token = IntPtr.Zero;
            try
            {
                using (Process cur = Process.GetCurrentProcess())
                {
                    if (!OpenProcessToken(cur.Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out token))
                        return false;
                }
                LUID luid;
                if (!LookupPrivilegeValue(null, privName, out luid))
                    return false;
                TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = SE_PRIVILEGE_ENABLED
                };
                return AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            catch { return false; }
            finally
            {
                if (token != IntPtr.Zero) try { CloseHandle(token); } catch { }
            }
        }

        private static float GetUsedRamMb()
        {
            MEMORYSTATUSEX_CLEAN mem = new MEMORYSTATUSEX_CLEAN { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX_CLEAN)) };
            if (!GlobalMemoryStatusEx(ref mem) || mem.ullTotalPhys == 0 || mem.ullAvailPhys > mem.ullTotalPhys) return -1f;
            ulong used = mem.ullTotalPhys > mem.ullAvailPhys ? (mem.ullTotalPhys - mem.ullAvailPhys) : 0UL;
            return (float)(used / (1024.0 * 1024.0));
        }

        public static float CleanRam(out bool standbyPurged)
        {
            standbyPurged = false;
            float beforeMb = GetUsedRamMb();

            try
            {
                TryEnablePrivilege("SeProfileSingleProcessPrivilege");
                TryEnablePrivilege("SeIncreaseQuotaPrivilege");

                // 1. Safely trim accessible non-critical idle user process working sets (skip self & foreground app/game)
                int selfPid;
                using (var self = Process.GetCurrentProcess()) selfPid = self.Id;
                int fgPid = -1;
                try
                {
                    IntPtr fgHwnd = GetForegroundWindow();
                    if (fgHwnd != IntPtr.Zero)
                    {
                        uint pidOut;
                        GetWindowThreadProcessId(fgHwnd, out pidOut);
                        fgPid = (int)pidOut;
                    }
                }
                catch { }

                Process[] procs = Process.GetProcesses();
                for (int i = 0; i < procs.Length; i++)
                {
                    Process p = procs[i];
                    try
                    {
                        if (p.Id <= 4 || p.Id == selfPid || (fgPid > 0 && p.Id == fgPid)) continue;
                        string n = p.ProcessName;
                        if (string.Equals(n, "csrss", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(n, "lsass", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(n, "wininit", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(n, "smss", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(n, "services", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(n, "dwm", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(n, "audiodg", StringComparison.OrdinalIgnoreCase))
                            continue;

                        IntPtr h = OpenProcess(PROCESS_SET_QUOTA | PROCESS_QUERY_LIMITED_INFORMATION, false, p.Id);
                        if (h != IntPtr.Zero)
                        {
                            try { EmptyWorkingSet(h); }
                            finally { CloseHandle(h); }
                        }
                    }
                    catch { }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }

                // 2. Purge Windows Standby & Modified memory lists (requires Admin; safe no-op otherwise)
                int cmdFlush = MemoryFlushModifiedList;
                try { NtSetSystemInformation(SystemMemoryListInformation, ref cmdFlush, sizeof(int)); } catch { }

                int cmdPurge = MemoryPurgeStandbyList;
                try
                {
                    int st = NtSetSystemInformation(SystemMemoryListInformation, ref cmdPurge, sizeof(int));
                    standbyPurged = (st == 0);
                }
                catch { }

                System.Threading.Thread.Sleep(120);
            }
            catch { }

            return FreedMb(beforeMb, GetUsedRamMb());
        }

        internal static float FreedMb(float beforeMb, float afterMb)
        {
            if (!(beforeMb >= 0 && afterMb >= 0) || float.IsInfinity(beforeMb) || float.IsInfinity(afterMb)) return -1f;
            float freed = beforeMb - afterMb;
            return freed > 0f ? freed : 0f;
        }
    }
}
