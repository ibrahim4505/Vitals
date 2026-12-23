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
        // The CPU values came from an ACPI thermal zone, not the CPU package sensor.
        public bool CpuTempApproximate { get; set; }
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
                sb.AppendFormat(english ? "CPU Avg / Max: {0:0}°C / {1:0}°C" : "CPU Ort / Maks: {0:0}°C / {1:0}°C", CpuAvgC, CpuMaxC)
                    .Append(CpuTempApproximate ? (english ? " (ACPI, approximate)" : " (ACPI, yaklaşık)") : "").AppendLine();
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
    /// Uses a fixed 1551-bucket multi-resolution frametime histogram (~6.2 KB) to compute exact whole-session
    /// Average FPS, 1% Low (P99), and 0.1% Low (P99.9) without unbounded lists or disk writes:
    /// - 0.15..100.0 ms at 0.1 ms resolution (buckets 1..1000)
    /// - 101..500 ms at 1 ms resolution (buckets 1001..1400)
    /// - 510..2000 ms at 10 ms resolution (buckets 1401..1550)
    /// Gaps &gt; 2000 ms are intentionally excluded as loading/Alt-Tab pauses (aligned with FpsTracker's 2.2s gap reset).
    /// </summary>
    public sealed class GameSessionTracker
    {
        internal const double MinSessionSeconds = 30.0;
        internal const double AltTabGraceSeconds = 30.0;
        internal const float MinFrameTimeMs = 0.15f;
        internal const float MaxFrameTimeMs = 2000.0f;

        private const int FineBucketsEnd = 1000;   // 0.1..100.0 ms (0.1 ms step)
        private const int MidBucketsEnd = 1400;    // 101..500 ms (1 ms step)
        private const int HistBuckets = 1551;      // 510..2000 ms (10 ms step), index 1550 = 2000 ms

        private sealed class SessionAccum
        {
            public readonly int[] FtHist = new int[HistBuckets];
            public long FtTotalSamples;
            public double FtSumMs;

            public bool Active;
            public bool InAltTab;
            public uint Pid;
            public string Name = "";
            public double PlaySec;
            public double LastSampleTimeSec;
            public double LastSeenTimeSec;

            public double CpuTempSum;
            public int CpuTempCount;
            public float CpuTempMax;
            // ACPI thermal zone readings are kept apart from package-sensor readings and used only when no
            // package reading exists in the session.
            public double CpuApproxSum;
            public int CpuApproxCount;
            public float CpuApproxMax;

            public double GpuTempSum;
            public int GpuTempCount;
            public float GpuTempMax;

            public bool HasGpuHotSpot;
            public float GpuHotSpotMax;

            public bool HasVram;
            public float VramMaxGb;

            public bool HasRam;
            public float RamMaxGb;

            public void Reset()
            {
                Active = false;
                InAltTab = false;
                Pid = 0;
                Name = "";
                PlaySec = 0.0;
                LastSampleTimeSec = 0.0;
                LastSeenTimeSec = 0.0;
                Array.Clear(FtHist, 0, FtHist.Length);
                FtTotalSamples = 0;
                FtSumMs = 0.0;
                CpuTempSum = 0.0; CpuTempCount = 0; CpuTempMax = 0f;
                CpuApproxSum = 0.0; CpuApproxCount = 0; CpuApproxMax = 0f;
                GpuTempSum = 0.0; GpuTempCount = 0; GpuTempMax = 0f;
                HasGpuHotSpot = false; GpuHotSpotMax = 0f;
                HasVram = false; VramMaxGb = 0f;
                HasRam = false; RamMaxGb = 0f;
            }

            public void Start(double nowSec, uint pid, string cleanName)
            {
                Reset();
                Active = true;
                InAltTab = false;
                Pid = pid;
                Name = cleanName;
                LastSampleTimeSec = nowSec;
                LastSeenTimeSec = nowSec;
            }

            public void Observe(double nowSec, SystemSnapshot snap)
            {
                if (InAltTab)
                {
                    InAltTab = false;
                }
                else
                {
                    double dt = nowSec - LastSampleTimeSec;
                    if (dt > 0.0 && dt <= 2.5)
                        PlaySec += dt;
                }
                LastSampleTimeSec = nowSec;
                LastSeenTimeSec = nowSec;

                if (snap.Cpu != null && snap.Cpu.Available && snap.Cpu.CurrentC > 1f)
                {
                    float c = snap.Cpu.CurrentC;
                    if (CpuTempSources.IsApproximate(snap.CpuTempSource))
                    {
                        CpuApproxSum += c;
                        CpuApproxCount++;
                        if (c > CpuApproxMax) CpuApproxMax = c;
                    }
                    else
                    {
                        CpuTempSum += c;
                        CpuTempCount++;
                        if (c > CpuTempMax) CpuTempMax = c;
                    }
                }
                if (snap.Gpu != null && snap.Gpu.Available && snap.Gpu.CurrentC > 1f)
                {
                    GpuTempSum += snap.Gpu.CurrentC;
                    GpuTempCount++;
                    if (snap.Gpu.CurrentC > GpuTempMax) GpuTempMax = snap.Gpu.CurrentC;
                }
                if (snap.GpuHotSpotAvailable && snap.GpuHotSpotC > 1f)
                {
                    HasGpuHotSpot = true;
                    if (snap.GpuHotSpotC > GpuHotSpotMax) GpuHotSpotMax = snap.GpuHotSpotC;
                }
                if (snap.VramAvailable && snap.VramUsedGb > 0f)
                {
                    HasVram = true;
                    if (snap.VramUsedGb > VramMaxGb) VramMaxGb = snap.VramUsedGb;
                }
                if (snap.RamTotalGb > 0.1f && snap.RamUsedGb > 0f)
                {
                    HasRam = true;
                    if (snap.RamUsedGb > RamMaxGb) RamMaxGb = snap.RamUsedGb;
                }
            }

            public void RecordFrame(float ms)
            {
                if (float.IsNaN(ms) || float.IsInfinity(ms) || ms < MinFrameTimeMs || ms > MaxFrameTimeMs) return;
                int bucket = MsToBucket(ms);
                FtHist[bucket]++;
                FtTotalSamples++;
                FtSumMs += ms;
            }

            public float PercentileMs(double percentile)
            {
                if (FtTotalSamples < 10) return 0f;
                long targetRank = (long)Math.Ceiling(FtTotalSamples * percentile);
                if (targetRank < 1) targetRank = 1;
                long seen = 0;
                for (int b = 1; b < HistBuckets; b++)
                {
                    seen += FtHist[b];
                    if (seen >= targetRank)
                        return BucketToMs(b);
                }
                return BucketToMs(HistBuckets - 1);
            }

            public GameSessionSummary TryBuildSummary()
            {
                if (!Active || PlaySec < MinSessionSeconds || FtTotalSamples < 20 || FtSumMs <= 0.1)
                    return null;

                int avgFps = Math.Max(1, (int)Math.Round(1000.0 / (FtSumMs / FtTotalSamples)));
                float p99Ms = PercentileMs(0.99);
                float p999Ms = PercentileMs(0.999);
                int low1 = p99Ms > 0.1f ? Math.Min(avgFps, Math.Max(1, (int)Math.Round(1000.0 / p99Ms))) : 0;
                int low01 = p999Ms > 0.1f ? Math.Min(low1 > 0 ? low1 : avgFps, Math.Max(1, (int)Math.Round(1000.0 / p999Ms))) : 0;
                // Package readings describe the session only when they cover at least half of it; a few seconds
                // of HWiNFO at the end of an ACPI session must not stand in for the whole session.
                bool usePackage = CpuTempCount > 0 && CpuTempCount >= CpuApproxCount;

                return new GameSessionSummary
                {
                    GameName = Name,
                    Duration = TimeSpan.FromSeconds(PlaySec),
                    AvgFps = avgFps,
                    OnePercentLowFps = low1,
                    PointOnePercentLowFps = low01,
                    HasCpuTemp = CpuTempCount > 0 || CpuApproxCount > 0,
                    CpuTempApproximate = !usePackage && CpuApproxCount > 0,
                    CpuAvgC = usePackage ? (float)(CpuTempSum / CpuTempCount)
                        : CpuApproxCount > 0 ? (float)(CpuApproxSum / CpuApproxCount) : 0f,
                    CpuMaxC = usePackage ? CpuTempMax : CpuApproxMax,
                    HasGpuTemp = GpuTempCount > 0,
                    GpuAvgC = GpuTempCount > 0 ? (float)(GpuTempSum / GpuTempCount) : 0f,
                    GpuMaxC = GpuTempMax,
                    HasGpuHotSpot = HasGpuHotSpot,
                    GpuHotSpotMaxC = GpuHotSpotMax,
                    HasVram = HasVram,
                    MaxVramGb = VramMaxGb,
                    HasRam = HasRam,
                    MaxRamGb = RamMaxGb
                };
            }
        }

        private readonly object _sync = new object();
        private SessionAccum _cur = new SessionAccum();
        private SessionAccum _cand = new SessionAccum();

        private GameSessionSummary _lastCompleted;

        // PID-keyed process name cache to avoid repeated Process.GetProcessById calls on ignored/background apps.
        // Failed lookups are never cached permanently so transient launch races recover cleanly.
        private uint _cachedPid;
        private string _cachedProcName;
        private uint _failedPid;
        private double _failedPidNextRetrySec;
        private double _lastObserveTimeSec = -1.0;
        internal Func<uint, string> ProcessNameResolver { get; set; }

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
                case "vlc":
                case "mpv":
                case "potplayermini64":
                case "potplayermini":
                case "mpc-hc64":
                case "mpc-hc":
                case "mpc-be64":
                case "mpc-be":
                case "wmplayer":
                case "microsoft.media.player":
                case "video.ui":
                case "kodi":
                case "plex":
                case "stremio":
                case "zoom":
                case "teams":
                case "ms-teams":
                case "slack":
                case "skype":
                case "anydesk":
                case "teamviewer":
                case "parsec":
                case "moonlight":
                case "sunshine":
                case "nvidia overlay":
                case "nvcontainer":
                case "radeonsoftware":
                case "amdrsserv":
                case "armourycrate":
                case "ghelper":
                case "icue":
                case "lghub":
                case "overwolf":
                case "medal":
                case "wallpaper64":
                case "wallpaper32":
                case "lively":
                case "powertoys":
                case "snippingtool":
                case "screenclippinghost":
                case "photos":
                case "mspaint":
                case "gimp":
                case "photoshop":
                case "premiere":
                case "afterfx":
                case "resolve":
                case "capcut":
                case "blender":
                case "virtualbox":
                case "vmware":
                case "qemu":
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
        /// Frames &gt; 2000 ms are intentionally excluded as loading/Alt-Tab pauses.
        /// </summary>
        public void RecordRawFrame(uint pid, float rawFrameMs)
        {
            if (pid == 0 || float.IsNaN(rawFrameMs) || float.IsInfinity(rawFrameMs) || rawFrameMs < MinFrameTimeMs || rawFrameMs > MaxFrameTimeMs)
                return;
            lock (_sync)
            {
                if (_cur.Active && _cur.Pid == pid)
                    _cur.RecordFrame(rawFrameMs);
                else if (_cand.Active && _cand.Pid == pid)
                    _cand.RecordFrame(rawFrameMs);
            }
        }

        public void Observe(uint targetPid, SystemSnapshot snap)
        {
            if (snap == null) return;
            double nowSec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            ObserveAt(nowSec, targetPid, snap);
        }

        internal void ObserveAt(double nowSec, uint targetPid, SystemSnapshot snap)
        {
            if (snap == null) return;
            string procName = null;
            if (targetPid > 0 && snap.Fps >= 1)
            {
                bool needQuery = false;
                lock (_sync)
                {
                    if (_cur.Active && _cur.Pid == targetPid)
                    {
                        procName = _cur.Name;
                    }
                    else if (_cand.Active && _cand.Pid == targetPid)
                    {
                        procName = _cand.Name;
                    }
                    else if (_cachedPid == targetPid && !string.IsNullOrEmpty(_cachedProcName))
                    {
                        procName = _cachedProcName;
                    }
                    else if (snap.Fps >= 15 && (_failedPid != targetPid || nowSec >= _failedPidNextRetrySec))
                    {
                        needQuery = true;
                    }
                }
                if (needQuery)
                {
                    var resolver = ProcessNameResolver;
                    if (resolver != null)
                    {
                        try { procName = resolver(targetPid); } catch { procName = null; }
                    }
                    else
                    {
                        try
                        {
                            using (var p = Process.GetProcessById((int)targetPid))
                                procName = p.ProcessName;
                        }
                        catch { procName = null; }
                    }
                    lock (_sync)
                    {
                        if (!string.IsNullOrEmpty(procName))
                        {
                            _cachedPid = targetPid;
                            _cachedProcName = procName;
                            if (_failedPid == targetPid) _failedPid = 0;
                        }
                        else
                        {
                            _failedPid = targetPid;
                            _failedPidNextRetrySec = nowSec + 1.0;
                        }
                    }
                }
            }
            ObserveSample(nowSec, targetPid, procName, snap);
        }

        internal void ObserveSample(double nowSec, uint targetPid, string processName, SystemSnapshot snap)
        {
            if (snap == null) return;

            lock (_sync)
            {
                // True system sleep / suspend gap: no ObserveSample poll ran for > AltTabGraceSeconds.
                // Checking (_lastObserveTimeSec) instead of (_cur.LastSeenTimeSec) avoids wiping _cand
                // during normal live back-to-back game transitions at 100/101/103/501 ms poll intervals.
                bool sleepGap = _lastObserveTimeSec >= 0.0 && (nowSec - _lastObserveTimeSec) > AltTabGraceSeconds;
                _lastObserveTimeSec = nowSec;
                if (sleepGap)
                {
                    if (_cur.Active) FinalizeCurrentLocked();
                    if (_cand.Active) _cand.Reset();
                }

                // Continuing an already-active game accepts any live frame stream (Fps >= 1);
                // starting a new session requires Fps >= 15 and a non-ignored process.
                bool continuingCur = _cur.Active && targetPid == _cur.Pid && snap.Fps >= 1;
                if (continuingCur)
                {
                    // Returned to active game within Alt+Tab grace: discard any transient candidate
                    if (_cand.Active) _cand.Reset();
                    _cur.Observe(nowSec, snap);
                    return;
                }

                if (_cur.Active)
                {
                    _cur.InAltTab = true;

                    // Track a potential back-to-back second game in _cand so its first 30s are never lost;
                    // if a different valid candidate game takes focus (e.g. CS2 -> 5s Launcher -> Valorant), replace the transient candidate immediately.
                    bool continuingCand = _cand.Active && targetPid == _cand.Pid && snap.Fps >= 1;
                    bool isValidCand = targetPid > 0 && targetPid != _cur.Pid && snap.Fps >= 15 &&
                                       !string.IsNullOrEmpty(processName) && !IsIgnoredProcess(processName);
                    if (continuingCand)
                    {
                        _cand.Observe(nowSec, snap);
                    }
                    else if (isValidCand)
                    {
                        _cand.Start(nowSec, targetPid, CleanGameName(processName));
                        _cand.Observe(nowSec, snap);
                    }
                    else if (_cand.Active)
                    {
                        _cand.InAltTab = true;
                        if ((nowSec - _cand.LastSeenTimeSec) >= AltTabGraceSeconds)
                            _cand.Reset();
                    }

                    // Once the original game's Alt+Tab grace expires, finalize it and promote candidate if active
                    if ((nowSec - _cur.LastSeenTimeSec) >= AltTabGraceSeconds)
                    {
                        FinalizeCurrentLocked();
                        if (_cand.Active)
                        {
                            SessionAccum tmp = _cur;
                            _cur = _cand;
                            _cand = tmp;
                            _cand.Reset();
                        }
                    }
                    return;
                }

                // No active session: start one if a valid non-ignored game is running at >= 15 FPS
                bool canStartNew = targetPid > 0 && snap.Fps >= 15 &&
                                   !string.IsNullOrEmpty(processName) && !IsIgnoredProcess(processName);
                if (canStartNew)
                {
                    _cur.Start(nowSec, targetPid, CleanGameName(processName));
                    _cur.Observe(nowSec, snap);
                }
            }
        }

        internal static int MsToBucket(float ms)
        {
            if (ms <= 100.0f)
            {
                int b = (int)Math.Round(ms * 10.0);
                if (b < 1) b = 1;
                if (b > FineBucketsEnd) b = FineBucketsEnd;
                return b;
            }
            if (ms <= 500.0f)
            {
                int b = FineBucketsEnd + (int)Math.Round(ms - 100.0);
                if (b <= FineBucketsEnd) b = FineBucketsEnd + 1;
                if (b > MidBucketsEnd) b = MidBucketsEnd;
                return b;
            }
            int coarse = MidBucketsEnd + (int)Math.Round((ms - 500.0) / 10.0);
            if (coarse <= MidBucketsEnd) coarse = MidBucketsEnd + 1;
            if (coarse >= HistBuckets) coarse = HistBuckets - 1;
            return coarse;
        }

        internal static float BucketToMs(int bucket)
        {
            if (bucket <= FineBucketsEnd)
                return bucket / 10.0f;
            if (bucket <= MidBucketsEnd)
                return 100.0f + (bucket - FineBucketsEnd);
            return 500.0f + (bucket - MidBucketsEnd) * 10.0f;
        }

        private void FinalizeCurrentLocked()
        {
            GameSessionSummary summary = _cur.TryBuildSummary();
            if (summary != null)
                _lastCompleted = summary;
            _cur.Reset();
        }
    }
}
