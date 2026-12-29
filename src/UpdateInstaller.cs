using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace TempPulse
{
    /// <summary>Every file the updater may touch. All of them sit next to the installed EXE and derive from its name.</summary>
    internal sealed class UpdatePaths
    {
        internal const string BackupSuffix = ".update-backup.exe";

        public readonly string Target;   // the installed EXE
        public readonly string Staged;   // verified new version, not yet active
        public readonly string Backup;   // copy of the running version; the helper runs from this file
        public readonly string Restore;  // temporary copy of the backup while rolling back
        public readonly string Journal;  // exists from "helper verified" until "new version is healthy"
        public readonly string JournalTemp;
        public readonly string Lock;     // one update per installation, across Windows sessions

        public UpdatePaths(string targetExe)
        {
            Target = Path.GetFullPath(targetExe);
            string stem = Path.Combine(Path.GetDirectoryName(Target), Path.GetFileNameWithoutExtension(Target));
            Staged = stem + ".update-new";
            Backup = stem + BackupSuffix;
            Restore = stem + ".update-restore";
            Journal = stem + ".update-journal";
            JournalTemp = Journal + ".tmp";
            Lock = stem + ".update-lock";
        }

        // The helper never takes a target path as an argument: it can only serve the installation it is a backup of.
        public static UpdatePaths FromBackup(string helperExe)
        {
            if (string.IsNullOrEmpty(helperExe) || !helperExe.EndsWith(BackupSuffix, StringComparison.OrdinalIgnoreCase)) return null;
            string stem = helperExe.Substring(0, helperExe.Length - BackupSuffix.Length);
            if (stem.Length == 0 || stem.EndsWith("\\", StringComparison.Ordinal) || stem.EndsWith("/", StringComparison.Ordinal)) return null;
            return new UpdatePaths(stem + ".exe");
        }
    }

    internal sealed class UpdateJournal
    {
        public string OldSha;
        public string NewSha;
        public int Starts; // starts of the new version that have not been confirmed healthy

        public string Format()
        {
            return "vitals-update=1\nold=" + OldSha + "\nnew=" + NewSha + "\nstarts=" + Starts.ToString(CultureInfo.InvariantCulture) + "\n";
        }

        public static UpdateJournal Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var j = new UpdateJournal();
            bool header = false, starts = false;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line == "vitals-update=1") header = true;
                else if (line.StartsWith("old=", StringComparison.Ordinal)) j.OldSha = line.Substring(4);
                else if (line.StartsWith("new=", StringComparison.Ordinal)) j.NewSha = line.Substring(4);
                else if (line.StartsWith("starts=", StringComparison.Ordinal))
                    starts = int.TryParse(line.Substring(7), NumberStyles.None, CultureInfo.InvariantCulture, out j.Starts);
            }
            return header && starts && UpdateChecker.IsHex64(j.OldSha) && UpdateChecker.IsHex64(j.NewSha) ? j : null;
        }
    }

    internal interface IUpdateChild
    {
        bool HasExited { get; }
        int ExitCode { get; }
    }

    /// <summary>Process and clock access of the helper. Files are always real.</summary>
    internal interface IUpdateHost
    {
        bool WaitForParentExit(int timeoutMs);
        IUpdateChild Launch(string exe, string args);
        void Sleep(int ms);
    }

    internal enum UpdateStartup
    {
        Normal,
        RollbackStarted, // the backup was launched to restore the previous version: this process must exit
        RestoreBlocked   // the previous version should come back but cannot now: open, tell the user, confirm nothing
    }

    /// <summary>
    /// Replaces the installed EXE without cmd.exe and restores the previous version when the new one does not start.
    ///
    /// 1. The running app writes the verified new EXE and a copy of itself, then starts the copy as helper.
    /// 2. The helper checks that it is a byte-exact copy of the installed EXE, writes the journal, waits for the app
    ///    to exit and renames the new EXE over the old one in a single step. The installed path is always a complete
    ///    old or a complete new version, never missing.
    /// 3. The new version deletes the journal once its UI has kept working. Until then the backup stays.
    /// 4. A crash before that restores the backup: at once while the helper is watching, or after
    ///    MaxUnconfirmedStarts starts if the helper is gone (power loss, sign-out). Time alone never does.
    /// </summary>
    internal static class UpdateInstaller
    {
        internal const string ApplyArg = "--apply-update";
        internal const string RecoverArg = "--recover-update";
        internal const string FailedArg = "--update-failed";

        internal const int MaxUnconfirmedStarts = 3;
        // Journal start counter once the new version has failed: it can never confirm itself any more.
        internal const int RestoreOwed = MaxUnconfirmedStarts + 1;
        // The same, on the journal file itself: Windows lets it be set while another program keeps the file from being written.
        // Explorer and attrib cannot set this one. A journal written anew does not have it, a start that is only counted keeps it.
        private const FileAttributes OwedMark = FileAttributes.Temporary;
        internal const int ParentExitTimeoutMs = 120000;
        internal const int HelperReadyTimeoutMs = 30000;
        internal const int WatchTimeoutMs = 10 * 60 * 1000;
        internal const int WatchStepMs = 500;
        internal const int HealthyAfterMs = 10000;

        internal const int ExitOk = 0;
        internal const int ExitRejected = 3;
        internal const int ExitNotApplied = 4;
        internal const int ExitRolledBack = 5;
        internal const int ExitRollbackFailed = 6;

        /// <summary>Not null: this helper opened no Vitals and has to say why. "changed" = missing or not a known version, "busy" = held or blocked.</summary>
        internal static string Refused;

        // Tests interrupt the sequence here. Always null in the product.
        internal static Action<string> StepHook = null;

        /// <summary>This process runs an unconfirmed version and may confirm it.</summary>
        private sealed class PendingStart
        {
            public UpdatePaths Paths;
            public string OwnSha;
            public UpdateJournal Seen; // null: the journal was damaged
            public string JournalFile; // FileIdentity of the journal at the start, only for a retry on exit
            public bool FromRecord;    // the journal could not be read: Seen is what the helper left beside it
        }

        private static PendingStart _pending;
        private static PendingStart _failed;     // this process runs a version whose restore failed
        private static long _healthySince;
        private static FileStream _appLock;      // held until this process ends once an update has been handed over

        private static void Step(string name)
        {
            Action<string> hook = StepHook;
            if (hook != null) hook(name);
        }

        // ---------------------------------------------------------------- running app: prepare

        internal static bool IsInstallWritable(string targetExe)
        {
            try
            {
                if (File.Exists(targetExe) && (File.GetAttributes(targetExe) & FileAttributes.ReadOnly) != 0) return false;
                string probe = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(targetExe)),
                    Path.GetFileNameWithoutExtension(targetExe) + ".update-probe-" + Guid.NewGuid().ToString("N"));
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Stages the update and starts the helper. Returns only when the helper has verified everything and waits for
        /// this process to exit. On any failure the installation is unchanged, the leftovers are removed and it throws.
        /// </summary>
        internal static void PrepareAndLaunch(string targetExe, byte[] newExe, string newSha)
        {
            var p = new UpdatePaths(targetExe);
            if (!UpdateChecker.IsValidPe64(newExe) || !UpdateChecker.VerifySha256(newExe, newSha))
                throw new CryptographicException("Update payload is not verified.");

            FileStream held = AcquireLock(p, 20, ms => Thread.Sleep(ms));
            if (held == null) throw new IOException("Another update of this installation is running.");
            if (File.Exists(p.Journal))
            {
                // An unconfirmed update still needs its journal and backup: leave both alone.
                held.Dispose();
                throw new IOException("The previous update is not finished.");
            }
            bool handedOver = false;
            try
            {
                string oldSha = Stage(p, newExe, newSha);
                using (Process self = Process.GetCurrentProcess())
                {
                    string args = ApplyArg + " --old " + oldSha + " --new " + newSha.ToLowerInvariant() + ParentArgs(self);
                    // Read-only sharing: nobody can swap the verified helper before it has started.
                    using (FileStream guard = OpenVerified(p.Backup, oldSha))
                    using (Process helper = Process.Start(HelperStartInfo(p.Backup, args)))
                    {
                        var clock = Stopwatch.StartNew();
                        while (!File.Exists(p.Journal))
                        {
                            if (helper.WaitForExit(50)) throw new IOException("Update helper refused (" + helper.ExitCode + ").");
                            if (clock.ElapsedMilliseconds > HelperReadyTimeoutMs)
                            {
                                try { helper.Kill(); helper.WaitForExit(5000); } catch { }
                                throw new IOException("Update helper did not answer.");
                            }
                        }
                    }
                }
                handedOver = true;
                _appLock = held;
            }
            finally
            {
                if (!handedOver)
                {
                    TryDelete(p.Journal);
                    DeleteLeftovers(p);
                    held.Dispose();
                }
            }
        }

        /// <summary>Writes the staged EXE and the backup. Returns the SHA-256 of the installed EXE.</summary>
        internal static string Stage(UpdatePaths p, byte[] newExe, string newSha)
        {
            // An unconfirmed update still needs its backup.
            if (File.Exists(p.Journal)) throw new IOException("The previous update is not finished.");
            DeleteStrict(p.Staged);
            DeleteStrict(p.Restore);
            DeleteStrict(p.Backup);

            WriteNew(p.Staged, newExe);
            Step("staged");
            byte[] current = File.ReadAllBytes(p.Target);
            string oldSha = Sha256Hex(current);
            WriteNew(p.Backup, current);
            Step("backup");

            using (OpenVerified(p.Staged, newSha)) { }
            using (OpenVerified(p.Backup, oldSha)) { }
            return oldSha;
        }

        // ---------------------------------------------------------------- helper

        /// <summary>Runs the helper when this process is one. Called first in Main: no mutex, no settings, no UI.</summary>
        internal static bool TryRunHelper(string[] args, out int exitCode)
        {
            exitCode = ExitOk;
            string self;
            try { using (Process cur = Process.GetCurrentProcess()) self = cur.MainModule.FileName; }
            catch { return false; }
            UpdatePaths p = UpdatePaths.FromBackup(self);
            if (p == null)
            {
                // Helper arguments on any other EXE are refused instead of opening a second app.
                if (args != null && (Array.IndexOf(args, ApplyArg) >= 0 || Array.IndexOf(args, RecoverArg) >= 0))
                {
                    exitCode = ExitRejected;
                    return true;
                }
                return false;
            }
            try
            {
                using (var host = new ProcessUpdateHost(args, p.Target))
                {
                    if (args != null && Array.IndexOf(args, ApplyArg) >= 0)
                        exitCode = host.ParentVerified ? RunApply(p, ArgValue(args, "--old"), ArgValue(args, "--new"), host) : ExitRejected;
                    else
                        exitCode = RunRecover(p, host); // also when someone starts the backup by hand
                }
            }
            catch { exitCode = ExitNotApplied; }
            return true;
        }

        internal static int RunApply(UpdatePaths p, string oldSha, string newSha, IUpdateHost host)
        {
            if (!UpdateChecker.IsHex64(oldSha) || !UpdateChecker.IsHex64(newSha) || File.Exists(p.Journal)) return ExitRejected;
            // Only the installation this file is an exact copy of, and only the version the app has verified.
            if (!SameSha(p.Backup, oldSha) || !SameSha(p.Target, oldSha) || !IsVerifiedExe(p.Staged, newSha)) return ExitRejected;

            var journal = new UpdateJournal { OldSha = oldSha, NewSha = newSha };
            WriteJournal(p, journal);
            Step("journal");

            if (!host.WaitForParentExit(ParentExitTimeoutMs)) return Abandon(p, oldSha, null, host, "timeout");
            Step("parent-exited");

            FileStream held = AcquireLock(p, 40, host.Sleep);
            if (held == null) return Abandon(p, oldSha, null, host, "locked");
            try
            {
                // Without the journal nobody would keep the backup: the old version was opened again and cancelled this.
                UpdateJournal current = ReadJournal(p);
                if (current == null || current.NewSha != newSha || !SameSha(p.Target, oldSha)) return Abandon(p, oldSha, held, host, "io");
                string failure = Replace(p.Staged, p.Target, newSha, host);
                if (failure != null) return Abandon(p, oldSha, held, host, failure);
                Step("swapped");

                IUpdateChild child;
                try
                {
                    using (OpenTarget(p, host, newSha)) child = host.Launch(p.Target, "");
                }
                catch { return Rollback(p, journal, held, host); }
                Step("launched");
                return Watch(p, journal, child, held, host);
            }
            finally { held.Dispose(); }
        }

        // The new version deletes the journal when it is healthy. A crash rolls back; being slow does not.
        private static int Watch(UpdatePaths p, UpdateJournal journal, IUpdateChild child, FileStream held, IUpdateHost host)
        {
            for (int waited = 0; waited < WatchTimeoutMs; waited += WatchStepMs)
            {
                if (!File.Exists(p.Journal)) return ExitOk;
                if (child.HasExited)
                {
                    if (!File.Exists(p.Journal)) return ExitOk;
                    // Closed, ended by the user or signed out: decided by the start counter.
                    return IsCrash(child.ExitCode) ? Rollback(p, journal, held, host) : ExitOk;
                }
                host.Sleep(WatchStepMs);
            }
            return ExitOk; // still running, not confirmed: the backup and the journal stay
        }

        /// <summary>Only exit codes of a crash: task manager, Process.Kill and sign-out end a process with others.</summary>
        internal static bool IsCrash(int exitCode)
        {
            uint c = unchecked((uint)exitCode);
            // Console closed, session ending, process started while the session ends.
            if (c == 0xC000013A || c == 0xC000026B || c == 0xC0000142) return false;
            // NTSTATUS error, .NET exception, CLR error or FailFast, C++ exception.
            return c >> 28 == 0xC || c == UnhandledException || c >> 16 == 0x8013 || c == 0xE06D7363;
        }

        private const uint UnhandledException = 0xE0434352;

        /// <summary>Restores the backup after an interrupted or repeatedly failing update.</summary>
        internal static int RunRecover(UpdatePaths p, IUpdateHost host)
        {
            if (!host.WaitForParentExit(ParentExitTimeoutMs)) return ExitNotApplied;
            FileStream held = AcquireLock(p, 40, host.Sleep);
            if (held == null)
            {
                // Another helper is at work or the folder is not writable. The user asked for Vitals: open it.
                UpdateJournal seen = ReadJournal(p);
                TryLaunch(p, host, FailedArg + "=rollback", TrySha(p.Backup), seen == null ? null : seen.NewSha);
                return ExitNotApplied;
            }
            try
            {
                UpdateJournal journal = ReadJournal(p);
                bool missing = !File.Exists(p.Target);
                string known = journal == null ? null : journal.NewSha; // the hash of a file found here proves nothing about it
                if (journal == null && !missing && File.Exists(p.Journal))
                    journal = new UpdateJournal { OldSha = Sha256Hex(File.ReadAllBytes(p.Backup)), NewSha = Sha256Hex(File.ReadAllBytes(p.Target)) }; // damaged
                if (!missing && (journal == null || !SameSha(p.Backup, journal.OldSha) || !SameSha(p.Target, journal.NewSha)))
                {
                    // Nothing to undo here: open what is installed, if it is one of the two versions.
                    held.Dispose();
                    return TryLaunch(p, host, "", TrySha(p.Backup), known) && Refused == null ? ExitOk : ExitNotApplied;
                }
                if (journal == null) journal = new UpdateJournal { OldSha = Sha256Hex(File.ReadAllBytes(p.Backup)) };
                return Rollback(p, journal, held, host, known);
            }
            finally { held.Dispose(); }
        }

        private static int Rollback(UpdatePaths p, UpdateJournal journal, FileStream held, IUpdateHost host)
        {
            return Rollback(p, journal, held, host, journal.NewSha);
        }

        private static int Rollback(UpdatePaths p, UpdateJournal journal, FileStream held, IUpdateHost host, string knownNew)
        {
            string failure;
            try
            {
                if (File.Exists(p.Target) && !SameSha(p.Target, journal.NewSha)) failure = "io"; // not ours any more
                else
                {
                    // First of all: the retries below take a while, and the user may open the failed version meanwhile.
                    MarkOwed(p, journal, host);
                    DeleteStrict(p.Restore);
                    WriteNew(p.Restore, File.ReadAllBytes(p.Backup));
                    Step("restore-copied");
                    failure = Replace(p.Restore, p.Target, journal.OldSha, host);
                }
            }
            catch (IOException) { failure = "io"; }
            catch (UnauthorizedAccessException) { failure = "io"; }

            if (failure != null)
            {
                // Keep the journal and the backup: a later start or running the backup by hand can still restore.
                // Again, in case an instance that was just opened wrote its own start in between.
                MarkOwed(p, journal, host);
                held.Dispose();
                TryLaunch(p, host, FailedArg + "=rollback", journal.OldSha, knownNew);
                return ExitRollbackFailed;
            }
            Step("restored");
            TryDelete(p.Journal);
            Step("rollback-journal");
            held.Dispose();
            return TryLaunch(p, host, FailedArg + "=launch", journal.OldSha) ? ExitRolledBack : ExitRollbackFailed;
        }

        // The next normal start asks for the restore instead of testing the failed version again.
        private static void MarkOwed(UpdatePaths p, UpdateJournal journal, IUpdateHost host)
        {
            if (!UpdateChecker.IsHex64(journal.OldSha) || !UpdateChecker.IsHex64(journal.NewSha)) return;
            // An EXE that cannot be read now may still be the failed one: the next start compares it again.
            if (!SameSha(p.Target, journal.NewSha) && (TrySha(p.Target) != null || !File.Exists(p.Target))) return;
            journal.Starts = RestoreOwed;
            Mark(p);
            for (int i = 0; i < 10; i++)
            {
                if (i > 0) host.Sleep(100); // a scanner may hold it for a moment
                try { WriteJournal(p, journal); return; } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        // Before the writes that may be refused. Without a journal there is nothing to mark.
        private static void Mark(UpdatePaths p)
        {
            try { File.SetAttributes(p.Journal, File.GetAttributes(p.Journal) | OwedMark); } catch { }
        }

        private static int Abandon(UpdatePaths p, string oldSha, FileStream held, IUpdateHost host, string reason)
        {
            // The installed version was not touched by this helper.
            TryDelete(p.Journal);
            TryDelete(p.Staged);
            if (held != null) held.Dispose();
            TryLaunch(p, host, FailedArg + "=" + reason, oldSha);
            return ExitNotApplied;
        }

        /// <summary>
        /// KI-15: this helper may be elevated, so a file someone else put in the place of the EXE would get its rights
        /// without a UAC prompt. False: the EXE is missing, cannot be read or is not one of the known versions.
        /// True says only that the file is a known version: Refused tells whether Windows started it (KI-24).
        /// </summary>
        private static bool TryLaunch(UpdatePaths p, IUpdateHost host, string args, params string[] known)
        {
            Refused = null;
            FileStream guard;
            try { guard = OpenTarget(p, host, known); }
            catch (Exception ex)
            {
                Refused = (ex is IOException && File.Exists(p.Target)) || ex is UnauthorizedAccessException ? "busy" : "changed";
                return false;
            }
            using (guard)
            {
                try { host.Launch(p.Target, args); } catch { Refused = "busy"; }
            }
            return true;
        }

        // Keep the result open until the process has started: the checked bytes are then the started bytes.
        private static FileStream OpenTarget(UpdatePaths p, IUpdateHost host, params string[] known)
        {
            for (int i = 0; ; i++)
            {
                try { return OpenVerified(p.Target, known); }
                catch (FileNotFoundException) { throw; }
                catch (IOException) { if (i == 9) throw; } // a scanner may hold it for a moment
                catch (UnauthorizedAccessException) { if (i == 9) throw; }
                host.Sleep(250);
            }
        }

        // ---------------------------------------------------------------- app start and health

        /// <summary>
        /// Called once the single-instance mutex is owned. Never throws and never blocks a normal start:
        /// without a journal it only looks for leftovers.
        /// </summary>
        internal static UpdateStartup OnStartup(bool allowRollback)
        {
            // Not Application.ExecutablePath: it decodes "%20" in folder names, and then the journal is never found.
            string exe;
            try { using (Process cur = Process.GetCurrentProcess()) exe = cur.MainModule.FileName; }
            catch { return UpdateStartup.Normal; }
            return OnStartup(exe, allowRollback, (p, args) =>
            {
                using (Process self = Process.GetCurrentProcess())
                using (Process.Start(HelperStartInfo(p.Backup, args + ParentArgs(self)))) { }
            });
        }

        internal static UpdateStartup OnStartup(string exePath, bool allowRollback, Action<UpdatePaths, string> launchHelper, int again = 2)
        {
            _pending = _failed = null;
            _healthySince = 0;
            try
            {
                var p = new UpdatePaths(exePath);
                if (!File.Exists(p.Journal))
                {
                    if (HasLeftovers(p)) CleanInBackground(p);
                    return UpdateStartup.Normal;
                }
                // Held by a scanner is not the same as damaged: decide nothing about the update in this session.
                UpdateJournal journal;
                string own = TrySha(p.Target);
                if (own == null) return UpdateStartup.Normal;
                if (!TryReadJournal(p, out journal))
                {
                    if (!allowRollback) RememberFailed(p, own);
                    return UpdateStartup.Normal;
                }
                if (journal != null && own == journal.OldSha)
                {
                    // Interrupted before the swap, or already rolled back. A live helper holds the lock and is left alone.
                    FileStream held = AcquireLock(p, 1, null);
                    if (held != null)
                    {
                        using (held) TryDelete(p.Journal);
                        CleanInBackground(p);
                    }
                    return UpdateStartup.Normal;
                }
                // Opened with a failure message while the update is still pending: the restore was blocked. This version has
                // failed, so neither closing it nor a working UI may confirm it (KI-10).
                var pending = new PendingStart { Paths = p, OwnSha = own, Seen = journal };
                if (!allowRollback)
                {
                    if (journal != null && own == journal.NewSha)
                    {
                        NoteFailed(pending);
                        pending.JournalFile = JournalIdentity(p);
                        _failed = pending;
                    }
                    return UpdateStartup.Normal;
                }
                if (journal == null || own != journal.NewSha)
                {
                    _pending = pending; // damaged journal or a version copied here by hand: ends when healthy
                    return UpdateStartup.Normal;
                }
                string seen = journal.Format();
                bool? recorded = RestoreRecorded(p, journal);
                bool begun = RestoreBegun(p, journal);
                // As with the journal: a record that cannot be read now decides nothing, and this session does not remove it.
                if (recorded == null && !begun && journal.Starts < MaxUnconfirmedStarts) return UpdateStartup.Normal;
                if (journal.Starts >= MaxUnconfirmedStarts || begun || recorded == true)
                {
                    string backup = File.Exists(p.Backup) ? TrySha(p.Backup) : "";
                    if (backup == null) return UpdateStartup.RestoreBlocked;
                    // Below the limit and without a record only the copy tells it, so the copy must have been read.
                    if (journal.Starts < MaxUnconfirmedStarts && recorded != true && !SameSha(p.Restore, journal.OldSha)) return UpdateStartup.RestoreBlocked;
                    if (backup == journal.OldSha)
                    {
                        // Without the lock the restore has to wait for a later start. No confirmation here either.
                        if (!CanLock(p)) return UpdateStartup.RestoreBlocked;
                        try
                        {
                            using (OpenVerified(p.Backup, journal.OldSha)) launchHelper(p, RecoverArg);
                        }
                        catch { return UpdateStartup.RestoreBlocked; }
                        return UpdateStartup.RollbackStarted;
                    }
                    journal.Starts = MaxUnconfirmedStarts - 1; // nothing to go back to: this version may prove itself
                }
                Step("start-judged");
                _pending = pending;
                journal.Starts++;
                // Changed meanwhile: judge the new state. If that does not end, this start is not counted, and Confirm judges again anyway.
                if (!CountStart(p, seen, journal) && again > 0) return OnStartup(exePath, allowRollback, launchHelper, again - 1);
            }
            catch { }
            return UpdateStartup.Normal;
        }

        /// <summary>
        /// KI-12, T-82: the helper keeps the lock while it watches, so a start cannot take it, and may note a failed restore after this
        /// start has read the journal. So the counter is changed in the file itself: while it is open nobody can replace the journal, and a
        /// mark set even now stays on it. False: the journal is not the one that was judged, nothing was written.
        /// </summary>
        private static bool CountStart(UpdatePaths p, string seen, UpdateJournal counted)
        {
            using (SafeFileHandle h = OpenJournal(p, GENERIC_WRITE, 0))
            {
                if (h.IsInvalid) return true; // gone or held: not counted, and a journal that is gone does not come back
                using (var fs = new FileStream(h, FileAccess.ReadWrite))
                {
                    bool stale = Marked(h); // before the judgement: there is nothing to go back to
                    UpdateJournal now = ReadJournal(fs);
                    if (now == null || now.Format() != seen || RestoreRecorded(p, now) != false) return false;
                    Step("start-held");
                    Overwrite(fs, counted);
                    if (stale) File.SetAttributes(p.Journal, FileAttributes.Normal);
                    return true;
                }
            }
        }

        // Others can read it meanwhile, but not write, replace or delete it.
        private static SafeFileHandle OpenJournal(UpdatePaths p, uint access, uint flags)
        {
            return CreateFile(p.Journal, GENERIC_READ | access, FILE_SHARE_READ, IntPtr.Zero, OPEN_EXISTING, flags, IntPtr.Zero);
        }

        private static UpdateJournal ReadJournal(FileStream fs)
        {
            var data = new byte[Math.Min(fs.Length, 4096)];
            return UpdateJournal.Parse(Encoding.ASCII.GetString(data, 0, fs.Read(data, 0, data.Length)));
        }

        // As long as before: only the digit of the counter differs.
        private static void Overwrite(FileStream fs, UpdateJournal journal)
        {
            byte[] data = Encoding.ASCII.GetBytes(journal.Format());
            fs.Position = 0;
            fs.Write(data, 0, data.Length);
            fs.SetLength(data.Length);
            fs.Flush(true);
        }

        private static bool Marked(SafeFileHandle h)
        {
            var info = new byte[52];
            return GetFileInformationByHandle(h, info) && (BitConverter.ToInt32(info, 0) & (int)OwedMark) != 0;
        }

        /// <summary>
        /// KI-12: the restore failed and the journal could not be written either. Only a restore makes the copy, and staging an
        /// update removes an older one, so the old version there beside its backup says the same. A file that cannot be read now counts.
        /// </summary>
        private static bool RestoreBegun(UpdatePaths p, UpdateJournal journal)
        {
            foreach (string file in new[] { p.Restore, p.Backup })
            {
                if (!File.Exists(file)) return false;
                string sha = TrySha(file);
                if (sha != null && sha != journal.OldSha) return false;
            }
            return true;
        }

        /// <summary>
        /// KI-12 K3/K4: no copy, no write to the journal, and the version with the message could not tell it either. What is left is
        /// the mark on the journal, or without it (FAT, no right to set it) the record the helper wrote beside the journal. Only a restore writes one that says "owed", and every later write of the
        /// journal takes it away, so a healthy update has none. It counts only for this pair of versions, beside its backup, and
        /// written after the last change of the journal: an old one proves nothing. null: there is one that cannot be read now.
        /// </summary>
        private static bool? RestoreRecorded(UpdatePaths p, UpdateJournal journal)
        {
            if (!File.Exists(p.Backup)) return false;
            string text, backup = TrySha(p.Backup);
            if (backup != null && backup != journal.OldSha) return false;
            try
            {
                if ((File.GetAttributes(p.Journal) & OwedMark) != 0) return true;
                if (!File.Exists(p.JournalTemp)) return false;
                text = File.ReadAllText(p.JournalTemp, Encoding.ASCII);
            }
            catch (FileNotFoundException) { return false; }
            catch { return null; }
            var owed = new UpdateJournal { OldSha = journal.OldSha, NewSha = journal.NewSha, Starts = RestoreOwed };
            return text == owed.Format() && WrittenAfter(p.JournalTemp, p.Journal);
        }

        // The change time of the older file cannot be put back like its other times. The USN also orders changes at the same moment.
        private static bool WrittenAfter(string path, string older)
        {
            byte[] info, basic, before;
            long usn, usnBefore;
            using (SafeFileHandle a = OpenAttributes(path))
            using (SafeFileHandle b = OpenAttributes(older))
            {
                if (a.IsInvalid || b.IsInvalid || !FileFacts(a, out info, out basic, out usn) || !FileFacts(b, out info, out before, out usnBefore)) return false;
            }
            long written = BitConverter.ToInt64(basic, 16), changed = BitConverter.ToInt64(before, 24);
            if (changed <= 0) return false; // FAT: nothing proves the order
            return usn != 0 && usnBefore != 0 ? usn > usnBefore && written >= changed : written > changed;
        }

        // K2b: the failed rename can leave the helper's exact restore record beside a locked journal.
        // Remember the pair now, not from whatever update happens to be installed at exit.
        private static void RememberFailed(UpdatePaths p, string own)
        {
            var journal = new FileInfo(p.Journal);
            if (!journal.Exists || (journal.Attributes & FileAttributes.ReparsePoint) != 0) return;
            string text = File.ReadAllText(p.JournalTemp, Encoding.ASCII);
            UpdateJournal copy = UpdateJournal.Parse(text);
            if (copy == null || copy.Starts != RestoreOwed || text != copy.Format() ||
                copy.NewSha != own || copy.OldSha == own || !SameSha(p.Backup, copy.OldSha) ||
                File.GetLastWriteTimeUtc(p.JournalTemp) < journal.LastWriteTimeUtc) return;
            // Without that (FAT) nothing would prove on exit that a journal nobody has read is still the same one.
            bool provable;
            string id = JournalIdentity(p, out provable);
            if (id != null && provable) _failed = new PendingStart { Paths = p, OwnSha = own, Seen = copy, JournalFile = id, FromRecord = true };
        }

        /// <summary>On exit: marks the journal this session has seen at its start, and no other one.</summary>
        private static void RetryFailed(PendingStart start)
        {
            if (start.JournalFile == null) return;
            UpdatePaths p = start.Paths;
            FileStream held = null;
            try
            {
                if (start.FromRecord)
                {
                    held = AcquireLock(p, 1, null);
                    if (held == null || !SameSha(p.Target, start.OwnSha) || !SameSha(p.Backup, start.Seen.OldSha) ||
                        (File.GetAttributes(p.JournalTemp) & FileAttributes.ReparsePoint) != 0 ||
                        File.ReadAllText(p.JournalTemp, Encoding.ASCII) != start.Seen.Format()) return;
                }
                // Judged and written through one handle: nobody can change, delete or replace the file in between,
                // and a journal that is gone is not created again.
                using (SafeFileHandle h = OpenJournal(p, GENERIC_WRITE, FILE_FLAG_OPEN_REPARSE_POINT))
                {
                    bool provable;
                    if (h.IsInvalid || FileIdentity(h, out provable) != start.JournalFile) return;
                    using (var fs = new FileStream(h, FileAccess.ReadWrite))
                    {
                        UpdateJournal now = ReadJournal(fs);
                        if (now == null || now.Starts >= RestoreOwed || now.OldSha != start.Seen.OldSha || now.NewSha != start.Seen.NewSha ||
                            (!start.FromRecord && now.Starts != start.Seen.Starts)) return;
                        now.Starts = RestoreOwed;
                        Overwrite(fs, now);
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally { if (held != null) held.Dispose(); }
        }

        private static string JournalIdentity(UpdatePaths p)
        {
            bool provable;
            return JournalIdentity(p, out provable);
        }

        // Asks only for attributes: that works while another program holds the file with no sharing at all.
        private static SafeFileHandle OpenAttributes(string path)
        {
            return CreateFile(path, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        }

        private static string JournalIdentity(UpdatePaths p, out bool provable)
        {
            using (SafeFileHandle h = OpenAttributes(p.Journal))
            {
                provable = false;
                return h.IsInvalid ? null : FileIdentity(h, out provable);
            }
        }

        /// <summary>
        /// Volume, file ID, size, times and last USN of a file, or null. A file made again gets another ID, also when Windows
        /// gives it the old creation time. A write or rename sets the change time and the USN, also when the other times are put back.
        /// provable: any later change will show. The clock alone cannot tell two changes at the same moment apart.
        /// </summary>
        private static string FileIdentity(SafeFileHandle h, out bool provable)
        {
            byte[] info, basic;
            long usn;
            provable = false;
            if (!FileFacts(h, out info, out basic, out usn)) return null;
            long changed = BitConverter.ToInt64(basic, 24);
            provable = usn != 0 || (changed > 0 && DateTime.UtcNow.ToFileTimeUtc() - changed > TimeSpan.TicksPerSecond);
            return BitConverter.ToString(info, 4, 8) + BitConverter.ToString(info, 20) + BitConverter.ToString(basic, 24, 8) + usn.ToString(CultureInfo.InvariantCulture);
        }

        // False: cannot be asked, or a link.
        private static bool FileFacts(SafeFileHandle h, out byte[] info, out byte[] basic, out long usn)
        {
            // BY_HANDLE_FILE_INFORMATION: attributes 0, created 4, accessed 12, written 20, volume 28, size 32, links 40, ID 44.
            // FILE_BASIC_INFO: created 0, accessed 8, written 16, changed 24, attributes 32.
            // USN_RECORD_V2: USN 24. It is 0 or fails on a volume without a change journal.
            info = new byte[52];
            basic = new byte[40];
            usn = 0;
            var record = new byte[1024];
            if (!GetFileInformationByHandle(h, info) || !GetFileInformationByHandleEx(h, 0, basic, (uint)basic.Length) ||
                (BitConverter.ToInt32(info, 0) & (int)FileAttributes.ReparsePoint) != 0) return false;
            uint got;
            if (DeviceIoControl(h, FSCTL_READ_FILE_USN_DATA, IntPtr.Zero, 0, record, (uint)record.Length, out got, IntPtr.Zero) && BitConverter.ToInt16(record, 4) == 2)
                usn = BitConverter.ToInt64(record, 24);
            return true;
        }

        // The helper said that the restore failed. It may have been unable to write that down, also without a copy.
        private static void NoteFailed(PendingStart start)
        {
            UpdateJournal now;
            if (!TryReadJournal(start.Paths, out now) || now == null || now.Starts >= RestoreOwed ||
                now.OldSha != start.Seen.OldSha || now.NewSha != start.Seen.NewSha) return;
            now.Starts = RestoreOwed;
            try { WriteJournal(start.Paths, now); } catch { }
        }

        private static bool CanLock(UpdatePaths p)
        {
            FileStream held = AcquireLock(p, 1, null);
            if (held == null) return false;
            held.Dispose();
            return true;
        }

        /// <summary>
        /// While this version is unproven, an exception in the UI ends the process as a crash. The usual dialog would
        /// end it with exit code 0, which looks like a normal exit. Call on the UI thread before the message loop.
        /// </summary>
        internal static void GuardUiExceptions()
        {
            if (_pending == null) return;
            System.Windows.Forms.Application.ThreadException += (s, e) =>
            {
                AppSettings.LogError("Update.Ui", e.Exception);
                PendingStart start = _pending;
                if (start != null && File.Exists(start.Paths.Backup)) Environment.Exit(unchecked((int)UnhandledException));
                // Confirmed meanwhile, or nothing to go back to: what WinForms does without a handler.
                System.Windows.Forms.DialogResult answer;
                using (var dlg = new System.Windows.Forms.ThreadExceptionDialog(e.Exception)) answer = dlg.ShowDialog();
                if (answer == System.Windows.Forms.DialogResult.Abort) { System.Windows.Forms.Application.Exit(); Environment.Exit(0); }
            };
        }

        /// <summary>After every successful UI refresh. A sensor cycle that takes long only delays the confirmation.</summary>
        internal static void OnUiRefreshed()
        {
            PendingStart start = _pending;
            if (start == null) return;
            long now = Stopwatch.GetTimestamp();
            if (_healthySince == 0) { _healthySince = now; return; }
            if ((now - _healthySince) * 1000 / Stopwatch.Frequency < HealthyAfterMs) return;
            _pending = null;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                for (int i = 0; i < 20; i++)
                {
                    if (Confirm(start)) { CleanInBackground(start.Paths); return; }
                    Thread.Sleep(500); // a scanner may hold the journal
                }
            });
        }

        /// <summary>The user closed the new version or restarted it as administrator: its UI was working.</summary>
        internal static void OnCleanExit()
        {
            PendingStart start = _pending;
            _pending = null;
            if (start != null) Confirm(start); // the files go at the next start
            if (_failed != null) RetryFailed(_failed);
        }

        internal static bool ConfirmPending()
        {
            PendingStart start = _pending;
            return start != null && Confirm(start);
        }

        // The journal may have changed since this process started, so it is judged again as it is now.
        private static bool Confirm(PendingStart start)
        {
            UpdatePaths p = start.Paths;
            if (!File.Exists(p.Journal)) return true;
            UpdateJournal now;
            if (!TryReadJournal(p, out now) || !MayConfirm(start, now)) return false;
            Step("confirm-judged");
            // KI-12: judged again and deleted through one handle, because the helper may just have noted a failed restore.
            try
            {
                using (SafeFileHandle h = OpenJournal(p, DELETE, 0))
                using (var fs = new FileStream(h, FileAccess.Read))
                {
                    bool marked = Marked(h);
                    if (!MayConfirm(start, ReadJournal(fs))) return false;
                    Step("confirm-held");
                    // The mark can be set in spite of the handle, but not once the file is being deleted: look again then.
                    if (!SetDelete(h, true) || (!marked && Marked(h) && SetDelete(h, false))) return false;
                }
            }
            catch { return false; } // held or gone: the caller asks again
            return !File.Exists(p.Journal);
        }

        private static bool MayConfirm(PendingStart start, UpdateJournal now)
        {
            UpdatePaths p = start.Paths;
            if (now == null || start.Seen == null) return now == null && start.Seen == null; // damaged then and now
            if (now.OldSha != start.Seen.OldSha || now.NewSha != start.Seen.NewSha) return false; // a later update
            return start.OwnSha != now.NewSha || (now.Starts <= MaxUnconfirmedStarts && !RestoreBegun(p, now) && RestoreRecorded(p, now) == false); // copied by hand, or not failed
        }

        private static bool SetDelete(SafeFileHandle h, bool delete)
        {
            IntPtr buf = Marshal.AllocHGlobal(4);
            try
            {
                Marshal.WriteInt32(buf, delete ? 1 : 0); // FILE_DISPOSITION_INFO { BOOLEAN DeleteFile; }
                return SetFileInformationByHandle(h, FileDispositionInfo, buf, 4);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // ---------------------------------------------------------------- messages

        /// <summary>null = not an update-failed argument, "" = the argument of v0.9.0 and older without a reason.</summary>
        internal static string ParseFailedReason(string arg)
        {
            if (arg == FailedArg) return "";
            return arg != null && arg.StartsWith(FailedArg + "=", StringComparison.Ordinal) ? arg.Substring(FailedArg.Length + 1) : null;
        }

        internal static string FailureMessage(string reason, bool en)
        {
            switch (reason)
            {
                case "timeout":
                    return en
                        ? "The update was not applied because Vitals did not close in time.\n\nYour current version is unchanged. Try updating again."
                        : "Vitals zamanında kapanmadığı için güncelleme uygulanmadı.\n\nMevcut sürümün değişmedi. Güncellemeyi tekrar dene.";
                case "launch":
                    return en
                        ? "The new version did not start correctly, so the previous version was restored."
                        : "Yeni sürüm düzgün açılmadığı için önceki sürüm geri yüklendi.";
                case "rollback":
                    return en
                        ? "The new version did not start correctly and the previous version could not be restored.\n\nClose Vitals and run the \"update-backup\" file in the Vitals folder to restore it."
                        : "Yeni sürüm düzgün açılmadı ve önceki sürüm geri yüklenemedi.\n\nGeri yüklemek için Vitals’ı kapatıp Vitals klasöründeki \"update-backup\" dosyasını çalıştır.";
                case "busy": // this and the next one are shown by the helper itself
                    return en
                        ? "Vitals could not be opened because another program is holding or blocking Vitals.exe.\n\nWait a moment and open Vitals again."
                        : "Başka bir program Vitals.exe dosyasını kullandığı veya engellediği için Vitals açılamadı.\n\nBiraz bekleyip Vitals’ı tekrar aç.";
                case "changed":
                    return en
                        ? "Vitals.exe is missing or is not a version this update knows, so it was not started.\n\nIf you installed it yourself, open it normally. Otherwise delete Vitals.exe if it is there and run the \"update-backup\" file in the Vitals folder to restore the previous version."
                        : "Vitals.exe eksik veya bu güncellemenin tanıdığı bir sürüm değil, bu yüzden başlatılmadı.\n\nDosyayı kendin kurduysan normal şekilde aç. Kurmadıysan Vitals.exe duruyorsa sil ve önceki sürümü geri yüklemek için Vitals klasöründeki \"update-backup\" dosyasını çalıştır.";
                case "io":
                    return en
                        ? "The update could not be applied because the Vitals files changed or could not be read.\n\nTry updating again."
                        : "Vitals dosyaları değiştiği veya okunamadığı için güncelleme uygulanamadı.\n\nGüncellemeyi tekrar dene.";
                default:
                    return en
                        ? "Vitals could not replace Vitals.exe because the file was locked.\n\nClose other Vitals instances or antivirus locks and try updating again."
                        : "Vitals.exe dosyası kilitli olduğu için güncelleme uygulanamadı.\n\nDiğer Vitals pencerelerini kapatıp güncellemeyi tekrar dene.";
            }
        }

        // ---------------------------------------------------------------- files

        private static bool HasLeftovers(UpdatePaths p)
        {
            return File.Exists(p.Staged) || File.Exists(p.Backup) || File.Exists(p.Restore) || File.Exists(p.JournalTemp);
        }

        // The backup cannot be deleted while the helper still runs from it, so this retries for a while.
        private static void CleanInBackground(UpdatePaths p)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                for (int i = 0; i < 40 && HasLeftovers(p); i++)
                {
                    CleanLeftovers(p);
                    if (HasLeftovers(p)) Thread.Sleep(500);
                }
            });
        }

        internal static void CleanLeftovers(UpdatePaths p)
        {
            FileStream held = AcquireLock(p, 1, null);
            if (held == null) return;
            using (held)
            {
                if (!File.Exists(p.Journal)) DeleteLeftovers(p);
            }
        }

        private static void DeleteLeftovers(UpdatePaths p)
        {
            TryDelete(p.Staged);
            TryDelete(p.Restore);
            TryDelete(p.JournalTemp);
            TryDelete(p.Backup);
        }

        internal static FileStream AcquireLock(UpdatePaths p, int attempts, Action<int> sleep)
        {
            for (int i = 0; i < attempts; i++)
            {
                if (i > 0) sleep(250);
                try { return new FileStream(p.Lock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return null;
        }

        internal static UpdateJournal ReadJournal(UpdatePaths p)
        {
            UpdateJournal journal;
            return TryReadJournal(p, out journal) ? journal : null;
        }

        /// <summary>False: could not be read now. True with null: read, but damaged.</summary>
        private static bool TryReadJournal(UpdatePaths p, out UpdateJournal journal)
        {
            journal = null;
            try { journal = UpdateJournal.Parse(File.ReadAllText(p.Journal, Encoding.ASCII)); return true; }
            catch { return false; }
        }

        internal static void WriteJournal(UpdatePaths p, UpdateJournal journal)
        {
            DeleteStrict(p.JournalTemp);
            WriteNew(p.JournalTemp, Encoding.ASCII.GetBytes(journal.Format()));
            if (!MoveFileEx(p.JournalTemp, p.Journal, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
                throw new IOException("Update journal", new Win32Exception(Marshal.GetLastWin32Error()));
        }

        // CreateNew after a delete: never writes through a link someone left under this name.
        private static void WriteNew(string path, byte[] data)
        {
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(data, 0, data.Length);
                fs.Flush(true);
            }
        }

        private static void DeleteStrict(string path)
        {
            if (File.Exists(path)) File.Delete(path);
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        // Nobody can write, delete or rename the file while the result is open.
        private static FileStream OpenVerified(string path, params string[] known)
        {
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            string actual;
            try { actual = Sha256Hex(fs); }
            catch { fs.Dispose(); throw; }
            foreach (string sha in known)
                if (string.Equals(actual, sha, StringComparison.OrdinalIgnoreCase)) return fs;
            fs.Dispose();
            throw new CryptographicException("SHA-256 mismatch.");
        }

        private static bool SameSha(string path, string sha)
        {
            string actual = TrySha(path);
            return actual != null && string.Equals(actual, sha, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>null when the file is missing or cannot be read now.</summary>
        private static string TrySha(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    return Sha256Hex(fs);
            }
            catch { return null; }
        }

        private static bool IsVerifiedExe(string path, string sha)
        {
            try
            {
                byte[] data = File.ReadAllBytes(path);
                return UpdateChecker.IsValidPe64(data) && UpdateChecker.VerifySha256(data, sha);
            }
            catch { return false; }
        }

        private static string Sha256Hex(byte[] data)
        {
            using (var ms = new MemoryStream(data, false)) return Sha256Hex(ms);
        }

        private static string Sha256Hex(Stream s)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>
        /// Renames source over target in one step, through the same handle the hash was checked on, so the bytes that
        /// become active are the bytes that were verified. Returns null or the failure reason.
        /// </summary>
        private static string Replace(string source, string target, string sha, IUpdateHost host)
        {
            string failure = "locked";
            int delay = 200;
            for (int i = 0; i < 12; i++)
            {
                if (i > 0) { host.Sleep(delay); delay = Math.Min(4000, delay * 2); }
                using (SafeFileHandle h = CreateFile(source, GENERIC_READ | GENERIC_WRITE | DELETE, FILE_SHARE_READ, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) { failure = File.Exists(source) ? "locked" : "io"; continue; }
                    using (var fs = new FileStream(h, FileAccess.ReadWrite))
                    {
                        if (!string.Equals(Sha256Hex(fs), sha, StringComparison.OrdinalIgnoreCase)) return "io";
                        Step("replace-verified");
                        if (RenameByHandle(h, target))
                        {
                            FlushFileBuffers(h);
                            return null;
                        }
                        failure = "locked";
                    }
                }
            }
            return failure;
        }

        private static bool RenameByHandle(SafeFileHandle h, string target)
        {
            // FILE_RENAME_INFO { BOOL ReplaceIfExists; HANDLE RootDirectory; DWORD FileNameLength; WCHAR FileName[]; }
            byte[] name = Encoding.Unicode.GetBytes(target);
            int lengthAt = IntPtr.Size * 2, nameAt = lengthAt + 4, size = nameAt + name.Length + 2;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.Copy(new byte[size], 0, buf, size);
                Marshal.WriteInt32(buf, 0, 1);
                Marshal.WriteInt32(buf, lengthAt, name.Length);
                Marshal.Copy(name, 0, new IntPtr(buf.ToInt64() + nameAt), name.Length);
                return SetFileInformationByHandle(h, FileRenameInfo, buf, (uint)size);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // ---------------------------------------------------------------- processes

        private static ProcessStartInfo HelperStartInfo(string exe, string args)
        {
            return new ProcessStartInfo(exe, args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) };
        }

        private static string ParentArgs(Process self)
        {
            return " --parent " + self.Id.ToString(CultureInfo.InvariantCulture) +
                " --parent-start " + self.StartTime.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture);
        }

        internal static string ArgValue(string[] args, string name)
        {
            int i = args == null ? -1 : Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        private sealed class ProcessUpdateHost : IUpdateHost, IDisposable
        {
            private sealed class Child : IUpdateChild
            {
                private readonly Process _p;
                public Child(Process p) { _p = p; }
                public bool HasExited { get { return _p.HasExited; } }
                public int ExitCode { get { return _p.ExitCode; } }
            }

            private readonly Process _parent;

            /// <summary>The caller is running, is the process that started us and runs the EXE we are a backup of.</summary>
            public readonly bool ParentVerified;

            public ProcessUpdateHost(string[] args, string target)
            {
                int pid;
                long start;
                if (!int.TryParse(ArgValue(args, "--parent"), NumberStyles.None, CultureInfo.InvariantCulture, out pid) ||
                    !long.TryParse(ArgValue(args, "--parent-start"), NumberStyles.None, CultureInfo.InvariantCulture, out start)) return;
                try
                {
                    Process p = Process.GetProcessById(pid);
                    if (p.StartTime.ToFileTimeUtc() != start) { p.Dispose(); return; } // the ID was reused
                    _parent = p;
                    ParentVerified = string.Equals(Path.GetFullPath(p.MainModule.FileName), target, StringComparison.OrdinalIgnoreCase);
                }
                catch { }
            }

            public bool WaitForParentExit(int timeoutMs)
            {
                return _parent == null || _parent.WaitForExit(timeoutMs);
            }

            public IUpdateChild Launch(string exe, string args)
            {
                return new Child(Process.Start(HelperStartInfo(exe, args)));
            }

            public void Sleep(int ms) { Thread.Sleep(ms); }

            public void Dispose() { if (_parent != null) _parent.Dispose(); }
        }

        private const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, DELETE = 0x00010000;
        private const uint FILE_READ_ATTRIBUTES = 0x80, FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000, FSCTL_READ_FILE_USN_DATA = 0x000900EB;
        private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4, OPEN_EXISTING = 3;
        private const uint MOVEFILE_REPLACE_EXISTING = 1, MOVEFILE_WRITE_THROUGH = 8;
        private const int FileRenameInfo = 3, FileDispositionInfo = 4;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileEx(string from, string to, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle h, int infoClass, IntPtr info, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle h, [Out] byte[] info);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int infoClass, [Out] byte[] info, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr input, uint inputSize, [Out] byte[] output, uint outputSize, out uint got, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlushFileBuffers(SafeFileHandle h);
    }
}
