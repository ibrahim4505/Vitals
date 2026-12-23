using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;

namespace TempPulse
{
    // NVML and NVAPI in a second process, for sessions without a removal notification (KI-14). Both fault inside the
    // NVIDIA DLL when the adapter goes away or comes back under them, and that ends the process that called them.
    //
    // Same EXE, hidden argument. The helper reads only when asked and never writes anything but its answers. The
    // sensor thread never waits for it: it posts a request and picks the answer up at a later poll.

    [Flags]
    internal enum NvidiaAsk : uint
    {
        Core = 1, MemoryV2 = 2, FanPercent = 4, FanV2 = 8, MemoryTemp = 16, ExtraTemps = 32, FanRpm = 64,
        ResetProbe = 128, ClearTemps = 256, Resumed = 512
    }

    /// <summary>Raw driver results of one read. Return codes are kept, so the reader judges them as it always did.</summary>
    internal sealed class NvidiaReading
    {
        /// <summary>Not asked for, or the driver has no such function.</summary>
        internal const int Missing = int.MinValue;

        public int TempRc = Missing, PstateRc = Missing, PowerRc = Missing, UtilRc = Missing, ClockRc = Missing, MemClockRc = Missing,
            FanV2Rc = Missing, FanRc = Missing, MemoryV2Rc = Missing, MemoryRc = Missing, MemTempRc = Missing, MemTempFieldRc = Missing;
        public uint Temp, Pstate, PowerMw, Util, Clock, MemClock, FanPercent, MemTemp;
        public ulong MemTotal, MemUsed, MemFree, MemReserved;
        public bool HasCore, HasHotSpot, HasVram, FanKnown, HasRpm, HasPercent;
        public float CoreC, HotSpotC, VramC;
        public int Rpm, Percent;

        internal void Write(BinaryWriter w)
        {
            foreach (int rc in new[] { TempRc, PstateRc, PowerRc, UtilRc, ClockRc, MemClockRc, FanV2Rc, FanRc, MemoryV2Rc, MemoryRc, MemTempRc, MemTempFieldRc }) w.Write(rc);
            foreach (uint v in new[] { Temp, Pstate, PowerMw, Util, Clock, MemClock, FanPercent, MemTemp }) w.Write(v);
            foreach (ulong v in new[] { MemTotal, MemUsed, MemFree, MemReserved }) w.Write(v);
            foreach (bool b in new[] { HasCore, HasHotSpot, HasVram, FanKnown, HasRpm, HasPercent }) w.Write(b);
            w.Write(CoreC); w.Write(HotSpotC); w.Write(VramC);
            w.Write(Rpm); w.Write(Percent);
        }

        internal static NvidiaReading Read(BinaryReader r)
        {
            var x = new NvidiaReading();
            x.TempRc = r.ReadInt32(); x.PstateRc = r.ReadInt32(); x.PowerRc = r.ReadInt32(); x.UtilRc = r.ReadInt32();
            x.ClockRc = r.ReadInt32(); x.MemClockRc = r.ReadInt32(); x.FanV2Rc = r.ReadInt32(); x.FanRc = r.ReadInt32();
            x.MemoryV2Rc = r.ReadInt32(); x.MemoryRc = r.ReadInt32(); x.MemTempRc = r.ReadInt32(); x.MemTempFieldRc = r.ReadInt32();
            x.Temp = r.ReadUInt32(); x.Pstate = r.ReadUInt32(); x.PowerMw = r.ReadUInt32(); x.Util = r.ReadUInt32();
            x.Clock = r.ReadUInt32(); x.MemClock = r.ReadUInt32(); x.FanPercent = r.ReadUInt32(); x.MemTemp = r.ReadUInt32();
            x.MemTotal = r.ReadUInt64(); x.MemUsed = r.ReadUInt64(); x.MemFree = r.ReadUInt64(); x.MemReserved = r.ReadUInt64();
            x.HasCore = r.ReadBoolean(); x.HasHotSpot = r.ReadBoolean(); x.HasVram = r.ReadBoolean();
            x.FanKnown = r.ReadBoolean(); x.HasRpm = r.ReadBoolean(); x.HasPercent = r.ReadBoolean();
            x.CoreC = r.ReadSingle(); x.HotSpotC = r.ReadSingle(); x.VramC = r.ReadSingle();
            x.Rpm = r.ReadInt32(); x.Percent = r.ReadInt32();
            return Finite(x.CoreC) && Finite(x.HotSpotC) && Finite(x.VramC) ? x : null;
        }

        private static bool Finite(float f) { return !float.IsNaN(f) && !float.IsInfinity(f); }
    }

