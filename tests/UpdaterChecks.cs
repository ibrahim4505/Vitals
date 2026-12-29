using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using TempPulse;

/// <summary>
/// T-9: the updater on real files in a temporary folder. Processes and the clock are simulated here;
/// tests\Updater\Run-UpdaterE2E.ps1 runs the same code with real processes.
/// </summary>
static class UpdaterChecks
{
    sealed class Interrupted : Exception { }

    sealed class Child : IUpdateChild
    {
        public Func<int?> Exit = () => null;
        public bool HasExited { get { return Exit() != null; } }
        public int ExitCode { get { return Exit().Value; } }
    }

    sealed class Host : IUpdateHost
    {
        public bool ParentExits = true;
        public Action OnParentWait, OnSleep;
        public Func<string, string, IUpdateChild> OnLaunch;
        public readonly List<string> Launches = new List<string>();
        public long SleptMs;
        public bool RefuseStart; // Windows starts nothing, whatever the arguments are
        public bool StartedForeign; // neither the old nor the new version was in the file that was started

        public bool WaitForParentExit(int timeoutMs) { if (OnParentWait != null) OnParentWait(); return ParentExits; }
        public void Sleep(int ms) { SleptMs += ms; if (OnSleep != null) OnSleep(); }
        public IUpdateChild Launch(string exe, string args)
        {
            Launches.Add(Path.GetFileName(exe) + "|" + args);
            if (!Is(exe, Old) && !Is(exe, New)) StartedForeign = true;
            if (RefuseStart) throw new System.ComponentModel.Win32Exception(5);
            // The answer to "--update-failed" is a normal start of the old version.
            return args.Length == 0 && OnLaunch != null ? OnLaunch(exe, args) : new Child();
        }
    }

    static Action<bool, string> _check;
    static void Check(bool ok, string name) { _check(ok, "updater: " + name); }

    static byte[] FakePe(byte seed)
    {
        var d = new byte[210 * 1024];
        for (int i = 512; i < d.Length; i++) d[i] = (byte)(seed + i % 251);
        d[0] = (byte)'M'; d[1] = (byte)'Z'; d[0x3C] = 0x80;
        d[0x80] = (byte)'P'; d[0x81] = (byte)'E';
        d[0x84] = 0x64; d[0x85] = 0x86; d[0x98] = 0x0B; d[0x99] = 0x02;
        return d;
    }

    static string Sha(byte[] d)
    {
        using (var s = System.Security.Cryptography.SHA256.Create())
            return BitConverter.ToString(s.ComputeHash(d)).Replace("-", "").ToLowerInvariant();
    }

    static readonly byte[] Old = FakePe(1), New = FakePe(77);
    static readonly string OldSha = Sha(Old), NewSha = Sha(New);
    const int CrashCode = unchecked((int)0xE0434352);
    static string _root;
    static int _n;

    static UpdatePaths Install()
    {
        // Every character that broke the old cmd script, plus Turkish letters.
        string dir = Path.Combine(_root, "Kurulum %TEMP% (a&b)! ^ 'ğüşİ' " + (++_n));
        Directory.CreateDirectory(dir);
        var p = new UpdatePaths(Path.Combine(dir, "Vitals.exe"));
        File.WriteAllBytes(p.Target, Old);
        return p;
    }

    static bool Is(string path, byte[] data) { return File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(data); }
    static bool Whole(UpdatePaths p) { return Is(p.Target, Old) || Is(p.Target, New); }

    static bool Eventually(Func<bool> f)
    {
        for (var c = Stopwatch.StartNew(); c.ElapsedMilliseconds < 15000; Thread.Sleep(20)) if (f()) return true;
        return f();
    }

    static bool OnlyTarget(UpdatePaths p)
    {
        return Eventually(() => { var f = Directory.GetFiles(Path.GetDirectoryName(p.Target)); return f.Length == 1 && f[0] == p.Target; });
    }

    static UpdatePaths Staged()
    {
        UpdatePaths p = Install();
        UpdateInstaller.Stage(p, New, NewSha);
        return p;
    }

    static int Apply(UpdatePaths p, Host h) { return UpdateInstaller.RunApply(p, OldSha, NewSha, h); }

    static UpdateStartup Start(UpdatePaths p, bool allowRollback, Host recover)
    {
        // OnStartup swallows exceptions, so an unwanted rollback is recorded here and not thrown.
        bool unwanted = false;
        UpdateStartup result = UpdateInstaller.OnStartup(p.Target, allowRollback, (q, args) =>
        {
            unwanted = recover == null || args != UpdateInstaller.RecoverArg;
            if (!unwanted) UpdateInstaller.RunRecover(q, recover);
        });
        if (unwanted) Check(false, "a rollback was requested where none is allowed");
        return result;
    }

