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

        /// <summary>Back to a new one. The helper keeps one object: garbage of every read would pile up to megabytes.</summary>
        internal void Reset()
        {
            TempRc = PstateRc = PowerRc = UtilRc = ClockRc = MemClockRc = FanV2Rc = FanRc = MemoryV2Rc = MemoryRc = MemTempRc = MemTempFieldRc = Missing;
            Temp = Pstate = PowerMw = Util = Clock = MemClock = FanPercent = MemTemp = 0;
            MemTotal = MemUsed = MemFree = MemReserved = 0;
            HasCore = HasHotSpot = HasVram = FanKnown = HasRpm = HasPercent = false;
            CoreC = HotSpotC = VramC = 0f;
            Rpm = Percent = 0;
        }

        // The same list for both directions. False when a number is none.
        internal bool Transfer(ref NvidiaBytes b)
        {
            b.Int(ref TempRc); b.Int(ref PstateRc); b.Int(ref PowerRc); b.Int(ref UtilRc); b.Int(ref ClockRc); b.Int(ref MemClockRc);
            b.Int(ref FanV2Rc); b.Int(ref FanRc); b.Int(ref MemoryV2Rc); b.Int(ref MemoryRc); b.Int(ref MemTempRc); b.Int(ref MemTempFieldRc);
            b.UInt(ref Temp); b.UInt(ref Pstate); b.UInt(ref PowerMw); b.UInt(ref Util); b.UInt(ref Clock); b.UInt(ref MemClock);
            b.UInt(ref FanPercent); b.UInt(ref MemTemp);
            b.ULong(ref MemTotal); b.ULong(ref MemUsed); b.ULong(ref MemFree); b.ULong(ref MemReserved);
            b.Bool(ref HasCore); b.Bool(ref HasHotSpot); b.Bool(ref HasVram); b.Bool(ref FanKnown); b.Bool(ref HasRpm); b.Bool(ref HasPercent);
            b.Float(ref CoreC); b.Float(ref HotSpotC); b.Float(ref VramC);
            b.Int(ref Rpm); b.Int(ref Percent);
            return Finite(CoreC) && Finite(HotSpotC) && Finite(VramC);
        }
        private static bool Finite(float f) { return !float.IsNaN(f) && !float.IsInfinity(f); }
    }

    /// <summary>Reads or writes fields of a message in place, little endian, without allocating.</summary>
    internal struct NvidiaBytes
    {
        [StructLayout(LayoutKind.Explicit)]
        private struct FloatBits { [FieldOffset(0)] public float F; [FieldOffset(0)] public uint U; }

        private readonly byte[] _buf;
        private readonly bool _write;
        internal int At;
        internal NvidiaBytes(byte[] buf, bool write) { _buf = buf; _write = write; At = 0; }

        internal void Byte(ref byte v) { if (_write) _buf[At] = v; else v = _buf[At]; At++; }
        internal void UInt(ref uint v)
        {
            if (!_write) v = 0;
            for (int i = 0; i < 32; i += 8, At++) if (_write) _buf[At] = (byte)(v >> i); else v |= (uint)_buf[At] << i;
        }
        internal void Int(ref int v) { uint u = unchecked((uint)v); UInt(ref u); v = unchecked((int)u); }
        internal void ULong(ref ulong v)
        {
            uint low = unchecked((uint)v), high = (uint)(v >> 32);
            UInt(ref low); UInt(ref high);
            v = (ulong)high << 32 | low;
        }
        internal void Bool(ref bool v) { byte b = v ? (byte)1 : (byte)0; Byte(ref b); v = b != 0; }
        internal void Float(ref float v) { var x = new FloatBits { F = v }; UInt(ref x.U); v = x.F; }
    }
    internal enum NvidiaFrameKind : byte { Ask = 1, Hello = 2, Reading = 3, Ping = 4, Pong = 5 }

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

        internal byte[] Encode() { var buf = new byte[Size]; EncodeTo(buf); return buf; }

        internal void EncodeTo(byte[] buf)
        {
            Array.Clear(buf, 0, Size);
            var b = new NvidiaBytes(buf, true);
            Header(ref b);
            if (Kind == NvidiaFrameKind.Ask) { uint ask = (uint)Ask; b.UInt(ref ask); }
            else if (Kind == NvidiaFrameKind.Hello)
            {
                byte[] name = Encoding.UTF8.GetBytes(Name ?? "");
                if (name.Length > MaxNameBytes) name = new byte[0];
                byte length = (byte)name.Length;
                b.Int(ref OpenRc); b.Int(ref Bus); b.Byte(ref length);
                name.CopyTo(buf, b.At);
            }
            else if (Kind == NvidiaFrameKind.Reading) Reading.Transfer(ref b);
            uint sum = Sum(buf);
            b.At = Size - 4;
            b.UInt(ref sum);
        }

        private bool Header(ref NvidiaBytes b)
        {
            uint magic = Magic;
            byte kind = (byte)Kind;
            b.UInt(ref magic); b.Byte(ref kind); b.UInt(ref Session); b.UInt(ref Seq);
            Kind = (NvidiaFrameKind)kind;
            return magic == Magic;
        }

        /// <summary>null for anything that is not a complete, unchanged message of this version.</summary>
        internal static NvidiaFrame Decode(byte[] buf)
        {
            var f = new NvidiaFrame();
            return f.TryDecode(buf) ? f : null;
        }

        internal bool TryDecode(byte[] buf)
        {
            if (buf == null || buf.Length != Size) return false;
            var b = new NvidiaBytes(buf, false) { At = Size - 4 };
            uint sum = 0;
            b.UInt(ref sum);
            b.At = 0;
            if (sum != Sum(buf) || !Header(ref b)) return false;
            switch (Kind)
            {
                case NvidiaFrameKind.Ask:
                    uint ask = 0;
                    b.UInt(ref ask);
                    Ask = (NvidiaAsk)ask;
                    return true;
                case NvidiaFrameKind.Hello:
                    byte length = 0;
                    b.Int(ref OpenRc); b.Int(ref Bus); b.Byte(ref length);
                    if (length > MaxNameBytes) return false;
                    Name = Encoding.UTF8.GetString(buf, b.At, length);
                    return true;
                case NvidiaFrameKind.Reading:
                    Reading = new NvidiaReading();
                    return Reading.Transfer(ref b);
                case NvidiaFrameKind.Ping:
                case NvidiaFrameKind.Pong:
                    return true;
                default:
                    return false;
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
                var answer = new NvidiaFrame { Kind = NvidiaFrameKind.Hello, Session = session };
                answer.OpenRc = driver.Open(out answer.Name, out answer.Bus);
                var buf = new byte[NvidiaFrame.Size];
                answer.EncodeTo(buf);
                output.Write(buf, 0, buf.Length);
                output.Flush();
                var ask = new NvidiaFrame();
                for (bool more = NvidiaFrame.ReadFirst(input, buf); more; more = NvidiaFrame.ReadExactly(input, buf))
                {
                    if (!ask.TryDecode(buf) || ask.Kind != NvidiaFrameKind.Ask && ask.Kind != NvidiaFrameKind.Ping || ask.Session != session) End(4);
                    answer.Kind = NvidiaFrameKind.Pong;
                    answer.Seq = ask.Seq;
                    // A ping is answered here and nowhere else: a call that hangs in the driver keeps this loop from it.
                    if (ask.Kind == NvidiaFrameKind.Ask) { answer.Kind = NvidiaFrameKind.Reading; answer.Reading = driver.Read(ask.Ask); }
                    answer.EncodeTo(buf);
                    output.Write(buf, 0, buf.Length);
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
            // An ordinary end (the adapter went away) waits as long as the first failure.
            long at = _endedAt + (GaveUp ? WindowSeconds : DelaySeconds[Math.Max(0, Math.Min(_failures, DelaySeconds.Length) - 1)]) * _hz;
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
        // Old values leave the screen within 1 s of the moment the helper stops: at most PingMs until the next message
        // to it, and WithdrawMs without an answer. A call that takes HangMs is not coming back.
        internal const int PingMs = 300, WithdrawMs = 500, HangMs = 3000, OpenMs = 10000, ExitMs = 1000;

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
        private uint _sessionSeq, _seq, _waitingFor, _pingSeq, _ignoreUpTo;
        private byte[] _outgoing; // a request nobody has sent yet
        private NvidiaAsk _unsent; // its resets: withdrawn with it, they go with the next one
        private long _askedAt, _replyAskedAt, _attentionAfter, _waitedMs, _healthySince;
        private long _sentAt, _openSince, _heardAt; // last message sent; oldest one without an answer; last answer
        private bool _withdrawn, _watched;
        private string _loss;
        private int _starts, _staleReplies;

        /// <summary>Set when the sensor thread should look before its next poll: a loss, or an answer that missed its poll.</summary>
        internal readonly AutoResetEvent Attention = new AutoResetEvent(false);

        /// <summary>True while the GPU sleeps. Asked on the thread of this class before every ping.</summary>
        internal Func<bool> Asleep;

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
                if (_pingSeq == 0) Opened(_askedAt); // otherwise the silence began with the ping
                ask |= _unsent;
                _unsent = ask & (NvidiaAsk.ResetProbe | NvidiaAsk.ClearTemps | NvidiaAsk.Resumed);
                _outgoing = new NvidiaFrame { Kind = NvidiaFrameKind.Ask, Session = _session.Id, Seq = _seq, Ask = ask }.Encode();
            }
            _work.Set();
            return true;
        }

        private void Opened(long at) { _openSince = at; _waitedMs = 0; _withdrawn = false; }

        /// <summary>
        /// Values of this session are on the screen: from now on a helper that stops is noticed between the requests too.
        /// The ping is answered by the loop that calls the driver, and calls no driver itself. Ends with DiscardPending.
        /// </summary>
        public void Watch()
        {
            lock (_gate)
            {
                if (_watched || _state != NvidiaHelperState.Ready) return;
                _watched = true;
                _sentAt = Stopwatch.GetTimestamp();
            }
            _work.Set();
        }

        /// <summary>The newest answer, once. It counts as read when it was asked for: that is never too late a time.</summary>
        public NvidiaReading TakeReply(out long askedAt)
        {
            lock (_gate) { NvidiaFrame r = _reply; _reply = null; askedAt = _replyAskedAt; return r != null ? r.Reading : null; }
        }

        /// <summary>
        /// Answers to requests sent so far describe a GPU state that is over (it fell asleep). A request still in the queue
        /// is not sent any more: it could wake the GPU, for an answer nobody uses. Neither is a helper started for one.
        /// </summary>
        public void DiscardPending(bool keepWatch)
        {
            lock (_gate) { _reply = null; _ignoreUpTo = _seq; _watched &= keepWatch; WithdrawLocked(); }
        }

        // Only until the supervisor takes it. From then on it counts as sent and stays open until its answer.
        private void WithdrawLocked()
        {
            if (_startWanted) { _startWanted = false; _state = NvidiaHelperState.Idle; } // no try used up: the policy counts at the start
            if (_outgoing == null) return;
            _outgoing = null;
            _waitingFor = 0;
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
                if (_startWanted) WithdrawLocked(); // not started yet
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
            _waitingFor = _pingSeq = 0;
            _watched = false;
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
                        : _waitingFor != 0 || _pingSeq != 0 ? (int)Math.Min(500, Math.Max(10, (_withdrawn ? HangMs : WithdrawMs) - _waitedMs)) : Timeout.Infinite;
                lock (_gate)
                    if (_watched && !_withdrawn && wait != 0)
                    {
                        int due = (int)Math.Max(10, PingMs - SinceMs(_sentAt));
                        if (wait == Timeout.Infinite || wait > due) wait = due; // Infinite is -1
                    }
                if (wait != 0) _work.WaitOne(wait);
                bool ping;
                lock (_gate) ping = PingDue();
                if (ping && Asleep != null && Asleep())
                {
                    // Not one message to a sleeping GPU. The sensor thread clears the values without waiting for its poll.
                    lock (_gate) { _watched = false; WithdrawLocked(); }
                    Attention.Set();
                }

                long now = Stopwatch.GetTimestamp();
                // A suspended computer must not look like a hanging driver call.
                long passed = Math.Min((now - last) * 1000 / Stopwatch.Frequency, 1000);
                last = now;

                Session s;
                NvidiaHelperState state;
                byte[] send;
                bool start;
                string silent = null;
                lock (_gate)
                {
                    if (_stop) return; // Dispose ends the process
                    start = _startWanted; _startWanted = false;
                    if (start)
                    {
                        _session = new Session { Id = ++_sessionSeq };
                        _waitedMs = 0; _healthySince = 0; _ignoreUpTo = 0; _seq = 0;
                        _hello = _reply = null; _starts++;
                        _pingSeq = 0;
                        _policy.OnStart(now);
                    }
                    s = _session;
                    if (!start && (_state == NvidiaHelperState.Starting || _waitingFor != 0 || _pingSeq != 0))
                    {
                        // Time counts from the oldest open message, not from the last wake-up of this thread.
                        long since = _state != NvidiaHelperState.Starting ? (now - _openSince) * 1000 / Stopwatch.Frequency : long.MaxValue;
                        _waitedMs = Math.Min(_waitedMs + passed, since);
                        if (_state == NvidiaHelperState.Starting) { if (_waitedMs >= OpenMs) EndLocked(s, "open-timeout", true); }
                        else if (_waitedMs >= HangMs) EndLocked(s, "hang", true);
                        else if (_waitedMs >= WithdrawMs && !_withdrawn)
                        {
                            _withdrawn = true; _loss = "no-answer"; Attention.Set();
                            _reply = null; // nobody took it, and it is older than the silence
                            // It stopped somewhere between these two moments.
                            silent = "no-answer session=" + s.Id + " last-answer=" + SinceMs(_heardAt) + "ms unanswered=" + SinceMs(_openSince) + "ms";
                        }
                    }
                    state = _state;
                    send = _outgoing; _outgoing = null;
                    if (send != null) { _sentAt = now; _unsent = 0; }
                    if (send == null && ping && PingDue())
                    {
                        _pingSeq = ++_seq;
                        _sentAt = now;
                        Opened(now);
                        send = new NvidiaFrame { Kind = NvidiaFrameKind.Ping, Session = s.Id, Seq = _seq }.Encode();
                    }
                }

                if (silent != null) AppSettings.LogEvent("GPU.Helper", silent);
                if (start) Start(s);
                else if (state == NvidiaHelperState.Ending) FinishEnd(s);
                else if (send != null)
                {
                    // At most a ping and a request are open, and the pipe holds many: this cannot block on a helper that hangs.
                    try { s.Input.Write(send, 0, send.Length); s.Input.Flush(); }
                    catch { lock (_gate) EndLocked(s, "pipe", true); _work.Set(); }
                }
            }
        }

        private static long SinceMs(long ticks) { return (Stopwatch.GetTimestamp() - ticks) * 1000 / Stopwatch.Frequency; }

        private bool PingDue()
        {
            return _watched && _state == NvidiaHelperState.Ready && _waitingFor == 0 && _pingSeq == 0 && SinceMs(_sentAt) >= PingMs;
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
                            _heardAt = now;
                            _waitedMs = 0;
                            Attention.Set();
                            continue;
                        }
                        bool pong = f.Kind == NvidiaFrameKind.Pong;
                        if (!pong && f.Kind != NvidiaFrameKind.Reading || _state != NvidiaHelperState.Ready || f.Seq == 0 || f.Seq > _seq) { end = "bad-answer"; break; }
                        if (f.Seq != (pong ? _pingSeq : _waitingFor)) { _staleReplies++; continue; } // a repeated or earlier answer
                        _heardAt = now;
                        if (pong)
                        {
                            _pingSeq = 0;
                            // A request sent behind the ping is the oldest open one now.
                            if (_waitingFor != 0) { _openSince = _askedAt; _waitedMs = 0; }
                            else { if (_withdrawn) _work.Set(); _withdrawn = false; }
                            continue;
                        }
                        _waitingFor = 0;
                        if (f.Seq <= _ignoreUpTo) continue;
                        _reply = f;
                        _replyAskedAt = _askedAt;
                        if (_healthySince == 0) _healthySince = now;
                        else if (now - _healthySince >= NvidiaRestartPolicy.HealthySeconds * Stopwatch.Frequency) _policy.OnHealthy();
                        if (now >= _attentionAfter || _withdrawn) Attention.Set();
                        if (_withdrawn) _work.Set(); // the supervisor did not plan a ping while it was
                        _withdrawn = false;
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
        private readonly NvidiaReading _r = new NvidiaReading(); // Read fills it again every time
        private readonly NativeSensorEngine.NvmlFieldValue[] _field = new NativeSensorEngine.NvmlFieldValue[1];

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibrary(string path);

        // Compiling these methods takes 0.3 MB for a moment. Done before NVML holds its 19 MB, that is no part of the peak.
        // No driver call: there is no device yet, and the reader is not connected.
        private void Prepare()
        {
            bool a, b; int i, j; float x, y;
            _nvApi = NvApiFanReader.Unconnected();
            _nvApi.TryReadCoreTemp(_name, out x);
            _nvApi.TryReadExtraTemps(_name, out a, out x, out b, out y);
            _nvApi.TryReadGpuFan(out a, out i, out b, out j);
            new NvidiaFrame { Kind = NvidiaFrameKind.Reading, Reading = Read(0) }.EncodeTo(new byte[NvidiaFrame.Size]);
            new NvidiaFrame().TryDecode(new byte[NvidiaFrame.Size]);
        }

        public int Open(out string name, out int bus)
        {
            Prepare();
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

        // One method for each call an old driver may not have. A shared one would need a new delegate every time.
        private int PowerState()
        {
            try { return NativeSensorEngine.nvmlDeviceGetPowerState(_device, out _r.Pstate); }
            catch (EntryPointNotFoundException) { return NvidiaReading.Missing; }
        }

        private int FanSpeedV2()
        {
            try { return NativeSensorEngine.nvmlDeviceGetFanSpeed_v2(_device, 0, out _r.FanPercent); }
            catch (EntryPointNotFoundException) { return NvidiaReading.Missing; }
        }

        private int FanSpeed()
        {
            try { return NativeSensorEngine.nvmlDeviceGetFanSpeed(_device, out _r.FanPercent); }
            catch (EntryPointNotFoundException) { return NvidiaReading.Missing; }
        }

        private int MemoryV2(ref NativeSensorEngine.NvmlMemoryV2 m)
        {
            try { return NativeSensorEngine.nvmlDeviceGetMemoryInfo_v2(_device, ref m); }
            catch (EntryPointNotFoundException) { return NvidiaReading.Missing; }
        }

        private int Fields()
        {
            try { return NativeSensorEngine.nvmlDeviceGetFieldValues(_device, 1, _field); }
            catch (EntryPointNotFoundException) { return NvidiaReading.Missing; }
        }

        public NvidiaReading Read(NvidiaAsk ask)
        {
            NvidiaReading r = _r;
            r.Reset();
            if (_device == IntPtr.Zero) return r;
            if ((ask & NvidiaAsk.Resumed) != 0) _nvApi.ResetOnResume();
            if ((ask & NvidiaAsk.ResetProbe) != 0) _nvApi.ResetThermalProbe();
            if ((ask & NvidiaAsk.ClearTemps) != 0) _nvApi.ClearCachedTemps();

            // Avoid additional clock and power probes when the dGPU may be asleep.
            r.TempRc = NativeSensorEngine.nvmlDeviceGetTemperature(_device, 0, out r.Temp);
            if (r.TempRc != 0 || r.Temp < 5u || r.Temp > 130u) return r;
            r.PstateRc = PowerState();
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
                if ((ask & NvidiaAsk.FanV2) != 0) r.FanV2Rc = FanSpeedV2();
                if (r.FanV2Rc != 0 || r.FanPercent > 100) r.FanRc = FanSpeed();
            }

            if ((ask & NvidiaAsk.MemoryV2) != 0)
            {
                var m2 = new NativeSensorEngine.NvmlMemoryV2 { version = NativeSensorEngine.NvmlMemoryV2Version };
                r.MemoryV2Rc = MemoryV2(ref m2);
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
                r.MemTempRc = Fields();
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