    internal enum NvidiaFrameKind : byte { Ask = 1, Hello = 2, Reading = 3 }

    /// <summary>One fixed-size message. Every answer names the session and the request it belongs to.</summary>
    internal sealed class NvidiaFrame
    {
        internal const int Size = 256;
        private const uint Magic = 0x31564E56; // "VNV1"
        private const int MaxNameBytes = 96;

        public NvidiaFrameKind Kind;
        public uint Session, Seq;
        public NvidiaAsk Ask;
        public int OpenRc, Bus = -1;   // Hello
        public string Name = "";       // Hello
        public NvidiaReading Reading;

        internal byte[] Encode()
        {
            var buf = new byte[Size];
            using (var ms = new MemoryStream(buf, 0, Size - 4))
            using (var w = new BinaryWriter(ms))
            {
                w.Write(Magic); w.Write((byte)Kind); w.Write(Session); w.Write(Seq);
                if (Kind == NvidiaFrameKind.Ask) w.Write((uint)Ask);
                else if (Kind == NvidiaFrameKind.Hello)
                {
                    byte[] name = Encoding.UTF8.GetBytes(Name ?? "");
                    if (name.Length > MaxNameBytes) name = new byte[0];
                    w.Write(OpenRc); w.Write(Bus); w.Write((byte)name.Length); w.Write(name);
                }
                else Reading.Write(w);
            }
            BitConverter.GetBytes(Sum(buf)).CopyTo(buf, Size - 4);
            return buf;
        }

        /// <summary>null for anything that is not a complete, unchanged message of this version.</summary>
        internal static NvidiaFrame Decode(byte[] buf)
        {
            if (buf == null || buf.Length != Size || BitConverter.ToUInt32(buf, Size - 4) != Sum(buf)) return null;
            using (var r = new BinaryReader(new MemoryStream(buf, 0, Size - 4)))
            {
                if (r.ReadUInt32() != Magic) return null;
                var f = new NvidiaFrame { Kind = (NvidiaFrameKind)r.ReadByte(), Session = r.ReadUInt32(), Seq = r.ReadUInt32() };
                switch (f.Kind)
                {
                    case NvidiaFrameKind.Ask:
                        f.Ask = (NvidiaAsk)r.ReadUInt32();
                        return f;
                    case NvidiaFrameKind.Hello:
                        f.OpenRc = r.ReadInt32(); f.Bus = r.ReadInt32();
                        int len = r.ReadByte();
                        if (len > MaxNameBytes) return null;
                        f.Name = Encoding.UTF8.GetString(r.ReadBytes(len));
                        return f;
                    case NvidiaFrameKind.Reading:
                        f.Reading = NvidiaReading.Read(r);
                        return f.Reading != null ? f : null;
                    default:
                        return null;
                }
            }
        }

        private static uint Sum(byte[] buf) // FNV-1a
        {
            uint h = 2166136261;
            for (int i = 0; i < Size - 4; i++) h = unchecked((h ^ buf[i]) * 16777619);
            return h;
        }

        /// <summary>.NET opens the input of a child process with a byte order mark when the system code page is UTF-8.</summary>
        internal static bool ReadFirst(Stream s, byte[] buf)
        {
            if (!ReadExactly(s, buf)) return false;
            if (buf[0] != 0xEF || buf[1] != 0xBB || buf[2] != 0xBF) return true;
            var rest = new byte[3];
            if (!ReadExactly(s, rest)) return false;
            Buffer.BlockCopy(buf, 3, buf, 0, buf.Length - 3);
            rest.CopyTo(buf, buf.Length - 3);
            return true;
        }

