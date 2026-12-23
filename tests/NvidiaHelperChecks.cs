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
            // The fault of KI-14: an access violation inside native code.
            if (_mode == "crash" && _reads == 2) RtlMoveMemory(new IntPtr(0x7FFF0000000), new IntPtr(0x7FFE0000000), new IntPtr(8));
            return Reading();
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
        if (Array.IndexOf(new[] { "ok", "openhang", "nonvml", "hang", "slow", "crash" }, mode) >= 0) NvidiaHelperServer.Run(args, new FakeDriver(mode));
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
        CoverageChecks();
        var errors = new List<Exception>();
        var threads = new Action[] { OnlyOne, BadEnvironment, EngineUnknownPower, EngineGuardLost, Normal, Crash, Hang, OpenHang, Slow, Repeat, Liars, NoStart, Orphans, () => Engine("ok"), () => Engine("crash"), () => Engine("hang"), EngineSleep, EngineOther }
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
            c.TryAsk(NvidiaAsk.Core, 0); c.DiscardPending(); Thread.Sleep(300);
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