    public static void Run(Action<bool, string> check)
    {
        _check = check;
        _root = Path.Combine(Path.GetTempPath(), "VitalsUpdaterChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        try
        {
            Names();
            Success();
            FailedStart();
            SlowStart();
            NotApplied();
            Rejected();
            Unverified();
            Interruptions();
            RollbackInterruptions();
            StartCounter();
            BlockedRollback();
            UnwrittenRollback();
            RollbackRecord();
            UnrecordedRollback();
            RacedRollback();
            UnreadableJournal();
            SameTimesJournal();
            OtherFiles();
            Messages();
        }
        finally
        {
            UpdateInstaller.StepHook = null;
            Directory.Delete(_root, true);
        }
    }

    static void Names()
    {
        var p = new UpdatePaths(@"C:\Araçlar 100% (x&y)\Vitals.exe");
        Check(UpdatePaths.FromBackup(p.Backup).Target == p.Target, "the helper derives its target from its own path");
        Check(UpdatePaths.FromBackup(p.Target) == null && UpdatePaths.FromBackup(@"C:\Araçlar\.update-backup.exe") == null &&
            UpdatePaths.FromBackup(null) == null, "any other EXE is not a helper");
        var other = new UpdatePaths(@"C:\Araçlar 100% (x&y)\Vitals 2.exe");
        Check(other.Backup != p.Backup && other.Journal != p.Journal && other.Lock != p.Lock, "two installations in one folder do not share files");

        var j = UpdateJournal.Parse(new UpdateJournal { OldSha = OldSha, NewSha = NewSha, Starts = 2 }.Format());
        Check(j != null && j.OldSha == OldSha && j.NewSha == NewSha && j.Starts == 2, "journal round trip");
        Check(UpdateJournal.Parse("") == null && UpdateJournal.Parse("vitals-update=1\nold=x\nnew=y\nstarts=0") == null &&
            UpdateJournal.Parse(new UpdateJournal { OldSha = OldSha, NewSha = NewSha }.Format().Replace("starts=0", "starts=-1")) == null, "damaged journal is refused");
        // run.ps1 compiles src\*.cs, the release build a fixed list: a file missing there breaks only the release.
        string repo = Environment.GetEnvironmentVariable("VITALS_REPO_ROOT"), build = File.ReadAllText(Path.Combine(repo, "build.ps1"));
        foreach (string f in Directory.GetFiles(Path.Combine(repo, "src"), "*.cs"))
            Check(build.Contains("\"src\\" + Path.GetFileName(f) + "\""), "build.ps1 compiles " + Path.GetFileName(f));
        string src = File.ReadAllText(Path.Combine(Environment.GetEnvironmentVariable("VITALS_REPO_ROOT"), "src", "UpdateChecker.cs"));
        src += File.ReadAllText(Path.Combine(Environment.GetEnvironmentVariable("VITALS_REPO_ROOT"), "src", "UpdateInstaller.cs"));
        Check(!src.Contains("\"cmd") && !src.Contains(".cmd\""), "no command script is written or started");
    }

    static void Success()
    {
        UpdatePaths p = Staged();
        Check(Is(p.Target, Old) && Is(p.Backup, Old) && Is(p.Staged, New), "staging leaves the installed EXE alone and backs it up");
        bool backupAtLaunch = false;
        int polls = 0;
        var h = new Host();
        h.OnLaunch = (exe, args) =>
        {
            backupAtLaunch = Is(p.Backup, Old) && File.Exists(p.Journal) && Is(p.Target, New);
            Start(p, true, null);
            return new Child { Exit = () => { if (++polls == 5) UpdateInstaller.ConfirmPending(); return null; } };
        };
        Check(Apply(p, h) == UpdateInstaller.ExitOk && Is(p.Target, New), "a healthy new version stays");
        Check(backupAtLaunch, "the backup exists while the new version is unproven");
        Check(h.Launches.Count == 1 && h.Launches[0] == "Vitals.exe|", "the new version is started once");
        UpdateInstaller.CleanLeftovers(p);
        Check(OnlyTarget(p), "nothing is left after a healthy start");
    }

    static void FailedStart()
    {
        UpdatePaths p = Staged();
        var h = new Host { OnLaunch = (e, a) => new Child { Exit = () => CrashCode } };
        Check(Apply(p, h) == UpdateInstaller.ExitRolledBack && Is(p.Target, Old), "a crashing new version is rolled back at once");
        Check(h.Launches.Count == 2 && h.Launches[1] == "Vitals.exe|--update-failed=launch", "the old version opens with the reason");
        Check(Start(p, false, null) == UpdateStartup.Normal && OnlyTarget(p), "the old version removes the leftovers");

        p = Staged();
        h = new Host { OnLaunch = (e, a) => { throw new System.ComponentModel.Win32Exception(5); } };
        Check(Apply(p, h) == UpdateInstaller.ExitRolledBack && Is(p.Target, Old), "a new version that cannot be started is rolled back");

        p = Staged();
        h = new Host { OnLaunch = (e, a) => { File.Delete(p.Target); throw new FileNotFoundException(); } };
        Check(Apply(p, h) == UpdateInstaller.ExitRolledBack && Is(p.Target, Old), "a new version removed by a scanner is replaced by the old one");
    }

    static void SlowStart()
    {
        UpdatePaths p = Staged();
        var h = new Host { OnLaunch = (e, a) => new Child() };
        Check(Apply(p, h) == UpdateInstaller.ExitOk && Is(p.Target, New) && h.Launches.Count == 1, "a slow start alone never rolls back");
        Check(h.SleptMs >= 9 * 60 * 1000 && Is(p.Backup, Old) && File.Exists(p.Journal), "the backup outlives the watch while nothing is confirmed");
        UpdateInstaller.CleanLeftovers(p);
        Check(Is(p.Backup, Old), "cleanup never takes the backup of an unconfirmed version");
        Check(Start(p, true, null) == UpdateStartup.Normal && UpdateInstaller.ConfirmPending(), "a late confirmation still works");

        p = Staged();
        h = new Host { OnLaunch = (e, a) => new Child { Exit = () => 0 } };
        Check(Apply(p, h) == UpdateInstaller.ExitOk && Is(p.Target, New) && File.Exists(p.Journal) && Is(p.Backup, Old),
            "a deliberate exit is not a crash and keeps the backup");

        // Ended by the user or by Windows: task manager, Process.Kill, sign-out, console close.
        foreach (int code in new[] { 1, -1, 0x40010004, unchecked((int)0xC000013A), unchecked((int)0xC000026B), unchecked((int)0xC0000142) })
        {
            p = Staged();
            h = new Host { OnLaunch = (e, a) => new Child { Exit = () => code } };
            Check(Apply(p, h) == UpdateInstaller.ExitOk && Is(p.Target, New) && Is(p.Backup, Old) && File.Exists(p.Journal),
                "ending a slow new version is not a crash (exit code " + code.ToString("X") + ")");
        }
        foreach (int code in new[] { unchecked((int)0xC0000005), unchecked((int)0xC0000409), unchecked((int)0xE0434352), unchecked((int)0x80131623), unchecked((int)0x80131506), unchecked((int)0xE06D7363) })
        {
            p = Staged();
            h = new Host { OnLaunch = (e, a) => new Child { Exit = () => code } };
            Check(Apply(p, h) == UpdateInstaller.ExitRolledBack && Is(p.Target, Old), "a crash rolls back at once (exit code " + code.ToString("X") + ")");
        }
    }

    static void NotApplied()
    {
        UpdatePaths p = Staged();
        var h = new Host { ParentExits = false };
        Check(Apply(p, h) == UpdateInstaller.ExitNotApplied && Is(p.Target, Old) && h.Launches.Single() == "Vitals.exe|--update-failed=timeout",
            "an app that does not close leaves the installation unchanged");

        p = Staged();
        h = new Host();
        using (new FileStream(p.Target, FileMode.Open, FileAccess.Read, FileShare.Read))
            Check(Apply(p, h) == UpdateInstaller.ExitNotApplied, "a permanently locked EXE is given up");
        Check(Is(p.Target, Old) && h.Launches.Single() == "Vitals.exe|--update-failed=locked" && h.SleptMs < 60000, "the locked EXE is unchanged and reported");
        Check(Start(p, false, null) == UpdateStartup.Normal && OnlyTarget(p), "leftovers go after a lock");

        p = Staged();
        h = new Host { OnLaunch = (e, a) => { Start(p, true, null); UpdateInstaller.ConfirmPending(); return new Child(); } };
        var scan = new FileStream(p.Target, FileMode.Open, FileAccess.Read, FileShare.Read);
        int sleeps = 0;
        h.OnSleep = () => { if (++sleeps == 4) scan.Dispose(); };
        Check(Apply(p, h) == UpdateInstaller.ExitOk && Is(p.Target, New) && sleeps == 4, "a temporary antivirus lock is waited out");

        p = Staged();
        using (UpdateInstaller.AcquireLock(p, 1, null))
        {
            h = new Host();
            Check(Apply(p, h) == UpdateInstaller.ExitNotApplied && Is(p.Target, Old), "a second updater of the same installation does nothing");
            Check(UpdateInstaller.AcquireLock(p, 1, null) == null, "the update lock is exclusive");
        }
    }

    static void Rejected()
    {
        UpdatePaths p = Staged();
        var h = new Host();
        Check(UpdateInstaller.RunApply(p, NewSha, NewSha, h) == UpdateInstaller.ExitRejected &&
            UpdateInstaller.RunApply(p, OldSha, OldSha, h) == UpdateInstaller.ExitRejected &&
            UpdateInstaller.RunApply(p, OldSha, null, h) == UpdateInstaller.ExitRejected, "wrong hashes are refused");
        File.WriteAllBytes(p.Target, FakePe(9));
        Check(Apply(p, h) == UpdateInstaller.ExitRejected && Is(p.Target, FakePe(9)), "an EXE the helper is not a copy of is refused");

        p = Staged();
        File.WriteAllBytes(p.Staged, FakePe(9));
        Check(Apply(p, h) == UpdateInstaller.ExitRejected && Is(p.Target, Old), "a changed download is refused");
        byte[] notPe = new byte[300 * 1024];
        File.WriteAllBytes(p.Staged, notPe);
        Check(UpdateInstaller.RunApply(p, OldSha, Sha(notPe), h) == UpdateInstaller.ExitRejected && Is(p.Target, Old), "a file that is not a 64-bit EXE is refused even with a matching hash");
        Check(h.Launches.Count == 0 && !File.Exists(p.Journal), "a refused helper starts nothing");

        p = Staged();
        h = new Host { OnParentWait = () => File.WriteAllBytes(p.Staged, FakePe(9)) };
        Check(Apply(p, h) == UpdateInstaller.ExitNotApplied && Is(p.Target, Old) && h.Launches.Single() == "Vitals.exe|--update-failed=io",
            "a download changed after the first check never becomes active");

        p = Staged();
        h = new Host { OnParentWait = () => File.WriteAllBytes(p.Target, FakePe(9)) };
        Check(Apply(p, h) == UpdateInstaller.ExitNotApplied && Is(p.Target, FakePe(9)), "an EXE replaced by the user meanwhile is not overwritten");

        // The old version was opened again before the helper got the lock, and tidied the update away.
        p = Staged();
        h = new Host { OnParentWait = () => File.Delete(p.Journal), OnLaunch = (e, a) => new Child { Exit = () => CrashCode } };
        Check(Apply(p, h) == UpdateInstaller.ExitNotApplied && Is(p.Target, Old), "without its journal the helper never swaps");

        p = Staged();
        File.SetAttributes(p.Target, FileAttributes.ReadOnly);
        Check(!UpdateInstaller.IsInstallWritable(p.Target), "a read-only EXE is refused before the download");
        File.SetAttributes(p.Target, FileAttributes.Normal);

        p = Staged();
        UpdateInstaller.WriteJournal(p, new UpdateJournal { OldSha = OldSha, NewSha = NewSha });
        bool threw = false;
        try { UpdateInstaller.PrepareAndLaunch(p.Target, New, NewSha); } catch (IOException) { threw = true; }
        Check(threw && Is(p.Backup, Old) && File.Exists(p.Journal), "a new update does not take the backup of an unconfirmed one");
        threw = false;
        try { UpdateInstaller.PrepareAndLaunch(Install().Target, New, OldSha); } catch (System.Security.Cryptography.CryptographicException) { threw = true; }
        Check(threw, "an unverified payload is never staged");
    }

    // KI-15: the helper may be elevated. It must not start a file in the place of Vitals.exe that it cannot identify.
    static void Unverified()
    {
        byte[] foreign = FakePe(9);
        Func<IUpdateChild> crash = () => new Child { Exit = () => CrashCode };

        UpdatePaths p = Staged();
        var h = new Host { OnParentWait = () => File.WriteAllBytes(p.Target, foreign) };
        UpdateInstaller.Refused = null;
        int rc = Apply(p, h);
        Check(!h.StartedForeign && h.Launches.Count == 0 && UpdateInstaller.Refused == "changed" && rc == UpdateInstaller.ExitNotApplied, "KI-15: an EXE changed while the app closes is not started");
        Check(Is(p.Target, foreign) && Is(p.Backup, Old), "KI-15: it is not overwritten and the backup stays (closing)");
        File.Delete(p.Target);
        Check(UpdateInstaller.RunRecover(p, new Host()) == UpdateInstaller.ExitRolledBack && Is(p.Target, Old), "KI-15: deleting it and opening the backup restores the old version (closing)");

        p = Staged();
        h = new Host();
        UpdateInstaller.StepHook = s => { if (s == "swapped") File.WriteAllBytes(p.Target, foreign); };
        UpdateInstaller.Refused = null;
        rc = Apply(p, h);
        UpdateInstaller.StepHook = null;
        Check(!h.StartedForeign && h.Launches.Count == 0 && UpdateInstaller.Refused == "changed" && rc == UpdateInstaller.ExitRollbackFailed, "KI-15: an EXE changed right after the swap is not started");
        Check(Is(p.Target, foreign) && Is(p.Backup, Old) && File.Exists(p.Journal), "KI-15: backup and journal stay (swapped)");
        File.Delete(p.Target);
        Check(UpdateInstaller.RunRecover(p, new Host()) == UpdateInstaller.ExitRolledBack && Is(p.Target, Old), "KI-15: deleting it and opening the backup restores the old version (swapped)");

        p = Staged();
        h = new Host { OnLaunch = (e, a) => crash() };
        UpdateInstaller.StepHook = s => { if (s == "launched") File.WriteAllBytes(p.Target, foreign); };
        UpdateInstaller.Refused = null;
        rc = Apply(p, h);
        UpdateInstaller.StepHook = null;
        Check(!h.StartedForeign && h.Launches.Count == 1 && UpdateInstaller.Refused == "changed" && rc == UpdateInstaller.ExitRollbackFailed, "KI-15: an EXE changed after the new version crashed is not started");
        Check(Is(p.Target, foreign) && Is(p.Backup, Old) && File.Exists(p.Journal), "KI-15: backup and journal stay (crashed)");

        p = Staged();
        h = new Host { OnLaunch = (e, a) => crash() };
        UpdateInstaller.StepHook = s => { if (s == "restored") File.WriteAllBytes(p.Target, foreign); };
        UpdateInstaller.Refused = null;
        rc = Apply(p, h);
        UpdateInstaller.StepHook = null;
        Check(!h.StartedForeign && h.Launches.Count == 1 && UpdateInstaller.Refused == "changed" && rc == UpdateInstaller.ExitRollbackFailed && Is(p.Backup, Old), "KI-15: an EXE changed right after the restore is not started");

        foreach (string journal in new[] { "valid", "damaged", "none" })
        {
            p = Staged();
            File.WriteAllBytes(p.Target, foreign);
            if (journal == "valid") UpdateInstaller.WriteJournal(p, new UpdateJournal { OldSha = OldSha, NewSha = NewSha });
            if (journal == "damaged") File.WriteAllText(p.Journal, "damaged");
            h = new Host();
            UpdateInstaller.Refused = null;
            rc = UpdateInstaller.RunRecover(p, h);
            Check(!h.StartedForeign && Is(p.Backup, Old), "KI-15: opening the backup never starts an unknown EXE (journal " + journal + ")");
            if (journal == "damaged") Check(rc == UpdateInstaller.ExitRolledBack && Is(p.Target, Old), "KI-15: with a damaged journal it still restores");
            else Check(UpdateInstaller.Refused == "changed" && rc == UpdateInstaller.ExitNotApplied && h.Launches.Count == 0 && Is(p.Target, foreign), "KI-15: it reports the unknown EXE (journal " + journal + ")");
        }

        // Restore blocked with a damaged journal: what is installed cannot be identified by its own hash.
        p = Staged();
        File.WriteAllBytes(p.Target, foreign);
        File.WriteAllText(p.Journal, "damaged");
        h = new Host();
        UpdateInstaller.Refused = null;
        using (new FileStream(p.Target, FileMode.Open, FileAccess.Read, FileShare.Read)) rc = UpdateInstaller.RunRecover(p, h);
        Check(!h.StartedForeign && UpdateInstaller.Refused == "changed" && rc == UpdateInstaller.ExitRollbackFailed && Is(p.Backup, Old), "KI-15: a blocked restore with a damaged journal does not start an unknown EXE");

        p = Staged();
        File.WriteAllBytes(p.Target, foreign);
        UpdateInstaller.WriteJournal(p, new UpdateJournal { OldSha = OldSha, NewSha = NewSha });
        h = new Host();
        UpdateInstaller.Refused = null;
        using (UpdateInstaller.AcquireLock(p, 1, null)) rc = UpdateInstaller.RunRecover(p, h);
        Check(!h.StartedForeign && UpdateInstaller.Refused == "changed" && rc == UpdateInstaller.ExitNotApplied, "KI-15: without the update lock an unknown EXE is not started either");

        // The checked bytes are the started bytes: nobody can write in between.
        p = Staged();
        bool wrote = false;
        Action<string> overwrite = f => { try { File.WriteAllBytes(f, foreign); wrote = true; } catch (IOException) { } };
        Apply(p, new Host { OnLaunch = (e, a) => { overwrite(p.Target); return new Child(); } });
        Check(!wrote && Is(p.Target, New), "KI-15: the EXE cannot be changed between check and start");
        for (int i = 0; i < UpdateInstaller.MaxUnconfirmedStarts; i++) Start(p, true, null);
        bool asked = false;
        wrote = false;
        UpdateInstaller.OnStartup(p.Target, true, (q, args) => { asked = true; overwrite(q.Backup); });
        Check(asked && !wrote && Is(p.Backup, Old), "KI-15: the backup cannot be changed between check and start");

        // Known versions still start, also when a scanner holds the file for a moment.
        p = Staged();
        FileStream scan = null;
        h = new Host();
        h.OnSleep = () => { if (scan != null) { scan.Dispose(); scan = null; } };
        UpdateInstaller.StepHook = s => { if (s == "swapped") scan = new FileStream(p.Target, FileMode.Open, FileAccess.Read, FileShare.None); };
        UpdateInstaller.Refused = null;
        rc = Apply(p, h);
        UpdateInstaller.StepHook = null;
        Check(UpdateInstaller.Refused == null && rc == UpdateInstaller.ExitOk && h.Launches.Count == 1 && Is(p.Target, New), "KI-15: a short scanner lock does not stop the new version");
        p = Staged();
        UpdateInstaller.StepHook = s => { if (s == "swapped") File.Delete(p.Target); };
        h = new Host();
        UpdateInstaller.Refused = null;
        rc = Apply(p, h);
        UpdateInstaller.StepHook = null;
        Check(rc == UpdateInstaller.ExitRolledBack && Is(p.Target, Old) && h.Launches.Single() == "Vitals.exe|--update-failed=launch", "KI-15: a new version removed before its start is replaced by the old one");

        // An unchanged EXE that something holds, or that Windows refuses to start: no word about a changed file.
        p = Staged();
        h = new Host { ParentExits = false };
        h.OnParentWait = () => scan = new FileStream(p.Target, FileMode.Open, FileAccess.Read, FileShare.None);
        UpdateInstaller.Refused = null;
        rc = Apply(p, h);
        scan.Dispose();
        Check(rc == UpdateInstaller.ExitNotApplied && h.Launches.Count == 0 && UpdateInstaller.Refused == "busy" && Is(p.Target, Old), "KI-15: an EXE held by another program is reported as busy, not as changed");
        p = Staged();
        h = new Host { OnLaunch = (e, a) => { throw new System.ComponentModel.Win32Exception(5); } };
        UpdateInstaller.Refused = null;
        rc = UpdateInstaller.RunRecover(p, h);
        Check(h.Launches.Count == 1 && UpdateInstaller.Refused == "busy", "KI-15: a known EXE that Windows does not start is reported");
        Check(rc == UpdateInstaller.ExitNotApplied, "KI-24: a refused start is no success (exit " + rc + ")");
        Check(Is(p.Target, Old) && Is(p.Backup, Old), "KI-24: the installed EXE and the backup stay");
        // The next attempt is judged on its own.
        rc = UpdateInstaller.RunRecover(p, new Host());
        Check(rc == UpdateInstaller.ExitOk && UpdateInstaller.Refused == null, "KI-24: a later start that works is a success again (exit " + rc + ")");

        // The files were restored, only the start failed: the exit code tells the first, the message the second.
        p = Staged();
        h = new Host { RefuseStart = true };
        UpdateInstaller.Refused = null;
        rc = Apply(p, h);
        Check(rc == UpdateInstaller.ExitRolledBack && UpdateInstaller.Refused == "busy" && Is(p.Target, Old) && Is(p.Backup, Old), "KI-24: a restore stays a restore when the old version cannot be started (update, exit " + rc + ")");
        p = Staged();
        File.WriteAllBytes(p.Target, New);
        UpdateInstaller.WriteJournal(p, new UpdateJournal { OldSha = OldSha, NewSha = NewSha });
        UpdateInstaller.Refused = null;
        rc = UpdateInstaller.RunRecover(p, new Host { RefuseStart = true });
        Check(rc == UpdateInstaller.ExitRolledBack && UpdateInstaller.Refused == "busy" && Is(p.Target, Old) && Is(p.Backup, Old), "KI-24: a restore stays a restore when the old version cannot be started (by hand, exit " + rc + ")");

        foreach (bool en in new[] { true, false })
            Check(UpdateInstaller.FailureMessage("busy", en) != UpdateInstaller.FailureMessage("locked", en) && !UpdateInstaller.FailureMessage("busy", en).Contains("update-backup"), "KI-15: busy has its own message (" + (en ? "en" : "tr") + ")");
        foreach (bool en in new[] { true, false })
            Check(UpdateInstaller.FailureMessage("changed", en).Contains("update-backup") && UpdateInstaller.FailureMessage("changed", en) != UpdateInstaller.FailureMessage("rollback", en),
                "KI-15: the helper has its own message (" + (en ? "en" : "tr") + ")");
    }

    // The process dies (power loss, kill) right after each step; then the user simply opens Vitals again.
    static void Interruptions()
    {
        string[] steps = { "staged", "backup", "journal", "parent-exited", "replace-verified", "swapped", "launched" };
        foreach (string step in steps)
            foreach (bool newWorks in new[] { true, false })
            {
                string at = " (cut after " + step + ", new version " + (newWorks ? "works" : "crashes") + ")";
                UpdatePaths p = Install();
                bool cut = false;
                UpdateInstaller.StepHook = s => { if (s == step) { cut = true; throw new Interrupted(); } };
                try
                {
                    UpdateInstaller.Stage(p, New, NewSha);
                    Apply(p, new Host { OnLaunch = (e, a) => new Child() });
                }
                catch (Interrupted) { }
                UpdateInstaller.StepHook = null;
                Check(cut && Whole(p), "the installed EXE is complete" + at);
                Check(Is(p.Target, Old) || Is(p.Backup, Old), "the old version is still there" + at);

                bool swapped = Is(p.Target, New);
                Check(swapped == (step == "swapped" || step == "launched"), "the swap happens at one point" + at);
                var recover = new Host();
                if (!swapped)
                {
                    Check(Start(p, true, recover) == UpdateStartup.Normal && OnlyTarget(p) && Is(p.Target, Old), "the old version starts and cleans up" + at);
                }
                else if (newWorks)
                {
                    Check(Start(p, true, recover) == UpdateStartup.Normal, "the new version starts" + at);
                    UpdateInstaller.OnCleanExit();
                    Start(p, true, recover);
                    Check(OnlyTarget(p) && Is(p.Target, New), "the new version confirms itself and cleans up" + at);
                }
                else
                {
                    int starts = 0;
                    while (starts < 10 && Start(p, true, recover) == UpdateStartup.Normal) starts++;
                    Check(starts == UpdateInstaller.MaxUnconfirmedStarts && Is(p.Target, Old), "repeated crashes restore the old version" + at);
                    Check(recover.Launches.Single() == "Vitals.exe|--update-failed=launch", "the restored version is opened with the reason" + at);
                    Check(Start(p, false, null) == UpdateStartup.Normal && OnlyTarget(p), "the restored version cleans up" + at);
                }
            }
    }

    static void RollbackInterruptions()
    {
        foreach (string step in new[] { "restore-copied", "replace-verified", "restored", "rollback-journal" })
        {
            UpdatePaths p = Staged();
            bool armed = false, cut = false;
            UpdateInstaller.StepHook = s =>
            {
                if (s == "launched") armed = true;
                if (armed && s == step) { cut = true; throw new Interrupted(); }
            };
            try { Apply(p, new Host { OnLaunch = (e, a) => new Child { Exit = () => CrashCode } }); } catch (Interrupted) { }
            UpdateInstaller.StepHook = null;
            Check(cut && Whole(p) && (Is(p.Target, Old) || Is(p.Backup, Old)), "a rollback cut after " + step + " leaves a complete EXE and the old version");
            for (int i = 0; i < 5 && !Is(p.Target, Old); i++) Start(p, true, new Host());
            Check(Is(p.Target, Old), "a rollback cut after " + step + " is finished later");
            Start(p, true, new Host());
            Check(OnlyTarget(p), "a rollback cut after " + step + " leaves no files");
        }

        UpdatePaths q = Staged();
        FileStream held = null;
        var h = new Host { OnLaunch = (e, a) => { held = new FileStream(q.Target, FileMode.Open, FileAccess.Read, FileShare.Read); return new Child { Exit = () => CrashCode }; } };
        Check(Apply(q, h) == UpdateInstaller.ExitRollbackFailed && Is(q.Target, New) && Is(q.Backup, Old) && File.Exists(q.Journal) &&
            h.Launches.Last() == "Vitals.exe|--update-failed=rollback", "a blocked rollback keeps the backup and says so");
        held.Dispose();
        Check(UpdateInstaller.RunRecover(q, new Host()) == UpdateInstaller.ExitRolledBack && Is(q.Target, Old), "running the backup by hand restores the old version");
    }

    static void StartCounter()
    {
        UpdatePaths p = Staged();
        Apply(p, new Host { OnLaunch = (e, a) => new Child() });
        for (int i = 0; i < 6; i++) Check(Start(p, false, null) == UpdateStartup.Normal, "a start that reports a failed update never loops into another rollback");
        File.Delete(p.Backup);
        Check(Start(p, true, null) == UpdateStartup.Normal, "without a backup the new version keeps starting");

        p = Staged();
        Apply(p, new Host { OnLaunch = (e, a) => new Child() });
        File.WriteAllBytes(p.Backup, FakePe(9));
        for (int i = 0; i < 4; i++) Check(Start(p, true, null) == UpdateStartup.Normal && Is(p.Target, New), "a changed backup is never restored");

        p = Staged();
        Apply(p, new Host { OnLaunch = (e, a) => new Child() });
        File.WriteAllText(p.Journal, "damaged");
        Check(Start(p, true, null) == UpdateStartup.Normal && Is(p.Backup, Old), "a damaged journal does not stop the start or drop the backup");

        // Someone else holds the lock: the app must still open instead of handing over to a helper that cannot work.
        p = Staged();
        Apply(p, new Host { OnLaunch = (e, a) => new Child() });
        for (int i = 0; i < UpdateInstaller.MaxUnconfirmedStarts; i++) Start(p, true, null);
        using (UpdateInstaller.AcquireLock(p, 1, null))
        {
            Check(Start(p, true, null) == UpdateStartup.RestoreBlocked, "without the update lock the app opens with a message instead of asking for a rollback");
            var busy = new Host();
            Check(UpdateInstaller.RunRecover(p, busy) == UpdateInstaller.ExitNotApplied && busy.Launches.Single() == "Vitals.exe|--update-failed=rollback",
                "a recovery that cannot work opens the installed version with a message");
        }
        Check(Start(p, true, new Host()) == UpdateStartup.RollbackStarted && Is(p.Target, Old), "the rollback follows once the lock is free");

        // Running the backup by hand restores even when the journal is damaged.
        p = Staged();
        Apply(p, new Host { OnLaunch = (e, a) => new Child() });
        File.WriteAllText(p.Journal, "damaged");
        Check(UpdateInstaller.RunRecover(p, new Host()) == UpdateInstaller.ExitRolledBack && Is(p.Target, Old), "the backup restores with a damaged journal");

        // Running the backup by hand when there is nothing to undo.
        p = Staged();
        var h = new Host();
        Check(UpdateInstaller.RunRecover(p, h) == UpdateInstaller.ExitOk && Is(p.Target, Old) && h.Launches.Single() == "Vitals.exe|", "the backup opens the installed version when nothing is pending");
        File.Delete(p.Target);
        Check(UpdateInstaller.RunRecover(p, new Host()) == UpdateInstaller.ExitRolledBack && Is(p.Target, Old), "the backup restores a missing EXE");
    }

    // KI-10: the rollback was blocked and the failed version is open with its message. Whatever the user does there,
    // the journal and the backup must survive until the old version is back.
    static void BlockedRollback()
    {
        foreach (string use in new[] { "closed at once", "used for more than 10 s, then closed", "opened twice" })
        {
            string at = " (" + use + ")";
            UpdatePaths p = Staged();
            FileStream scan = null;
            var h = new Host { OnLaunch = (e, a) => { scan = new FileStream(p.Target, FileMode.Open, FileAccess.Read, FileShare.Read); return new Child { Exit = () => CrashCode }; } };
            Check(Apply(p, h) == UpdateInstaller.ExitRollbackFailed && h.Launches.Last() == "Vitals.exe|--update-failed=rollback", "KI-10 setup: the rollback is blocked" + at);

            for (int i = 0; i < (use == "opened twice" ? 2 : 1); i++)
            {
                Start(p, false, null); // the start with the message
                if (use.StartsWith("used"))
                {
                    UpdateInstaller.OnUiRefreshed();
                    Thread.Sleep(UpdateInstaller.HealthyAfterMs + 100);
                    UpdateInstaller.OnUiRefreshed();
                    Thread.Sleep(700); // the confirmation runs in the background
                }
                UpdateInstaller.OnCleanExit();
                UpdateInstaller.CleanLeftovers(p);
            }
            Check(File.Exists(p.Journal) && Is(p.Backup, Old), "KI-10: the failed version does not confirm itself" + at);

            // Still blocked: a second attempt by hand must not cost the backup either.
            Check(UpdateInstaller.RunRecover(p, new Host()) == UpdateInstaller.ExitRollbackFailed && File.Exists(p.Journal) && Is(p.Backup, Old), "KI-10: another blocked attempt keeps the backup" + at);
            scan.Dispose();
            var manual = new Host();
            Check(UpdateInstaller.RunRecover(p, manual) == UpdateInstaller.ExitRolledBack && Is(p.Target, Old) &&
                manual.Launches.Single() == "Vitals.exe|--update-failed=launch", "KI-10: the backup opened by hand restores the old version" + at);
            Start(p, false, null);
            Check(OnlyTarget(p), "KI-10: nothing is left after the restore" + at);
        }

        // Opened normally instead of running the backup: the restore is still owed and is tried again.
        UpdatePaths q = Staged();
        FileStream block = null;
        Apply(q, new Host { OnLaunch = (e, a) => { block = new FileStream(q.Target, FileMode.Open, FileAccess.Read, FileShare.Read); return new Child { Exit = () => CrashCode }; } });
        block.Dispose();
        Start(q, false, null);
        UpdateInstaller.OnCleanExit();
        Check(Start(q, true, new Host()) == UpdateStartup.RollbackStarted && Is(q.Target, Old), "KI-10: the next normal start finishes the restore");

        // Same loss by another way: the start counter wants a rollback, but the lock is taken.
        q = Staged();
        Apply(q, new Host { OnLaunch = (e, a) => new Child() });
        for (int i = 0; i < UpdateInstaller.MaxUnconfirmedStarts; i++) Start(q, true, null);
        using (UpdateInstaller.AcquireLock(q, 1, null))
        {
            Check(Start(q, true, null) == UpdateStartup.RestoreBlocked, "KI-10: the app opens while the restore has to wait");
            UpdateInstaller.OnCleanExit();
        }
        Check(File.Exists(q.Journal) && Is(q.Backup, Old), "KI-10: closing it while the restore waits keeps the backup");

        // Nothing is visible while the helper retries, so the user opens Vitals again.
        foreach (bool cut in new[] { false, true })
        {
            string at = cut ? " (helper ended during the retries)" : " (helper gives up)";
            UpdatePaths r = Staged();
            FileStream scan = null;
            bool crashed = false, opened = false;
            var h = new Host();
            h.OnLaunch = (e, a) => { crashed = true; scan = new FileStream(r.Target, FileMode.Open, FileAccess.Read, FileShare.Read); return new Child { Exit = () => CrashCode }; };
            h.OnSleep = () =>
            {
                if (!crashed || opened) return;
                opened = true;
                if (cut) throw new Interrupted();
                Start(r, true, null);
            };
            try { Apply(r, h); } catch (Interrupted) { }
            if (cut) { scan.Dispose(); Check(Start(r, true, new Host()) == UpdateStartup.RollbackStarted && Is(r.Target, Old), "KI-10: the next start restores" + at); continue; }
            UpdateInstaller.OnCleanExit();
            UpdateInstaller.CleanLeftovers(r);
            Check(opened && File.Exists(r.Journal) && Is(r.Backup, Old), "KI-10: a start during the retries does not confirm" + at);
            scan.Dispose();
            Check(Start(r, true, new Host()) == UpdateStartup.RollbackStarted && Is(r.Target, Old), "KI-10: the next start restores" + at);
        }

        // Opened just before the helper notices the crash: pending already, the restore becomes owed afterwards.
        q = Staged();
        Apply(q, new Host { OnLaunch = (e, a) => new Child() });
        Start(q, true, null);
        UpdateJournal late = UpdateInstaller.ReadJournal(q);
        late.Starts = UpdateInstaller.RestoreOwed;
        UpdateInstaller.WriteJournal(q, late);
        UpdateInstaller.OnCleanExit();
        Check(File.Exists(q.Journal) && Is(q.Backup, Old), "KI-10: an instance that is already open cannot confirm an owed restore");

        // A scanner holds the journal while the restore is marked as owed.
        q = Staged();
        block = null;
        FileStream journalHeld = null;
        int waits = 0;
        var busyHost = new Host { OnLaunch = (e, a) =>
        {
            block = new FileStream(q.Target, FileMode.Open, FileAccess.Read, FileShare.Read);
            journalHeld = new FileStream(q.Journal, FileMode.Open, FileAccess.Read, FileShare.Read);
            return new Child { Exit = () => CrashCode };
        } };
        busyHost.OnSleep = () => { if (journalHeld != null && ++waits == 3) journalHeld.Dispose(); };
        UpdateInstaller.StepHook = step => { if (step == "restore-copied") throw new Interrupted(); }; // and the helper ends right after
        try { Apply(q, busyHost); } catch (Interrupted) { }
        UpdateInstaller.StepHook = null;
        block.Dispose();
        Check(UpdateInstaller.ReadJournal(q).Starts == UpdateInstaller.RestoreOwed, "KI-10: a briefly held journal is still marked as owed");

        // The third start is allowed to prove itself: the limit alone does not mean owed.
        q = Staged();
        Apply(q, new Host { OnLaunch = (e, a) => new Child() });
        for (int i = 0; i < UpdateInstaller.MaxUnconfirmedStarts; i++) Start(q, true, null);
        Check(UpdateInstaller.ConfirmPending() && !File.Exists(q.Journal), "the last allowed start can still confirm the new version");

        // An unconfirmed instance must not take the journal of the update after it.
        q = Staged();
        Apply(q, new Host { OnLaunch = (e, a) => new Child() });
        Start(q, true, null);
        UpdateInstaller.WriteJournal(q, new UpdateJournal { OldSha = NewSha, NewSha = Sha(FakePe(9)) });
        UpdateInstaller.OnCleanExit();
        Check(File.Exists(q.Journal), "an instance only confirms its own update");

        // A scanner holds a file for a moment: unreadable is not the same as damaged or changed.
        foreach (string held in new[] { "journal", "backup" })
        {
            q = Staged();
            Apply(q, new Host { OnLaunch = (e, a) => new Child() });
            for (int i = 0; i < UpdateInstaller.MaxUnconfirmedStarts; i++) Start(q, true, null);
            using (new FileStream(held == "journal" ? q.Journal : q.Backup, FileMode.Open, FileAccess.Read, FileShare.None)) Start(q, true, null);
            UpdateInstaller.OnCleanExit();
            Check(File.Exists(q.Journal) && Is(q.Backup, Old), "an unreadable " + held + " confirms nothing");
            Check(Start(q, true, new Host()) == UpdateStartup.RollbackStarted && Is(q.Target, Old), "the restore follows once the " + held + " is readable");
        }

        // The way out by hand: another version copied over the failed one.
        q = Staged();
        block = null;
        Apply(q, new Host { OnLaunch = (e, a) => { block = new FileStream(q.Target, FileMode.Open, FileAccess.Read, FileShare.Read); return new Child { Exit = () => CrashCode }; } });
        block.Dispose();
        File.WriteAllBytes(q.Target, FakePe(9));
        Check(Start(q, true, null) == UpdateStartup.Normal, "a version copied over the failed one starts normally");
        UpdateInstaller.OnCleanExit();
        Start(q, true, null);
        Check(Eventually(() => Directory.GetFiles(Path.GetDirectoryName(q.Target)).Length == 1) && Is(q.Target, FakePe(9)), "and ends the failed update");
    }

    static FileStream Hold(string path) { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }

    /// <summary>The new version is installed and started once, then a restore fails: the EXE is held, and the first writes of the journal too.</summary>
    static UpdatePaths FailedRestore(int refusedWrites, bool copy, string at, bool record = true)
    {
        UpdatePaths p = Staged();
        Apply(p, new Host { OnLaunch = (e, a) => new Child() });
        Start(p, true, null);
        if (!copy) Directory.CreateDirectory(p.Restore); // no copy can be written
        if (!record) Directory.CreateDirectory(p.JournalTemp); // and no record
        // 10 writes with 9 waits, 11 waits for the EXE, 10 writes with 9 waits: 29 waits come before the 20th write.
        int waits = 0, until = refusedWrites == 20 ? int.MaxValue : copy ? 29 : 18;
        FileStream journal = Hold(p.Journal);
        var h = new Host();
        h.OnSleep = () => { if (++waits == until) journal.Dispose(); };
        int rc;
        using (Hold(p.Target)) rc = UpdateInstaller.RunRecover(p, h);
        journal.Dispose();
        if (!copy) Directory.Delete(p.Restore);
        if (!record) Directory.Delete(p.JournalTemp);
        Check(rc == UpdateInstaller.ExitRollbackFailed && waits == (copy ? 29 : 18) && h.Launches.Single() == "Vitals.exe|--update-failed=rollback" &&
            UpdateInstaller.ReadJournal(p).Starts == (refusedWrites == 20 ? 1 : UpdateInstaller.RestoreOwed) && Is(p.Target, New) && Is(p.Backup, Old) && (copy ? Is(p.Restore, Old) : !File.Exists(p.Restore)),
            "KI-12 setup: the restore failed and " + refusedWrites + " writes of the journal were refused" + at);
        return p;
    }

    static void StayOpen()
    {
        UpdateInstaller.OnUiRefreshed();
        Thread.Sleep(UpdateInstaller.HealthyAfterMs + 100);
        UpdateInstaller.OnUiRefreshed();
        Thread.Sleep(700); // the confirmation runs in the background
    }

    // KI-12 K2b: the helper could write the temporary record, but a scanner kept it from replacing the journal.
    static void UnreadableJournal()
    {
        byte[] foreign = FakePe(33);
        foreach (string change in new[] { "none", "deleted", "different old", "different new", "new update", "replaced", "advanced", "damaged",
            "changed target", "foreign backup", "missing backup", "wrong backup at start", "missing temp", "wrong temp", "temp removed", "temp changed", "still busy" })
        {
            UpdatePaths p = Install();
            File.WriteAllBytes(p.Target, New);
            File.WriteAllBytes(p.Backup, Old);
            var j = new UpdateJournal { OldSha = OldSha, NewSha = NewSha, Starts = 1 };
            File.WriteAllText(p.Journal, j.Format());
            if (change != "missing temp")
                File.WriteAllText(p.JournalTemp, new UpdateJournal { OldSha = OldSha, NewSha = NewSha, Starts = change == "wrong temp" ? 1 : UpdateInstaller.RestoreOwed }.Format());
            if (change == "wrong backup at start") File.WriteAllBytes(p.Backup, foreign);
            if (change == "none") Thread.Sleep(1100); // a volume without USNs needs a journal that has settled
            using (new FileStream(p.Journal, FileMode.Open, FileAccess.Read, FileShare.None))
                Check(Start(p, false, null) == UpdateStartup.Normal, "KI-12: unreadable journal in the message session, " + change);
            if (change == "wrong backup at start") File.WriteAllBytes(p.Backup, Old);
            if (change == "deleted") File.Delete(p.Journal);
            if (change == "changed target") File.WriteAllBytes(p.Target, foreign);
            if (change == "foreign backup") File.WriteAllBytes(p.Backup, foreign);
            if (change == "missing backup") File.Delete(p.Backup);
            if (change == "damaged") File.WriteAllText(p.Journal, "damaged");
            if (change == "temp removed") File.Delete(p.JournalTemp);
            if (change == "temp changed") File.WriteAllText(p.JournalTemp, j.Format());
            if (change == "different old" || change == "new update") j.OldSha = Sha(foreign);
            if (change == "different new") j.NewSha = Sha(foreign);
            if (change == "new update") File.WriteAllBytes(p.Backup, foreign);
            if (change == "advanced") j.Starts++;
            if (change == "different old" || change == "different new" || change == "new update" || change == "advanced" || change == "replaced")
            {
                File.Delete(p.Journal);
                File.WriteAllText(p.Journal, j.Format());
                File.SetLastWriteTimeUtc(p.Journal, DateTime.UtcNow.AddMinutes(1));
            }
            string before = File.Exists(p.Journal) ? File.ReadAllText(p.Journal) : null;
            using (change == "still busy" ? new FileStream(p.Journal, FileMode.Open, FileAccess.Read, FileShare.None) : null)
                UpdateInstaller.OnCleanExit();
            if (change == "none")
            {
                Check(UpdateInstaller.ReadJournal(p).Starts == UpdateInstaller.RestoreOwed && Is(p.Backup, Old), "KI-12: a journal readable only on exit is marked for restore");
                Check(UpdateInstaller.OnStartup(p.Target, true, (q, args) => {}) == UpdateStartup.RollbackStarted, "KI-12: the next start asks for a restore");
            }
            else Check((File.Exists(p.Journal) ? File.ReadAllText(p.Journal) : null) == before, "KI-12: no blind retry, " + change);
        }
    }

    // T-64: the old size, creation and write time do not prove that it is still the same, unchanged journal.
    static void SameTimesJournal()
    {
        DateTime day = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        foreach (bool readable in new[] { false, true })
            foreach (string change in new[] { "none", "only read", "advanced", "made again", "made again and advanced", "written by another instance", "moved away and back", "deleted" })
            {
                string at = " (" + (readable ? "readable" : "unreadable") + " at the start, " + change + ")";
                UpdatePaths p = Install();
                File.WriteAllBytes(p.Target, New);
                File.WriteAllBytes(p.Backup, Old);
                var j = new UpdateJournal { OldSha = OldSha, NewSha = NewSha, Starts = 1 };
                File.WriteAllText(p.Journal, j.Format());
                File.SetCreationTimeUtc(p.Journal, day);
                File.SetLastWriteTimeUtc(p.Journal, day);
                File.WriteAllText(p.JournalTemp, new UpdateJournal { OldSha = OldSha, NewSha = NewSha, Starts = UpdateInstaller.RestoreOwed }.Format());
                if (!readable && (change == "none" || change == "only read")) Thread.Sleep(1100); // a volume without USNs needs a journal that has settled
                using (new FileStream(p.Journal, FileMode.Open, FileAccess.Read, readable ? FileShare.Read : FileShare.None)) Start(p, false, null);
                Check(File.ReadAllText(p.Journal) == j.Format(), "KI-12 setup: nothing was written while the journal was held" + at);

                if (change.EndsWith("advanced") || change.StartsWith("written")) j.Starts++;
                if (change.StartsWith("made again") || change == "deleted") File.Delete(p.Journal);
                if (change == "only read") File.ReadAllText(p.Journal);
                if (change == "advanced" || change.StartsWith("made again")) File.WriteAllText(p.Journal, j.Format());
                if (change.StartsWith("written")) UpdateInstaller.WriteJournal(p, j);
                if (change.StartsWith("moved")) { File.Move(p.Journal, p.Journal + "2"); File.Move(p.Journal + "2", p.Journal); }
                // WriteJournal takes the temporary record with it. Put it back, so that only the journal itself can tell.
                if (change.StartsWith("written")) File.WriteAllText(p.JournalTemp, new UpdateJournal { OldSha = OldSha, NewSha = NewSha, Starts = UpdateInstaller.RestoreOwed }.Format());
                bool same = change == "none" || change == "only read";
                if (!same && change != "deleted") { File.SetCreationTimeUtc(p.Journal, day); File.SetLastWriteTimeUtc(p.Journal, day); }

                UpdateInstaller.OnCleanExit();
                if (change == "deleted") { Check(!File.Exists(p.Journal), "KI-12: a deleted journal does not come back" + at); continue; }
                Check(UpdateInstaller.ReadJournal(p).Starts == (same ? UpdateInstaller.RestoreOwed : j.Starts), "KI-12: only the journal seen at the start is marked" + at);
                Check(Start(p, true, same ? new Host() : null) == (same ? UpdateStartup.RollbackStarted : UpdateStartup.Normal) && Is(p.Target, same ? Old : New),
                    "KI-12: the next start restores only a marked update" + at);
                UpdateInstaller.OnCleanExit();
            }
    }

    // KI-12: the restore failed and the journal could not say so. The failed version must not confirm itself.
    static void UnwrittenRollback()
    {
        foreach (int refused in new[] { 19, 20 })
            foreach (bool copy in new[] { true, false })
                foreach (string use in new[] { "message closed", "journal held all the time", "no message", "by hand" })
                {
                    string at = " (" + refused + " refused, " + (copy ? "copy" : "no copy") + ", " + use + ")";
                    UpdatePaths p = FailedRestore(refused, copy, at);
                    if (use == "message closed") { Start(p, false, null); UpdateInstaller.OnCleanExit(); }
                    if (use == "journal held all the time") using (Hold(p.Journal)) { Start(p, false, null); UpdateInstaller.OnCleanExit(); }
                    UpdateInstaller.CleanLeftovers(p);
                    Check(File.Exists(p.Journal) && Is(p.Backup, Old), "KI-12: journal and backup stay" + at);
                    if (use == "by hand") Check(UpdateInstaller.RunRecover(p, new Host()) == UpdateInstaller.ExitRolledBack, "KI-12: the backup opened by hand restores" + at);
                    else Check(Start(p, true, new Host()) == UpdateStartup.RollbackStarted, "KI-12: the next normal start asks for the restore" + at);
                    UpdateInstaller.OnCleanExit();
                    UpdateInstaller.CleanLeftovers(p);
                    Check(Is(p.Target, Old), "KI-12: the old version is back" + at);
                    Start(p, false, null);
                    Check(OnlyTarget(p), "KI-12: nothing is left after the restore" + at);
                }

        // The journal becomes free only while the version with the message is open.
        UpdatePaths q = FailedRestore(20, false, " (free at the end)");
        using (Hold(q.Journal)) Start(q, false, null);
        UpdateInstaller.OnCleanExit();
        Check(Start(q, true, new Host()) == UpdateStartup.RollbackStarted && Is(q.Target, Old), "KI-12: closing the version with the message still notes the failed restore");

        // Ended by a sign-out or a crash instead of being closed.
        q = FailedRestore(20, false, " (never closed)");
        Start(q, false, null);
        Check(Start(q, true, new Host()) == UpdateStartup.RollbackStarted && Is(q.Target, Old), "KI-12: opening the version with the message already notes the failed restore");

        // Restored by hand meanwhile: the version with the message must not bring the journal back.
        q = FailedRestore(20, true, " (restored meanwhile)");
        using (Hold(q.Journal)) Start(q, false, null);
        UpdateInstaller.RunRecover(q, new Host());
        UpdateInstaller.OnCleanExit();
        Check(Is(q.Target, Old) && !File.Exists(q.Journal), "KI-12: a finished restore is not noted as failed");

        // An instance that was already open when the restore failed: neither closing it nor its working UI confirms.
        foreach (bool closed in new[] { true, false })
        {
            q = Staged();
            Apply(q, new Host { OnLaunch = (e, a) => new Child() });
            Start(q, true, null);
            File.WriteAllBytes(q.Restore, Old);
            if (closed) UpdateInstaller.OnCleanExit(); else StayOpen();
            UpdateInstaller.CleanLeftovers(q);
            Check(File.Exists(q.Journal) && Is(q.Backup, Old), "KI-12: an open instance does not confirm after a failed restore (" + (closed ? "closed" : "used for more than 10 s") + ")");
        }

        // Only a copy that is the old version of this update, beside a good backup, asks for a restore.
        foreach (string file in new[] { "foreign copy", "cut copy", "empty copy", "copy of the new version", "foreign backup", "no backup" })
        {
            q = Staged();
            Apply(q, new Host { OnLaunch = (e, a) => new Child() });
            File.WriteAllBytes(q.Restore, file == "foreign copy" ? FakePe(9) : file == "cut copy" ? Old.Take(1000).ToArray() : file == "empty copy" ? new byte[0] : file == "copy of the new version" ? New : Old);
            if (file == "foreign backup") File.WriteAllBytes(q.Backup, FakePe(9));
            if (file == "no backup") File.Delete(q.Backup);
            Check(Start(q, true, null) == UpdateStartup.Normal && UpdateInstaller.ReadJournal(q).Starts == 1 && Is(q.Target, New), "KI-12: no restore because of a " + file);
            UpdateInstaller.OnCleanExit();
            Check(!File.Exists(q.Journal), "KI-12: the new version can still confirm itself with a " + file);
        }

        // Held for a moment: decide nothing, and start no restore because of a file that was not read.
        foreach (bool good in new[] { true, false })
        {
            q = Staged();
            Apply(q, new Host { OnLaunch = (e, a) => new Child() });
            Start(q, true, null);
            File.WriteAllBytes(q.Restore, good ? Old : FakePe(9));
            using (new FileStream(q.Restore, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                UpdateInstaller.OnCleanExit();
                Check(File.Exists(q.Journal), "KI-12: an unreadable copy confirms nothing");
                Check(Start(q, true, null) == UpdateStartup.RestoreBlocked, "KI-12: an unreadable copy starts no restore");
                UpdateInstaller.OnCleanExit();
            }
            Check(File.Exists(q.Journal) && Is(q.Backup, Old), "KI-12: journal and backup stay while the copy is unreadable");
            if (good) Check(Start(q, true, new Host()) == UpdateStartup.RollbackStarted && Is(q.Target, Old), "KI-12: the restore follows once the copy is readable");
            else Check(Start(q, true, null) == UpdateStartup.Normal && Is(q.Target, New), "KI-12: a foreign copy that is readable again does not matter");
        }

        // Held from the beginning is another case: nothing is written and nothing is tried.
        q = Staged();
        Apply(q, new Host { OnLaunch = (e, a) => new Child() });
        Start(q, true, null);
        var never = new Host();
        using (new FileStream(q.Target, FileMode.Open, FileAccess.Read, FileShare.None))
            Check(UpdateInstaller.RunRecover(q, never) == UpdateInstaller.ExitNotApplied && never.Launches.Count == 0, "KI-12: an EXE that cannot be read stops the restore before it begins");
        Check(UpdateInstaller.ReadJournal(q).Starts == 1 && !File.Exists(q.JournalTemp) && !File.Exists(q.Restore) && Is(q.Backup, Old), "KI-12: and leaves the files as they were");
    }

    static int Counted(UpdatePaths p) { UpdateJournal j = UpdateInstaller.ReadJournal(p); return j == null ? -1 : j.Starts; }
    static string Owed() { return new UpdateJournal { OldSha = OldSha, NewSha = NewSha, Starts = UpdateInstaller.RestoreOwed }.Format(); }

    // KI-12 K3 and K4: no copy, 20 refused writes, and the version with the message could not write either or was never opened.
    static void RollbackRecord()
    {
        foreach (string session in new[] { "K3, journal held without sharing", "K3, journal held for reading", "K4, message never opened" })
            foreach (bool held in new[] { false, true })
            {
                string at = " (" + session + (held ? ", held again at the next start" : "") + ")";
                UpdatePaths p = FailedRestore(20, false, at);
                Check(File.ReadAllText(p.JournalTemp) == Owed(), "KI-12 setup: the helper left its record" + at);
                Check(Marked(p), "KI-12 setup: and its mark" + at);
                File.SetAttributes(p.Journal, FileAttributes.Normal); // only the record says it here, as on FAT
                Thread.Sleep(30);
                File.WriteAllText(p.JournalTemp, Owed());
                if (session[1] == '3') using (new FileStream(p.Journal, FileMode.Open, FileAccess.Read, session.EndsWith("reading") ? FileShare.Read : FileShare.None)) { Start(p, false, null); UpdateInstaller.OnCleanExit(); }
                if (held) using (new FileStream(p.JournalTemp, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    // It cannot be read now: neither a restore nor a confirmation because of that.
                    Check(Start(p, true, null) == UpdateStartup.Normal, "KI-12: a record that cannot be read starts nothing" + at);
                    UpdateInstaller.OnCleanExit();
                    Check(Counted(p) == 1 && Is(p.Backup, Old), "KI-12: and confirms nothing" + at);
                }
                UpdateInstaller.CleanLeftovers(p);
                var h = new Host();
                Check(Start(p, true, h) == UpdateStartup.RollbackStarted && Is(p.Target, Old) && h.Launches.SingleOrDefault() == "Vitals.exe|--update-failed=launch", "KI-12: the next normal start restores" + at);
                UpdateInstaller.OnCleanExit();
                Start(p, false, null);
                Check(OnlyTarget(p), "KI-12: nothing is left after the restore" + at);
            }

        // The instance was already open when the restore failed: neither closing it nor its working UI confirms.
        foreach (bool closed in new[] { true, false })
        {
            UpdatePaths p = FailedRestore(20, false, " (open instance)");
            string record = File.ReadAllText(p.JournalTemp);
            File.SetAttributes(p.Journal, FileAttributes.Normal); // only the record says it here
            File.Delete(p.JournalTemp);
            Start(p, true, null);
            Thread.Sleep(30); // the helper needs seconds for this
            File.WriteAllText(p.JournalTemp, record);
            if (closed) UpdateInstaller.OnCleanExit(); else StayOpen();
            UpdateInstaller.CleanLeftovers(p);
            Check(File.Exists(p.Journal) && Is(p.Backup, Old), "KI-12: an open instance does not confirm after the helper left its record (" + (closed ? "closed" : "used for more than 10 s") + ")");
        }

        // The record alone is no reason: it has to belong to this update and to be newer than the last change of its journal.
        foreach (string what in new[] { "no record", "older record", "older record copied here", "journal written after it", "counter changed after it, same times", "journal made again after it, same times",
            "another old version", "another new version", "not owed", "changed text", "damaged", "foreign backup", "no backup" })
        {
            UpdatePaths p = Staged();
            Apply(p, new Host { OnLaunch = (e, a) => new Child() });
            Start(p, true, null); // starts=1
            DateTime created = File.GetCreationTimeUtc(p.Journal), written = File.GetLastWriteTimeUtc(p.Journal);
            Thread.Sleep(30);
            string text = Owed();
            if (what == "another old version") text = text.Replace(OldSha, Sha(FakePe(9)));
            if (what == "another new version") text = text.Replace(NewSha, Sha(FakePe(9)));
            if (what == "not owed") text = text.Replace("starts=4", "starts=3");
            if (what == "changed text") text += "\n";
            if (what == "damaged") text = text.Substring(0, 40);
            if (what != "no record") File.WriteAllText(p.JournalTemp, text);
            if (what == "older record") File.SetLastWriteTimeUtc(p.JournalTemp, written.AddMinutes(-1));
            if (what == "older record copied here")
            {
                File.SetLastWriteTimeUtc(p.JournalTemp, written.AddMinutes(-1));
                File.Copy(p.JournalTemp, p.JournalTemp + "2"); File.Delete(p.JournalTemp); File.Move(p.JournalTemp + "2", p.JournalTemp);
            }
            var j = new UpdateJournal { OldSha = OldSha, NewSha = NewSha, Starts = 1 };
            if (what.StartsWith("counter")) j.Starts = 2;
            if (what.StartsWith("journal made")) File.Delete(p.Journal);
            if (what.StartsWith("journal") || what.StartsWith("counter")) File.WriteAllText(p.Journal, j.Format());
            if (what.EndsWith("same times")) { File.SetCreationTimeUtc(p.Journal, created); File.SetLastWriteTimeUtc(p.Journal, written); }
            if (what == "foreign backup") File.WriteAllBytes(p.Backup, FakePe(9));
            if (what == "no backup") File.Delete(p.Backup);
            Check(Start(p, true, null) == UpdateStartup.Normal && Is(p.Target, New) && Counted(p) == j.Starts + 1, "KI-12: no restore because of the record, " + what);
            UpdateInstaller.OnCleanExit();
            UpdateInstaller.CleanLeftovers(p);
            Check(OnlyTarget(p) && Is(p.Target, New), "KI-12: the new version can still confirm itself, " + what);
        }

        // A healthy update never leaves such a record, whatever it is interrupted by.
        foreach (string cut in new[] { "", "journal", "parent-exited", "replace-verified", "swapped", "launched" })
        {
            UpdatePaths p = Staged();
            bool seen = false;
            UpdateInstaller.StepHook = step => { seen |= File.Exists(p.JournalTemp); if (step == cut) throw new Interrupted(); };
            try { Apply(p, new Host { OnLaunch = (e, a) => new Child { Exit = () => 0 } }); } catch (Interrupted) { }
            UpdateInstaller.StepHook = null;
            for (int i = 0; i < 2; i++) { Start(p, true, null); seen |= File.Exists(p.JournalTemp) || Marked(p); }
            // Not even when a start could not be counted: that record says starts=2 or 3.
            if (File.Exists(p.Journal))
            {
                using (Hold(p.Journal)) Start(p, true, null);
                seen |= Marked(p) || (File.Exists(p.JournalTemp) && File.ReadAllText(p.JournalTemp) == Owed());
            }
            Check(!seen && Whole(p), "KI-12: no owed record in a healthy update" + (cut == "" ? "" : ", helper ended at " + cut));
            UpdateInstaller.OnCleanExit();
        }
    }

    static bool Marked(UpdatePaths p) { return File.Exists(p.Journal) && (File.GetAttributes(p.Journal) & FileAttributes.Temporary) != 0; }

    // KI-12, T-80: as above, but the record beside the journal was never written or is gone as well.
    static void UnrecordedRollback()
    {
        foreach (bool record in new[] { true, false })
            foreach (string session in new[] { "K3, journal held without sharing", "K3, journal held for reading", "K4, message never opened" })
                foreach (bool closed in new[] { true, false })
                {
                    string at = " (" + (record ? "record removed, " : "record never written, ") + session + (closed ? ", closed)" : ", used for more than 10 s)");
                    UpdatePaths p = FailedRestore(20, false, at, record);
                    File.Delete(p.JournalTemp);
                    if (session[1] == '3')
                    {
                        Directory.CreateDirectory(p.JournalTemp);
                        using (new FileStream(p.Journal, FileMode.Open, FileAccess.Read, session.EndsWith("reading") ? FileShare.Read : FileShare.None)) { Start(p, false, null); UpdateInstaller.OnCleanExit(); }
                        Directory.Delete(p.JournalTemp);
                    }
                    Check(Counted(p) == 1 && !File.Exists(p.JournalTemp) && !File.Exists(p.Restore) && Is(p.Target, New) && Is(p.Backup, Old), "KI-12 setup: only starts=1 is left" + at);
                    var h = new Host();
                    UpdateStartup next = Start(p, true, h);
                    if (next == UpdateStartup.Normal && !closed) StayOpen();
                    UpdateInstaller.OnCleanExit();
                    UpdateInstaller.CleanLeftovers(p);
                    Check(Is(p.Target, Old) || Is(p.Backup, Old), "KI-12: the only good copy is not deleted" + at);
                    Check(next == UpdateStartup.RollbackStarted && Is(p.Target, Old) && h.Launches.SingleOrDefault() == "Vitals.exe|--update-failed=launch", "KI-12: the next normal start restores without a record" + at);
                    Start(p, false, null);
                    Check(OnlyTarget(p), "KI-12: nothing is left after the restore" + at);
                }

        // Open since before the restore failed: neither closing it nor its working UI confirms.
        foreach (bool closed in new[] { true, false })
        {
            UpdatePaths p = FailedRestore(20, false, " (open instance, no record)", false);
            if (closed) UpdateInstaller.OnCleanExit(); else StayOpen();
            UpdateInstaller.CleanLeftovers(p);
            Check(File.Exists(p.Journal) && Is(p.Backup, Old), "KI-12: an open instance does not confirm without a record (" + (closed ? "closed" : "used for more than 10 s") + ")");
        }

        // The helper that watched the crash, and an EXE that cannot even be read during the restore.
        foreach (FileShare share in new[] { FileShare.Read, FileShare.None })
        {
            string at = " (crash, EXE held with " + share + ")";
            UpdatePaths p = Staged();
            FileStream journal = null, exe = null;
            var h = new Host();
            h.OnLaunch = (e, a) =>
            {
                if (a != "") return new Child();
                Start(p, true, null); // starts=1
                Directory.CreateDirectory(p.Restore); Directory.CreateDirectory(p.JournalTemp);
                journal = Hold(p.Journal);
                return new Child { Exit = () => { if (exe == null) exe = new FileStream(p.Target, FileMode.Open, FileAccess.Read, share); return CrashCode; } };
            };
            int rc = Apply(p, h);
            journal.Dispose(); exe.Dispose();
            Directory.Delete(p.Restore); Directory.Delete(p.JournalTemp);
            Check(rc == UpdateInstaller.ExitRollbackFailed && Counted(p) == 1 && Is(p.Target, New) && Is(p.Backup, Old), "KI-12 setup: the restore after the crash failed" + at);
            UpdateStartup next = Start(p, true, new Host());
            UpdateInstaller.OnCleanExit();
            UpdateInstaller.CleanLeftovers(p);
            Check(next == UpdateStartup.RollbackStarted && Is(p.Target, Old), "KI-12: the next normal start restores" + at);
        }

        // A healthy starts=1 stays healthy, whatever ordinary programs do to the file, and a mark needs its own journal and backup.
        foreach (string what in new[] { "untouched", "Normal", "Hidden", "System", "NotContentIndexed", "Offline", "mark removed", "journal replaced after it", "foreign backup", "no backup" })
        {
            bool failed = !Enum.IsDefined(typeof(FileAttributes), what) && what != "untouched";
            UpdatePaths p = failed ? FailedRestore(20, false, " (" + what + ")", false) : Staged();
            if (!failed)
            {
                Apply(p, new Host { OnLaunch = (e, a) => new Child() });
                Start(p, true, null);
                Check(Counted(p) == 1 && !Marked(p), "KI-12: a healthy start is not marked");
                if (what != "untouched") File.SetAttributes(p.Journal, (FileAttributes)Enum.Parse(typeof(FileAttributes), what));
            }
            if (what == "mark removed") File.SetAttributes(p.Journal, FileAttributes.Normal);
            if (what == "journal replaced after it") { string text = File.ReadAllText(p.Journal); File.Delete(p.Journal); File.WriteAllText(p.Journal, text); }
            if (what == "foreign backup") File.WriteAllBytes(p.Backup, FakePe(9));
            if (what == "no backup") File.Delete(p.Backup);
            Check(Start(p, true, null) == UpdateStartup.Normal && Is(p.Target, New) && Counted(p) == 2 && !Marked(p), "KI-12: starts=1 alone restores nothing, " + what);
            UpdateInstaller.OnCleanExit();
            UpdateInstaller.CleanLeftovers(p);
            Check(OnlyTarget(p) && Is(p.Target, New), "KI-12: the new version confirms itself, " + what);
        }
    }

    /// <summary>
    /// KI-12, T-82: the new version is opened again while the helper still handles the crash of the first start. The second start or its
    /// confirmation is stopped at one point until the helper has written its decision and has ended.
    /// </summary>
    static void RacedRollback()
    {
        foreach (string stop in new[] { "start-judged", "start-held", "confirm-judged", "confirm-held", "no stop", "opened after the helper", "copy left" })
            foreach (bool written in new[] { true, false })
                foreach (bool closed in new[] { true, false })
                {
                    // Being used for more than 10 s takes as long here: only where it can make a difference.
                    if (!closed && stop != "start-judged" && !(stop == "confirm-judged" && written) && !(stop == "confirm-held" && !written)) continue;
                    string at = " (" + stop + (written ? ", journal writable" : ", journal and record not writable") + (closed ? ", closed)" : ", used for more than 10 s)");
                    UpdatePaths p = Staged();
                    var block = new List<FileStream>();
                    var started = new ManualResetEvent(false);
                    var crashed = new ManualResetEvent(false);
                    bool stopped = false, blocked = false, copy = stop == "copy left";
                    int rc = -1;
                    var h = new Host();
                    h.OnLaunch = (e, a) =>
                    {
                        Start(p, true, null); // the first start: starts=1
                        started.Set();
                        return new Child { Exit = () =>
                        {
                            crashed.WaitOne(20000);
                            if (!blocked)
                            {
                                blocked = true;
                                block.Add(Hold(p.Target));
                                if (!copy) Directory.CreateDirectory(p.Restore);
                                if (!written) Directory.CreateDirectory(p.JournalTemp);
                                if (!written && !stop.EndsWith("held")) block.Add(Hold(p.Journal)); // there the second start holds it
                            }
                            return CrashCode;
                        } };
                    };
                    var helper = new Thread(() => rc = Apply(p, h));
                    Action crash = () =>
                    {
                        crashed.Set();
                        Check(helper.Join(20000), "KI-12: the helper does not wait for the second start" + at);
                        foreach (FileStream f in block) f.Dispose();
                        if (!copy) Directory.Delete(p.Restore);
                        if (!written) Directory.Delete(p.JournalTemp);
                    };
                    UpdateInstaller.StepHook = step =>
                    {
                        if (stopped || Thread.CurrentThread == helper || step != (copy ? "start-judged" : stop)) return;
                        if (stop.EndsWith("held"))
                        {
                            Check(Refused(() => new FileStream(p.Journal, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose()) &&
                                Refused(() => File.Move(p.Journal, p.Journal + "2")), "KI-12: nobody writes or replaces the journal between the last look and the change" + at);
                        }
                        crash();
                        stopped = true;
                    };
                    helper.Start();
                    started.WaitOne(20000);
                    if (stop.StartsWith("opened")) crash();
                    int asked = 0;
                    UpdateStartup second = UpdateInstaller.OnStartup(p.Target, true, (q, args) => asked++);
                    if (stop == "no stop")
                    {
                        Check(second == UpdateStartup.Normal && Counted(p) == 2, "KI-12 setup: a start is counted while the helper watches" + at);
                        crash();
                    }
                    if (stop == "start-judged") Check(second == UpdateStartup.RollbackStarted, "KI-12: the second start sees the decision and asks for the restore" + at);
                    if (second == UpdateStartup.Normal && !closed) StayOpen();
                    UpdateInstaller.OnCleanExit();
                    UpdateInstaller.StepHook = null;
                    if (!crashed.WaitOne(0)) crash();
                    UpdateInstaller.CleanLeftovers(p);
                    Check(rc == UpdateInstaller.ExitRollbackFailed && Is(p.Target, New) && (stopped || stop == "no stop" || stop.StartsWith("opened")) && asked == (second == UpdateStartup.RollbackStarted ? 1 : 0),
                        "KI-12 setup: the restore failed while the second start was at that point" + at);
                    Check(File.Exists(p.Journal) && Is(p.Backup, Old), "KI-12: the second start does not remove the journal and the backup" + at);
                    Check(Counted(p) == UpdateInstaller.RestoreOwed || Marked(p) || Is(p.Restore, Old), "KI-12: the decision of the helper stays" + at);
                    var again = new Host();
                    Check(Start(p, true, again) == UpdateStartup.RollbackStarted && Is(p.Target, Old) && again.Launches.SingleOrDefault() == "Vitals.exe|--update-failed=launch",
                        "KI-12: the next start brings the old version back" + at);
                    UpdateInstaller.OnCleanExit();
                    Check(Start(p, false, null) == UpdateStartup.Normal && OnlyTarget(p) && Start(p, true, null) == UpdateStartup.Normal, "KI-12: nothing is left and nothing starts again" + at);
                }

        // Two starts of a healthy version: no restore, and it is confirmed.
        foreach (string other in new[] { "opened again", "counted by another session meanwhile", "confirmed by another session meanwhile" })
            foreach (bool closed in new[] { true, false })
            {
                if (!closed && other != "opened again") continue;
                string at = " (" + other + (closed ? ", closed)" : ", used for more than 10 s)");
                UpdatePaths p = Staged();
                var h = new Host { OnLaunch = (e, a) => { Start(p, true, null); return new Child { Exit = () => 0 }; } };
                Check(Apply(p, h) == UpdateInstaller.ExitOk && Counted(p) == 1, "KI-12 setup: a healthy first start" + at);
                bool once = false;
                UpdateInstaller.StepHook = step =>
                {
                    if (step != "start-judged" || once) return;
                    once = true;
                    if (other.StartsWith("counted")) UpdateInstaller.WriteJournal(p, new UpdateJournal { OldSha = OldSha, NewSha = NewSha, Starts = 2 });
                    if (other.StartsWith("confirmed")) File.Delete(p.Journal);
                };
                Check(Start(p, true, null) == UpdateStartup.Normal, "KI-12: a healthy second start opens" + at);
                UpdateInstaller.StepHook = null;
                Check(once && (other.StartsWith("confirmed") ? !File.Exists(p.Journal) : Counted(p) == (other.StartsWith("opened") ? 2 : 3)) && !Marked(p), "KI-12: every start is counted, and a journal that is gone stays gone" + at);
                if (!closed) StayOpen();
                UpdateInstaller.OnCleanExit();
                UpdateInstaller.CleanLeftovers(p);
                Check(OnlyTarget(p) && Is(p.Target, New) && h.Launches.Count == 1, "KI-12: the healthy new version is confirmed" + at);
            }
    }

    static bool Refused(Action a) { try { a(); return false; } catch (IOException) { return true; } }

    static void OtherFiles()
    {
        UpdatePaths p = Install();
        string dir = Path.GetDirectoryName(p.Target);
        string[] names = { "Vitals.exe.new", "Vitals.exe.old", "notlar.txt", "Vitals 2.exe", "Vitals 2.update-backup.exe", "Vitals 2.update-journal", "vitals_update_1.cmd" };
        foreach (string n in names) File.WriteAllText(Path.Combine(dir, n), n);
        UpdateInstaller.Stage(p, New, NewSha);
        Apply(p, new Host { OnLaunch = (e, a) => new Child { Exit = () => CrashCode } });
        Start(p, false, null);
        Check(Eventually(() => Directory.GetFiles(dir).Length == names.Length + 1) && Is(p.Target, Old), "update and rollback remove only their own files");
        Check(names.All(n => File.ReadAllText(Path.Combine(dir, n)) == n), "files of others are unchanged");
        Check(UpdateInstaller.IsInstallWritable(p.Target) && !UpdateInstaller.IsInstallWritable(Path.Combine(dir, "yok", "Vitals.exe")) &&
            Directory.GetFiles(dir).Length == names.Length + 1, "the write test leaves nothing behind");
    }

    static void Messages()
    {
        Check(UpdateInstaller.ParseFailedReason("--update-failed") == "" && UpdateInstaller.ParseFailedReason("--update-failed=timeout") == "timeout" &&
            UpdateInstaller.ParseFailedReason("--restart") == null && UpdateInstaller.ParseFailedReason("--update-failedx") == null, "failure argument, with and without a reason");
        Check(UpdateInstaller.FailureMessage("", true).Contains("file was locked") && UpdateInstaller.FailureMessage("", false).Contains("kilitli"), "the v0.9.0 argument keeps its message");
        string[] reasons = { "locked", "timeout", "launch", "io", "rollback" };
        Check(reasons.Select(r => UpdateInstaller.FailureMessage(r, false)).Distinct().Count() == 5 && reasons.Select(r => UpdateInstaller.FailureMessage(r, true)).Distinct().Count() == 5,
            "every reason has its own text in both languages");
        Check(UpdateChecker.FormatStatusMessage(UpdateStatusKind.FolderNotWritable, "", 0, false).Contains("yazmaya kapalı") &&
            UpdateChecker.FormatStatusMessage(UpdateStatusKind.ApplyFailed, "", 0, true).Contains("unchanged"), "status texts");
    }
}
