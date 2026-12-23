using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace TempPulse
{
    /// <summary>
    /// Universal, zero-injection, anti-cheat-safe real-time FPS & Frametime tracker
    /// using Windows ETW (DXGI + D3D9 + DxgKrnl Base Present/PresentHistory).
    /// Covers DX8/DX9 (e.g. GTA IV), DX10/11/12, Vulkan/DXVK, and OpenGL.
    /// Requires Administrator privileges (or Performance Log Users group).
    /// </summary>
    public sealed partial class FpsTracker : IDisposable
    {
        private readonly string SessionName;

        private static readonly Guid DxgiProviderGuid = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
        private static readonly Guid D3d9ProviderGuid = new Guid("783ACA0A-790E-4D7F-8451-AA850511C6B9");
        private static readonly Guid DxgKrnlProviderGuid = new Guid("802EC45A-1E99-4B83-9920-87C98277BA9D");

        // Verified via wevtutil: DxgKrnl Present(184) & PresentHistory(171) use Base keyword = 0x1
        private const ulong DxgKrnlBaseKeyword = 0x0000000000000001UL;

        private const uint ERROR_SUCCESS = 0;
        private const uint ERROR_ACCESS_DENIED = 5;
        private const uint ERROR_ALREADY_EXISTS = 183;

        private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;
        private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
        // Windows 8+: FlushTimer is read as milliseconds. Never sent before Windows 8, where 100 could mean 100 seconds.
        internal const uint EVENT_TRACE_USE_MS_FLUSH_TIMER = 0x00000010;
        private const uint ERROR_INVALID_PARAMETER = 87;
        private const uint EVENT_TRACE_CONTROL_STOP = 1;
        private const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1;

        // ClientContext=1 uses QPC. Without RAW_TIMESTAMP ETW converts ticks to FILETIME.
        private const uint PROCESS_TRACE_MODE_RAW_TIMESTAMP = 0x00001000;
        private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
        private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
        private const byte TRACE_LEVEL_VERBOSE = 5;

        private readonly uint _ownPid;
        private readonly object _lock = new object();

        // QPC timestamps of recent frames for FPS calculation (8192 supports up to 10,000+ FPS)
        private readonly long[] _frameTicks = new long[8192];
        private int _frameHead;
        private int _frameCount;
        private long _lastFrameQpc;

        // Frametime ring buffer (in milliseconds) for live frametime graph
        public const int FrameTimeHistoryCapacity = 72;
        private readonly float[] _frameTimesMs = new float[FrameTimeHistoryCapacity];
        private int _ftHead;
        private int _ftCount;
        private float _smoothedFrameTimeMs;

        // Larger frametime ring buffer for accurate 1% Low FPS (zero per-tick allocation)
        private readonly float[] _lowBuf = new float[512];
        private readonly float[] _sortScratch = new float[512];
        private int _lowHead;
        private int _lowCount;

        private volatile uint _foregroundPid;
        private int _activeTier;
        private long _lastInputTick;
        internal volatile string LastFpsGap;
        // 1=DXGI, 2=D3D9, 3=DxgKrnl184, 4=DxgKrnl171, 5=DxgKrnl184 of the foreground process into the foreground
        // window, 6=DxgKrnl184 of another process into the foreground window.
        private readonly long[] _tierLastTicks = new long[7];

        // KI-8: while the active tier may still resume (up to freq/3), a lower tier's frames are held back. They are
        // real frames of the foreground process, so a tier that then takes over counts the ones it presented since
        // the last accepted frame; otherwise the FPS window keeps a ~333 ms hole (60 Hz read as 35 for ~0.48 s).
        // Per tier, tied to the last accepted frame, one surface only (two surfaces are not summed).
        private const int PendingCap = 128;
        private readonly long[] _pendTicks = new long[7 * PendingCap];
        private readonly int[] _pendCount = new int[7];
        private readonly long[] _pendBase = new long[7];
        private readonly ulong[] _pendKey = new ulong[7];
        private readonly bool[] _pendMixed = new bool[7];

        // Window attribution (T-1, T-2). Measured on real games (Roblox, 3DMark DX12, RDR2, Minecraft, CS 1.6):
        // the game's 184 events carry the foreground window in hWindow and count the same frames as DXGI,
        // while overlays and helpers in other processes carry hWindow=0.
        // Ranked above every other tier: when the game resumes after a stall, its own window frames take
        // the count back from a helper surface within two frames (KI-1, P1-5). There is no hold while the
        // window is silent: a game that goes on presenting through another source keeps its count (KI-8).
        internal const int WindowTier = 5;
        // 184 into the foreground window from another process (split renderer, KI-3).
        internal const int ForeignWindowTier = 6;
        private volatile IntPtr _foregroundHwnd;
        private volatile int _foregroundGen;
        private readonly long[] _rootKeys = new long[8];
        private readonly bool[] _rootOk = new bool[8];
        private readonly int[] _rootGen = new int[8];
        private int _rootNext;
        internal Func<IntPtr, IntPtr> RootOfHook;
        private long _retryAfter;
        private long _sessionStartedQpc;
        private int _restartAttempts;
        private volatile bool _traceExited;

        private ulong _sessionHandle;
        private ulong _traceHandle = ulong.MaxValue;
        private Thread _traceThread;
        private EventRecordCallback _eventCallback; // Keep rooted for GC safety
        private Mutex _ownerMutex;
        private bool _ownsMutex;
        private int _mutexOwnerThreadId;
        private int _windowsSessionId;
        private volatile bool _disposed;

        private volatile bool _running;
        public bool IsRunning { get { return _running; } private set { _running = value; } }
        public bool RequiresAdmin { get; private set; }
        public uint ActiveTargetPid { get { return _foregroundPid; } }
        internal bool DxgiFilterApplied { get; private set; }
        internal bool D3d9FilterApplied { get; private set; }
        internal bool DxgKrnlFilterApplied { get; private set; }
        internal string EtwFilterStatus { get; private set; }
        internal Action<uint, float> RawFrameRecorded;

        // Multi-surface / swapchain deduplication within the same foreground PID (zero-allocation, fixed 16 slots)
        private readonly ulong[] _surfKeys = new ulong[16];
        private readonly int[] _surfCounts = new int[16];
        private readonly int[] _surfTotalHits = new int[16];
        private readonly int[] _surfLastRate = new int[16];
        private readonly long[] _surfLastTicks = new long[16];
        private readonly long[] _surfPrevTicks = new long[16];
        private readonly long[] _surfFirstTicks = new long[16];
        private readonly long[] _surfOriginTicks = new long[16];
        private ulong _primarySurface;
        private long _primarySurfaceLastTick;
        private ulong _prevPrimarySurface;
        private long _prevPrimarySwitchedTick;
        private long _surfWindowStartTick;
        private long _lastRebuiltSwitchTick;
        private long _lastNewKeyTick;
        private int _postSilenceNewKeys;
        private bool _surfChurnFallback;

        internal static string FormatProviderFilterState(uint status, bool filtered)
        {
            if (status != ERROR_SUCCESS) return "Failed";
            return filtered ? "OK" : "Fallback";
        }

        internal static string BuildFilterStatusText(
            uint dxgiStatus, bool dxgiFiltered,
            uint d3d9Status, bool d3d9Filtered,
            uint dxgStatus, bool dxgFiltered)
        {
            return string.Format("DXGI={0} D3D9={1} DxgKrnl={2}",
                FormatProviderFilterState(dxgiStatus, dxgiFiltered),
                FormatProviderFilterState(d3d9Status, d3d9Filtered),
                FormatProviderFilterState(dxgStatus, dxgFiltered));
        }

        private bool _lowDirty;
        private int _cachedLow;

        public FpsTracker()
        {
            using (var process = Process.GetCurrentProcess())
            {
                _ownPid = (uint)process.Id;
                _windowsSessionId = process.SessionId;
                SessionName = "Vitals_ETW_FPS_" + _windowsSessionId;
            }
            RefreshForegroundPid();
            StartSession();
        }

        // Called only on the UI thread that owns the session mutex. Do not
        // restart on idle scenes, unsupported games, failed startup or exit.
        internal void RecoverExitedTrace(long now)
        {
            if (!_traceExited || IsRunning || _disposed || RequiresAdmin) return;
            if (_sessionStartedQpc > 0 && (now - _sessionStartedQpc) >= Stopwatch.Frequency * 60)
            {
                _restartAttempts = 0;
                _sessionStartedQpc = 0;
            }
            if (_restartAttempts >= 3) return;
            if (_retryAfter == 0)
                _retryAfter = now + (Stopwatch.Frequency << _restartAttempts);
            if (now < _retryAfter || (_traceThread != null && _traceThread.IsAlive)) return;
            _retryAfter = 0;
            _restartAttempts++;
            OnSystemResume();
        }

        public void OnSystemResume()
        {
            if (_disposed || IsRunning || RequiresAdmin) return;
            CleanupStaleHandles(IsRunning, _disposed, ref _traceHandle, ref _sessionHandle,
                th => { try { CloseTrace(th); } catch { } },
                sh => StopSessionHandle(sh));
            try
            {
                if (_traceThread != null && _traceThread.IsAlive)
                    _traceThread.Join(200);
            }
            catch { }
            _traceThread = null;
            lock (_lock) ResetHistory();
            // Loss counters describe one ETW session, like EventsLost: a restarted session starts at 0.
            Interlocked.Exchange(ref _lateFramesDropped, 0);
            _lossStatus = null;
            _retryAfter = 0;
            _traceExited = false;
            ReleaseOwnerMutex();
            StartSession();
            if (!IsRunning && !RequiresAdmin && !_disposed) _traceExited = true;
        }

        internal static bool CleanupStaleHandles(
            bool isRunning, bool disposed, ref ulong traceHandle, ref ulong sessionHandle,
            Action<ulong> closeTrace, Action<ulong> stopSession)
        {
            if (isRunning || disposed) return false;
            bool cleaned = false;
            if (traceHandle != ulong.MaxValue)
            {
                ulong th = traceHandle;
                traceHandle = ulong.MaxValue;
                if (closeTrace != null) closeTrace(th);
                cleaned = true;
            }
            if (sessionHandle != 0)
            {
                ulong sh = sessionHandle;
                sessionHandle = 0;
                if (stopSession != null) stopSession(sh);
                cleaned = true;
            }
            return cleaned;
        }

        public int GetCurrentFps()
        {
            if (_disposed || !IsRunning)
                return -1;

            RefreshForegroundPid();

            return ComputeCurrentFps(Stopwatch.GetTimestamp(), Stopwatch.Frequency);
        }

        internal int ComputeCurrentFps(long nowQpc, long freq)
        {
            if (freq <= 0) return -1;
            long maxStaleTicks = freq * 15 / 10;    // 1.5s: avoid holding stale high FPS during stalls
            long lowFpsGraceTicks = freq * 22 / 10; // 2.2s grace for very low FPS (1-2 FPS)
            long windowTicks = freq * 8 / 10;       // 0.8s responsive sliding window

            lock (_lock)
            {
                if (_frameCount == 0)
                {
                    if (_lastInputTick > 0 && (nowQpc - _lastInputTick) < freq * 2)
                        LastFpsGap = "present-filtered";
                    return -1;
                }

                int lastIdx = (_frameHead - 1 + _frameTicks.Length) % _frameTicks.Length;
                long newest = _frameTicks[lastIdx];
                long ageTicks = nowQpc - newest;
                if (ageTicks < 0) ageTicks = 0;

                // Keep just the most recent gap reason across Alt+Tab for support.
                // No process name, PID, per-frame logging or new hardware queries.
                if (ageTicks > maxStaleTicks)
                {
                    int before = (lastIdx + _frameTicks.Length - 1) % _frameTicks.Length;
                    if (_frameCount == 1 || ageTicks > lowFpsGraceTicks || newest - _frameTicks[before] <= windowTicks)
                        LastFpsGap = _lastInputTick > newest && nowQpc - _lastInputTick < freq / 2
                            ? "present-filtered" : "no-target-present";
                }

                if (ageTicks > lowFpsGraceTicks)
                    return -1;

                long cutoff = newest - windowTicks;
                int validCount = 0;
                long oldest = newest;

                // _frameTicks is monotonically increasing; scan backwards and stop at cutoff
                for (int i = 0; i < _frameCount; i++)
                {
                    int idx = (_frameHead - 1 - i + _frameTicks.Length) % _frameTicks.Length;
                    long t = _frameTicks[idx];
                    if (t < cutoff)
                        break;
                    if (t <= newest)
                    {
                        oldest = t;
                        validCount++;
                    }
                }

                // Support very low FPS (e.g. 1 FPS where 2 frames are ~1.0s apart, outside the 0.8s window)
                if (validCount < 2)
                {
                    if (_frameCount >= 2)
                    {
                        int prevIdx = (_frameHead - 2 + _frameTicks.Length) % _frameTicks.Length;
                        long prev = _frameTicks[prevIdx];
                        long gap = newest - prev;
                        if (gap > 0 && gap <= lowFpsGraceTicks && ageTicks <= lowFpsGraceTicks)
                        {
                            double lowSpan = Math.Max((double)gap, (double)ageTicks) / freq;
                            int lowFps = (int)Math.Round(1.0 / lowSpan);
                            return lowFps >= 1 ? lowFps : -1;
                        }
                    }
                    return -1;
                }

                // Do not keep reporting a stale burst FPS when no new frames arrived for > 1.5s
                if (ageTicks > maxStaleTicks)
                    return -1;

                long effectiveEnd = ageTicks > (freq / 2) ? newest + (ageTicks - (freq / 2)) : newest;
                double spanSec = (double)(effectiveEnd - oldest) / freq;
                if (spanSec <= 0.005)
                    return -1;

                int fps = (int)Math.Round((validCount - 1) / spanSec);
                if (fps < 1) return 1;
                if (fps > 9999) return 9999;
                return fps;
            }
        }

        public void CopyFrameTimes(float[] dest, out int count, out float currentMs, out int onePercentLowFps, int currentFps)
        {
            count = 0;
            currentMs = -1f;
            onePercentLowFps = -1;
            if (_disposed || !IsRunning || dest == null || dest.Length == 0)
                return;

            long nowQpc = Stopwatch.GetTimestamp();
            long maxStaleTicks = Stopwatch.Frequency * 22 / 10;

            lock (_lock)
            {
                if (_ftCount == 0 || _lastFrameQpc == 0 || (nowQpc - _lastFrameQpc) > maxStaleTicks)
                    return;

                int toCopy = Math.Min(_ftCount, dest.Length);
                int start = (_ftHead - toCopy + _frameTimesMs.Length) % _frameTimesMs.Length;
                int first = Math.Min(toCopy, _frameTimesMs.Length - start);
                Array.Copy(_frameTimesMs, start, dest, 0, first);
                if (first < toCopy) Array.Copy(_frameTimesMs, 0, dest, first, toCopy - first);
                count = toCopy;
                currentMs = _smoothedFrameTimeMs;

                if (_lowCount < 10) return;
                if (_lowDirty)
                {
                    // Order is irrelevant for a percentile. Only sort when new samples arrive.
                    Array.Copy(_lowBuf, _sortScratch, _lowCount);
                    Array.Sort(_sortScratch, 0, _lowCount);
                    int p99Idx = Math.Min(_lowCount - 1, Math.Max(0, (int)Math.Ceiling(_lowCount * 0.99) - 1));
                    float p99Ms = _sortScratch[p99Idx];
                    _cachedLow = Math.Max(1, (int)Math.Round(1000.0 / p99Ms));
                    _lowDirty = false;
                }
                onePercentLowFps = currentFps > 0 ? Math.Min(_cachedLow, currentFps) : _cachedLow;
            }
        }

        private void ResetHistory()
        {
            _frameHead = _frameCount = _ftHead = _ftCount = _lowHead = _lowCount = 0;
            _lastFrameQpc = 0;
            for (int i = 0; i < _tierLastTicks.Length; i++) _tierLastTicks[i] = 0;
            _activeTier = 0;
            _lastInputTick = 0;
            _smoothedFrameTimeMs = 0f;
            _lowDirty = false;
            for (int i = 0; i < _pendCount.Length; i++) _pendCount[i] = 0;
            ResetSurfaceTrackingLocked();
        }

        private void HoldPendingLocked(int tier, long frameQpc, ulong surfaceKey)
        {
            if (_pendCount[tier] == 0 || _pendBase[tier] != _lastFrameQpc)
            {
                _pendBase[tier] = _lastFrameQpc;
                _pendCount[tier] = 0;
                _pendKey[tier] = surfaceKey;
                _pendMixed[tier] = false;
            }
            else if (_pendKey[tier] != surfaceKey)
            {
                _pendMixed[tier] = true;
            }
            _pendTicks[tier * PendingCap + (_pendCount[tier] % PendingCap)] = frameQpc;
            _pendCount[tier]++;
        }

        private void RefreshForegroundPid()
        {
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return;

                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0 || pid == _ownPid) return;

                ApplyForeground(pid, hwnd);
            }
            catch
            {
                // Ignore
            }
        }

        private void ApplyForeground(uint pid, IntPtr hwnd)
        {
            if (pid == _foregroundPid && hwnd == _foregroundHwnd) return;
            lock (_lock)
            {
                if (pid != _foregroundPid)
                {
                    _foregroundPid = pid;
                    ResetHistory();
                }
                else
                {
                    // Same process, another window in front (dialog, launcher page): keep the history,
                    // and let the process's other surfaces take over at once from the old window's tier.
                    _tierLastTicks[WindowTier] = 0;
                    _tierLastTicks[ForeignWindowTier] = 0;
                }
                _foregroundHwnd = hwnd;
                _foregroundGen++;
            }
        }

        // Called on the ETW thread. Win32 is asked only for a window not seen since the foreground changed.
        private bool IsForegroundWindowFrame(ulong hWindow)
        {
            if (hWindow == 0UL) return false;
            long fg = _foregroundHwnd.ToInt64();
            if (fg == 0) return false;
            long h = unchecked((long)hWindow);
            if (h == fg) return true;
            int gen = _foregroundGen;
            for (int i = 0; i < _rootKeys.Length; i++)
                if (_rootGen[i] == gen && _rootKeys[i] == h) return _rootOk[i];
            bool ok = false;
            try
            {
                var hook = RootOfHook;
                IntPtr root = hook != null ? hook(new IntPtr(h)) : GetAncestor(new IntPtr(h), 2 /* GA_ROOT */);
                ok = root != IntPtr.Zero && root.ToInt64() == fg;
            }
            catch { }
            int slot = _rootNext;
            _rootNext = (slot + 1) % _rootKeys.Length;
            _rootKeys[slot] = h;
            _rootOk[slot] = ok;
            _rootGen[slot] = gen;
            return ok;
        }

        // hWindow from DxgKrnl Present (184). Only the layout measured with TDH is trusted:
        // version 1, 64-bit header, hWindow pointer at offset 4, 44-byte payload. Anything else reads 0.
        private static ulong ReadDxgKrnlWindow(IntPtr eventRecordPtr)
        {
            if (Marshal.ReadByte(eventRecordPtr, 42) != 1) return 0UL;
            ushort flags = unchecked((ushort)Marshal.ReadInt16(eventRecordPtr, 4));
            if ((flags & 0x0020) != 0) return 0UL; // EVENT_HEADER_FLAG_32_BIT_HEADER: 4-byte pointer, not measured
            ushort userDataLen = unchecked((ushort)Marshal.ReadInt16(eventRecordPtr, 86));
            if (userDataLen != 44) return 0UL;
            IntPtr userDataPtr = Marshal.ReadIntPtr(eventRecordPtr, 96);
            if (userDataPtr == IntPtr.Zero) return 0UL;
            return unchecked((ulong)Marshal.ReadInt64(userDataPtr, 4));
        }

        private bool TryAcquireOwnerMutex()
        {
            if (_ownsMutex) return true;
            string mutexName = @"Local\Vitals_ETW_Owner_v1_" + _windowsSessionId;
            try
            {
                if (_ownerMutex == null)
                    _ownerMutex = new Mutex(false, mutexName);
                try
                {
                    _ownsMutex = _ownerMutex.WaitOne(0, false);
                }
                catch (AbandonedMutexException)
                {
                    // Previous owner in this Windows session died/was force-killed; we now hold ownership.
                    _ownsMutex = true;
                }
                if (_ownsMutex)
                    _mutexOwnerThreadId = Thread.CurrentThread.ManagedThreadId;
                return _ownsMutex;
            }
            catch (UnauthorizedAccessException)
            {
                // Elevated Vitals instance already owns this session's ETW mutex.
                RequiresAdmin = true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        private void ReleaseOwnerMutex()
        {
            if (_ownerMutex == null) return;
            if (_ownsMutex)
            {
                if (Thread.CurrentThread.ManagedThreadId == _mutexOwnerThreadId)
                {
                    try { _ownerMutex.ReleaseMutex(); } catch { }
                }
                _ownsMutex = false;
                _mutexOwnerThreadId = 0;
            }
            try { _ownerMutex.Close(); } catch { }
            _ownerMutex = null;
        }

        private void StartSession()
        {
            try
            {
                if (!TryAcquireOwnerMutex())
                {
                    IsRunning = false;
                    return;
                }

                uint res = StartOwnTrace();
                if (res == ERROR_ALREADY_EXISTS)
                {
                    var queryProps = CreateSessionProperties();
                    uint qRes = ControlTraceW(0, SessionName, ref queryProps, EVENT_TRACE_CONTROL_QUERY);
                    if (qRes == ERROR_ACCESS_DENIED)
                    {
                        RequiresAdmin = true;
                        IsRunning = false;
                        ReleaseOwnerMutex();
                        return;
                    }
                    if (ShouldReclaimExistingSession(SessionName, _windowsSessionId, _ownsMutex, qRes, queryProps.Properties))
                    {
                        if (StopSessionByName())
                            res = StartOwnTrace();
                    }
                }

                if (res != ERROR_SUCCESS) _sessionHandle = 0;
                if (res == ERROR_ACCESS_DENIED)
                {
                    RequiresAdmin = true;
                    IsRunning = false;
                    ReleaseOwnerMutex();
                    return;
                }

                if (res != ERROR_SUCCESS)
                {
                    IsRunning = false;
                    ReleaseOwnerMutex();
                    return;
                }

                // Enable DXGI (DX10/11/12), D3D9 (DX9), and DxgKrnl Base (Vulkan/OpenGL/DXVK)
                // using kernel-side EVENT_FILTER_TYPE_EVENT_ID with safe unfiltered fallback.
                bool dxgiFiltered, d3d9Filtered, dxgFiltered;
                uint dxgiStatus = EnableProviderWithEventIds(_sessionHandle, DxgiProviderGuid,
                    TRACE_LEVEL_VERBOSE, 0xFFFFFFFFFFFFFFFFUL, new ushort[] { 42, 55 }, out dxgiFiltered);

                uint d3d9Status = EnableProviderWithEventIds(_sessionHandle, D3d9ProviderGuid,
                    TRACE_LEVEL_VERBOSE, 0xFFFFFFFFFFFFFFFFUL, new ushort[] { 1 }, out d3d9Filtered);

                uint dxgStatus = EnableProviderWithEventIds(_sessionHandle, DxgKrnlProviderGuid,
                    TRACE_LEVEL_VERBOSE, DxgKrnlBaseKeyword, new ushort[] { 184, 171 }, out dxgFiltered);

                DxgiFilterApplied = dxgiStatus == ERROR_SUCCESS && dxgiFiltered;
                D3d9FilterApplied = d3d9Status == ERROR_SUCCESS && d3d9Filtered;
                DxgKrnlFilterApplied = dxgStatus == ERROR_SUCCESS && dxgFiltered;
                EtwFilterStatus = BuildFilterStatusText(dxgiStatus, dxgiFiltered, d3d9Status, d3d9Filtered, dxgStatus, dxgFiltered);

                if (dxgiStatus != ERROR_SUCCESS && d3d9Status != ERROR_SUCCESS && dxgStatus != ERROR_SUCCESS)
                {
                    RequiresAdmin = dxgiStatus == ERROR_ACCESS_DENIED || d3d9Status == ERROR_ACCESS_DENIED || dxgStatus == ERROR_ACCESS_DENIED;
                    AppSettings.LogError("ETW.Enable", new System.ComponentModel.Win32Exception((int)dxgiStatus));
                    StopOwnSession();
                    ReleaseOwnerMutex();
                    return;
                }

                _eventCallback = OnEventRecord;

                EVENT_TRACE_LOGFILEW logfile = new EVENT_TRACE_LOGFILEW();
                logfile.LoggerName = SessionName;
                logfile.ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD | PROCESS_TRACE_MODE_RAW_TIMESTAMP;
                logfile.EventCallback = _eventCallback;

                _traceHandle = OpenTraceW(ref logfile);
                if (_traceHandle == ulong.MaxValue)
                {
                    StopOwnSession();
                    IsRunning = false;
                    ReleaseOwnerMutex();
                    return;
                }

                _sessionStartedQpc = Stopwatch.GetTimestamp();
                IsRunning = true;
                _traceThread = new Thread(TraceLoop)
                {
                    IsBackground = true,
                    Name = "TempPulse_ETW_FPS",
                    Priority = ThreadPriority.BelowNormal
                };
                _traceThread.Start();
            }
            catch (Exception ex)
            {
                AppSettings.LogError("ETW.Start", ex);
                if (_traceHandle != ulong.MaxValue)
                {
                    try { CloseTrace(_traceHandle); } catch { }
                    _traceHandle = ulong.MaxValue;
                }
                if (_sessionHandle != 0)
                    StopOwnSession();
                IsRunning = false;
                ReleaseOwnerMutex();
            }
        }

        private void TraceLoop()
        {
            try
            {
                ulong[] handles = new ulong[] { _traceHandle };
                ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception ex)
            {
                if (!_disposed) AppSettings.LogError("ETW.Trace", ex);
            }
            finally
            {
                IsRunning = false;
                if (!_disposed)
                {
                    LastFpsGap = "trace-ended";
                    _traceExited = true;
                }
            }
        }

        private void OnEventRecord(IntPtr eventRecordPtr)
        {
            if (_disposed || eventRecordPtr == IntPtr.Zero) return;

            try
            {
                // Fast zero-allocation pre-filter on raw EVENT_HEADER offsets (ProcessId @ 12, EventDescriptor.Id @ 40)
                uint targetPid = _foregroundPid;
                if (targetPid == 0)
                    return;
                uint evPid = unchecked((uint)Marshal.ReadInt32(eventRecordPtr, 12));
                ushort id = unchecked((ushort)Marshal.ReadInt16(eventRecordPtr, 40));
                // Another process counts only through a DxgKrnl Present into the foreground window (T-1, KI-3).
                bool ownPid = evPid == targetPid;
                if (!ownPid && id != 184)
                    return;
                ulong foreignWindow = 0UL;
                if (!ownPid)
                {
                    // Decided from the raw payload before any header copy: most 184 events of other processes
                    // carry hWindow=0 and leave here without allocating.
                    foreignWindow = ReadDxgKrnlWindow(eventRecordPtr);
                    if (foreignWindow == 0UL || !IsForegroundWindowFrame(foreignWindow))
                        return;
                }
                if (id != 42 && id != 55 && id != 1 && id != 184 && id != 171)
                    return;

                EVENT_HEADER header = Marshal.PtrToStructure<EVENT_HEADER>(eventRecordPtr);
                Guid prov = header.ProviderId;

                // Verified event IDs:
                // DXGI: 42 = Present_Start, 55 = PresentMultiplaneOverlay_Start
                // D3D9: 1 = Present_Start
                // DxgKrnl (Base 0x1): 184 = Present, 171 = PresentHistory_Start
                bool isDxgi = prov == DxgiProviderGuid && (id == 42 || id == 55);
                bool isD3d9 = prov == D3d9ProviderGuid && id == 1;
                bool isDxg184 = prov == DxgKrnlProviderGuid && id == 184;
                bool isDxg171 = prov == DxgKrnlProviderGuid && id == 171;

                if (!isDxgi && !isD3d9 && !isDxg184 && !isDxg171)
                    return;

                int tier = isDxgi ? 1 : isD3d9 ? 2 : isDxg184 ? 3 : 4;
                uint dxgiFlags;
                ulong surfaceKey = ReadSurfaceAndFlags(eventRecordPtr, isDxgi, isD3d9, out dxgiFlags);
                if (isDxgi && IsDxgiPresentTest(dxgiFlags))
                    return;
                uint framePid = evPid;
                int windowGen = -1;
                if (isDxg184)
                {
                    int gen = _foregroundGen;
                    ulong hWindow = ownPid ? ReadDxgKrnlWindow(eventRecordPtr) : foreignWindow;
                    if (IsForegroundWindowFrame(hWindow))
                    {
                        // The frame belongs to the foreground process's window, whoever rendered it.
                        // One surface per (producer process, window): the root and its child views, and two
                        // processes presenting into the same window, are separate surfaces; one is counted (KI-9).
                        // HWNDs carry 32 significant bits, so the producer PID fits in the upper half.
                        // The foreground process's own frames rank above another producer's in the same window:
                        // a foreign producer counts only while the own process presents nothing there (KI-3).
                        tier = ownPid ? WindowTier : ForeignWindowTier;
                        framePid = targetPid;
                        windowGen = gen;
                        surfaceKey = (hWindow & 0xFFFFFFFFUL) | ((ulong)evPid << 32);
                    }
                    else if (!ownPid)
                    {
                        return; // hWindow=0 or another application's window: never enough in another process
                    }
                    else
                    {
                        // Same process, not the foreground window: each window is its own surface (T-2, KI-2).
                        // hWindow=0 stays key 0 and is accepted as before.
                        surfaceKey = hWindow;
                    }
                }

                long frameQpc = header.TimeStamp > 0 ? header.TimeStamp : Stopwatch.GetTimestamp();
                long freq = Stopwatch.Frequency;
                float rawFrameMs = RecordPresentEvent(framePid, frameQpc, freq, tier, surfaceKey, isDxgi ? dxgiFlags : 0u, windowGen);

                if (rawFrameMs >= 0.15f)
                {
                    var cb = RawFrameRecorded;
                    if (cb != null) cb(framePid, rawFrameMs);
                }
            }
            catch
            {
                // Never throw across native ETW callback boundary
            }
        }

        internal const uint DXGI_PRESENT_TEST = 0x00000001u;

        internal static bool IsDxgiPresentTest(uint dxgiFlags)
        {
            return (dxgiFlags & DXGI_PRESENT_TEST) != 0u;
        }

        private static ulong ReadSurfaceAndFlags(IntPtr eventRecordPtr, bool isDxgi, bool isD3d9, out uint dxgiFlags)
        {
            dxgiFlags = 0u;
            // x64 EVENT_RECORD: UserDataLength (ushort) @ offset 86, UserData (IntPtr) @ offset 96.
            // DXGI 42/55 UserData: [0..7] pIDXGISwapChain, [8..11] Flags (bit 0 = DXGI_PRESENT_TEST).
            // D3D9 1 UserData: [0..7] pSwapchain.
            // DxgKrnl 184/171 UserData[0..7] can be per-present Token/hContext (not a persistent swapchain), so surfaceKey stays 0.
            if (!isDxgi && !isD3d9) return 0UL;
            ushort userDataLen = unchecked((ushort)Marshal.ReadInt16(eventRecordPtr, 86));
            if (userDataLen < 8) return 0UL;
            IntPtr userDataPtr = Marshal.ReadIntPtr(eventRecordPtr, 96);
            if (userDataPtr == IntPtr.Zero) return 0UL;
            ulong key = unchecked((ulong)Marshal.ReadInt64(userDataPtr, 0));
            if (isDxgi && userDataLen >= 12)
                dxgiFlags = unchecked((uint)Marshal.ReadInt32(userDataPtr, 8));
            return key;
        }

        private void ResetSurfaceTrackingLocked()
        {
            _primarySurface = 0UL;
            _primarySurfaceLastTick = 0;
            _prevPrimarySurface = 0UL;
            _prevPrimarySwitchedTick = 0;
            _surfWindowStartTick = 0;
            _lastRebuiltSwitchTick = 0;
            _lastNewKeyTick = 0;
            _postSilenceNewKeys = 0;
            _surfChurnFallback = false;
            for (int i = 0; i < _surfKeys.Length; i++)
            {
                _surfKeys[i] = 0UL;
                _surfCounts[i] = 0;
                _surfTotalHits[i] = 0;
                _surfLastRate[i] = 0;
                _surfLastTicks[i] = 0;
                _surfPrevTicks[i] = 0;
                _surfFirstTicks[i] = 0;
                _surfOriginTicks[i] = 0;
            }
        }

        private bool AcceptSurfaceLocked(ulong surfaceKey, long frameQpc, long freq, out long overridePrevTick)
        {
            overridePrevTick = 0;
            if (surfaceKey == 0UL) return true;
            if (_surfWindowStartTick == 0 || (frameQpc - _surfWindowStartTick) >= freq)
            {
                bool hadWindow = _surfWindowStartTick != 0;
                _surfWindowStartTick = frameQpc;
                for (int i = 0; i < _surfKeys.Length; i++)
                {
                    if ((frameQpc - _surfLastTicks[i]) > freq * 2)
                    {
                        _surfKeys[i] = 0UL;
                        _surfCounts[i] = 0;
                        _surfTotalHits[i] = 0;
                        _surfLastRate[i] = 0;
                        _surfLastTicks[i] = 0;
                        _surfPrevTicks[i] = 0;
                        _surfFirstTicks[i] = 0;
                        _surfOriginTicks[i] = 0;
                    }
                    else if (_surfKeys[i] != 0UL)
                    {
                        if (hadWindow) _surfLastRate[i] = _surfCounts[i];
                        _surfCounts[i] = 0;
                        _surfFirstTicks[i] = frameQpc;
                    }
                }
            }

            int slot = -1;
            int oldestSlot = -1;
            long oldestTick = long.MaxValue;
            for (int i = 0; i < _surfKeys.Length; i++)
            {
                if (_surfKeys[i] == surfaceKey) { slot = i; break; }
                if (_surfKeys[i] == 0UL && slot < 0) slot = i;
                if (_surfKeys[i] == _primarySurface) continue;
                if (_surfLastTicks[i] < oldestTick) { oldestTick = _surfLastTicks[i]; oldestSlot = i; }
            }
            bool isNewKey = false;
            if (slot < 0)
            {
                slot = oldestSlot >= 0 ? oldestSlot : 0;
                _surfCounts[slot] = 0;
                _surfTotalHits[slot] = 0;
                _surfLastRate[slot] = 0;
                _surfPrevTicks[slot] = 0;
                isNewKey = true;
            }
            else if (_surfKeys[slot] != surfaceKey)
            {
                _surfCounts[slot] = 0;
                _surfTotalHits[slot] = 0;
                _surfLastRate[slot] = 0;
                _surfPrevTicks[slot] = 0;
                isNewKey = true;
            }
            if (isNewKey)
            {
                _surfKeys[slot] = surfaceKey;
                _surfFirstTicks[slot] = frameQpc;
                _surfOriginTicks[slot] = frameQpc;
                _lastNewKeyTick = frameQpc;
                if (_primarySurface != 0UL) _postSilenceNewKeys++;
            }
            _surfCounts[slot]++;
            _surfTotalHits[slot]++;
            _surfPrevTicks[slot] = isNewKey ? 0 : _surfLastTicks[slot];
            _surfLastTicks[slot] = frameQpc;

            if (_surfChurnFallback)
            {
                if (isNewKey || _surfTotalHits[slot] < 8 || (frameQpc - _lastNewKeyTick) < freq)
                {
                    _postSilenceNewKeys = 0;
                    return true;
                }
                _surfChurnFallback = false;
                _primarySurface = surfaceKey;
                _primarySurfaceLastTick = frameQpc;
                _prevPrimarySurface = 0UL;
                _postSilenceNewKeys = 0;
                overridePrevTick = _surfPrevTicks[slot] > 0 ? _surfPrevTicks[slot] : -1;
                return true;
            }

            if (_primarySurface == 0UL)
            {
                _primarySurface = surfaceKey;
                _primarySurfaceLastTick = frameQpc;
                _postSilenceNewKeys = 0;
                return true;
            }
            if (_primarySurface == surfaceKey)
            {
                _primarySurfaceLastTick = frameQpc;
                _postSilenceNewKeys = 0;
                return true;
            }

            // If the previous primary surface resumes smoothly after a stall switched to a helper, restore it.
            if (_prevPrimarySurface != 0UL && surfaceKey == _prevPrimarySurface &&
                (frameQpc - _prevPrimarySwitchedTick) <= freq * 2 &&
                _surfPrevTicks[slot] > 0 && (frameQpc - _surfPrevTicks[slot]) <= (freq / 10))
            {
                _primarySurface = surfaceKey;
                _primarySurfaceLastTick = frameQpc;
                _prevPrimarySurface = 0UL;
                _postSilenceNewKeys = 0;
                _frameHead = _frameCount = 0;
                _frameTicks[0] = _surfPrevTicks[slot];
                _frameHead = _frameCount = 1;
                overridePrevTick = _surfPrevTicks[slot];
                return true;
            }

            long silence = frameQpc - _primarySurfaceLastTick;
            // Enter churn fallback if primary went silent (>= 250ms) and >= 3 distinct new keys arrived
            // (covers 1-frame churn AND 2..5-frame rotating key clusters at any FPS without fake frametime gaps).
            if (silence >= freq / 4 && _postSilenceNewKeys >= 3)
            {
                _surfChurnFallback = true;
                _primarySurface = 0UL;
                _prevPrimarySurface = 0UL;
                _postSilenceNewKeys = 0;
                _frameHead = _frameCount = 0;
                if (_surfPrevTicks[slot] > 0)
                {
                    _frameTicks[0] = _surfPrevTicks[slot];
                    _frameHead = _frameCount = 1;
                    overridePrevTick = _surfPrevTicks[slot];
                }
                else
                {
                    overridePrevTick = -1;
                }
                return true;
            }

            // Switch to a genuinely rebuilt swapchain (started AFTER primary went silent) or after >1.5s silence.
            if ((silence >= freq / 4 && _surfCounts[slot] >= 6 && _surfOriginTicks[slot] > _primarySurfaceLastTick) ||
                (silence > freq * 15 / 10 && !isNewKey))
            {
                if (_lastRebuiltSwitchTick > 0 && (frameQpc - _lastRebuiltSwitchTick) < freq * 2)
                {
                    _surfChurnFallback = true;
                    _primarySurface = 0UL;
                    _prevPrimarySurface = 0UL;
                }
                else
                {
                    _prevPrimarySurface = _primarySurface;
                    _prevPrimarySwitchedTick = frameQpc;
                    _primarySurface = surfaceKey;
                    _primarySurfaceLastTick = frameQpc;
                }
                _frameHead = _frameCount = 0;
                if (_surfPrevTicks[slot] > 0)
                {
                    _frameTicks[0] = _surfPrevTicks[slot];
                    _frameHead = _frameCount = 1;
                    overridePrevTick = _surfPrevTicks[slot];
                }
                else
                {
                    overridePrevTick = -1;
                }
                _lastRebuiltSwitchTick = frameQpc;
                _postSilenceNewKeys = 0;
                return true;
            }

            // Promote a clearly faster sustained game surface ONLY when the locked primary is slow (< 45 FPS),
            // so a 30/40 FPS helper/launcher surface that appeared first never hides a 144 FPS game.
            int primSlot = -1;
            for (int i = 0; i < _surfKeys.Length; i++)
            {
                if (_surfKeys[i] == _primarySurface) { primSlot = i; break; }
            }
            if (primSlot >= 0 && _surfCounts[slot] >= 20)
            {
                long primSpan = frameQpc - _surfFirstTicks[primSlot];
                long chalSpan = frameQpc - _surfFirstTicks[slot];
                double primFps = 0.0;
                if (primSpan >= (freq / 2) && _surfCounts[primSlot] > 0)
                    primFps = _surfCounts[primSlot] * (double)freq / primSpan;
                else if (_surfLastRate[primSlot] > 0)
                    primFps = _surfLastRate[primSlot];

                if (primFps > 0.0 && chalSpan >= (freq / 2))
                {
                    double chalFps = _surfCounts[slot] * (double)freq / chalSpan;
                    if (primFps < 45.0 && chalFps >= 55.0 && chalFps >= primFps * 2.0)
                    {
                        _prevPrimarySurface = 0UL;
                        _primarySurface = surfaceKey;
                        _primarySurfaceLastTick = frameQpc;
                        _postSilenceNewKeys = 0;
                        overridePrevTick = _surfPrevTicks[slot] > 0 ? _surfPrevTicks[slot] : -1;
                        return true;
                    }
                }
            }
            return false;
        }

        private void ResetFrameBuffersOnlyLocked()
        {
            _frameHead = _frameCount = _ftHead = _ftCount = _lowHead = _lowCount = 0;
            _lastFrameQpc = 0;
            _smoothedFrameTimeMs = 0f;
            _lowDirty = false;
            for (int i = 0; i < _pendCount.Length; i++) _pendCount[i] = 0;
        }

        // Lower rank = preferred: the foreground process's window, then DXGI, D3D9, DxgKrnl 184 and 171 of the
        // foreground process, and last another process's frames into the foreground window. Any own stream
        // outranks a foreign producer; the foreign one counts when the own process has stopped or is sparse.
        private static int TierRank(int tier)
        {
            return tier == WindowTier ? 0 : tier == ForeignWindowTier ? 5 : tier;
        }

        private static bool IsWindowTier(int tier)
        {
            return tier == WindowTier || tier == ForeignWindowTier;
        }

        // Diagnostics only: nothing here feeds back into what FPS counts.
        private long _lateFramesDropped;
        private long _lossQueryTicks;
        private string _lossStatus;

        // Events of the active tier whose timestamp is older than or equal to the last counted frame. This includes
        // helper surfaces of the same tier, so it is not a number of lost game frames. Copies on other tiers are not
        // counted. Per ETW session: reset on restart.
        public long LateFramesDropped { get { return Interlocked.Read(ref _lateFramesDropped); } }

        internal static string FormatLossCounters(long lateFrames, uint eventsLost, uint realTimeBuffersLost, bool queried)
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "late={0} events={1} rtbuffers={2}", lateFrames,
                queried ? eventsLost.ToString(System.Globalization.CultureInfo.InvariantCulture) : "--",
                queried ? realTimeBuffersLost.ToString(System.Globalization.CultureInfo.InvariantCulture) : "--");
        }

        // The ETW session's own loss counters, queried at most every 5 s (one ControlTrace call).
        public string LossStatus
        {
            get
            {
                long now = Stopwatch.GetTimestamp();
                if (_lossStatus == null || now - _lossQueryTicks >= 5 * Stopwatch.Frequency)
                {
                    _lossQueryTicks = now;
                    uint ev = 0, rt = 0;
                    bool ok = false;
                    ulong handle = _sessionHandle;
                    if (handle != 0)
                    {
                        try
                        {
                            var props = CreateSessionProperties();
                            ok = ControlTraceW(handle, null, ref props, EVENT_TRACE_CONTROL_QUERY) == ERROR_SUCCESS;
                            if (ok) { ev = props.Properties.EventsLost; rt = props.Properties.RealTimeBuffersLost; }
                        }
                        catch { ok = false; }
                    }
                    _lossStatus = FormatLossCounters(LateFramesDropped, ev, rt, ok);
                }
                return _lossStatus;
            }
        }

        internal float RecordPresentEvent(uint processId, long frameQpc, long freq, int tier, ulong surfaceKey, uint dxgiFlags = 0u, int windowGen = -1)
        {
            if (tier == 1 && IsDxgiPresentTest(dxgiFlags))
                return 0f;
            if (freq <= 0 || frameQpc <= 0 || tier < 1 || tier > ForeignWindowTier) return 0f;
            float rawFrameMs = 0f;
            lock (_lock)
            {
                if (_foregroundPid == 0 || processId != _foregroundPid)
                    return 0f;
                // A window frame judged against a foreground window that has since changed is dropped.
                if (IsWindowTier(tier) && windowGen != _foregroundGen)
                    return 0f;

                // Never let delayed events change the selected source or surface.
                if (frameQpc <= _lastFrameQpc)
                {
                    // Only the stream FPS is counting from: copies of a frame on another tier are not lost.
                    if (tier == _activeTier) Interlocked.Increment(ref _lateFramesDropped);
                    return 0f;
                }
                if (frameQpc > _lastInputTick) _lastInputTick = frameQpc;

                long prevThisTier = _tierLastTicks[tier];
                long activeLast = _activeTier > 0 ? _tierLastTicks[_activeTier] : 0;
                _tierLastTicks[tier] = frameQpc;

                long tierSwitchPrevTick = 0;
                bool countPending = false;
                if (_activeTier != tier)
                {
                    // Prefer the runtime, but sparse runtime helper presents (e.g. 4 Hz)
                    // must yield to or never starve a continuous kernel stream (e.g. 60 Hz).
                    // When the active tier actually stops (>= 333ms), ANY tier (even 10 FPS) may take over.
                    if (_activeTier != 0)
                    {
                        bool activeStopped = activeLast == 0 || (frameQpc - activeLast) >= (freq / 3);
                        if (!activeStopped)
                        {
                            if (TierRank(tier) > TierRank(_activeTier))
                            {
                                // The foreground window is what the user sees: a slow window (4 Hz) is read as
                                // slow, not replaced by a faster stream of the process. Only its stop releases it.
                                if (_activeTier == WindowTier)
                                {
                                    HoldPendingLocked(tier, frameQpc, surfaceKey);
                                    return 0f;
                                }
                                bool runtimeSparse = (frameQpc - activeLast) > (freq / 8);
                                bool kernelSteady = prevThisTier != 0 && (frameQpc - prevThisTier) <= (freq / 12);
                                if (!(runtimeSparse && kernelSteady))
                                {
                                    HoldPendingLocked(tier, frameQpc, surfaceKey);
                                    return 0f;
                                }
                            }
                            else if (prevThisTier == 0 || (frameQpc - prevThisTier) > (freq / 12))
                            {
                                HoldPendingLocked(tier, frameQpc, surfaceKey);
                                return 0f;
                            }
                        }
                        else
                        {
                            // KI-8: this tier streamed while the stopped tier could still resume; its held frames
                            // since the last accepted frame are counted (same surface, ending at its previous frame).
                            int pc = _pendCount[tier];
                            countPending = pc > 0 && !_pendMixed[tier] && _pendKey[tier] == surfaceKey &&
                                _pendBase[tier] == _lastFrameQpc && prevThisTier > 0 &&
                                _pendTicks[tier * PendingCap + ((pc - 1) % PendingCap)] == prevThisTier;
                        }
                    }
                    _activeTier = tier;
                    ResetSurfaceTrackingLocked();
                    // The tier's own previous frame is the reference only while that tier was streaming. After it
                    // was silent (another tier carried the frames), the gap since the last accepted frame is the real
                    // one; its own old tick would add all the silent time (Astra P1-4: 1.4/5.4/30.4 s).
                    if (prevThisTier <= 0) tierSwitchPrevTick = -1;
                    else if (frameQpc - prevThisTier < freq / 3) tierSwitchPrevTick = prevThisTier;

                    // Orion T-3 #4: DXGI and 184 see the same frame about 1 ms apart. When the new tier's frame lands
                    // much closer to the last accepted frame than to its own previous frame, it is that frame seen
                    // again: the tier switches, but the frame is not counted or reported a second time.
                    // The 2 ms bound keeps a distinct frame of a slower stream from being taken for a copy.
                    if (tierSwitchPrevTick > 0 && _lastFrameQpc > 0 && _lastFrameQpc < frameQpc &&
                        frameQpc - _lastFrameQpc < freq / 500 &&
                        (frameQpc - _lastFrameQpc) * 2 < (frameQpc - prevThisTier))
                    {
                        long ignored;
                        AcceptSurfaceLocked(surfaceKey, frameQpc, freq, out ignored);
                        _lastFrameQpc = frameQpc;
                        return 0f;
                    }
                }

                long overridePrevTick;
                if (!AcceptSurfaceLocked(surfaceKey, frameQpc, freq, out overridePrevTick))
                    return 0f;

                if (_lastFrameQpc > 0 && frameQpc - _lastFrameQpc > freq * 22 / 10)
                    ResetFrameBuffersOnlyLocked();

                if (countPending && tierSwitchPrevTick > 0 && _lastFrameQpc > 0)
                {
                    int pc = _pendCount[tier];
                    int start = pc > PendingCap ? pc - PendingCap : 0;
                    for (int k = start; k < pc; k++)
                    {
                        long t = _pendTicks[tier * PendingCap + (k % PendingCap)];
                        if (t <= _lastFrameQpc || t >= frameQpc) continue;
                        _frameTicks[_frameHead] = t;
                        _frameHead = (_frameHead + 1) % _frameTicks.Length;
                        if (_frameCount < _frameTicks.Length) _frameCount++;
                        _lastFrameQpc = t;
                    }
                }
                _pendCount[tier] = 0;

                bool skipDt = overridePrevTick == -1 || (overridePrevTick == 0 && tierSwitchPrevTick == -1);
                long prevTick = overridePrevTick > 0 ? overridePrevTick : (tierSwitchPrevTick > 0 ? tierSwitchPrevTick : _lastFrameQpc);
                if (!skipDt && prevTick > 0 && frameQpc > prevTick)
                {
                    float dtMs = (float)((frameQpc - prevTick) * 1000.0 / freq);
                    if (dtMs >= 0.15f)
                    {
                        rawFrameMs = dtMs;
                        _frameTimesMs[_ftHead] = dtMs;
                        _ftHead = (_ftHead + 1) % _frameTimesMs.Length;
                        if (_ftCount < _frameTimesMs.Length) _ftCount++;

                        _lowDirty = true;
                        _lowBuf[_lowHead] = dtMs;
                        _lowHead = (_lowHead + 1) % _lowBuf.Length;
                        if (_lowCount < _lowBuf.Length) _lowCount++;

                        _smoothedFrameTimeMs = _smoothedFrameTimeMs <= 0.1f
                            ? dtMs
                            : (_smoothedFrameTimeMs * 0.80f + dtMs * 0.20f);
                    }
                }
                _lastFrameQpc = frameQpc;

                _frameTicks[_frameHead] = frameQpc;
                _frameHead = (_frameHead + 1) % _frameTicks.Length;
                if (_frameCount < _frameTicks.Length)
                    _frameCount++;
            }
            return rawFrameMs;
        }

        // Measured with a fixed-rate Present source: with a 1 s flush timer, events
        // reached the consumer 1.5-2.9 s late in bursts, so the 0.8 s FPS window read about
        // half the real rate and often went blank. A 100 ms timer brought delivery to ~0.17 s.
        internal const uint MsFlushTimerMs = 100;
        private static readonly int WindowsBuild = ReadWindowsBuild();
        private bool _legacyFlush;

        internal static void SelectFlush(int windowsBuild, bool forceLegacy, out uint modeFlags, out uint flushTimer)
        {
            // Unknown build (0) keeps the old one-second timer: a system that ignored the flag would read 100 as 100 s.
            if (!forceLegacy && windowsBuild >= 9200)
            {
                modeFlags = EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_USE_MS_FLUSH_TIMER;
                flushTimer = MsFlushTimerMs;
            }
            else
            {
                modeFlags = EVENT_TRACE_REAL_TIME_MODE;
                flushTimer = 1;
            }
        }

        private static int ReadWindowsBuild()
        {
            // Environment.OSVersion reports 6.2 for unmanifested .NET Framework apps.
            try
            {
                using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    int build;
                    if (key != null && int.TryParse(key.GetValue("CurrentBuildNumber") as string, out build) && build > 0)
                        return build;
                }
            }
            catch { }
            return 0;
        }

        // Both StartTraceW calls (first start and after reclaiming an orphan) go through here.
        private uint StartOwnTrace()
        {
            var props = CreateSessionProperties();
            uint res = StartTraceW(out _sessionHandle, SessionName, ref props);
            if (res == ERROR_INVALID_PARAMETER && !_legacyFlush)
            {
                // A system that rejects the millisecond timer keeps the previous settings for this run.
                _legacyFlush = true;
                AppSettings.LogError("ETW.FlushFallback", new System.ComponentModel.Win32Exception((int)res));
                props = CreateSessionProperties();
                res = StartTraceW(out _sessionHandle, SessionName, ref props);
            }
            return res;
        }

        private SessionPropertiesBuffer CreateSessionProperties()
        {
            var buf = new SessionPropertiesBuffer();
            buf.Properties.Wnode.BufferSize = (uint)Marshal.SizeOf(typeof(SessionPropertiesBuffer));
            buf.Properties.Wnode.Guid = GetSessionGuid(_windowsSessionId);
            buf.Properties.Wnode.Flags = WNODE_FLAG_TRACED_GUID;
            buf.Properties.Wnode.ClientContext = 1; // QPC clock
            buf.Properties.BufferSize = 8; // 8 KB low-latency buffers
            buf.Properties.MinimumBuffers = 2;
            buf.Properties.MaximumBuffers = 16;
            uint mode, flush;
            SelectFlush(WindowsBuild, _legacyFlush, out mode, out flush);
            buf.Properties.LogFileMode = mode;
            buf.Properties.FlushTimer = flush;
            buf.Properties.LoggerNameOffset = (uint)Marshal.SizeOf(typeof(EVENT_TRACE_PROPERTIES));
            return buf;
        }

        private const uint ERROR_WMI_INSTANCE_NOT_FOUND = 4201;

        private bool StopOwnSession()
        {
            ulong handle = _sessionHandle;
            _sessionHandle = 0;
            return StopSessionHandle(handle);
        }

        private bool StopSessionHandle(ulong handle)
        {
            if (handle == 0) return false;
            try
            {
                var props = CreateSessionProperties();
                uint res = ControlTraceW(handle, null, ref props, EVENT_TRACE_CONTROL_STOP);
                if (res == ERROR_SUCCESS || res == ERROR_WMI_INSTANCE_NOT_FOUND)
                    return true;
                AppSettings.LogError("ETW.StopHandle", new System.ComponentModel.Win32Exception((int)res));
                return false;
            }
            catch
            {
                return false;
            }
        }

        private bool StopSessionByName()
        {
            try
            {
                var props = CreateSessionProperties();
                uint res = ControlTraceW(0, SessionName, ref props, EVENT_TRACE_CONTROL_STOP);
                if (res == ERROR_SUCCESS || res == ERROR_WMI_INSTANCE_NOT_FOUND)
                    return true;
                AppSettings.LogError("ETW.StopName", new System.ComponentModel.Win32Exception((int)res));
                return false;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            IsRunning = false;

            // Stop our own ETW session by handle FIRST so ProcessTrace unblocks cleanly without waiting for flush timeout
            if (_sessionHandle != 0)
                StopOwnSession();

            if (_traceHandle != ulong.MaxValue)
            {
                try { CloseTrace(_traceHandle); } catch { }
                _traceHandle = ulong.MaxValue;
            }

            try
            {
                if (_traceThread != null && _traceThread.IsAlive)
                    _traceThread.Join(1000);
            }
            catch { }

            ReleaseOwnerMutex();
        }

        internal const uint EVENT_TRACE_CONTROL_QUERY = 0;

        // Deterministic per-Windows-SessionId GUID so Fast User Switching never collides on StartTraceW.
        internal static Guid GetSessionGuid(int windowsSessionId)
        {
            byte[] b = new byte[] {
                0x14, 0x7B, 0x3A, 0x9F, 0x2D, 0x6E, 0x85, 0x4C,
                0xA1, 0xD0, 0x52, 0xE8, 0x4B, 0x93, 0xC7, 0x01
            };
            uint s = unchecked((uint)windowsSessionId);
            b[12] ^= (byte)(s & 0xFF);
            b[13] ^= (byte)((s >> 8) & 0xFF);
            b[14] ^= (byte)((s >> 16) & 0xFF);
            b[15] ^= (byte)((s >> 24) & 0xFF);
            b[7] = (byte)((b[7] & 0x0F) | 0x40);
            b[8] = (byte)((b[8] & 0x3F) | 0x80);
            return new Guid(b);
        }

        internal static bool IsOwnedVitalsSession(EVENT_TRACE_PROPERTIES props, int currentWindowsSessionId)
        {
            return props.Wnode.Guid == GetSessionGuid(currentWindowsSessionId);
        }

        internal static bool ShouldReclaimExistingSession(
            string sessionName, int currentWindowsSessionId, bool ownsSessionMutex,
            uint queryStatus, EVENT_TRACE_PROPERTIES queriedProps)
        {
            if (!ownsSessionMutex) return false;
            string expectedName = "Vitals_ETW_FPS_" + currentWindowsSessionId;
            if (!string.Equals(sessionName, expectedName, StringComparison.Ordinal)) return false;
            if (queryStatus != ERROR_SUCCESS) return false;
            return IsOwnedVitalsSession(queriedProps, currentWindowsSessionId);
        }

        #region Native ETW & User32 P/Invoke (x64)

        internal const uint ENABLE_TRACE_PARAMETERS_VERSION_2 = 2;
        internal const uint EVENT_FILTER_TYPE_EVENT_ID = 0x80000200u;

        [StructLayout(LayoutKind.Sequential)]
        internal struct EVENT_FILTER_DESCRIPTOR
        {
            public ulong Ptr;
            public uint Size;
            public uint Type;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ENABLE_TRACE_PARAMETERS
        {
            public uint Version;
            public uint EnableProperty;
            public uint ControlFlags;
            public Guid SourceId;
            public IntPtr EnableFilterDesc;
            public uint FilterDescCount;
        }

        internal static byte[] BuildEventIdFilterPayload(ushort[] eventIds)
        {
            if (eventIds == null || eventIds.Length == 0) return null;
            // EVENT_FILTER_EVENT_ID: [0]=FilterIn(1), [1]=Reserved(0), [2..3]=Count(ushort), [4..]=Events(ushort[])
            byte[] payload = new byte[4 + (eventIds.Length * 2)];
            payload[0] = 1; // FilterIn = TRUE (include listed event IDs)
            payload[1] = 0;
            payload[2] = (byte)(eventIds.Length & 0xFF);
            payload[3] = (byte)((eventIds.Length >> 8) & 0xFF);
            for (int i = 0; i < eventIds.Length; i++)
            {
                payload[4 + i * 2] = (byte)(eventIds[i] & 0xFF);
                payload[5 + i * 2] = (byte)((eventIds[i] >> 8) & 0xFF);
            }
            return payload;
        }

        internal static uint EnableProviderWithFallback(Func<IntPtr, uint> enableWithParams, ushort[] eventIds, out bool filterApplied)
        {
            filterApplied = false;
            byte[] payload = BuildEventIdFilterPayload(eventIds);
            if (payload != null)
            {
                IntPtr payloadPtr = IntPtr.Zero;
                IntPtr descPtr = IntPtr.Zero;
                IntPtr paramsPtr = IntPtr.Zero;
                try
                {
                    payloadPtr = Marshal.AllocHGlobal(payload.Length);
                    descPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(EVENT_FILTER_DESCRIPTOR)));
                    paramsPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(ENABLE_TRACE_PARAMETERS)));

                    Marshal.Copy(payload, 0, payloadPtr, payload.Length);
                    var desc = new EVENT_FILTER_DESCRIPTOR
                    {
                        Ptr = unchecked((ulong)payloadPtr.ToInt64()),
                        Size = (uint)payload.Length,
                        Type = EVENT_FILTER_TYPE_EVENT_ID
                    };
                    Marshal.StructureToPtr(desc, descPtr, false);

                    var traceParams = new ENABLE_TRACE_PARAMETERS
                    {
                        Version = ENABLE_TRACE_PARAMETERS_VERSION_2,
                        EnableProperty = 0,
                        ControlFlags = 0,
                        SourceId = Guid.Empty,
                        EnableFilterDesc = descPtr,
                        FilterDescCount = 1
                    };
                    Marshal.StructureToPtr(traceParams, paramsPtr, false);

                    uint filteredStatus = enableWithParams(paramsPtr);
                    if (filteredStatus == ERROR_SUCCESS)
                    {
                        filterApplied = true;
                        return ERROR_SUCCESS;
                    }
                }
                finally
                {
                    if (paramsPtr != IntPtr.Zero) Marshal.FreeHGlobal(paramsPtr);
                    if (descPtr != IntPtr.Zero) Marshal.FreeHGlobal(descPtr);
                    if (payloadPtr != IntPtr.Zero) Marshal.FreeHGlobal(payloadPtr);
                }
            }

            return enableWithParams(IntPtr.Zero);
        }

        private static uint EnableProviderWithEventIds(
            ulong sessionHandle, Guid providerGuid, byte level, ulong matchAnyKeyword, ushort[] eventIds, out bool filterApplied)
        {
            return EnableProviderWithFallback(p =>
            {
                Guid g = providerGuid;
                return EnableTraceEx2(sessionHandle, ref g, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                    level, matchAnyKeyword, 0, 0, p);
            }, eventIds, out filterApplied);
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void EventRecordCallback(IntPtr eventRecord);

        [StructLayout(LayoutKind.Sequential)]
        internal struct WNODE_HEADER
        {
            public uint BufferSize;
            public uint ProviderId;
            public ulong HistoricalContext;
            public long TimeStamp;
            public Guid Guid;
            public uint ClientContext;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct EVENT_TRACE_PROPERTIES
        {
            public WNODE_HEADER Wnode;
            public uint BufferSize;
            public uint MinimumBuffers;
            public uint MaximumBuffers;
            public uint MaximumFileSize;
            public uint LogFileMode;
            public uint FlushTimer;
            public uint EnableFlags;
            public int AgeLimit;
            public uint NumberOfBuffers;
            public uint FreeBuffers;
            public uint EventsLost;
            public uint BuffersWritten;
            public uint LogBuffersLost;
            public uint RealTimeBuffersLost;
            public IntPtr LoggerThreadId;
            public uint LogFileNameOffset;
            public uint LoggerNameOffset;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SessionPropertiesBuffer
        {
            public EVENT_TRACE_PROPERTIES Properties;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string LoggerName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_DESCRIPTOR
        {
            public ushort Id;
            public byte Version;
            public byte Channel;
            public byte Level;
            public byte Opcode;
            public ushort Task;
            public ulong Keyword;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_HEADER
        {
            public ushort Size;
            public ushort HeaderType;
            public ushort Flags;
            public ushort EventProperty;
            public uint ThreadId;
            public uint ProcessId;
            public long TimeStamp;
            public Guid ProviderId;
            public EVENT_DESCRIPTOR EventDescriptor;
            public ulong ProcessorTime;
            public Guid ActivityId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_TRACE_HEADER
        {
            public ushort Size;
            public ushort FieldTypeFlags;
            public uint Version;
            public uint ThreadId;
            public uint ProcessId;
            public long TimeStamp;
            public Guid Guid;
            public uint KernelTime;
            public uint UserTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_TRACE
        {
            public EVENT_TRACE_HEADER Header;
            public uint InstanceId;
            public uint ParentInstanceId;
            public Guid ParentGuid;
            public IntPtr MofData;
            public uint MofLength;
            public uint ClientContext;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEMTIME
        {
            public ushort Year;
            public ushort Month;
            public ushort DayOfWeek;
            public ushort Day;
            public ushort Hour;
            public ushort Minute;
            public ushort Second;
            public ushort Milliseconds;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct TIME_ZONE_INFORMATION
        {
            public int Bias;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string StandardName;
            public SYSTEMTIME StandardDate;
            public int StandardBias;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DaylightName;
            public SYSTEMTIME DaylightDate;
            public int DaylightBias;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TRACE_LOGFILE_HEADER
        {
            public uint BufferSize;
            public uint Version;
            public uint ProviderVersion;
            public uint NumberOfProcessors;
            public long EndTime;
            public uint TimerResolution;
            public uint MaximumFileSize;
            public uint LogFileMode;
            public uint BuffersWritten;
            public Guid LogInstanceGuid;
            public IntPtr LoggerName;
            public IntPtr LogFileName;
            public TIME_ZONE_INFORMATION TimeZone;
            public long BootTime;
            public long PerfFreq;
            public long StartTime;
            public uint ReservedFlags;
            public uint BuffersLost;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct EVENT_TRACE_LOGFILEW
        {
            [MarshalAs(UnmanagedType.LPWStr)]
            public string LogFileName;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string LoggerName;
            public long CurrentTime;
            public uint BuffersRead;
            public uint ProcessTraceMode;
            public EVENT_TRACE CurrentEvent;
            public TRACE_LOGFILE_HEADER LogfileHeader;
            public IntPtr BufferCallback;
            public uint BufferSize;
            public uint Filled;
            public uint EventsLost;
            public EventRecordCallback EventCallback;
            public uint IsKernelTrace;
            public IntPtr Context;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint StartTraceW(out ulong sessionHandle, string sessionName, ref SessionPropertiesBuffer properties);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint ControlTraceW(ulong sessionHandle, string sessionName, ref SessionPropertiesBuffer properties, uint controlCode);

        [DllImport("advapi32.dll")]
        private static extern uint EnableTraceEx2(
            ulong traceHandle,
            ref Guid providerId,
            uint controlCode,
            byte level,
            ulong matchAnyKeyword,
            ulong matchAllKeyword,
            uint timeout,
            IntPtr enableParameters);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

        [DllImport("advapi32.dll")]
        private static extern uint ProcessTrace(
            [In] ulong[] handleArray,
            uint handleCount,
            IntPtr startTime,
            IntPtr endTime);

        [DllImport("advapi32.dll")]
        private static extern uint CloseTrace(ulong traceHandle);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

        #endregion
    }
}
