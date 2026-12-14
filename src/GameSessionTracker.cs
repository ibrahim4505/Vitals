using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace TempPulse
{
    public sealed class GameSessionSummary
    {
        public string GameName { get; set; }
        public TimeSpan Duration { get; set; }
        public int AvgFps { get; set; }
        public int OnePercentLowFps { get; set; }
        public int PointOnePercentLowFps { get; set; }
        public bool HasCpuTemp { get; set; }
        public float CpuAvgC { get; set; }
        public float CpuMaxC { get; set; }
        public bool HasGpuTemp { get; set; }
        public float GpuAvgC { get; set; }
        public float GpuMaxC { get; set; }
        public bool HasGpuHotSpot { get; set; }
        public float GpuHotSpotMaxC { get; set; }
        public bool HasVram { get; set; }
        public float MaxVramGb { get; set; }
        public bool HasRam { get; set; }
        public float MaxRamGb { get; set; }

        public string FormatDuration()
        {
            int totalSec = Math.Max(0, (int)Math.Round(Duration.TotalSeconds));
            int h = totalSec / 3600;
            int m = (totalSec % 3600) / 60;
            int s = totalSec % 60;
            return string.Format("{0:00}:{1:00}:{2:00}", h, m, s);
        }

        public string FormatText(bool english)
        {
            var sb = new StringBuilder(256);
            sb.AppendFormat("{0}  ({1})", GameName, FormatDuration()).AppendLine();
            sb.AppendFormat(english ? "Avg FPS: {0}  |  1% Low: {1}  |  0.1% Low: {2}" : "Ortalama FPS: {0}  |  %1 Low: {1}  |  %0.1 Low: {2}",
                AvgFps, OnePercentLowFps > 0 ? OnePercentLowFps.ToString() : "--", PointOnePercentLowFps > 0 ? PointOnePercentLowFps.ToString() : "--").AppendLine();
            if (HasCpuTemp)
                sb.AppendFormat(english ? "CPU Avg / Max: {0:0}°C / {1:0}°C" : "CPU Ort / Maks: {0:0}°C / {1:0}°C", CpuAvgC, CpuMaxC).AppendLine();
            if (HasGpuTemp)
            {
                sb.AppendFormat(english ? "GPU Avg / Max: {0:0}°C / {1:0}°C" : "GPU Ort / Maks: {0:0}°C / {1:0}°C", GpuAvgC, GpuMaxC);
                if (HasGpuHotSpot)
                    sb.AppendFormat("  (Hot Spot {0:0}°C)", GpuHotSpotMaxC);
                sb.AppendLine();
            }
            if (HasVram)
                sb.AppendFormat(english ? "Max VRAM: {0:0.0} GB" : "Maks. VRAM: {0:0.0} GB", MaxVramGb).AppendLine();
            if (HasRam)
                sb.AppendFormat(english ? "Max RAM: {0:0.0} GB" : "Maks. RAM: {0:0.0} GB", MaxRamGb).AppendLine();
            return sb.ToString().TrimEnd();
        }
    }

    /// <summary>
    /// Zero-disk, O(1)-memory in-RAM game session summary tracker.
    /// Uses a fixed 1001-bucket 0.1ms frametime histogram (4 KB) to compute exact whole-session
    /// Average FPS, 1% Low (P99), and 0.1% Low (P99.9) without unbounded lists or disk writes.
    /// </summary>
    public sealed class GameSessionTracker
    {
        internal const double MinSessionSeconds = 30.0;
        internal const double AltTabGraceSeconds = 30.0;
        private const int HistBuckets = 1001; // 0.1ms .. 100.0ms (bucket 1000 = >100ms)

        private readonly object _sync = new object();
        private readonly int[] _ftHist = new int[HistBuckets];
        private long _ftTotalSamples;
        private double _ftSumMs;

        private bool _active;
        private uint _activePid;
        private string _activeName = "";
        private double _activePlaySec;
        private double _lastSampleTimeSec;
        private double _lastSeenTimeSec;

        private double _cpuTempSum;
        private int _cpuTempCount;
        private float _cpuTempMax;

        private double _gpuTempSum;
        private int _gpuTempCount;
        private float _gpuTempMax;

        private bool _hasGpuHotSpot;
        private float _gpuHotSpotMax;

        private bool _hasVram;
        private float _vramMaxGb;

        private bool _hasRam;
        private float _ramMaxGb;

        private GameSessionSummary _lastCompleted;

        public GameSessionSummary LastCompleted
        {
            get { lock (_sync) return _lastCompleted; }
        }

        public void DismissLastCompleted()
        {
            lock (_sync) _lastCompleted = null;
        }

        internal static bool IsIgnoredProcess(string processName)
        {
            if (string.IsNullOrEmpty(processName)) return true;
            string n = processName.Trim().ToLowerInvariant();
            if (n.Length == 0) return true;
            switch (n)
            {
                case "vitals":
                case "temppulse":
                case "explorer":
                case "dwm":
                case "searchhost":
                case "shellexperiencehost":
                case "startmenuexperiencehost":
                case "applicationframehost":
                case "lockapp":
                case "chrome":
                case "msedge":
                case "firefox":
                case "opera":
                case "brave":
                case "vivaldi":
                case "discord":
                case "telegram":
                case "whatsapp":
                case "spotify":
                case "steam":
                case "steamwebhelper":
                case "epicgameslauncher":
                case "obs64":
                case "obs32":
                case "code":
                case "devenv":
                case "windowsterminal":
                case "powershell":
                case "cmd":
                case "notepad":
                case "taskmgr":
                case "hwinfo64":
                case "hwinfo32":
                case "msiafterburner":
                case "rtss":
                    return true;
                default:
                    return false;
            }
        }

        internal static string CleanGameName(string processName)
        {
            if (string.IsNullOrEmpty(processName)) return "GAME";
            string s = processName.Trim();
            string[] suffixes = { "-Win64-Shipping", "-Win32-Shipping", "_Win64_Shipping", "_x64", "-x64", "_64", "64" };
            for (int i = 0; i < suffixes.Length; i++)
            {
                if (s.Length > suffixes[i].Length + 2 && s.EndsWith(suffixes[i], StringComparison.OrdinalIgnoreCase))
                {
                    s = s.Substring(0, s.Length - suffixes[i].Length);
                    break;
                }
            }
            s = s.Replace('_', ' ').Replace('-', ' ').Trim();
            if (s.Length > 24) s = s.Substring(0, 24).Trim();
            return s.Length > 0 ? s.ToUpperInvariant() : "GAME";
        }

        /// <summary>
        /// Records a single raw per-frame ETW frametime (in ms) for the active game PID.
        /// O(1), zero-allocation, independent of sensor poll interval and EMA smoothing.
        /// </summary>
        public void RecordRawFrame(uint pid, float rawFrameMs)
        {
            if (pid == 0 || float.IsNaN(rawFrameMs) || float.IsInfinity(rawFrameMs) || rawFrameMs < 0.15f || rawFrameMs > 500f)
                return;
            lock (_sync)
            {
                if (_active && _activePid == pid)
                    RecordFrameTimeLocked(rawFrameMs);
            }
        }

        public void Observe(uint targetPid, SystemSnapshot snap)
        {
            if (snap == null) return;
            double nowSec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            string procName = null;
            if (targetPid > 0 && snap.Fps >= 15)
            {
                bool samePid;
                lock (_sync)
                {
                    samePid = _active && _activePid == targetPid;
                    if (samePid) procName = _activeName;
                }
                if (!samePid)
                {
                    try
                    {
                        using (var p = Process.GetProcessById((int)targetPid))
                            procName = p.ProcessName;
                    }
                    catch { procName = null; }
                }
            }
            ObserveSample(nowSec, targetPid, procName, snap);
        }

        internal void ObserveSample(double nowSec, uint targetPid, string processName, SystemSnapshot snap)
        {
            if (snap == null) return;

            lock (_sync)
            {
                bool validGameFrame = targetPid > 0 && snap.Fps >= 15 && !string.IsNullOrEmpty(processName) &&
                                      ((_active && _activePid == targetPid) || !IsIgnoredProcess(processName));
                if (validGameFrame)
                {
                    if (_active && _activePid != targetPid)
                    {
                        FinalizeActiveLocked();
                    }

                    if (!_active)
                    {
                        ResetActiveLocked();
                        _active = true;
                        _activePid = targetPid;
                        _activeName = CleanGameName(processName);
                        _lastSampleTimeSec = nowSec;
                        _lastSeenTimeSec = nowSec;
                    }
                    else
                    {
                        double dt = nowSec - _lastSampleTimeSec;
                        if (dt > 0.0 && dt <= 2.5)
                            _activePlaySec += dt;
                        _lastSampleTimeSec = nowSec;
                        _lastSeenTimeSec = nowSec;
                    }

                    if (snap.Cpu != null && snap.Cpu.Available && snap.Cpu.CurrentC > 1f)
                    {
                        _cpuTempSum += snap.Cpu.CurrentC;
                        _cpuTempCount++;
                        if (snap.Cpu.CurrentC > _cpuTempMax) _cpuTempMax = snap.Cpu.CurrentC;
                    }
                    if (snap.Gpu != null && snap.Gpu.Available && snap.Gpu.CurrentC > 1f)
                    {
                        _gpuTempSum += snap.Gpu.CurrentC;
                        _gpuTempCount++;
                        if (snap.Gpu.CurrentC > _gpuTempMax) _gpuTempMax = snap.Gpu.CurrentC;
                    }
                    if (snap.GpuHotSpotAvailable && snap.GpuHotSpotC > 1f)
                    {
                        _hasGpuHotSpot = true;
                        if (snap.GpuHotSpotC > _gpuHotSpotMax) _gpuHotSpotMax = snap.GpuHotSpotC;
                    }
                    if (snap.VramAvailable && snap.VramUsedGb > 0f)
                    {
                        _hasVram = true;
                        if (snap.VramUsedGb > _vramMaxGb) _vramMaxGb = snap.VramUsedGb;
                    }
                    if (snap.RamTotalGb > 0.1f && snap.RamUsedGb > 0f)
                    {
                        _hasRam = true;
                        if (snap.RamUsedGb > _ramMaxGb) _ramMaxGb = snap.RamUsedGb;
                    }
                }
                else if (_active)
                {
                    // Allow short Alt-Tab pauses without splitting the session
                    if ((nowSec - _lastSeenTimeSec) >= AltTabGraceSeconds)
                    {
                        FinalizeActiveLocked();
                    }
                }
            }
        }

        private void RecordFrameTimeLocked(float ms)
        {
            if (float.IsNaN(ms) || float.IsInfinity(ms) || ms < 0.1f || ms > 500f) return;
            int bucket = (int)Math.Round(ms * 10.0);
            if (bucket < 1) bucket = 1;
            if (bucket >= HistBuckets) bucket = HistBuckets - 1;
            _ftHist[bucket]++;
            _ftTotalSamples++;
            _ftSumMs += ms;
        }

        private float PercentileFrameTimeMsLocked(double percentile)
        {
            if (_ftTotalSamples < 10) return 0f;
            long targetRank = (long)Math.Ceiling(_ftTotalSamples * percentile);
            if (targetRank < 1) targetRank = 1;
            long seen = 0;
            for (int b = 1; b < HistBuckets; b++)
            {
                seen += _ftHist[b];
                if (seen >= targetRank)
                    return b / 10.0f;
            }
            return (HistBuckets - 1) / 10.0f;
        }

        private void FinalizeActiveLocked()
        {
            if (_active && _activePlaySec >= MinSessionSeconds && _ftTotalSamples >= 20 && _ftSumMs > 0.1)
            {
                int avgFps = Math.Max(1, (int)Math.Round(1000.0 / (_ftSumMs / _ftTotalSamples)));
                float p99Ms = PercentileFrameTimeMsLocked(0.99);
                float p999Ms = PercentileFrameTimeMsLocked(0.999);
                int low1 = p99Ms > 0.1f ? Math.Min(avgFps, Math.Max(1, (int)Math.Round(1000.0 / p99Ms))) : 0;
                int low01 = p999Ms > 0.1f ? Math.Min(low1 > 0 ? low1 : avgFps, Math.Max(1, (int)Math.Round(1000.0 / p999Ms))) : 0;

                _lastCompleted = new GameSessionSummary
                {
                    GameName = _activeName,
                    Duration = TimeSpan.FromSeconds(_activePlaySec),
                    AvgFps = avgFps,
                    OnePercentLowFps = low1,
                    PointOnePercentLowFps = low01,
                    HasCpuTemp = _cpuTempCount > 0,
                    CpuAvgC = _cpuTempCount > 0 ? (float)(_cpuTempSum / _cpuTempCount) : 0f,
                    CpuMaxC = _cpuTempMax,
                    HasGpuTemp = _gpuTempCount > 0,
                    GpuAvgC = _gpuTempCount > 0 ? (float)(_gpuTempSum / _gpuTempCount) : 0f,
                    GpuMaxC = _gpuTempMax,
                    HasGpuHotSpot = _hasGpuHotSpot,
                    GpuHotSpotMaxC = _gpuHotSpotMax,
                    HasVram = _hasVram,
                    MaxVramGb = _vramMaxGb,
                    HasRam = _hasRam,
                    MaxRamGb = _ramMaxGb
                };
            }
            ResetActiveLocked();
        }

        private void ResetActiveLocked()
        {
            _active = false;
            _activePid = 0;
            _activeName = "";
            _activePlaySec = 0.0;
            _lastSampleTimeSec = 0.0;
            _lastSeenTimeSec = 0.0;
            Array.Clear(_ftHist, 0, _ftHist.Length);
            _ftTotalSamples = 0;
            _ftSumMs = 0.0;
            _cpuTempSum = 0.0; _cpuTempCount = 0; _cpuTempMax = 0f;
            _gpuTempSum = 0.0; _gpuTempCount = 0; _gpuTempMax = 0f;
            _hasGpuHotSpot = false; _gpuHotSpotMax = 0f;
            _hasVram = false; _vramMaxGb = 0f;
            _hasRam = false; _ramMaxGb = 0f;
        }
    }
}
