using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using TempPulse;

/// <summary>
/// Stand-in for Vitals.exe in Run-UpdaterE2E.ps1: the real updater code in the order Program.Main uses it, without
/// sensors, windows, settings or registry. Behaviour comes from E2E_* environment variables.
/// </summary>
static class FakeVitals
{
#if VERSION_C
    const string Version = "C";
#elif VERSION_B
    const string Version = "B";
#else
    const string Version = "A";
#endif

    [DllImport("kernel32.dll")]
    static extern uint SetErrorMode(uint mode);

    static string Env(string name) { return Environment.GetEnvironmentVariable("E2E_" + name) ?? ""; }

    static void Log(string text)
    {
        for (int i = 0; i < 50; i++)
        {
            try { File.AppendAllText(Env("LOG"), Version + " " + text + "\n"); return; }
            catch (IOException) { Thread.Sleep(20); }
        }
    }

    // The NVIDIA helper runs from the same EXE. No driver here: only its process, its file lock and its end matter.
    sealed class NoDriver : INvidiaDriver
    {
        public int Open(out string name, out int bus) { name = "Test GPU"; bus = 1; return 0; }
        public NvidiaReading Read(NvidiaAsk ask) { return new NvidiaReading { TempRc = 0, Temp = 50 }; }
    }

    static NvidiaHelperClient StartHelper()
    {
        var helper = new NvidiaHelperClient(null);
        for (int i = 0; i < 1500 && helper.State != NvidiaHelperState.Ready; i++) { helper.TryStart(); Thread.Sleep(10); }
        if (helper.State != NvidiaHelperState.Ready) { Log("no-gpu-helper"); throw new InvalidOperationException("GPU helper did not start"); }
        return helper;
    }

    static void Main(string[] args)
    {
        SetErrorMode(0x8003); // no crash dialogs during the test
        if (Array.IndexOf(args, NvidiaHelperServer.Arg) >= 0) { NvidiaHelperServer.Run(args, new NoDriver()); return; }
        string cut = Env("CUT");
        if (cut.Length > 0)
            UpdateInstaller.StepHook = s => { if (s == cut) { Log("cut " + s); Process.GetCurrentProcess().Kill(); Thread.Sleep(Timeout.Infinite); } };

        int code;
        if (UpdateInstaller.TryRunHelper(args, out code))
        {
            Log("helper-exit " + code);
            Environment.ExitCode = code;
            return;
        }

        string self = Process.GetCurrentProcess().MainModule.FileName, reason = null;
        foreach (string a in args) reason = UpdateInstaller.ParseFailedReason(a) ?? reason;
        bool created;
        using (var mutex = new Mutex(true, "Local\\VitalsE2E_" + Env("ID"), out created))
        {
            if (!created) { Log("second-instance"); return; }
            Log("start " + string.Join(" ", args));
            UpdateStartup startup = UpdateInstaller.OnStartup(reason == null);
            if (startup == UpdateStartup.RollbackStarted) { Log("rollback-requested"); return; }
            if (startup == UpdateStartup.RestoreBlocked) { Log("restore-blocked"); reason = "rollback"; }
            NvidiaHelperClient gpu = StartHelper();

            if (Array.IndexOf(args, "--update") >= 0)
            {
                byte[] data = File.ReadAllBytes(Env("NEW"));
                string sha;
                using (var h = SHA256.Create()) sha = BitConverter.ToString(h.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
                if (!UpdateInstaller.IsInstallWritable(self)) { Log("not-writable"); return; }
                try { UpdateInstaller.PrepareAndLaunch(self, data, sha); }
                catch (Exception ex) { Log("prepare-failed " + ex.Message); return; }
                Log("handed-over");
                int close;
                if (int.TryParse(Env("CLOSE_MS"), out close)) Thread.Sleep(close);
                UpdateInstaller.OnCleanExit();
                gpu.Dispose();
                Log("closed");
                return;
            }

            string mode = Version == Env("BAD_VERSION") && reason == null ? Env("MODE") : "";
            if (mode == "throw") throw new InvalidOperationException("test crash");
            if (mode == "uithrow")
            {
                UpdateInstaller.GuardUiExceptions();
                var timer = new System.Windows.Forms.Timer { Interval = 500 };
                timer.Tick += (s, e) => { throw new InvalidOperationException("test UI crash"); };
                timer.Start();
                System.Windows.Forms.Application.Run();
                return;
            }
            if (mode == "slow") Thread.Sleep(45000); // first sensor cycle
            var clock = Stopwatch.StartNew();
            string journal = new UpdatePaths(self).Journal;
            while (clock.ElapsedMilliseconds < 15000 && (File.Exists(journal) || clock.ElapsedMilliseconds < 3000))
            {
                UpdateInstaller.OnUiRefreshed();
                Thread.Sleep(100);
            }
            Thread.Sleep(2500); // background cleanup
            Log("ran");
            UpdateInstaller.OnCleanExit();
            gpu.Dispose();
        }
    }
}