        /// <summary>false at the end of the stream.</summary>
        internal static bool ReadExactly(Stream s, byte[] buf)
        {
            for (int got = 0; got < buf.Length;)
            {
                int n = s.Read(buf, got, buf.Length - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }
    }

    /// <summary>The driver calls of the helper. Checks replace it.</summary>
    internal interface INvidiaDriver
    {
        /// <summary>0 when a device is open, NvidiaReading.Missing without nvml.dll, otherwise the NVML error.</summary>
        int Open(out string name, out int bus);
        NvidiaReading Read(NvidiaAsk ask);
    }

    // Stopwatch and Process would load System.dll into the helper: 3 MB of the 30 it may use, and NVML alone takes 20.
    internal static class HelperClock
    {
        [DllImport("kernel32.dll")]
        private static extern bool QueryPerformanceCounter(out long ticks);
        [DllImport("kernel32.dll")]
        private static extern bool QueryPerformanceFrequency(out long perSecond);

        internal static readonly long Frequency = ReadFrequency();
        private static long ReadFrequency() { long f; QueryPerformanceFrequency(out f); return f; }
        internal static long GetTimestamp() { long t; QueryPerformanceCounter(out t); return t; }
    }

    /// <summary>Helper side. Uses mscorlib only, see HelperClock.</summary>
    internal static class NvidiaHelperServer
    {
        internal const string Arg = "--nvidia-helper";

        [DllImport("kernel32.dll")]
        private static extern uint SetErrorMode(uint mode);
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);
        [DllImport("kernel32.dll")]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")]
        private static extern bool GetProcessTimes(IntPtr process, out long created, out long ended, out long kernel, out long user);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder path, ref int size);
        [DllImport("kernel32.dll")]
        private static extern bool RegisterWaitForSingleObject(out IntPtr wait, IntPtr handle, IntPtr callback, IntPtr context, uint ms, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        /// <summary>Called first in Main: no mutex, no settings, no update state, no window.</summary>
        internal static bool TryRun(string[] args)
        {
            if (args == null || Array.IndexOf(args, Arg) < 0) return false;
            Run(args, new NvidiaDriver());
            return true;
        }

        internal static void Run(string[] args, INvidiaDriver driver)
        {
            SetErrorMode(0x8003); // no error dialogs
            uint session;
            IntPtr parent = FindParent(args);
            if (!uint.TryParse(Value(args, Arg), NumberStyles.None, CultureInfo.InvariantCulture, out session) || parent == IntPtr.Zero) End(3);

            // The pipe closes with the parent, but a call that hangs in the driver never gets to read that.
            // Windows itself makes the call TerminateProcess(this process, 0) then: context first, "timed out" = 0 second.
            IntPtr wait;
            if (!RegisterWaitForSingleObject(out wait, parent, GetProcAddress(GetModuleHandle("kernel32.dll"), "TerminateProcess"), GetCurrentProcess(), uint.MaxValue, 8 /* once */)) End(3);
            Serve(driver, session, Console.OpenStandardInput(), Console.OpenStandardOutput());
            End(0);
        }

        // A fault in the NVIDIA DLL ends this process at once, without an error report that would keep the driver
        // files open while Windows is replacing them.
        [HandleProcessCorruptedStateExceptions, SecurityCritical]
        private static void Serve(INvidiaDriver driver, uint session, Stream input, Stream output)
        {
            try
            {
                var hello = new NvidiaFrame { Kind = NvidiaFrameKind.Hello, Session = session };
                hello.OpenRc = driver.Open(out hello.Name, out hello.Bus);
                output.Write(hello.Encode(), 0, NvidiaFrame.Size);
                output.Flush();
                var buf = new byte[NvidiaFrame.Size];
                for (bool more = NvidiaFrame.ReadFirst(input, buf); more; more = NvidiaFrame.ReadExactly(input, buf))
                {
                    NvidiaFrame ask = NvidiaFrame.Decode(buf);
                    if (ask == null || ask.Kind != NvidiaFrameKind.Ask || ask.Session != session) End(4);
                    var answer = new NvidiaFrame { Kind = NvidiaFrameKind.Reading, Session = session, Seq = ask.Seq, Reading = driver.Read(ask.Ask) };
                    output.Write(answer.Encode(), 0, NvidiaFrame.Size);
                    output.Flush();
                }
            }
            catch (AccessViolationException) { End(0xC0000005); }
            catch (IOException) { End(0); } // the parent is gone
            catch { End(5); }
        }

        /// <summary>Ends without DLL detach code: that code would call into a driver that may be going away.</summary>
        internal static void End(uint exitCode)
        {
            TerminateProcess(GetCurrentProcess(), exitCode);
            Thread.Sleep(Timeout.Infinite);
        }

        // Only the program that started us, running the same EXE.
        private static IntPtr FindParent(string[] args)
        {
            int pid;
            long start, created, ended, kernel, user;
            if (!int.TryParse(Value(args, "--parent"), NumberStyles.None, CultureInfo.InvariantCulture, out pid) ||
                !long.TryParse(Value(args, "--parent-start"), NumberStyles.None, CultureInfo.InvariantCulture, out start)) return IntPtr.Zero;
            IntPtr p = OpenProcess(0x00101000 /* SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (p == IntPtr.Zero || !GetProcessTimes(p, out created, out ended, out kernel, out user) || created != start) return IntPtr.Zero;
            string path = ImagePath(p);
            return path != null && string.Equals(path, ImagePath(GetCurrentProcess()), StringComparison.OrdinalIgnoreCase) ? p : IntPtr.Zero;
        }

        private static string ImagePath(IntPtr process)
        {
            foreach (int length in new[] { 1024, 32768 }) // the long one costs memory for the life of the helper
            {
                var path = new StringBuilder(length);
                int size = length;
                if (QueryFullProcessImageNameW(process, 0, path, ref size)) return path.ToString();
            }
            return null;
        }

        private static string Value(string[] args, string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
    }

    /// <summary>When the helper may start again. Pure state, no process access.</summary>
    internal sealed class NvidiaRestartPolicy
    {
        internal const int MaxRestarts = 3, WindowSeconds = 600, HealthySeconds = 60;
        private static readonly int[] DelaySeconds = { 1, 5, 30 };
        private readonly List<long> _restarts = new List<long>();
        private readonly long _hz;
        private bool _started;
        private int _failures;
        private long _endedAt;

        public NvidiaRestartPolicy(long frequency) { _hz = frequency; }

        /// <summary>The first start and three more failed in a row.</summary>
        public bool GaveUp { get { return _failures > MaxRestarts; } }

        /// <summary>Earliest time of the next start. After giving up only one try per window is left.</summary>
        public long NextStart(long now)
        {
            if (!_started) return now;
            if (GaveUp) return _endedAt + WindowSeconds * _hz;
            // An ordinary end (the adapter went away) waits as long as the first failure.
            long at = _endedAt + DelaySeconds[Math.Max(0, Math.Min(_failures, DelaySeconds.Length) - 1)] * _hz;
            // Every start after the first one counts, whatever asked for it.
            _restarts.RemoveAll(t => now - t >= WindowSeconds * _hz);
            if (_restarts.Count >= MaxRestarts) at = Math.Max(at, _restarts[_restarts.Count - MaxRestarts] + WindowSeconds * _hz);
            return at;
        }

        public void OnStart(long now) { if (_started) _restarts.Add(now); _started = true; }
        public void OnEnd(long now, bool failure) { _endedAt = now; if (failure) _failures++; }
        public void OnHealthy() { _failures = 0; }
        /// <summary>The adapter came back or Windows resumed: worth another try, within the same window.</summary>
        public void OnSignal() { if (GaveUp) _failures = 1; }
    }

    internal enum NvidiaHelperState { Idle, Starting, Ready, Ending }

    /// <summary>
    /// Vitals side. Owns at most one helper process. Every public method returns at once; starting, writing, timeouts and
    /// ending run on a thread of its own, reading on one thread per session.
    /// </summary>
    internal sealed class NvidiaHelperClient : IDisposable
    {
        // Old values leave the screen within 1 s of an unanswered request; a call this long is not coming back.
        internal const int WithdrawMs = 500, HangMs = 3000, OpenMs = 10000, ExitMs = 1000;

        private sealed class Session
        {
            public uint Id;
            public Process Process;
            public Stream Input, Output;
        }

        private readonly object _gate = new object(); // Never held during process or pipe calls.
        private readonly Func<uint, ProcessStartInfo> _startInfo;
        private readonly NvidiaRestartPolicy _policy = new NvidiaRestartPolicy(Stopwatch.Frequency);
        private readonly AutoResetEvent _work = new AutoResetEvent(false);
        private readonly Thread _thread;
        private readonly IntPtr _job;
        private Session _session;
        private NvidiaHelperState _state;
        private bool _startWanted, _stop;
        private string _endReason;
        private NvidiaFrame _hello, _reply;
        private uint _sessionSeq, _seq, _waitingFor, _ignoreUpTo;
        private byte[] _outgoing;
        private long _askedAt, _replyAskedAt, _attentionAfter, _waitedMs, _healthySince;
        private bool _withdrawn;
        private string _loss;
        private int _starts, _staleReplies;

        /// <summary>Set when the sensor thread should look before its next poll: a loss, or an answer that missed its poll.</summary>
        internal readonly AutoResetEvent Attention = new AutoResetEvent(false);

        public NvidiaHelperClient(Func<uint, ProcessStartInfo> startInfo)
        {
            _startInfo = startInfo ?? DefaultStartInfo;
            _job = CreateKillOnCloseJob();
            _thread = new Thread(Supervise, 256 * 1024) { IsBackground = true, Name = "Vitals_NvidiaHelper" };
            _thread.Start();
        }

        internal static ProcessStartInfo DefaultStartInfo(uint session)
        {
            using (Process self = Process.GetCurrentProcess())
                return new ProcessStartInfo(self.MainModule.FileName, NvidiaHelperServer.Arg + " " + session.ToString(CultureInfo.InvariantCulture) + ParentArgs(self))
                { WorkingDirectory = Environment.SystemDirectory };
        }

        internal static string ParentArgs(Process self)
        {
            return " --parent " + self.Id.ToString(CultureInfo.InvariantCulture) +
                " --parent-start " + self.StartTime.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture);
        }

        public NvidiaHelperState State { get { lock (_gate) return _state; } }
        public bool GaveUp { get { lock (_gate) return _policy.GaveUp; } }
        internal int Starts { get { lock (_gate) return _starts; } }
        internal int StaleReplies { get { lock (_gate) return _staleReplies; } }
        internal int ProcessId { get { lock (_gate) return _session != null && _session.Process != null ? _session.Process.Id : 0; } }

        /// <summary>Starts a helper if none exists and the limits allow one now.</summary>
        public void TryStart()
        {
            lock (_gate)
            {
                long now = Stopwatch.GetTimestamp();
                if (_stop || _state != NvidiaHelperState.Idle || _startWanted || now < _policy.NextStart(now)) return;
                // Counts as starting from here on: a second request must not start a second process.
                _startWanted = true;
                _state = NvidiaHelperState.Starting;
                _waitedMs = 0;
            }
            _work.Set();
        }

        /// <summary>The first message of the current session, once.</summary>
        public NvidiaFrame TakeHello()
        {
            lock (_gate) { NvidiaFrame h = _hello; _hello = null; return h; }
        }

        /// <summary>Asks for one reading; false while another request is open. attentionAfterMs 0: never signal the answer.</summary>
        public bool TryAsk(NvidiaAsk ask, int attentionAfterMs)
        {
            lock (_gate)
            {
                if (_state != NvidiaHelperState.Ready || _hello != null || _waitingFor != 0) return false;
                _reply = null; // nobody took it in time
                _waitingFor = ++_seq;
                _askedAt = Stopwatch.GetTimestamp();
                _attentionAfter = attentionAfterMs > 0 ? _askedAt + attentionAfterMs * Stopwatch.Frequency / 1000 : long.MaxValue;
                _waitedMs = 0;
                _withdrawn = false;
                _outgoing = new NvidiaFrame { Kind = NvidiaFrameKind.Ask, Session = _session.Id, Seq = _seq, Ask = ask }.Encode();
            }
            _work.Set();
            return true;
        }

        /// <summary>The newest answer, once. It counts as read when it was asked for: that is never too late a time.</summary>
        public NvidiaReading TakeReply(out long askedAt)
        {
            lock (_gate) { NvidiaFrame r = _reply; _reply = null; askedAt = _replyAskedAt; return r != null ? r.Reading : null; }
        }

        /// <summary>Answers to requests sent so far describe a GPU state that is over (it fell asleep).</summary>
        public void DiscardPending()
        {
            lock (_gate) { _reply = null; _ignoreUpTo = _seq; }
        }

        /// <summary>Why the shown values are no longer backed by the helper, once per loss; null otherwise.</summary>
        public string TakeLoss()
        {
            lock (_gate) { string l = _loss; _loss = null; return l; }
        }

        /// <summary>Ends the session. No answer of it is used after this returns.</summary>
        public void Drop(string reason, bool failure)
        {
            lock (_gate)
            {
                if (_startWanted) { _startWanted = false; _state = NvidiaHelperState.Idle; } // not started yet
                else EndLocked(_session, reason, failure);
            }
            _work.Set();
        }

        public void OnSignal() { lock (_gate) _policy.OnSignal(); }

        private void EndLocked(Session s, string reason, bool failure)
        {
            if (s == null || s != _session || _state == NvidiaHelperState.Ending) return;
            _state = NvidiaHelperState.Ending;
            _endReason = reason;
            _hello = _reply = null;
            _outgoing = null;
            _waitingFor = 0;
            _loss = reason;
            _policy.OnEnd(Stopwatch.GetTimestamp(), failure);
            Attention.Set();
        }

        private void Supervise()
        {
            long last = Stopwatch.GetTimestamp();
            while (true)
            {
                int wait;
                lock (_gate)
                    wait = _startWanted || _stop || _outgoing != null ? 0
                        : _state == NvidiaHelperState.Ending ? 50
                        : _state == NvidiaHelperState.Starting ? 250
                        : _waitingFor != 0 ? (int)Math.Min(500, Math.Max(10, (_withdrawn ? HangMs : WithdrawMs) - _waitedMs)) : Timeout.Infinite;
                if (wait != 0) _work.WaitOne(wait);

                long now = Stopwatch.GetTimestamp();
                // A suspended computer must not look like a hanging driver call.
                long passed = Math.Min((now - last) * 1000 / Stopwatch.Frequency, 1000);
                last = now;

                Session s;
                NvidiaHelperState state;
                byte[] send;
                bool start;
                lock (_gate)
                {
                    if (_stop) return; // Dispose ends the process
                    start = _startWanted; _startWanted = false;
                    if (start)
                    {
                        _session = new Session { Id = ++_sessionSeq };
                        _waitedMs = 0; _healthySince = 0; _ignoreUpTo = 0; _seq = 0;
                        _hello = _reply = null; _starts++;
                        _policy.OnStart(now);
                    }
                    s = _session;
                    if (!start && (_state == NvidiaHelperState.Starting || _waitingFor != 0))
                    {
                        // Time counts from the request, not from the last wake-up of this thread.
                        long since = _waitingFor != 0 ? (now - _askedAt) * 1000 / Stopwatch.Frequency : long.MaxValue;
                        _waitedMs = Math.Min(_waitedMs + passed, since);
                        if (_state == NvidiaHelperState.Starting) { if (_waitedMs >= OpenMs) EndLocked(s, "open-timeout", true); }
                        else if (_waitedMs >= HangMs) EndLocked(s, "hang", true);
                        else if (_waitedMs >= WithdrawMs && !_withdrawn) { _withdrawn = true; _loss = "no-answer"; Attention.Set(); }
                    }
                    state = _state;
                    send = _outgoing; _outgoing = null;
                }

                if (start) Start(s);
                else if (state == NvidiaHelperState.Ending) FinishEnd(s);
                else if (send != null)
                {
                    // One request at a time and a pipe that holds many: this cannot block on a helper that hangs.
                    try { s.Input.Write(send, 0, send.Length); s.Input.Flush(); }
                    catch { lock (_gate) EndLocked(s, "pipe", true); _work.Set(); }
                }
            }
        }

        private void Start(Session s)
        {
            try
            {
                ProcessStartInfo psi = _startInfo(s.Id);
                try
                {
                    psi.EnvironmentVariables["COMPlus_gcConcurrent"] = "0"; // a small heap and no GC thread; it holds about 1 MB
                    psi.EnvironmentVariables["COMPlus_GCHeapHardLimit"] = "1000000"; // hexadecimal: 16 MB
                }
                catch (ArgumentException) { psi = _startInfo(s.Id); } // both "Path" and "PATH" exist: go without, untouched
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                psi.RedirectStandardInput = psi.RedirectStandardOutput = true;
                Process p = Process.Start(psi);
                if (_job != IntPtr.Zero) AssignProcessToJobObject(_job, p.Handle); // refused before Windows 8 inside another job
                s.Input = p.StandardInput.BaseStream; s.Output = p.StandardOutput.BaseStream;
                bool stopped;
                lock (_gate) { s.Process = p; stopped = _stop; }
                if (stopped) { EndProcess(s, 0); return; } // Dispose ran while the process was being created
                new Thread(() => ReadAnswers(s), 128 * 1024) { IsBackground = true, Name = "Vitals_NvidiaAnswers" }.Start();
                AppSettings.LogEvent("GPU.Helper", "started session=" + s.Id);
            }
            catch (Exception ex)
            {
                AppSettings.LogEvent("GPU.Helper", "start failed " + ex.GetType().Name);
                lock (_gate) EndLocked(s, "start", true);
                _work.Set();
            }
        }

        // The next helper starts only after this one is really gone: two must never hold the driver.
        private void FinishEnd(Session s)
        {
            string code = "-";
            if (s.Process != null)
            {
                try
                {
                    if (!s.Process.HasExited) { try { s.Process.Kill(); } catch { } }
                    if (!s.Process.WaitForExit(20)) return;
                    code = "0x" + s.Process.ExitCode.ToString("X8", CultureInfo.InvariantCulture);
                }
                catch { return; }
                Close(s);
            }
            string reason;
            bool gaveUp;
            lock (_gate)
            {
                if (_session != s) return;
                _session = null; _state = NvidiaHelperState.Idle;
                reason = _endReason; gaveUp = _policy.GaveUp;
            }
            AppSettings.LogEvent("GPU.Helper", "ended session=" + s.Id + " reason=" + reason + " exit=" + code + (gaveUp ? " gave-up" : ""));
            Attention.Set();
        }

        private void ReadAnswers(Session s)
        {
            var buf = new byte[NvidiaFrame.Size];
            string end = "exit";
            try
            {
                while (NvidiaFrame.ReadExactly(s.Output, buf))
                {
                    NvidiaFrame f = NvidiaFrame.Decode(buf);
                    long now = Stopwatch.GetTimestamp();
                    lock (_gate)
                    {
                        if (_session != s || _state == NvidiaHelperState.Ending) return;
                        if (f == null || f.Session != s.Id) { end = "bad-answer"; break; }
                        if (f.Kind == NvidiaFrameKind.Hello)
                        {
                            if (_state != NvidiaHelperState.Starting) { end = "bad-answer"; break; }
                            _state = NvidiaHelperState.Ready;
                            _hello = f;
                            _waitedMs = 0;
                            Attention.Set();
                            continue;
                        }
                        if (f.Kind != NvidiaFrameKind.Reading || _state != NvidiaHelperState.Ready || f.Seq == 0 || f.Seq > _seq) { end = "bad-answer"; break; }
                        if (f.Seq != _waitingFor) { _staleReplies++; continue; } // a repeated or earlier answer
                        _waitingFor = 0;
                        if (f.Seq <= _ignoreUpTo) continue;
                        _reply = f;
                        _replyAskedAt = _askedAt;
                        if (_healthySince == 0) _healthySince = now;
                        else if (now - _healthySince >= NvidiaRestartPolicy.HealthySeconds * Stopwatch.Frequency) _policy.OnHealthy();
                        if (now >= _attentionAfter || _withdrawn) Attention.Set();
                    }
                }
            }
            catch { }
            lock (_gate) EndLocked(s, end, true);
            _work.Set();
        }

        private static void Close(Session s)
        {
            try { s.Input.Dispose(); } catch { }
            try { s.Output.Dispose(); } catch { }
            try { s.Process.Dispose(); } catch { }
        }

        private static void EndProcess(Session s, int waitMs)
        {
            if (s == null || s.Process == null) return;
            try { s.Input.Dispose(); } catch { } // the helper ends itself when the pipe closes
            try
            {
                if (!s.Process.WaitForExit(waitMs)) { s.Process.Kill(); s.Process.WaitForExit(ExitMs); }
            }
            catch { }
        }

        /// <summary>The helper runs from our EXE: it has to be gone before an update may replace the file.</summary>
        public void Dispose()
        {
            Session s;
            lock (_gate)
            {
                if (_stop) return;
                _stop = true;
                s = _session;
                _hello = _reply = null;
            }
            _work.Set();
            EndProcess(s, ExitMs);
            bool joined = false;
            try { joined = _thread.Join(ExitMs); } catch { }
            // Ends whatever is still in it. A thread still creating a process may be about to use the handle.
            if (joined && _job != IntPtr.Zero) CloseHandle(_job);
        }

        #region Job object: Windows ends the helper when Vitals ends in any way

        [StructLayout(LayoutKind.Sequential)]
        private struct JobLimits
        {
            public long PerProcessTime, PerJobTime;
            public uint LimitFlags;
            public UIntPtr MinWorkingSet, MaxWorkingSet;
            public uint ActiveProcesses;
            public UIntPtr Affinity;
            public uint Priority, Scheduling;
            public ulong Io0, Io1, Io2, Io3, Io4, Io5;
            public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr security, string name);
        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JobLimits info, int size);
        [DllImport("kernel32.dll")]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        private static IntPtr CreateKillOnCloseJob()
        {
            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return job;
            var limits = new JobLimits { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (SetInformationJobObject(job, 9 /* extended limits */, ref limits, Marshal.SizeOf(typeof(JobLimits)))) return job;
            CloseHandle(job);
            return IntPtr.Zero;
        }

