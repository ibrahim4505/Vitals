using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using TempPulse;

/// <summary>
/// NVIDIA helper process (KI-14): the real client, protocol and helper loop in real processes, with a synthetic driver.
/// No NVML or NVAPI call. This EXE starts itself as the helper and as a Vitals that gets killed.
/// </summary>
static class NvidiaHelperChecks
{
    static Action<bool, string> _check;
    static void Check(bool ok, string name) { lock (typeof(NvidiaHelperChecks)) _check(ok, "helper: " + name); }

    [DllImport("ntdll.dll")]
    static extern void RtlMoveMemory(IntPtr to, IntPtr from, IntPtr size);

    // ---------------------------------------------------------------- child processes

    sealed class FakeDriver : INvidiaDriver
    {
        readonly string _mode;
        int _reads;
        public FakeDriver(string mode) { _mode = mode; }

        public int Open(out string name, out int bus)
        {
            name = "Test GPU"; bus = 1;
            if (_mode == "openhang") Thread.Sleep(Timeout.Infinite);
            return _mode == "nonvml" ? 9 : 0;
        }

        public NvidiaReading Read(NvidiaAsk ask)
        {
            _reads++;
            if (_mode == "hang" && _reads == 2) Thread.Sleep(Timeout.Infinite);
            if (_mode == "slow") Thread.Sleep(1300);
            if (_mode == "lazy") Thread.Sleep(350);
            // The fault of KI-14: an access violation inside native code.
            if (_mode == "crash" && _reads == 2) RtlMoveMemory(new IntPtr(0x7FFF0000000), new IntPtr(0x7FFE0000000), new IntPtr(8));
            NvidiaReading r = Reading();
            r.Rpm = 1000 + _reads; // how many driver reads there were
            r.Percent = (int)ask; // what was asked for; not shown without HasPercent
            return r;
        }
    }

    static NvidiaReading Reading()
    {
        return new NvidiaReading
        {
            TempRc = 0, Temp = 51, PstateRc = 0, PowerRc = 0, PowerMw = 23456, UtilRc = 0, Util = 37, ClockRc = 0, Clock = 1425,
            MemClockRc = 0, MemClock = 7001, FanV2Rc = 0, FanPercent = 44, MemoryV2Rc = 0, MemTotal = 6442450944, MemUsed = 1073741824,
            MemFree = 5268045824, MemReserved = 100663296, HasHotSpot = true, HotSpotC = 62.5f, FanKnown = true, HasRpm = true, Rpm = 2900
        };
    }

    // Answers that a working helper never gives.
    static void RunLiar(string mode, uint session)
    {
        Stream input = Console.OpenStandardInput(), output = Console.OpenStandardOutput();
        Action<NvidiaFrame> send = f => { byte[] b = f.Encode(); output.Write(b, 0, b.Length); output.Flush(); };
        if (mode == "exit") return;
        if (mode == "garbage") { output.Write(new byte[NvidiaFrame.Size], 0, NvidiaFrame.Size); output.Flush(); Thread.Sleep(Timeout.Infinite); }
        send(new NvidiaFrame { Kind = NvidiaFrameKind.Hello, Session = mode == "foreignhello" ? session + 7 : session, Name = "Test GPU", Bus = 1 });
        var buf = new byte[NvidiaFrame.Size];
        for (bool more = NvidiaFrame.ReadFirst(input, buf); more; more = NvidiaFrame.ReadExactly(input, buf))
        {
            NvidiaFrame ask = NvidiaFrame.Decode(buf);
            var answer = new NvidiaFrame { Kind = NvidiaFrameKind.Reading, Session = session, Seq = ask.Seq, Reading = Reading() };
            if (mode == "foreign") answer.Session--;
            if (mode == "future") answer.Seq++;
            if (mode == "repeat")
            {
                if (ask.Seq > 1) { var old = new NvidiaFrame { Kind = NvidiaFrameKind.Reading, Session = session, Seq = ask.Seq - 1, Reading = Reading() }; old.Reading.Temp = 99; send(old); }
                send(answer);
                continue;
            }
            if (mode == "corrupt") { byte[] b = answer.Encode(); b[90] ^= 4; output.Write(b, 0, b.Length); output.Flush(); continue; }
            if (mode == "cut") { byte[] b = answer.Encode(); output.Write(b, 0, 100); output.Flush(); NvidiaHelperServer.End(0); }
            send(answer);
        }
    }

    internal static bool RunAsChild(string[] args)
    {
        string mode = UpdateInstaller.ArgValue(args, "--fake");
        if (mode == null) return false;
        if (mode.StartsWith("app-", StringComparison.Ordinal))
        {
            // Stands for Vitals: one running helper, then killed or closed by the test.
            var client = new NvidiaHelperClient(Info(mode.Substring(4)));
            Until(5000, () => { client.TryStart(); return client.State == NvidiaHelperState.Ready; });
            client.TakeHello();
            client.TryAsk(NvidiaAsk.Core, 0); Thread.Sleep(200); client.TryAsk(NvidiaAsk.Core, 0); // "hang" hangs in the second one
            Thread.Sleep(200);
            Console.WriteLine(client.ProcessId);
            Console.Out.Flush();
            Console.ReadLine();
            client.Dispose();
            return true;
        }
        uint session = uint.Parse(UpdateInstaller.ArgValue(args, NvidiaHelperServer.Arg), CultureInfo.InvariantCulture);
        if (Array.IndexOf(new[] { "ok", "openhang", "nonvml", "hang", "slow", "lazy", "crash" }, mode) >= 0) NvidiaHelperServer.Run(args, new FakeDriver(mode));
        else RunLiar(mode, session);
        return true;
    }

    // ---------------------------------------------------------------- helpers

    static string Self { get { using (Process p = Process.GetCurrentProcess()) return p.MainModule.FileName; } }

    static Func<uint, ProcessStartInfo> Info(string mode)
    {
        return session =>
        {
            ProcessStartInfo psi = NvidiaHelperClient.DefaultStartInfo(session);
            psi.Arguments += " --fake " + mode;
            return psi;
        };
    }

    static bool Until(int ms, Func<bool> done)
    {
        var c = Stopwatch.StartNew();
        while (c.ElapsedMilliseconds < ms) { if (done()) return true; Thread.Sleep(5); }
        return done();
    }

    static bool Gone(int pid)
    {
        try { using (Process p = Process.GetProcessById(pid)) return p.HasExited; } catch (ArgumentException) { return true; }
    }

    static bool Ready(NvidiaHelperClient c)
    {
        return Until(8000, () => { c.TryStart(); return c.State == NvidiaHelperState.Ready; }) && c.TakeHello() != null;
    }

    static NvidiaReading Answer(NvidiaHelperClient c, int ms)
    {
        NvidiaReading r = null;
        long at;
        Until(ms, () => (r = c.TakeReply(out at)) != null);
        return r;
    }

    static string Loss(NvidiaHelperClient c, int ms)
    {
        string l = null;
        Until(ms, () => (l = c.TakeLoss()) != null);
        return l;
    }

    // ---------------------------------------------------------------- checks

    internal static void Run(Action<bool, string> check)
    {
        _check = check;
        PolicyChecks();
        FrameChecks();
        AllocationChecks();
        CoverageChecks();
        var errors = new List<Exception>();
        var threads = new Action[] { OnlyOne, BadEnvironment, EngineUnknownPower, EngineGuardLost, Normal, Crash, Hang, OpenHang, Slow, Repeat, Liars, NoStart, Orphans, () => Engine("ok"), () => Engine("crash"), () => Engine("hang"), EngineSleep, EngineOther, FreezeAt(100, 6), FreezeAt(250, 6), FreezeAt(500, 8), FreezeAt(2000, 12), () => Healthy("ok", 2000), () => Healthy("ok", 500), () => Healthy("lazy", 500), SleepBetweenPolls, StaysInHelper, DisabledWhileAsleep, StoppedBeforeOpen, ErrorBetweenPolls, KeepsWatching, UntakenAnswer, ClearsCounted, FreezeWhilePowerUnknown, SilentWhilePowerUnknown, FreezeAfterRecovery, QueuedRequest, QueuedInEngine, QueuedStart, StartTaken, () => HelloAsleep("poll"), () => HelloAsleep("ahead"), () => HelloAsleep("between") }
            .Select(a => new Thread(() => { try { a(); } catch (Exception ex) { lock (errors) errors.Add(ex); } }) { IsBackground = true }).ToArray();
        foreach (Thread t in threads) t.Start();
        foreach (Thread t in threads) t.Join();
        if (errors.Count > 0) throw new Exception("helper checks: " + errors[0]);
    }

