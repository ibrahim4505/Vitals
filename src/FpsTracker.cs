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
        private long _lastDxgiTick;
        private long _lastD3d9Tick;
        private long _lastDxg184Tick;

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
        internal Action<uint, float> RawFrameRecorded;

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
            ReleaseOwnerMutex();
            StartSession();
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

            long nowQpc = Stopwatch.GetTimestamp();
            long freq = Stopwatch.Frequency;
            long maxStaleTicks = freq * 22 / 10; // 2.2s grace for ETW flush timer
            long windowTicks = freq * 8 / 10;    // 0.8s responsive sliding window

            lock (_lock)
            {
                if (_frameCount == 0)
                    return -1;

                int lastIdx = (_frameHead - 1 + _frameTicks.Length) % _frameTicks.Length;
                long newest = _frameTicks[lastIdx];

                if (nowQpc - newest > maxStaleTicks)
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

                if (validCount < 2)
                    return -1;

                double spanSec = (double)(newest - oldest) / freq;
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
                    float p99Ms = _sortScratch[(int)(_lowCount * 0.99)];
                    _cachedLow = Math.Max(1, (int)Math.Round(1000.0 / p99Ms));
                    _lowDirty = false;
                }
                onePercentLowFps = currentFps > 0 ? Math.Min(_cachedLow, currentFps) : _cachedLow;
            }
        }

        private void ResetHistory()
        {
            _frameHead = _frameCount = _ftHead = _ftCount = _lowHead = _lowCount = 0;
            _lastFrameQpc = _lastDxgiTick = _lastD3d9Tick = _lastDxg184Tick = 0;
            _smoothedFrameTimeMs = 0f;
            _lowDirty = false;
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

                if (pid != _foregroundPid)
                {
                    lock (_lock)
                    {
                        _foregroundPid = pid;
                        ResetHistory();
                    }
                }
            }
            catch
            {
                // Ignore
            }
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

                var props = CreateSessionProperties();
                uint res = StartTraceW(out _sessionHandle, SessionName, ref props);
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
                        {
                            props = CreateSessionProperties();
                            res = StartTraceW(out _sessionHandle, SessionName, ref props);
                        }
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
                uint dxgiStatus = EnableProviderWithEventIds(_sessionHandle, DxgiProviderGuid,
                    TRACE_LEVEL_VERBOSE, 0xFFFFFFFFFFFFFFFFUL, new ushort[] { 42, 55 });

                uint d3d9Status = EnableProviderWithEventIds(_sessionHandle, D3d9ProviderGuid,
                    TRACE_LEVEL_VERBOSE, 0xFFFFFFFFFFFFFFFFUL, new ushort[] { 1 });

                uint dxgStatus = EnableProviderWithEventIds(_sessionHandle, DxgKrnlProviderGuid,
                    TRACE_LEVEL_VERBOSE, DxgKrnlBaseKeyword, new ushort[] { 184, 171 });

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
            finally { IsRunning = false; }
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
                if (evPid != targetPid)
                    return;
                ushort id = unchecked((ushort)Marshal.ReadInt16(eventRecordPtr, 40));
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

                long frameQpc = header.TimeStamp > 0 ? header.TimeStamp : Stopwatch.GetTimestamp();
                long freq = Stopwatch.Frequency;
                long tierTimeout = freq * 2; // 2 seconds

                float rawFrameMs = 0f;
                lock (_lock)
                {
                    // Re-verify foreground PID inside lock so a concurrent RefreshForegroundPid()
                    // cannot have reset our buffers for a new process while we were outside _lock.
                    if (_foregroundPid == 0 || header.ProcessId != _foregroundPid)
                        return;

                    if (_lastFrameQpc > 0 && frameQpc <= _lastFrameQpc) return;
                    if (_lastFrameQpc > 0 && frameQpc - _lastFrameQpc > freq * 22 / 10)
                        ResetHistory();

                    // Strict priority hierarchy prevents double-counting while guaranteeing universal coverage:
                    // Tier 1: DXGI -> Tier 2: D3D9 -> Tier 3: DxgKrnl 184 -> Tier 4: DxgKrnl 171
                    if (isDxgi)
                    {
                        _lastDxgiTick = frameQpc;
                    }
                    else if (isD3d9)
                    {
                        if (_lastDxgiTick != 0 && (frameQpc - _lastDxgiTick) < tierTimeout)
                            return;
                        _lastD3d9Tick = frameQpc;
                    }
                    else if (isDxg184)
                    {
                        if ((_lastDxgiTick != 0 && (frameQpc - _lastDxgiTick) < tierTimeout) ||
                            (_lastD3d9Tick != 0 && (frameQpc - _lastD3d9Tick) < tierTimeout))
                            return;
                        _lastDxg184Tick = frameQpc;
                    }
                    else if (isDxg171)
                    {
                        if ((_lastDxgiTick != 0 && (frameQpc - _lastDxgiTick) < tierTimeout) ||
                            (_lastD3d9Tick != 0 && (frameQpc - _lastD3d9Tick) < tierTimeout) ||
                            (_lastDxg184Tick != 0 && (frameQpc - _lastDxg184Tick) < tierTimeout))
                            return;
                    }

                    // Record frametime delta in milliseconds
                    if (_lastFrameQpc > 0)
                    {
                        float dtMs = (float)((frameQpc - _lastFrameQpc) * 1000.0 / freq);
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

                if (rawFrameMs >= 0.15f)
                {
                    var cb = RawFrameRecorded;
                    if (cb != null) cb(header.ProcessId, rawFrameMs);
                }
            }
            catch
            {
                // Never throw across native ETW callback boundary
            }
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
            buf.Properties.LogFileMode = EVENT_TRACE_REAL_TIME_MODE;
            buf.Properties.FlushTimer = 1;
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
            ulong sessionHandle, Guid providerGuid, byte level, ulong matchAnyKeyword, ushort[] eventIds)
        {
            bool applied;
            return EnableProviderWithFallback(p =>
            {
                Guid g = providerGuid;
                return EnableTraceEx2(sessionHandle, ref g, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                    level, matchAnyKeyword, 0, 0, p);
            }, eventIds, out applied);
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

        #endregion
    }
}