        #endregion
    }

    /// <summary>The real driver calls, in the order the sensor engine makes them.</summary>
    internal sealed class NvidiaDriver : INvidiaDriver
    {
        private IntPtr _device;
        private string _name = "GPU";
        private NvApiFanReader _nvApi;
        private readonly NativeSensorEngine.NvmlFieldValue[] _field = new NativeSensorEngine.NvmlFieldValue[1];

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibrary(string path);

        public int Open(out string name, out int bus)
        {
            name = "";
            bus = -1;
            int rc;
            try
            {
                try { rc = NativeSensorEngine.nvmlInit_v2(); }
                catch (DllNotFoundException)
                {
                    LoadLibrary(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvml.dll"));
                    rc = NativeSensorEngine.nvmlInit_v2();
                }
            }
            catch (DllNotFoundException) { return NvidiaReading.Missing; }
            catch (EntryPointNotFoundException) { return NvidiaReading.Missing; }
            if (rc != 0) return rc;

            for (uint i = 0; i < 4 && _device == IntPtr.Zero; i++)
            {
                IntPtr device;
                rc = NativeSensorEngine.nvmlDeviceGetHandleByIndex_v2(i, out device);
                if (rc == 0) _device = device;
            }
            if (_device == IntPtr.Zero) return rc != 0 ? rc : 6; // NVML_ERROR_NOT_FOUND
            var text = new byte[96];
            if (NativeSensorEngine.nvmlDeviceGetName(_device, text, (uint)text.Length) == 0)
            {
                int len = Array.IndexOf<byte>(text, 0);
                string n = Encoding.ASCII.GetString(text, 0, len < 0 ? text.Length : len).Trim();
                if (n.Length > 0) _name = n.Replace("NVIDIA ", "");
            }
            try
            {
                NativeSensorEngine.NvmlPciInfo pci;
                if (NativeSensorEngine.nvmlDeviceGetPciInfo_v3(_device, out pci) == 0) bus = (int)pci.bus;
            }
            catch (EntryPointNotFoundException) { }
            _nvApi = new NvApiFanReader(bus);
            name = _name;
            return 0;
        }

        private static int Call(Func<int> f)
        {
            try { return f(); } catch (EntryPointNotFoundException) { return NvidiaReading.Missing; }
        }

        public NvidiaReading Read(NvidiaAsk ask)
        {
            var r = new NvidiaReading();
            if ((ask & NvidiaAsk.Resumed) != 0) _nvApi.ResetOnResume();
            if ((ask & NvidiaAsk.ResetProbe) != 0) _nvApi.ResetThermalProbe();
            if ((ask & NvidiaAsk.ClearTemps) != 0) _nvApi.ClearCachedTemps();

            // Avoid additional clock and power probes when the dGPU may be asleep.
            r.TempRc = NativeSensorEngine.nvmlDeviceGetTemperature(_device, 0, out r.Temp);
            if (r.TempRc != 0 || r.Temp < 5u || r.Temp > 130u) return r;
            r.PstateRc = Call(() => NativeSensorEngine.nvmlDeviceGetPowerState(_device, out r.Pstate));
            if (r.PstateRc != 0 && r.PstateRc != 3 && r.PstateRc != NvidiaReading.Missing) return r;

            r.PowerRc = NativeSensorEngine.nvmlDeviceGetPowerUsage(_device, out r.PowerMw);
            if ((ask & NvidiaAsk.Core) != 0) r.HasCore = _nvApi.TryReadCoreTemp(_name, out r.CoreC);
            NativeSensorEngine.NvmlUtilization util;
            r.UtilRc = NativeSensorEngine.nvmlDeviceGetUtilizationRates(_device, out util);
            r.Util = util.gpu;
            r.ClockRc = NativeSensorEngine.nvmlDeviceGetClockInfo(_device, 0, out r.Clock);
            r.MemClockRc = NativeSensorEngine.nvmlDeviceGetClockInfo(_device, 2, out r.MemClock);

            if ((ask & NvidiaAsk.FanPercent) != 0)
            {
                if ((ask & NvidiaAsk.FanV2) != 0) r.FanV2Rc = Call(() => NativeSensorEngine.nvmlDeviceGetFanSpeed_v2(_device, 0, out r.FanPercent));
                if (r.FanV2Rc != 0 || r.FanPercent > 100) r.FanRc = Call(() => NativeSensorEngine.nvmlDeviceGetFanSpeed(_device, out r.FanPercent));
            }

            if ((ask & NvidiaAsk.MemoryV2) != 0)
            {
                var m2 = new NativeSensorEngine.NvmlMemoryV2 { version = NativeSensorEngine.NvmlMemoryV2Version };
                r.MemoryV2Rc = Call(() => NativeSensorEngine.nvmlDeviceGetMemoryInfo_v2(_device, ref m2));
                r.MemTotal = m2.total; r.MemUsed = m2.used; r.MemFree = m2.free; r.MemReserved = m2.reserved;
            }
            if (r.MemoryV2Rc != 0)
            {
                NativeSensorEngine.NvmlMemory m;
                r.MemoryRc = NativeSensorEngine.nvmlDeviceGetMemoryInfo(_device, out m);
                r.MemTotal = m.total; r.MemUsed = m.used; r.MemFree = m.free;
            }

            if ((ask & NvidiaAsk.MemoryTemp) != 0)
            {
                _field[0] = new NativeSensorEngine.NvmlFieldValue { fieldId = NativeSensorEngine.NVML_FI_DEV_MEMORY_TEMP };
                r.MemTempRc = Call(() => NativeSensorEngine.nvmlDeviceGetFieldValues(_device, 1, _field));
                r.MemTempFieldRc = _field[0].nvmlReturn;
                r.MemTemp = (uint)_field[0].value;
            }
            if ((ask & NvidiaAsk.ExtraTemps) != 0)
                _nvApi.TryReadExtraTemps(_name, out r.HasHotSpot, out r.HotSpotC, out r.HasVram, out r.VramC);
            if ((ask & NvidiaAsk.FanRpm) != 0 && _nvApi.IsActive)
                r.FanKnown = _nvApi.TryReadGpuFan(out r.HasRpm, out r.Rpm, out r.HasPercent, out r.Percent);
            return r;
        }
    }
}