    static void PolicyChecks()
    {
        const long hz = 1000;
        var p = new NvidiaRestartPolicy(hz);
        Check(p.NextStart(0) == 0, "the first start is free");
        long now = 0;
        p.OnStart(now);
        foreach (int delay in new[] { 1, 5, 30 })
        {
            now += 100; p.OnEnd(now, true);
            Check(p.NextStart(now) == now + delay * hz, "retry after " + delay + " s");
            now += delay * hz; p.OnStart(now);
        }
        p.OnEnd(now, true);
        Check(p.GaveUp && p.NextStart(now) == now + 600 * hz, "no fourth automatic retry within 10 minutes, then one more try");
        // Signals may ask again and again: the window still holds.
        var starts = new List<long>();
        for (long t = now; t < now + 7200 * hz; t += hz / 4)
        {
            p.OnSignal();
            if (t < p.NextStart(t)) continue;
            starts.Add(t); p.OnStart(t); p.OnEnd(t, true);
        }
        Check(starts.Count > 3 && Enumerable.Range(0, starts.Count - 3).All(i => starts[i + 3] - starts[i] >= 600 * hz), "a storm of signals never gets a fourth restart within 10 minutes");
        // The same for ends that are no failure: the adapter flickers.
        p = new NvidiaRestartPolicy(hz);
        starts.Clear();
        for (long t = 0; t < 7200 * hz; t += hz / 4)
        {
            p.OnSignal();
            if (t < p.NextStart(t)) continue;
            starts.Add(t); p.OnStart(t); p.OnEnd(t, false); p.OnHealthy();
        }
        starts.RemoveAt(0); // the first start is no restart
        Check(Enumerable.Range(0, starts.Count - 3).All(i => starts[i + 3] - starts[i] >= 600 * hz), "a flickering adapter keeps the same limit");

        // Three restarts at 1, 2 and 3 s: the window (t-600 s, t] has room again exactly 600 s after the first of them.
        foreach (bool failed in new[] { true, false })
        {
            p = new NvidiaRestartPolicy(hz);
            p.OnStart(0);
            foreach (long t in new long[] { 1000, 2000, 3000 }) p.OnStart(t);
            p.OnEnd(3500, false);
            if (failed) for (int i = 0; i < 4; i++) p.OnEnd(3500, true);
            p.OnSignal();
            Check(1000 + 599 * hz < p.NextStart(1000 + 599 * hz), "599 s: the window is full (" + failed + ")");
            Check(1000 + 600 * hz >= p.NextStart(1000 + 600 * hz), "600 s: one place is free (" + failed + ")");
            p.OnStart(1000 + 600 * hz); p.OnEnd(1000 + 600 * hz, false); p.OnHealthy();
            Check(1000 + 601 * hz >= p.NextStart(1000 + 601 * hz), "601 s: the second restart has left the window too (" + failed + ")");
            p.OnStart(1000 + 601 * hz); p.OnEnd(1000 + 601 * hz, false);
            Check(p.NextStart(1000 + 601 * hz) >= 3000 + 600 * hz, "601 s: no fourth restart (" + failed + ")");
        }

        // Two days without any signal: one try per window, and no growing history.
        p = new NvidiaRestartPolicy(hz);
        starts.Clear();
        int kept = 0;
        FieldInfo history = typeof(NvidiaRestartPolicy).GetField("_restarts", Bf);
        for (long t = 0; t < 172800 * hz; t += hz / 2)
        {
            if (t < p.NextStart(t)) continue;
            starts.Add(t); p.OnStart(t); p.OnEnd(t, true);
            kept = Math.Max(kept, ((List<long>)history.GetValue(p)).Count);
        }
        starts.RemoveAt(0);
        Check(starts.Count > 280 && starts.Count < 295 && Enumerable.Range(0, starts.Count - 3).All(i => starts[i + 3] - starts[i] >= 600 * hz), "two days of failures: one try per 10 minutes (" + starts.Count + ")");
        Check(kept <= 4, "two days of failures: the history does not grow (" + kept + ")");
    }

    static void FrameChecks()
    {
        var f = new NvidiaFrame { Kind = NvidiaFrameKind.Reading, Session = 3, Seq = 9, Reading = Reading() };
        byte[] b = f.Encode();
        NvidiaFrame back = NvidiaFrame.Decode(b);
        Check(b.Length == NvidiaFrame.Size && back.Session == 3 && back.Seq == 9, "frame header survives");
        Check(typeof(NvidiaReading).GetFields(BindingFlags.Instance | BindingFlags.Public).All(x => x.GetValue(f.Reading).Equals(x.GetValue(back.Reading))), "every reading field survives");
        int accepted = 0;
        for (int i = 0; i < b.Length; i++) { b[i] ^= 1; if (NvidiaFrame.Decode(b) != null) accepted++; b[i] ^= 1; }
        Check(accepted == 0, "a changed byte anywhere is refused");
        Check(NvidiaFrame.Decode(new byte[NvidiaFrame.Size]) == null && NvidiaFrame.Decode(b.Take(255).ToArray()) == null && NvidiaFrame.Decode(null) == null, "empty and short frames are refused");
        foreach (byte[] mark in new[] { new byte[0], new byte[] { 0xEF, 0xBB, 0xBF } })
        {
            var s = new MemoryStream(mark.Concat(b).Concat(b).ToArray());
            var buf = new byte[NvidiaFrame.Size];
            Check(NvidiaFrame.ReadFirst(s, buf) && buf.SequenceEqual(b) && NvidiaFrame.ReadExactly(s, buf) && buf.SequenceEqual(b), "requests arrive with a byte order mark of " + mark.Length + " bytes in front");
        }
        f.Reading.HotSpotC = float.NaN;
        Check(NvidiaFrame.Decode(f.Encode()) == null, "a value that is no number is refused");
        NvidiaFrame hello = NvidiaFrame.Decode(new NvidiaFrame { Kind = NvidiaFrameKind.Hello, Session = 1, Name = "GeForce RTX 3060 Laptop GPU", Bus = 1 }.Encode());
        Check(hello.Name == "GeForce RTX 3060 Laptop GPU" && hello.Bus == 1, "hello survives");
    }

    // The structures as NVAPI declares them. The reader passes them as plain arrays.
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    struct ThermalSensors { public uint Version, Mask; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public int[] Reserved; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public int[] Temperatures; }
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    struct Cooler { public uint Id, Rpm, Min, Max, Level; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] Reserved; }
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    struct Coolers { public uint Version, Count; public ulong R1, R2, R3, R4; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public Cooler[] Items; }

    static void AllocationChecks()
    {
        int t = Marshal.SizeOf(typeof(ThermalSensors)), c = Marshal.SizeOf(typeof(Coolers));
        Check(NvApiFanReader.ThermalInts * 4 == t && NvApiFanReader.ThermalVersion == (t | 2 << 16) && NvApiFanReader.ThermalFirst * 4 == (int)Marshal.OffsetOf(typeof(ThermalSensors), "Temperatures"), "NVAPI thermal layout");
        Check(NvApiFanReader.CoolersInts * 4 == c && NvApiFanReader.CoolersVersion == (uint)(c | 1 << 16) && NvApiFanReader.CoolerFirst * 4 == (int)Marshal.OffsetOf(typeof(Coolers), "Items") &&
            NvApiFanReader.CoolerInts * 4 == Marshal.SizeOf(typeof(Cooler)) && (int)Marshal.OffsetOf(typeof(Cooler), "Rpm") == 4 && (int)Marshal.OffsetOf(typeof(Cooler), "Level") == 16, "NVAPI cooler layout");

        FieldInfo[] fields = typeof(NvidiaReading).GetFields(BindingFlags.Instance | BindingFlags.Public);
        var used = new NvidiaReading();
        foreach (FieldInfo f in fields) f.SetValue(used, f.FieldType == typeof(bool) ? true : Convert.ChangeType(77, f.FieldType));
        NvidiaReading back = NvidiaFrame.Decode(new NvidiaFrame { Kind = NvidiaFrameKind.Reading, Reading = used }.Encode()).Reading;
        Check(fields.All(f => f.GetValue(used).Equals(f.GetValue(back))), "every field in use survives");
        used.Reset();
        var fresh = new NvidiaReading();
        Check(fields.All(f => f.GetValue(used).Equals(f.GetValue(fresh))), "a reused reading keeps nothing of the one before");

        // One day of messages at 250 ms: garbage would pile up in the helper until its first collection.
        AppDomain.MonitoringIsEnabled = true;
        var ask = new NvidiaFrame();
        var answer = new NvidiaFrame { Kind = NvidiaFrameKind.Reading, Session = 1, Reading = used };
        var buf = new byte[NvidiaFrame.Size];
        byte[] request = new NvidiaFrame { Kind = NvidiaFrameKind.Ask, Session = 1, Seq = 5, Ask = NvidiaAsk.Core }.Encode();
        bool ok = true;
        long before = 0;
        for (int i = 0; i < 20000; i++)
        {
            if (i == 100) before = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
            ok &= ask.TryDecode(request) && ask.Ask == NvidiaAsk.Core && ask.Seq == 5;
            used.Reset(); answer.Seq = ask.Seq; answer.EncodeTo(buf);
        }
        long bytes = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize - before;
        Check(ok && bytes < 100000, "messages leave no garbage in the helper (" + bytes + " bytes for 20000)");
    }

    static void CoverageChecks()
    {
        Func<string[], List<string>> l = s => new List<string>(s);
        var a = l(new[] { "\\\\?\\PCI#A" }); var b = l(new[] { "\\\\?\\PCI#B" });
        Func<List<string>[], string[], bool> covered = (t, w) => NativeSensorEngine.NvidiaTargetsCovered(new List<List<string>>(t), l(w));
        Check(covered(new[] { a }, new[] { "\\\\?\\pci#a" }), "one protected card may stay in this process");
        Check(!covered(new[] { a, b }, new[] { "\\\\?\\PCI#A" }) && !covered(new[] { a, b }, new[] { "\\\\?\\PCI#B" }), "two cards, only one protected: helper");
        Check(!covered(new[] { a }, new[] { "\\\\?\\PCI#B" }), "only the wrong card protected: helper");
        Check(!covered(new[] { a }, new string[0]) && !covered(new[] { new List<string>() }, new[] { "\\\\?\\PCI#A" }), "no notification or no interface: helper");
        // An open handle without a registered notification is no protection.
        object e = NewEngine(null, null);
        Type wt = typeof(NativeSensorEngine).GetNestedType("NvidiaHandleWatch", BindingFlags.NonPublic);
        object watch = Activator.CreateInstance(wt, true);
        wt.GetField("File").SetValue(watch, new IntPtr(5)); wt.GetField("Path").SetValue(watch, "\\\\?\\PCI#A");
        var watches = (System.Collections.IDictionary)Get(e, "_nvidiaWatches");
        watches.Add(1, watch);
        var paths = typeof(NativeSensorEngine).GetMethod("WatchedNvidiaPaths", Bf);
        Check(((List<string>)paths.Invoke(e, null)).Count == 0, "an open handle alone does not count");
        wt.GetField("Notify").SetValue(watch, new IntPtr(6));
        Check(((List<string>)paths.Invoke(e, null)).Count == 1, "a registered notification counts");
        var alive = typeof(NativeSensorEngine).GetMethod("NvidiaGuardAlive", Bf);
        Check((bool)alive.Invoke(e, null), "the notification is in place");
        wt.GetField("Notify").SetValue(watch, IntPtr.Zero);
        Check(!(bool)alive.Invoke(e, null), "a lost notification is noticed");

        string src = Path.Combine(Environment.GetEnvironmentVariable("VITALS_REPO_ROOT"), "src");
        string code = File.ReadAllText(Path.Combine(src, "NativeSensors.cs"));
        int calls = 0, guarded = 0;
        for (int i = code.IndexOf("InitNvml();", StringComparison.Ordinal); i >= 0; i = code.IndexOf("InitNvml();", i + 1, StringComparison.Ordinal))
        {
            if (code.Substring(i - 12, 12).Contains("void")) continue;
            calls++;
            if (code.Substring(Math.Max(0, i - 260), 260).Contains("ChooseDirectNvml(")) guarded++;
        }
        Check(calls == 3 && guarded == 3, "every NVML start decides the path first (" + guarded + "/" + calls + ")");
        string main = File.ReadAllText(Path.Combine(src, "Program.cs"));
        main = main.Substring(main.IndexOf("static void Main(", StringComparison.Ordinal));
        int branch = main.IndexOf("NvidiaHelperServer.TryRun(args)", StringComparison.Ordinal);
        Check(branch > 0 && branch < main.IndexOf("UpdateInstaller.", StringComparison.Ordinal) && branch < main.IndexOf("new Mutex", StringComparison.Ordinal), "the helper branches before updater, mutex and settings");
    }

    // Requests to start arrive at any moment, also while the process is being created.
    static void OnlyOne()
    {
        int most = 0;
        for (int i = 0; i < 12; i++)
            using (var c = new NvidiaHelperClient(Info("ok")))
            {
                var callers = Enumerable.Range(0, 3).Select(x => new Thread(() => { while (c.State != NvidiaHelperState.Ready) c.TryStart(); })).ToArray();
                foreach (Thread t in callers) t.Start();
                foreach (Thread t in callers) if (!t.Join(10000)) { Check(false, "one helper: never ready"); return; }
                Thread.Sleep(20);
                most = Math.Max(most, c.Starts);
            }
        Check(most == 1, "never a second helper while one is starting (" + most + ")");
    }

    static void Normal()
    {
        var c = new NvidiaHelperClient(Info("ok"));
        try
        {
            Check(!c.TryAsk(NvidiaAsk.Core, 0), "no request without a helper");
            Check(Ready(c), "starts and says hello");
            int pid = c.ProcessId;
            Check(c.TryAsk(NvidiaAsk.Core, 0) && !c.TryAsk(NvidiaAsk.Core, 0), "one request at a time");
            NvidiaReading r = Answer(c, 2000);
            Check(r != null && r.Temp == 51 && r.PowerMw == 23456 && r.HotSpotC == 62.5f, "values arrive");
            for (int i = 0; i < 20; i++) c.TryStart();
            Thread.Sleep(200);
            Check(c.Starts == 1 && c.ProcessId == pid, "a running helper is not started again");
            c.TryAsk(NvidiaAsk.Core, 0); c.DiscardPending(false); Thread.Sleep(300);
            Check(Answer(c, 0) == null, "an answer from before the GPU fell asleep is dropped");
            Check(c.TryAsk(NvidiaAsk.Core, 0) && Answer(c, 2000) != null, "the next one is used again");
            c.TryAsk(NvidiaAsk.Core, 0);
            c.Drop("adapter", false);
            Check(Answer(c, 300) == null && c.TakeLoss() == "adapter", "nothing of a dropped session is used");
            Check(Until(1000, () => Gone(pid)), "a dropped helper ends within 1 s");
            Check(Ready(c) && c.ProcessId != pid && c.TryAsk(NvidiaAsk.Core, 0) && Answer(c, 2000) != null, "a new session works");
            pid = c.ProcessId;
            var w = Stopwatch.StartNew(); c.Dispose();
            Check(Gone(pid) && w.ElapsedMilliseconds < 1500, "exit leaves no helper (" + w.ElapsedMilliseconds + " ms)");
            c.TryStart(); Thread.Sleep(200);
            Check(c.Starts == 2, "no start after exit");
        }
        finally { c.Dispose(); }
    }

    static void Crash()
    {
        using (var c = new NvidiaHelperClient(Info("crash")))
        {
            Check(Ready(c), "crash: ready");
            int pid = c.ProcessId;
            c.TryAsk(NvidiaAsk.Core, 0); Answer(c, 2000);
            int code = 0;
            using (Process p = Process.GetProcessById(pid))
            {
                IntPtr keep = p.Handle;
                var w = Stopwatch.StartNew();
                c.TryAsk(NvidiaAsk.Core, 0);
                string loss = Loss(c, 3000);
                Check(loss == "exit" && w.ElapsedMilliseconds < 1000, "crash: noticed within 1 s (" + loss + ", " + w.ElapsedMilliseconds + " ms)");
                if (p.WaitForExit(2000)) code = p.ExitCode;
            }
            Check(code == unchecked((int)0xC0000005), "crash: it was a real access violation (0x" + code.ToString("X8") + ")");
            var gap = Stopwatch.StartNew();
            Check(Until(4000, () => { c.TryStart(); return c.Starts == 2; }) && gap.ElapsedMilliseconds >= 600 && Gone(pid), "crash: restart after about 1 s, not before the old one is gone (" + gap.ElapsedMilliseconds + " ms)");
        }
    }

    static void Hang()
    {
        using (var c = new NvidiaHelperClient(Info("hang")))
        {
            Check(Ready(c), "hang: ready");
            int pid = c.ProcessId;
            c.TryAsk(NvidiaAsk.Core, 0); Answer(c, 2000);
            var w = Stopwatch.StartNew();
            c.TryAsk(NvidiaAsk.Core, 0);
            long slowest = 0;
            string loss = null;
            long lossAt = 0, endAt = 0, at;
            while (w.ElapsedMilliseconds < 6000 && endAt == 0)
            {
                long t = w.ElapsedMilliseconds;
                c.TryStart(); c.TryAsk(NvidiaAsk.Core, 0); c.TakeReply(out at); c.OnSignal();
                string l = c.TakeLoss();
                slowest = Math.Max(slowest, w.ElapsedMilliseconds - t);
                if (l != null && loss == null) { loss = l; lossAt = w.ElapsedMilliseconds; }
                if (l == "hang") endAt = w.ElapsedMilliseconds;
                Thread.Sleep(5);
            }
            Check(loss == "no-answer" && lossAt < 1000, "hang: values withdrawn within 1 s (" + loss + ", " + lossAt + " ms)");
            Check(endAt >= 2500 && endAt < 4000, "hang: ended after about 3 s (" + endAt + " ms)");
            Check(slowest < 150, "hang: no caller waits for the helper (" + slowest + " ms)");
            Check(Until(1000, () => Gone(pid)), "hang: the process is gone");
        }
    }

    static void OpenHang()
    {
        var c = new NvidiaHelperClient(Info("openhang"));
        Until(3000, () => { c.TryStart(); return c.ProcessId != 0; });
        int pid = c.ProcessId;
        var w = Stopwatch.StartNew(); c.Dispose();
        Check(pid != 0 && Gone(pid) && w.ElapsedMilliseconds < 2500, "exit during a hanging start leaves no helper (" + w.ElapsedMilliseconds + " ms)");
    }

    static void Slow()
    {
        using (var c = new NvidiaHelperClient(Info("slow")))
        {
            Check(Ready(c) && c.TryAsk(NvidiaAsk.Core, 0), "slow: ready");
            Check(Loss(c, 1000) == "no-answer", "slow: withdrawn while the answer is late");
            Check(Answer(c, 2500) != null && c.Starts == 1, "slow: the late answer to the open request is used, without a restart");
        }
    }

    static void Repeat()
    {
        using (var c = new NvidiaHelperClient(Info("repeat")))
        {
            Check(Ready(c), "repeat: ready");
            for (int i = 0; i < 5; i++)
            {
                c.TryAsk(NvidiaAsk.Core, 0);
                NvidiaReading r = Answer(c, 2000);
                if (r == null || r.Temp != 51) { Check(false, "repeat: an old answer was used"); return; }
            }
            Check(c.StaleReplies == 4 && c.Starts == 1, "repeat: old answers are skipped (" + c.StaleReplies + ")");
        }
    }

    static void Liars()
    {
        foreach (string mode in new[] { "exit", "garbage", "foreignhello", "foreign", "future", "corrupt", "cut" })
            using (var c = new NvidiaHelperClient(Info(mode)))
            {
                string loss = null;
                bool used = false;
                c.TryStart();
                Until(5000, () =>
                {
                    long at;
                    if (c.TakeHello() != null) c.TryAsk(NvidiaAsk.Core, 0);
                    used |= c.TakeReply(out at) != null;
                    return (loss = c.TakeLoss()) != null;
                });
                Check(!used && (loss == "bad-answer" || (mode == "exit" || mode == "cut") && loss == "exit"), mode + ": refused and ended (" + loss + ")");
            }
    }

    static void NoStart()
    {
        using (var c = new NvidiaHelperClient(s => new ProcessStartInfo(Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid().ToString("N") + ".exe"))))
        {
            c.TryStart();
            Check(Loss(c, 2000) == "start" && Until(1000, () => c.State == NvidiaHelperState.Idle), "a failed start is reported");
            var w = Stopwatch.StartNew();
            while (w.ElapsedMilliseconds < 2500) { c.OnSignal(); c.TryStart(); Thread.Sleep(5); }
            Check(c.Starts == 2, "a failed start is not repeated in a loop (" + c.Starts + ")");
        }
    }

    // Vitals is killed, or closes normally, while its helper works or hangs inside a driver call.
    static void Orphans()
    {
        foreach (string mode in new[] { "ok", "hang" })
            foreach (bool kill in new[] { true, false })
            {
                var psi = new ProcessStartInfo(Self, "--fake app-" + mode) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
                using (Process app = Process.Start(psi))
                {
                    int pid = int.Parse(app.StandardOutput.ReadLine(), CultureInfo.InvariantCulture);
                    bool ran = pid != 0 && !Gone(pid);
                    if (kill) app.Kill(); else app.StandardInput.WriteLine();
                    Check(ran && app.WaitForExit(5000) && Until(kill ? 1000 : 0, () => Gone(pid)), "no helper left after Vitals " + (kill ? "was killed" : "closed") + " (" + mode + ")");
                }
            }
    }

    // ---------------------------------------------------------------- sensor engine

    const BindingFlags Bf = BindingFlags.Instance | BindingFlags.NonPublic;
    static object Get(object e, string n) { return typeof(NativeSensorEngine).GetField(n, Bf).GetValue(e); }
    static void Set(object e, string n, object v) { typeof(NativeSensorEngine).GetField(n, Bf).SetValue(e, v); }

    // An engine without its constructor: no hardware is opened.
    static NativeSensorEngine NewEngine(NvidiaHelperClient client, Func<int> power)
    {
        var e = (NativeSensorEngine)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(NativeSensorEngine));
        foreach (FieldInfo f in typeof(NativeSensorEngine).GetFields(Bf))
            if (f.FieldType == typeof(object) || f.FieldType.IsClass && f.IsInitOnly && f.FieldType.GetConstructor(Type.EmptyTypes) != null)
                f.SetValue(e, Activator.CreateInstance(f.FieldType));
        foreach (string n in new[] { "_nvidiaWatches", "_nvidiaIds", "_wakeTrace", "_report", "_wakeSettle", "_gpuPoll" })
            if (Get(e, n) == null) Set(e, n, Activator.CreateInstance(typeof(NativeSensorEngine).GetField(n, Bf).FieldType, true));
        Set(e, "_nvmlMemTempField", new NativeSensorEngine.NvmlFieldValue[1]);
        Set(e, "_powerData", new byte[64]);
        Set(e, "_nvidiaInstance", "test"); // keeps the engine from looking for the real card
        Set(e, "_helperAdapterStarted", true);
        Set(e, "_isDesktop", power == null);
        Set(e, "_helper", client);
        FieldInfo asleep = typeof(NvidiaHelperClient).GetField("Asleep", Bf);
        if (client != null && asleep != null) asleep.SetValue(client, Delegate.CreateDelegate(typeof(Func<bool>), e, "HelperGpuAsleep"));
        e.DevicePowerHook = power;
        typeof(NativeSensorEngine).GetProperty("Snapshot").SetValue(e, new SystemSnapshot { Gpu = new SensorMetric("gpu", "GPU", "Test GPU"), GpuPowerStats = new RunningStats() }, null);
        return e;
    }

    static readonly MethodInfo PollHelper = typeof(NativeSensorEngine).GetMethod("PollNvidiaHelper", Bf);
    static void Poll(NativeSensorEngine e) { lock (Get(e, "_pollDisposeLock")) PollHelper.Invoke(e, new object[] { false }); }

    // The poll loop of Program.cs with a long interval: a loss has to get through between two polls.
    static void Engine(string mode)
    {
        using (var c = new NvidiaHelperClient(Info(mode)))
        {
            NativeSensorEngine e = NewEngine(c, null);
            Until(8000, () => { Poll(e); Thread.Sleep(20); return e.Snapshot.Gpu.Available; });
            Check(e.Snapshot.Gpu.Available && e.Snapshot.Gpu.CurrentC == 51 && e.Snapshot.GpuLoadPercent == 37 && e.Snapshot.GpuClockMhz == 1425 &&
                Math.Abs(e.Snapshot.GpuPowerWatts - 23.456f) < 0.001 && e.Snapshot.VramAvailable && e.Snapshot.GpuHotSpotC == 62.5f, "engine " + mode + ": values shown");
            Check((bool)Get(e, "_nvmlInitialized") == false && Get(e, "_nvApiFan") == null, "engine " + mode + ": no driver session in this process");

            if (mode == "ok")
            {
                // Windows reports the interface gone: also with a long poll interval.
                Set(e, "_nvidiaGone", true); c.Attention.Set();
            }
            var w = Stopwatch.StartNew();
            long slowest = 0;
            if (mode != "ok") Poll(e); // sends the request that crashes or hangs, unless the second one already went out
            FieldInfo asked = typeof(NvidiaHelperClient).GetField("_askedAt", Bf);
            while (w.ElapsedMilliseconds < 3000 && e.Snapshot.Gpu.Available)
                if (e.GpuAttention.WaitOne(3000)) { long t = w.ElapsedMilliseconds; e.ServiceGpu(); slowest = Math.Max(slowest, w.ElapsedMilliseconds - t); }
            // From the request that got no answer, whenever that was sent.
            long since = mode == "ok" ? w.ElapsedMilliseconds : (Stopwatch.GetTimestamp() - (long)asked.GetValue(c)) * 1000 / Stopwatch.Frequency;
            Check(!e.Snapshot.Gpu.Available && !e.Snapshot.GpuLoadAvailable && !e.Snapshot.GpuPowerAvailable && !e.Snapshot.VramAvailable && !e.Snapshot.GpuHotSpotAvailable && since < 1000,
                "engine " + mode + ": old values gone within 1 s without a poll (" + since + " ms)");
            Check(e.Snapshot.Gpu.UnavailableReason == "GPU yeniden ba\u011Flan\u0131yor", "engine " + mode + ": says reconnecting (" + e.Snapshot.Gpu.UnavailableReason + ")");
            Check(slowest < 150, "engine " + mode + ": the sensor lock does not wait (" + slowest + " ms)");
            if (mode != "ok") return;
            w.Restart();
            Until(8000, () => { Poll(e); Thread.Sleep(20); return e.Snapshot.Gpu.Available; });
            Check(e.Snapshot.Gpu.Available && c.Starts == 2, "engine: a new session after the return (" + w.ElapsedMilliseconds + " ms)");
            // The arrival of that removal comes after the new session: nothing to reset. A second one without a removal: missed one.
            Set(e, "_nvidiaArrived", true); Poll(e);
            Check(c.State == NvidiaHelperState.Ready, "engine: the late arrival keeps the new session");
            Set(e, "_nvidiaIds", new List<string>()); // the arrival looked up the real adapters
            Set(e, "_nvidiaArrived", true); Poll(e);
            Check(c.State != NvidiaHelperState.Ready && !e.Snapshot.Gpu.Available, "engine: an arrival without its removal ends the old session");
        }
    }

    static void EngineSleep()
    {
        int power = 4;
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(c, () => power);
            var w = Stopwatch.StartNew();
            while (w.ElapsedMilliseconds < 1500) { Poll(e); e.BeginGpuRead(0); e.ServiceGpu(); Thread.Sleep(10); }
            Check(c.Starts == 0 && !e.Snapshot.Gpu.Available && e.Snapshot.Gpu.UnavailableReason == "Uyku modunda", "D3: no helper is started");
            power = 1;
            Until(15000, () => { Poll(e); Thread.Sleep(20); return e.Snapshot.Gpu.Available; });
            Check(e.Snapshot.Gpu.Available && c.Starts == 1, "D0: first valid reading within 15 s");
            uint before = (uint)typeof(NvidiaHelperClient).GetField("_seq", Bf).GetValue(c);
            power = 4; Poll(e);
            Check(!e.Snapshot.Gpu.Available, "D3: values gone with the next poll");
            before = (uint)typeof(NvidiaHelperClient).GetField("_seq", Bf).GetValue(c);
            w.Restart();
            while (w.ElapsedMilliseconds < 1000) { Poll(e); e.BeginGpuRead(0); Thread.Sleep(10); }
            Check((uint)typeof(NvidiaHelperClient).GetField("_seq", Bf).GetValue(c) == before && c.Starts == 1, "D3: no request");
            power = 0; Poll(e); Thread.Sleep(50); Poll(e);
            Check((uint)typeof(NvidiaHelperClient).GetField("_seq", Bf).GetValue(c) == before, "one unreadable power state does not wake the GPU");
        }
    }

    // Windows stops telling the power state: nothing old may stay on the screen or come back later.
    static void EngineUnknownPower()
    {
        int power = 1;
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(c, () => power);
            Until(15000, () => { Poll(e); Thread.Sleep(20); return e.Snapshot.Gpu.Available; });
            Check(e.Snapshot.Gpu.Available, "unknown power: ready");
            c.TryAsk(NvidiaAsk.Core, 0); Thread.Sleep(200); // an answer is waiting
            power = 0; Poll(e);
            Check(e.Snapshot.Gpu.Available, "unknown power: one failed query changes nothing");
            Thread.Sleep(1100); Poll(e);
            Check(!e.Snapshot.Gpu.Available, "unknown power: values gone after 1 s");
            long at;
            Check(c.TakeReply(out at) == null, "unknown power: the waiting answer is dropped");
        }
    }

    // The notification of a direct session disappears. Its device handle is no real one: any NVML call would end this process.
    static void EngineGuardLost()
    {
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(null, null);
            e.HelperFactory = () => c;
            Set(e, "_nvmlWasActive", true); Set(e, "_nvmlInitialized", true); Set(e, "_nvmlDevice", new IntPtr(777));
            e.Snapshot.Gpu.UpdateTemp(45, "direct");
            lock (Get(e, "_pollDisposeLock")) typeof(NativeSensorEngine).GetMethod("PollNvml", Bf).Invoke(e, null);
            Check(Get(e, "_helper") == c && !(bool)Get(e, "_nvmlInitialized") && !e.Snapshot.Gpu.Available, "a direct session without its notification goes to the helper");
            // The abandoned session is not shut down in this process either.
            int calls = 0;
            NativeSensorEngine back = NewEngine(null, null);
            Set(back, "_nvmlShutdownHook", new Func<int>(() => { calls++; return 0; }));
            Set(back, "_nvmlAbandoned", 1); Set(back, "_nvidiaRemoved", true); Set(back, "_nvidiaArrived", true); Set(back, "_watchUnavailable", true);
            lock (Get(back, "_pollDisposeLock")) typeof(NativeSensorEngine).GetMethod("ServiceNvidiaRemoval", Bf).Invoke(back, null);
            Check(calls == 0 && (int)Get(back, "_nvmlAbandoned") == 0, "no driver call after a return without a notification");
        }
    }

    // ---------------------------------------------------------------- freeze, seen from the moment it happens

    [DllImport("ntdll.dll")]
    static extern int NtSuspendProcess(IntPtr process);
    [DllImport("ntdll.dll")]
    static extern int NtResumeProcess(IntPtr process);

    static uint Seq(NvidiaHelperClient c) { return (uint)typeof(NvidiaHelperClient).GetField("_seq", Bf).GetValue(c); }

    // PollLoop and WaitForPoll of Program.cs around the GPU part of the engine.
    sealed class Loop : IDisposable
    {
        readonly NativeSensorEngine _e;
        readonly int _ms;
        readonly Thread _thread;
        readonly ManualResetEvent _stop = new ManualResetEvent(false);
        public int Polls, Blanks; // Blanks: how often shown values went away
        public long PolledAt, GoneAt;
        bool _shown;
        public Loop(NativeSensorEngine e, int ms) { _e = e; _ms = ms; _thread = new Thread(Run) { IsBackground = true }; _thread.Start(); }

        void Look()
        {
            bool now = _e.Snapshot.Gpu.Available;
            if (_shown && !now) { Blanks++; Interlocked.Exchange(ref GoneAt, Stopwatch.GetTimestamp()); }
            _shown = now;
        }

        bool Wait(int ms)
        {
            var w = Stopwatch.StartNew();
            while (true)
            {
                int hit = WaitHandle.WaitAny(new WaitHandle[] { _stop, _e.GpuAttention }, (int)Math.Max(0, ms - w.ElapsedMilliseconds));
                if (hit == 0) return true;
                if (hit == WaitHandle.WaitTimeout) return false;
                _e.ServiceGpu(); Look();
            }
        }

        void Run()
        {
            while (true)
            {
                int lead = _e.GpuReadLeadMs(_ms);
                if (Wait(_ms - lead)) return;
                if (lead > 0) { _e.BeginGpuRead(lead); Look(); if (Wait(lead)) return; }
                NvidiaHelperChecks.Poll(_e); Look();
                Polls++; Interlocked.Exchange(ref PolledAt, Stopwatch.GetTimestamp());
            }
        }

        public void Dispose() { _stop.Set(); _thread.Join(); }
    }

    static double Ms(long ticks) { return ticks * 1000.0 / Stopwatch.Frequency; }

    // The helper stands still at evenly spread moments of the poll cycle. Counted from that moment, not from a request.
    static Action FreezeAt(int interval, int phases)
    {
        return () =>
        {
            double worst = 0, worstAsked = 0;
            int missed = 0;
            var lanes = Enumerable.Range(0, 4).Select(lane => new Thread(() =>
            {
                using (var c = new NvidiaHelperClient(Info("ok")))
                {
                    NativeSensorEngine e = NewEngine(c, () => 1);
                    using (var loop = new Loop(e, interval))
                        for (int k = lane; k < phases; k += 4)
                        {
                            if (!Until(15000, () => e.Snapshot.Gpu.Available)) { Interlocked.Increment(ref missed); return; }
                            long polled = Interlocked.Read(ref loop.PolledAt);
                            Until(interval * 2 + 500, () => Interlocked.Read(ref loop.PolledAt) != polled);
                            Thread.Sleep(interval * k / phases);
                            using (Process p = Process.GetProcessById(c.ProcessId))
                            {
                                IntPtr h = p.Handle;
                                long before = Interlocked.Read(ref loop.GoneAt);
                                uint answered = Seq(c);
                                long frozen = Stopwatch.GetTimestamp();
                                NtSuspendProcess(h);
                                bool gone = Until(2400, () => Interlocked.Read(ref loop.GoneAt) != before);
                                long at = Interlocked.Read(ref loop.GoneAt);
                                NtResumeProcess(h);
                                if (!gone) Interlocked.Increment(ref missed);
                                lock (typeof(Loop))
                                {
                                    if (gone) worst = Math.Max(worst, Ms(at - frozen));
                                    FieldInfo asked = typeof(NvidiaHelperClient).GetField("_openSince", Bf);
                                    if (gone && asked != null) worstAsked = Math.Max(worstAsked, Ms(at - (long)asked.GetValue(c)));
                                }
                            }
                            Thread.Sleep(300);
                        }
                }
            }) { IsBackground = true }).ToArray();
            foreach (Thread t in lanes) t.Start();
            foreach (Thread t in lanes) t.Join();
            Check(missed == 0 && worst > 0 && worst < 1000, "frozen helper, " + interval + " ms: old values gone within 1 s of the freeze (worst " + worst.ToString("0") + " ms, " + phases + " moments, " + missed + " missed; from the first unanswered message " + worstAsked.ToString("0") + " ms)");
        };
    }

    // The same watch must not disturb a working helper, and must not read the driver more often.
    static void Healthy(string mode, int interval)
    {
        using (var c = new NvidiaHelperClient(Info(mode)))
        {
            NativeSensorEngine e = NewEngine(c, () => 1);
            Set(e, "_helperWantsFan", true);
            using (var loop = new Loop(e, interval))
            {
                Until(15000, () => e.Snapshot.Gpu.Available);
                int polls = loop.Polls, reads = ((NvidiaReading)Get(e, "_nvFan")).Rpm;
                Thread.Sleep(9000);
                polls = loop.Polls - polls; reads = ((NvidiaReading)Get(e, "_nvFan")).Rpm - reads;
                Check(loop.Blanks == 0 && e.Snapshot.Gpu.Available && c.Starts == 1, "healthy " + mode + ", " + interval + " ms: never blank (" + loop.Blanks + ")");
                Check(reads >= polls - 2 && reads <= polls + 1, "healthy " + mode + ", " + interval + " ms: one driver read per poll (" + reads + "/" + polls + ")");
            }
        }
    }

    // Without any request the watch must go on by itself, ping after ping, on many clients at once.
    static void KeepsWatching()
    {
        var clients = Enumerable.Range(0, 6).Select(i => new NvidiaHelperClient(Info("ok"))).ToArray();
        try
        {
            foreach (NvidiaHelperClient c in clients) { if (!Ready(c)) { Check(false, "watch: never ready"); return; } typeof(NvidiaHelperClient).GetMethod("Watch").Invoke(c, null); }
            Thread.Sleep(8000);
            string counts = string.Join(" ", clients.Select(c => Seq(c).ToString()));
            Check(clients.All(c => Seq(c) >= 20 && Seq(c) <= 30), "watch: a message about every 300 ms (" + counts + " in 8 s)");
        }
        finally { foreach (NvidiaHelperClient c in clients) c.Dispose(); }
    }

    static void Freeze(NvidiaHelperClient c, bool on)
    {
        using (Process p = Process.GetProcessById(c.ProcessId)) { if (on) NtSuspendProcess(p.Handle); else NtResumeProcess(p.Handle); }
    }

    // The answer came, the sensor thread was busy, the helper froze: the answer is too old by the time it is looked at.
    static void UntakenAnswer()
    {
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            Check(Ready(c), "untaken answer: ready");
            c.Watch();
            c.TryAsk(NvidiaAsk.Core, 0); Thread.Sleep(150);
            Freeze(c, true);
            string loss = Loss(c, 1500);
            long at;
            Check(loss == "no-answer" && c.TakeReply(out at) == null, "untaken answer: not shown after the values were withdrawn (" + loss + ")");
        }
    }

    // Windows stops telling the power state right after a freeze: the freeze still counts.
    static void FreezeWhilePowerUnknown()
    {
        int power = 1;
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(c, () => power);
            using (var loop = new Loop(e, 2000))
            {
                Until(15000, () => e.Snapshot.Gpu.Available);
                long polled = loop.PolledAt;
                Until(5000, () => loop.PolledAt != polled);
                Thread.Sleep(1800); // the state is unknown first in the request just before the poll
                power = 0;
                Thread.Sleep(250);
                Check(e.Snapshot.Gpu.Available, "unknown power and freeze: shown at first");
                long frozen = Stopwatch.GetTimestamp();
                Freeze(c, true);
                Until(2500, () => !e.Snapshot.Gpu.Available);
                double gone = Ms(loop.GoneAt - frozen);
                Check(gone > 0 && gone < 1000, "unknown power and freeze: values gone within 1 s (" + gone.ToString("0") + " ms)");
            }
        }
    }

    // Nothing is shown any more, and the GPU may be asleep: no messages until its state is known.
    static void SilentWhilePowerUnknown()
    {
        int power = 1;
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(c, () => power);
            using (var loop = new Loop(e, 250))
            {
                Until(15000, () => e.Snapshot.Gpu.Available);
                power = 0;
                Until(2500, () => !e.Snapshot.Gpu.Available);
                Thread.Sleep(50); // a message that was already on its way
                uint before = Seq(c);
                int clears = e.GpuClears;
                Thread.Sleep(2500);
                Check(e.GpuClears == clears, "clears: none while nothing is shown (" + (e.GpuClears - clears) + ")");
                Check(!e.Snapshot.Gpu.Available && Seq(c) == before, "unknown power: no message once the values are gone (" + (Seq(c) - before) + ")");
                power = 1;
                Check(Until(3000, () => e.Snapshot.Gpu.Available), "unknown power: the values return with the state");
            }
        }
    }

    // The helper comes back late and stops again at once.
    static void FreezeAfterRecovery()
    {
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            Check(Ready(c), "second freeze: ready");
            c.Watch();
            double worst = 0;
            for (int i = 0; i < 4; i++)
            {
                Freeze(c, true);
                c.TryAsk(NvidiaAsk.Core, 0);
                bool lost = Loss(c, 1500) == "no-answer";
                Thread.Sleep(20);
                Freeze(c, false);
                bool back = Answer(c, 1000) != null;
                var w = Stopwatch.StartNew();
                Freeze(c, true);
                if (!lost || !back || Loss(c, 2000) != "no-answer") { Check(false, "second freeze: not noticed"); return; }
                worst = Math.Max(worst, w.Elapsed.TotalMilliseconds);
                Freeze(c, false);
                Thread.Sleep(400);
            }
            Check(worst < 900, "second freeze right after a late answer: noticed in time (" + worst.ToString("0") + " ms)");
        }
    }

    // The GPU falls asleep in the middle of a long interval.
    static void SleepBetweenPolls()
    {
        int power = 1;
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(c, () => power);
            using (var loop = new Loop(e, 2000))
            {
                Until(15000, () => e.Snapshot.Gpu.Available);
                long polled = loop.PolledAt;
                Until(5000, () => loop.PolledAt != polled);
                Thread.Sleep(50);
                power = 4;
                long asleep = Stopwatch.GetTimestamp();
                Thread.Sleep(20); // a message that was already on its way
                uint before = Seq(c);
                Until(2500, () => !e.Snapshot.Gpu.Available);
                double gone = Ms(loop.GoneAt - asleep);
                Check(gone > 0 && gone < 1000 && e.Snapshot.Gpu.UnavailableReason == "Uyku modunda", "asleep between two polls: values gone within 1 s (" + gone.ToString("0") + " ms)");
                Thread.Sleep(3000);
                Check(Seq(c) == before && c.Starts == 1, "asleep between two polls: not one message more (" + (Seq(c) - before) + ")");
            }
        }
    }

    // The thread of the client stands in its power query, as it does while Windows is busy with the adapter. A request made
    // meanwhile waits in the queue: the order of T-90 through the ways the engine uses, without touching a lock of the client.
    sealed class Held : IDisposable
    {
        public readonly NvidiaHelperClient C;
        public volatile bool Asleep;
        readonly ManualResetEvent _in = new ManualResetEvent(false), _go = new ManualResetEvent(false);
        public Held(string mode)
        {
            C = new NvidiaHelperClient(Info(mode));
            bool ready = Ready(C);
            C.Asleep = () => { _in.Set(); _go.WaitOne(5000); return Asleep; };
            C.Watch();
            Check(ready && _in.WaitOne(3000), "queue: held");
        }
        public void Go() { _go.Set(); }
        public void Dispose() { _go.Set(); C.Dispose(); }
    }

    // The next request that gets through, and its answer.
    static NvidiaReading Next(NvidiaHelperClient c)
    {
        return Until(3000, () => c.TryAsk(NvidiaAsk.Core, 0)) ? Answer(c, 3000) : null;
    }
    static string Count(NvidiaReading r) { return r == null ? "no answer" : (r.Rpm - 1000) + " driver reads, asked for " + (NvidiaAsk)r.Percent; }

    static void QueuedRequest()
    {
        const NvidiaAsk resets = NvidiaAsk.Resumed | NvidiaAsk.ResetProbe | NvidiaAsk.ClearTemps;
        foreach (bool keepWatch in new[] { false, true })
            using (var h = new Held("ok"))
            {
                string name = keepWatch ? "queue, unknown power: " : "queue, asleep or resumed: ";
                Check(h.C.TryAsk(NvidiaAsk.Core | resets, 0), name + "accepted");
                h.C.DiscardPending(keepWatch);
                uint before = Seq(h.C);
                h.Go();
                // The withdrawn request was no message: it must not put off the ping that is due.
                if (keepWatch) Check(Until(200, () => Seq(h.C) != before), name + "the ping that was due goes out at once");
                Thread.Sleep(keepWatch ? 0 : 500);
                if (!keepWatch) Check(Seq(h.C) == before, name + "no ping either");
                NvidiaReading r = Next(h.C);
                Check(r != null && r.Rpm == 1001, name + "a request that was not sent is not sent any more (" + Count(r) + ")");
                Check(r != null && (NvidiaAsk)r.Percent == (NvidiaAsk.Core | resets), name + "its resets go with the next one (" + Count(r) + ")");
                r = Next(h.C);
                Check(r != null && r.Rpm == 1002 && (NvidiaAsk)r.Percent == NvidiaAsk.Core, name + "and only once (" + Count(r) + ")");
                if (!keepWatch) continue;
                Freeze(h.C, true);
                var w = Stopwatch.StartNew();
                string loss = Loss(h.C, 2000);
                Check(loss == "no-answer" && w.ElapsedMilliseconds < 1000, name + "a freeze is still noticed (" + loss + ", " + w.ElapsedMilliseconds + " ms)");
                Freeze(h.C, false);
            }

        // The client itself finds the GPU asleep, before the sensor thread does.
        using (var h = new Held("ok"))
        {
            h.C.TryAsk(NvidiaAsk.Core, 0);
            h.Asleep = true; h.Go();
            Check(h.C.Attention.WaitOne(2000), "queue, client sees the sleep: the sensor thread is told");
            Thread.Sleep(200);
            h.Asleep = false;
            NvidiaReading r = Next(h.C);
            Check(r != null && r.Rpm == 1001, "queue, client sees the sleep: the request is not sent (" + Count(r) + ")");
        }

        // Too late: what the client took is sent, stays open and counts until it is answered.
        using (var c = new NvidiaHelperClient(Info("lazy")))
        {
            Check(Ready(c) && c.TryAsk(NvidiaAsk.Core | NvidiaAsk.Resumed, 0), "sent: ready");
            Thread.Sleep(100);
            c.DiscardPending(false);
            Check(!c.TryAsk(NvidiaAsk.Core, 0), "sent: the request stays open");
            Check(Answer(c, 600) == null, "sent: its answer is not used");
            NvidiaReading r = Next(c);
            Check(r != null && r.Rpm == 1002 && (NvidiaAsk)r.Percent == NvidiaAsk.Core, "sent: counted as sent, resets not repeated (" + Count(r) + ")");
        }
        // The same for a helper that never answers: the open request still ends the session.
        using (var c = new NvidiaHelperClient(Info("hang")))
        {
            Check(Ready(c) && Next(c) != null && c.TryAsk(NvidiaAsk.Core, 0), "sent, hang: ready");
            Thread.Sleep(100);
            c.DiscardPending(false);
            string loss = Loss(c, 1500);
            Check(loss == "no-answer" && Until(4000, () => (loss = c.TakeLoss()) != null) && loss == "hang", "sent, hang: noticed and ended (" + loss + ")");
        }
    }

    // The same order through the polls of the engine: asked in D0, asleep at the next look.
    static void QueuedInEngine()
    {
        int power = 1;
        bool hold = false;
        using (var inside = new ManualResetEvent(false))
        using (var go = new ManualResetEvent(false))
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(c, () =>
            {
                if (Volatile.Read(ref hold) && Thread.CurrentThread.Name == "Vitals_NvidiaHelper") { inside.Set(); go.WaitOne(5000); return 1; } // read just before
                return Volatile.Read(ref power);
            });
            Until(15000, () => { Poll(e); Thread.Sleep(20); return e.Snapshot.Gpu.Available; });
            Volatile.Write(ref hold, true);
            Check(inside.WaitOne(3000), "queue, engine: held");
            Set(e, "_helperOnce", NvidiaAsk.Resumed);
            Poll(e);
            int before = ((NvidiaReading)Get(e, "_nvFan")).Rpm;
            Volatile.Write(ref power, 4); Poll(e);
            Check(!e.Snapshot.Gpu.Available && e.Snapshot.Gpu.UnavailableReason == "Uyku modunda", "queue, engine: asleep");
            Volatile.Write(ref hold, false); go.Set();
            Thread.Sleep(200);
            Volatile.Write(ref power, 1);
            var w = Stopwatch.StartNew();
            Until(15000, () => { Poll(e); Thread.Sleep(20); return Get(e, "_nvFan") != null; });
            var r = (NvidiaReading)Get(e, "_nvFan"); // the first answer after the sleep; the engine lets it settle before it shows one
            Check(r != null && r.Rpm == before + 1, "queue, engine: nothing was read while it slept (" + (r == null ? 0 : r.Rpm - before - 1) + ")");
            Check(r != null && ((NvidiaAsk)r.Percent & NvidiaAsk.Resumed) != 0, "queue, engine: the reset after a resume is not lost");
            Until(15000, () => { Poll(e); Thread.Sleep(20); return e.Snapshot.Gpu.Available; });
            Check(e.Snapshot.Gpu.Available && c.Starts == 1 && w.ElapsedMilliseconds < 15000, "queue, engine: values back within 15 s, same helper (" + w.ElapsedMilliseconds + " ms)");
        }
    }

    static int Restarts(NvidiaHelperClient c)
    {
        object policy = typeof(NvidiaHelperClient).GetField("_policy", Bf).GetValue(c);
        return ((List<long>)typeof(NvidiaRestartPolicy).GetField("_restarts", Bf).GetValue(policy)).Count;
    }

    // Asked to start in D0, and the next look comes before the thread of the client took the request. An idle client asks for
    // nothing that could hold it, so its lock does (T-90).
    static void QueuedStart()
    {
        int power = 1;
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(c, () => power);
            object gate = typeof(NvidiaHelperClient).GetField("_gate", Bf).GetValue(c);
            Action<int> cancelled = then => { lock (gate) { power = 1; Poll(e); power = then; Poll(e); } };
            foreach (int then in new[] { 4, 2, 0 })
            {
                string name = "queued start, then " + (then == 0 ? "unknown" : "D" + (then - 1)) + ": ";
                cancelled(then);
                Thread.Sleep(300);
                Check(c.Starts == 0 && c.ProcessId == 0, name + "no helper (" + c.Starts + " starts)");
                Check(c.State == NvidiaHelperState.Idle, name + "not left starting (" + c.State + ")");
            }
            power = 4;
            for (int i = 0; i < 20; i++) { Poll(e); e.BeginGpuRead(0); e.ServiceGpu(); Thread.Sleep(10); }
            Check(c.Starts == 0 && Seq(c) == 0, "queued start: nothing while it sleeps");

            power = 1;
            var w = Stopwatch.StartNew();
            Until(15000, () => { Poll(e); Thread.Sleep(20); return Get(e, "_nvFan") != null; });
            var r = (NvidiaReading)Get(e, "_nvFan");
            Check(r != null && r.Rpm == 1001 && c.Starts == 1 && Restarts(c) == 0, "queued start: one helper and a first answer after the return (" + w.ElapsedMilliseconds + " ms, " + c.Starts + " starts)");
            Until(15000, () => { Poll(e); Thread.Sleep(20); return e.Snapshot.Gpu.Available; });
            Check(e.Snapshot.Gpu.Available && w.ElapsedMilliseconds < 15000, "queued start: values within 15 s of the return (" + w.ElapsedMilliseconds + " ms)");

            // Withdrawn starts are no tries: more of them than a window allows, and the real one still goes at once.
            c.Drop("adapter", false);
            Check(Until(3000, () => c.State == NvidiaHelperState.Idle), "queued start: session ended");
            Thread.Sleep(1200); // the wait after an ordinary end
            for (int i = 0; i < 5; i++) { cancelled(4); Thread.Sleep(20); }
            Check(c.Starts == 1 && Restarts(c) == 0, "queued start: withdrawn ones use up no restart (" + c.Starts + " starts, " + Restarts(c) + " restarts)");
            power = 1; Poll(e);
            Check(Until(3000, () => c.State == NvidiaHelperState.Ready) && c.Starts == 2 && Restarts(c) == 1, "queued start: the next real one goes at once (" + c.Starts + " starts, " + Restarts(c) + " restarts)");
        }
    }

    // Too late: the client took the start before the GPU fell asleep. That helper opens, but is asked nothing.
    static void StartTaken()
    {
        int power = 1;
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(c, () => power);
            Poll(e);
            Check(Until(3000, () => c.Starts == 1), "start taken: started");
            power = 4; Poll(e);
            Check(Until(8000, () => { Poll(e); Thread.Sleep(10); return c.State == NvidiaHelperState.Ready; }), "start taken: the helper opens");
            for (int i = 0; i < 30; i++) { Poll(e); e.ServiceGpu(); Thread.Sleep(10); }
            Check(Seq(c) == 0 && c.Starts == 1, "start taken: no message while it sleeps (" + Seq(c) + ")");
            power = 1;
            Until(15000, () => { Poll(e); Thread.Sleep(20); return Get(e, "_nvFan") != null; });
            var r = (NvidiaReading)Get(e, "_nvFan");
            Check(r != null && r.Rpm == 1001 && c.Starts == 1, "start taken: the same helper answers after the return");
        }
    }

    // D0 at the start of a look that also takes the hello, another state at its second power query. By every way into the engine.
    static void HelloAsleep(string way)
    {
        foreach (int second in new[] { 4, 1, 0 })
            using (var c = new NvidiaHelperClient(Info("ok")))
            {
                int power = 1, calls = 0;
                bool sequence = false;
                NativeSensorEngine e = NewEngine(c, () => sequence && ++calls > 1 ? second : power);
                string name = "hello by " + way + ", then " + (second == 0 ? "unknown" : "D" + (second - 1)) + ": ";
                Poll(e);
                Check(Until(8000, () => c.State == NvidiaHelperState.Ready), name + "ready");
                e.Snapshot.Gpu.UpdateTemp(45, "old");
                sequence = true;
                if (way == "ahead") e.BeginGpuRead(100); else if (way == "between") e.ServiceGpu(); else Poll(e);
                Check(calls == 2, name + "two power queries, as before (" + calls + ")");
                if (second != 4) { Check(Seq(c) == 1, name + "asked as before (" + Seq(c) + ")"); continue; }
                Check(Seq(c) == 0, name + "no request (" + Seq(c) + ")");
                Check(!e.Snapshot.Gpu.Available && e.Snapshot.Gpu.UnavailableReason == "Uyku modunda", name + "no old value, says asleep (" + e.Snapshot.Gpu.UnavailableReason + ")");
                for (int i = 0; i < 40; i++) { Poll(e); e.BeginGpuRead(0); e.ServiceGpu(); Thread.Sleep(10); }
                Check(Seq(c) == 0, name + "nor a message later (" + Seq(c) + ")");
                sequence = false;
                var w = Stopwatch.StartNew();
                Until(15000, () => { Poll(e); Thread.Sleep(20); return Get(e, "_nvFan") != null; });
                var r = (NvidiaReading)Get(e, "_nvFan");
                Check(r != null && r.Rpm == 1001 && c.Starts == 1, name + "nothing was read meanwhile, same helper (" + (r == null ? "no answer" : (r.Rpm - 1001) + " reads") + ")");
                Until(15000, () => { Poll(e); Thread.Sleep(20); return e.Snapshot.Gpu.Available; });
                Check(e.Snapshot.Gpu.Available && w.ElapsedMilliseconds < 15000, name + "values within 15 s of the return (" + w.ElapsedMilliseconds + " ms)");
            }
    }

    // The windows repaint at once only when shown values went away, not at every look while there are none.
    static void ClearsCounted()
    {
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(c, () => 1);
            using (var loop = new Loop(e, 250))
            {
                Until(15000, () => e.Snapshot.Gpu.Available);
                int before = e.GpuClears;
                Thread.Sleep(1000);
                Check(e.GpuClears == before, "clears: none while the values are fine");
                Freeze(c, true);
                Until(2500, () => !e.Snapshot.Gpu.Available);
                Thread.Sleep(1000);
                Check(!e.Snapshot.Gpu.Available && e.GpuClears == before + 1, "clears: one per loss (" + (e.GpuClears - before) + ")");
            }
        }
    }
    // The helper keeps the session for the life of this process, also when the notification works again.
    static void StaysInHelper()
    {
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(c, null);
            Until(8000, () => { Poll(e); Thread.Sleep(20); return e.Snapshot.Gpu.Available; });
            Type wt = typeof(NativeSensorEngine).GetNestedType("NvidiaHandleWatch", BindingFlags.NonPublic);
            object watch = Activator.CreateInstance(wt, true);
            wt.GetField("File").SetValue(watch, new IntPtr(5)); wt.GetField("Notify").SetValue(watch, new IntPtr(6)); wt.GetField("Path").SetValue(watch, "\\\\?\\PCI#A");
            ((System.Collections.IDictionary)Get(e, "_nvidiaWatches")).Add(1, watch);
            MethodInfo choose = typeof(NativeSensorEngine).GetMethod("ChooseDirectNvml", Bf), poll = typeof(NativeSensorEngine).GetMethod("PollNvml", Bf);
            bool direct = false;
            for (int i = 0; i < 20; i++)
            {
                if (i == 5) { Set(e, "_nvidiaGone", true); Set(e, "_nvidiaArrived", true); }
                if (i == 6) Set(e, "_nvidiaIds", new List<string>()); // the arrival looked up the real adapters
                lock (Get(e, "_pollDisposeLock"))
                {
                    poll.Invoke(e, null);
                    direct |= (bool)choose.Invoke(e, new object[] { new List<NativeSensorEngine.DisplayAdapter>() }) || (bool)Get(e, "_nvmlInitialized") || Get(e, "_nvApiFan") != null;
                }
                Thread.Sleep(20);
            }
            Check(!direct && Get(e, "_helper") == c, "a notification that works again does not bring the driver back into this process");
            Until(8000, () => { Poll(e); Thread.Sleep(20); return e.Snapshot.Gpu.Available; });
            Check(e.Snapshot.Gpu.Available && c.Starts == 2 && !(bool)Get(e, "_nvmlInitialized"), "after the return the readings come from a helper again");
        }
    }

    static List<NativeSensorEngine.DisplayAdapter> Adapters(uint problem)
    {
        return new List<NativeSensorEngine.DisplayAdapter> { new NativeSensorEngine.DisplayAdapter { InstanceId = "PCI\\VEN_10DE&DEV_0000\\TEST", Name = "Test GPU", Problem = problem, Bus = 1 } };
    }

    // A sleeping card is disabled before its first start: the other GPU takes over.
    static void DisabledWhileAsleep()
    {
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(null, () => 0);
            e.HelperFactory = () => c;
            Set(e, "_nvidiaDeferred", true);
            lock (Get(e, "_pollDisposeLock")) typeof(NativeSensorEngine).GetMethod("StartNvidiaHelper", Bf).Invoke(e, new object[] { Adapters(22) });
            Check((bool)Get(e, "_helperOff") && !(bool)Get(e, "_nvidiaDeferred") && (Get(e, "_amdAdl") != null || Get(e, "_intelIgcl") != null) && c.Starts == 0, "disabled while asleep: the other GPU is used, no helper");
        }
    }

    // The same after the helper was wanted but before it ever opened the card.
    static void StoppedBeforeOpen()
    {
        int power = 4;
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(c, () => power);
            Set(e, "_nvidiaDeferred", true);
            Poll(e);
            Set(e, "_nvidiaIds", new List<string> { "PCI\\VEN_10DE&DEV_0000\\TEST" }); // Windows does not know it: not started
            Poll(e);
            Check(!(bool)Get(e, "_helperOff"), "stopped before the first opening: a short gap changes nothing");
            Until(20000, () => { Poll(e); Thread.Sleep(50); return (bool)Get(e, "_helperOff"); });
            Check((bool)Get(e, "_helperOff") && c.Starts == 0, "stopped before the first opening: the other GPU is used");
        }
    }

    // An error in the request between two polls is an error like any other in the poll loop.
    static void ErrorBetweenPolls()
    {
        int calls = 0;
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(c, () => { Interlocked.Increment(ref calls); throw new InvalidOperationException(); });
            Type t = typeof(TempPulseAppContext);
            object app = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t);
            GC.SuppressFinalize(app);
            var stop = new ManualResetEventSlim(false);
            t.GetField("_engine", Bf).SetValue(app, e);
            t.GetField("_stopEvent", Bf).SetValue(app, stop);
            t.GetField("_settings", Bf).SetValue(app, new AppSettings { PollIntervalMs = 500 });
            var loop = new Thread(() => t.GetMethod("PollLoop", Bf).Invoke(app, null)) { IsBackground = true };
            loop.Start();
            Until(5000, () => calls >= 3);
            Check(calls >= 3 && loop.IsAlive, "an error between two polls does not end the poll loop (" + calls + ")");
            stop.Set();
            Check(loop.Join(3000), "and it still ends when asked");
        }
    }

    // MSYS and npm shells pass on both "Path" and "PATH"; .NET then refuses to list the environment.
    static void BadEnvironment()
    {
        int asked = 0;
        using (var c = new NvidiaHelperClient(s =>
        {
            ProcessStartInfo psi = Info("ok")(s);
            if (asked++ == 0) typeof(ProcessStartInfo).GetField("environmentVariables", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(psi, new BadVariables());
            return psi;
        }))
            Check(Ready(c) && c.Starts == 1, "starts without the heap settings when the environment cannot be read");
    }

    sealed class BadVariables : System.Collections.Specialized.StringDictionary
    {
        public override string this[string key] { get { throw new ArgumentException("duplicate"); } set { throw new ArgumentException("duplicate"); } }
    }

    // NVML does not work: the other GPU takes over, and a later loss does not touch it.
    static void EngineOther()
    {
        using (var c = new NvidiaHelperClient(Info("ok")))
        {
            NativeSensorEngine e = NewEngine(c, null);
            Check(Ready(c), "other GPU: ready");
            Set(e, "_helperOff", true);
            e.Snapshot.Gpu.UpdateTemp(45, "other");
            Set(e, "_nvidiaGone", true);
            using (Process p = Process.GetProcessById(c.ProcessId)) p.Kill();
            Check(c.Attention.WaitOne(2000), "other GPU: the end is signalled");
            for (int i = 0; i < 5; i++) { e.ServiceGpu(); e.BeginGpuRead(100); Thread.Sleep(20); }
            Check(e.Snapshot.Gpu.Available && c.Starts == 1, "another GPU in use is not blanked by the NVIDIA card");
        }
    }
}
