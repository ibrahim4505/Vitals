using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TempPulse
{
    internal enum UpdateState
    {
        Idle,
        Checking,
        UpToDate,
        Available,
        Downloading,
        Applying,
        Error
    }

    internal enum UpdateStatusKind
    {
        None,
        Checking,
        Available,
        UpToDateTag,
        NoReleaseYet,
        GitHubUnreachable,
        UnexpectedResponse,
        CheckFailed,
        Downloading,
        Verifying,
        Applying,
        IntegrityFailed,
        DownloadFailed,
        FolderNotWritable,
        ApplyFailed
    }

    internal sealed class UpdateInfo
    {
        public string Tag;
        public string DownloadUrl;
        public string Sha256Url;
        public string ReleasePageUrl;
        public bool IsZip;
    }

    /// <summary>
    /// Lightweight, zero-dependency GitHub Releases updater.
    /// Checks github.com/ibrahim4505/Vitals/releases/latest asynchronously, verifies SHA-256
    /// checksums and PE headers before replacing Vitals.exe, and relaunches cleanly.
    /// </summary>
    internal sealed class UpdateChecker
    {
        internal const string CurrentVersion = "0.9.0";
        private const string LatestWebUrl = "https://github.com/ibrahim4505/Vitals/releases/latest";
        private const string AllowedDownloadPrefix = "https://github.com/ibrahim4505/Vitals/releases/download/";
        private const string ReleasesPageFallback = "https://github.com/ibrahim4505/Vitals/releases";

        private readonly object _sync = new object();
        private UpdateState _state = UpdateState.Idle;
        private UpdateInfo _available;
        private UpdateStatusKind _statusKind = UpdateStatusKind.None;
        private string _statusArg = "";
        private int _downloadPercent;
        private int _busy;

        public UpdateState State { get { lock (_sync) return _state; } }
        public UpdateInfo Available { get { lock (_sync) return _available; } }
        public string StatusMessage
        {
            get
            {
                UpdateStatusKind kind;
                string arg;
                int pct;
                lock (_sync)
                {
                    kind = _statusKind;
                    arg = _statusArg;
                    pct = _downloadPercent;
                }
                return FormatStatusMessage(kind, arg, pct, UiText.English);
            }
        }
        public int DownloadPercent { get { lock (_sync) return _downloadPercent; } }
        public bool HasUpdate { get { lock (_sync) return _state == UpdateState.Available && _available != null; } }

        internal static string FormatStatusMessage(UpdateStatusKind kind, string arg, int downloadPercent, bool english)
        {
            string a = arg ?? "";
            switch (kind)
            {
                case UpdateStatusKind.Checking:
                    return english ? "Checking for updates..." : "Güncellemeler kontrol ediliyor...";
                case UpdateStatusKind.Available:
                    return english ? ("Update available: " + a) : ("Yeni sürüm mevcut: " + a);
                case UpdateStatusKind.UpToDateTag:
                    return english ? ("Up to date (" + a + ")") : ("Güncelsin (" + a + ")");
                case UpdateStatusKind.NoReleaseYet:
                    return english ? "No release published yet." : "Henüz yayınlanmış yeni sürüm yok.";
                case UpdateStatusKind.GitHubUnreachable:
                    return english ? ("Could not reach GitHub" + a + ".") : ("GitHub’a bağlanılamadı" + a + ".");
                case UpdateStatusKind.UnexpectedResponse:
                    return english ? "Unexpected response from GitHub. Try again." : "GitHub’dan beklenmeyen yanıt alındı. Tekrar dene.";
                case UpdateStatusKind.CheckFailed:
                    return english ? "Update check failed." : "Güncelleme kontrolü başarısız.";
                case UpdateStatusKind.Downloading:
                    if (downloadPercent > 0)
                        return english ? ("Downloading update... " + downloadPercent + "%") : ("Güncelleme indiriliyor... %" + downloadPercent);
                    return english ? "Downloading update..." : "Güncelleme indiriliyor...";
                case UpdateStatusKind.Verifying:
                    return english ? "Verifying SHA-256 checksum..." : "SHA-256 bütünlüğü doğrulanıyor...";
                case UpdateStatusKind.Applying:
                    return english ? "Applying update and restarting..." : "Güncelleme uygulanıyor, yeniden başlatılıyor...";
                case UpdateStatusKind.IntegrityFailed:
                    return english ? "SHA-256 verification failed. Update cancelled." : "SHA-256 doğrulaması başarısız. Güncelleme iptal edildi.";
                case UpdateStatusKind.DownloadFailed:
                    return english ? "Download failed. Try again." : "İndirme başarısız. Tekrar dene.";
                default:
                    return "";
            }
        }

        public void CheckAsync(bool silent, Action onChanged)
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;

            lock (_sync)
            {
                if (!silent)
                {
                    _state = UpdateState.Checking;
                    _statusKind = UpdateStatusKind.Checking;
                    _statusArg = "";
                }
            }
            if (!silent && onChanged != null) onChanged();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (silent) Thread.Sleep(3000);
                    EnsureTls12();
                    UpdateInfo info = FetchLatestFromRedirect(10000);
                    Version parsedTag;
                    if (info == null || string.IsNullOrEmpty(info.Tag) || !TryParseLooseVersion(info.Tag, out parsedTag))
                    {
                        SetResult(silent ? UpdateState.Idle : UpdateState.Error, null,
                            silent ? UpdateStatusKind.None : UpdateStatusKind.UnexpectedResponse, "");
                    }
                    else if (IsNewerVersion(CurrentVersion, HardwareReport.BuildId, info.Tag))
                    {
                        SetResult(UpdateState.Available, info, UpdateStatusKind.Available, info.Tag);
                    }
                    else
                    {
                        SetResult(UpdateState.UpToDate, null,
                            silent ? UpdateStatusKind.None : UpdateStatusKind.UpToDateTag, info.Tag);
                    }
                }
                catch (WebException wex)
                {
                    var resp = wex.Response as HttpWebResponse;
                    if (resp != null && resp.StatusCode == HttpStatusCode.NotFound)
                    {
                        SetResult(silent ? UpdateState.Idle : UpdateState.Error, null,
                            silent ? UpdateStatusKind.None : UpdateStatusKind.NoReleaseYet, "");
                    }
                    else
                    {
                        string code = resp != null ? (" (" + (int)resp.StatusCode + ")") : (" (" + wex.Status + ")");
                        SetResult(silent ? UpdateState.Idle : UpdateState.Error, null,
                            silent ? UpdateStatusKind.None : UpdateStatusKind.GitHubUnreachable, code);
                    }
                }
                catch
                {
                    SetResult(silent ? UpdateState.Idle : UpdateState.Error, null,
                        silent ? UpdateStatusKind.None : UpdateStatusKind.CheckFailed, "");
                }
                finally
                {
                    Interlocked.Exchange(ref _busy, 0);
                    if (onChanged != null) onChanged();
                }
            });
        }

        public void DownloadAndApplyAsync(Action onChanged, Action onRequestExit)
        {
            UpdateInfo info;
            lock (_sync) info = _available;
            if (info == null) return;

            if (string.IsNullOrEmpty(info.DownloadUrl))
            {
                try { Process.Start(new ProcessStartInfo(info.ReleasePageUrl ?? ReleasesPageFallback) { UseShellExecute = true }); }
                catch { }
                return;
            }

            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;

            lock (_sync)
            {
                _state = UpdateState.Downloading;
                _downloadPercent = 0;
                _statusKind = UpdateStatusKind.Downloading;
                _statusArg = "";
            }
            if (onChanged != null) onChanged();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                string currentExe = Process.GetCurrentProcess().MainModule.FileName;
                string dir = Path.GetDirectoryName(currentExe);
                string stagedExe = Path.Combine(dir, "Vitals.exe.new");
                try
                {
                    EnsureTls12();
                    byte[] payload = DownloadBytes(info.DownloadUrl, 45000, pct =>
                    {
                        lock (_sync)
                        {
                            _downloadPercent = pct;
                            _statusKind = UpdateStatusKind.Downloading;
                            _statusArg = "";
                        }
                        if (onChanged != null) onChanged();
                    });

                    byte[] exeBytes = info.IsZip ? ExtractVitalsExeFromZip(payload) : payload;
                    if (!IsValidPe64(exeBytes))
                        throw new InvalidDataException("Invalid Vitals.exe binary.");

                    lock (_sync)
                    {
                        _statusKind = UpdateStatusKind.Verifying;
                        _statusArg = "";
                    }
                    if (onChanged != null) onChanged();

                    if (string.IsNullOrEmpty(info.Sha256Url) || !IsTrustedDownloadUrl(info.Sha256Url))
                        throw new CryptographicException("Missing SHA-256 manifest URL.");

                    byte[] sumsBytes = DownloadBytes(info.Sha256Url, 15000, null, 64 * 1024);
                    string sumsText = Encoding.UTF8.GetString(sumsBytes);
                    string expectedHash = ParseExpectedSha256(sumsText, "Vitals.exe");
                    if (string.IsNullOrEmpty(expectedHash) || !VerifySha256(exeBytes, expectedHash))
                        throw new CryptographicException("SHA-256 verification failed.");

                    File.WriteAllBytes(stagedExe, exeBytes);

                    lock (_sync)
                    {
                        _state = UpdateState.Applying;
                        _statusKind = UpdateStatusKind.Applying;
                        _statusArg = "";
                    }
                    if (onChanged != null) onChanged();

                    LaunchSwapAndRestart(Process.GetCurrentProcess().Id, currentExe, stagedExe);
                    if (onRequestExit != null) onRequestExit();
                }
                catch (CryptographicException)
                {
                    try { if (File.Exists(stagedExe)) File.Delete(stagedExe); } catch { }
                    lock (_sync)
                    {
                        _state = UpdateState.Available;
                        _statusKind = UpdateStatusKind.IntegrityFailed;
                        _statusArg = "";
                    }
                    Interlocked.Exchange(ref _busy, 0);
                    if (onChanged != null) onChanged();
                }
                catch
                {
                    try { if (File.Exists(stagedExe)) File.Delete(stagedExe); } catch { }
                    lock (_sync)
                    {
                        _state = UpdateState.Available;
                        _statusKind = UpdateStatusKind.DownloadFailed;
                        _statusArg = "";
                    }
                    Interlocked.Exchange(ref _busy, 0);
                    if (onChanged != null) onChanged();
                }
            });
        }

        private void SetResult(UpdateState state, UpdateInfo info, UpdateStatusKind kind, string arg)
        {
            lock (_sync)
            {
                _state = state;
                _available = info;
                _statusKind = kind;
                _statusArg = arg ?? "";
            }
        }

        private static void EnsureTls12()
        {
            // Never keep legacy Ssl3/Tls1.0 flags via |= — Windows 11 24H2/25H2 Schannel rejects them.
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; }
            catch { }
        }

        // Uses github.com/releases/latest 302 Location header — zero api.github.com 403 rate limits on CGNAT/Wi-Fi.
        private static UpdateInfo FetchLatestFromRedirect(int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(LatestWebUrl);
            req.Method = "HEAD";
            req.UserAgent = "Vitals-PC/" + CurrentVersion;
            req.AllowAutoRedirect = false;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                string location = resp.Headers["Location"];
                return ParseRedirectLocation(location);
            }
        }

        internal static UpdateInfo ParseRedirectLocation(string location)
        {
            if (string.IsNullOrEmpty(location)) return null;
            const string marker = "/releases/tag/";
            int idx = location.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            string tag = location.Substring(idx + marker.Length).Trim().Trim('/');
            int q = tag.IndexOfAny(new[] { '?', '#' });
            if (q >= 0) tag = tag.Substring(0, q);
            if (string.IsNullOrEmpty(tag)) return null;
            string dl = AllowedDownloadPrefix + tag + "/Vitals.exe";
            string sha = AllowedDownloadPrefix + tag + "/SHA256SUMS.txt";
            return new UpdateInfo
            {
                Tag = tag,
                DownloadUrl = IsTrustedDownloadUrl(dl) ? dl : null,
                Sha256Url = IsTrustedDownloadUrl(sha) ? sha : null,
                ReleasePageUrl = location.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? location : ReleasesPageFallback,
                IsZip = false
            };
        }

        private static byte[] DownloadBytes(string url, int timeoutMs, Action<int> onProgress, long maxBytes = 25L * 1024 * 1024)
        {
            if (!IsTrustedDownloadUrl(url))
                throw new InvalidOperationException("Untrusted update URL.");

            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.UserAgent = "Vitals-PC/" + CurrentVersion;
            req.AllowAutoRedirect = true;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;

            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var stream = resp.GetResponseStream())
            using (var ms = new MemoryStream())
            {
                long total = resp.ContentLength;
                if (total > maxBytes)
                    throw new InvalidDataException("Update package too large.");

                byte[] buf = new byte[16384];
                long readTotal = 0;
                int lastPct = -1;
                int n;
                while ((n = stream.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, n);
                    readTotal += n;
                    if (readTotal > maxBytes)
                        throw new InvalidDataException("Update package too large.");
                    if (total > 0 && onProgress != null)
                    {
                        int pct = (int)Math.Min(100, readTotal * 100 / total);
                        if (pct != lastPct && (pct - lastPct >= 5 || pct == 100))
                        {
                            lastPct = pct;
                            onProgress(pct);
                        }
                    }
                }
                return ms.ToArray();
            }
        }

        internal static string ParseExpectedSha256(string sumsText, string fileName)
        {
            if (string.IsNullOrWhiteSpace(sumsText) || string.IsNullOrWhiteSpace(fileName)) return null;
            using (var reader = new StringReader(sumsText))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length < 66) continue;
                    int sp = trimmed.IndexOfAny(new[] { ' ', '\t' });
                    if (sp != 64) continue;
                    string hex = trimmed.Substring(0, 64);
                    if (!IsHex64(hex)) continue;
                    string name = trimmed.Substring(sp).Trim().TrimStart('*');
                    if (string.Equals(Path.GetFileName(name), fileName, StringComparison.OrdinalIgnoreCase))
                        return hex.ToLowerInvariant();
                }
            }
            return null;
        }

        internal static bool VerifySha256(byte[] data, string expectedHex)
        {
            if (data == null || data.Length == 0 || !IsHex64(expectedHex)) return false;
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                var sb = new StringBuilder(64);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return string.Equals(sb.ToString(), expectedHex, StringComparison.OrdinalIgnoreCase);
            }
        }

        internal static bool IsHex64(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length != 64) return false;
            for (int i = 0; i < 64; i++)
            {
                char c = s[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        internal static bool IsTrustedDownloadUrl(string url)
        {
            return !string.IsNullOrEmpty(url) &&
                url.StartsWith(AllowedDownloadPrefix, StringComparison.OrdinalIgnoreCase);
        }

        internal static byte[] ExtractVitalsExeFromZip(byte[] zipBytes)
        {
            if (zipBytes == null || zipBytes.Length < 22) return null;
            using (var ms = new MemoryStream(zipBytes))
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    if (string.Equals(Path.GetFileName(entry.FullName), "Vitals.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        if (entry.Length < 200 * 1024 || entry.Length > 25 * 1024 * 1024) return null;
                        using (var es = entry.Open())
                        using (var outMs = new MemoryStream())
                        {
                            es.CopyTo(outMs);
                            return outMs.ToArray();
                        }
                    }
                }
            }
            return null;
        }

        internal static bool IsValidPe64(byte[] data)
        {
            if (data == null || data.Length < 200 * 1024 || data.Length > 25 * 1024 * 1024) return false;
            if (data[0] != (byte)'M' || data[1] != (byte)'Z') return false;
            int peOffset = BitConverter.ToInt32(data, 0x3C);
            if (peOffset < 0x40 || peOffset + 26 >= data.Length) return false;
            if (data[peOffset] != (byte)'P' || data[peOffset + 1] != (byte)'E' ||
                data[peOffset + 2] != 0 || data[peOffset + 3] != 0)
                return false;
            // Verify COFF Machine == IMAGE_FILE_MACHINE_AMD64 (0x8664) and Optional Header Magic == PE32+ (0x020B)
            ushort machine = BitConverter.ToUInt16(data, peOffset + 4);
            ushort optMagic = BitConverter.ToUInt16(data, peOffset + 24);
            return machine == 0x8664 && optMagic == 0x020B;
        }

        internal static UpdateInfo ParseReleaseJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            string tag = MatchJsonString(json, "tag_name");
            if (string.IsNullOrEmpty(tag)) return null;
            string htmlUrl = MatchJsonString(json, "html_url") ?? ReleasesPageFallback;

            string exeUrl = null;
            string zipUrl = null;
            foreach (Match m in Regex.Matches(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]+)\""))
            {
                string u = m.Groups[1].Value.Replace("\\/", "/");
                if (!IsTrustedDownloadUrl(u)) continue;
                if (u.EndsWith("/Vitals.exe", StringComparison.OrdinalIgnoreCase) && exeUrl == null)
                    exeUrl = u;
                else if (u.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && zipUrl == null)
                    zipUrl = u;
            }

            string chosen = exeUrl ?? zipUrl;
            return new UpdateInfo
            {
                Tag = tag,
                DownloadUrl = chosen,
                ReleasePageUrl = htmlUrl,
                IsZip = chosen != null && chosen.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            };
        }

        private static string MatchJsonString(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"([^\"]+)\"");
            return m.Success ? m.Groups[1].Value.Replace("\\/", "/") : null;
        }

        internal static bool IsNewerVersion(string currentVersion, string currentBuildId, string releaseTag)
        {
            if (string.IsNullOrWhiteSpace(releaseTag)) return false;
            string cleanTag = releaseTag.Trim();
            if (cleanTag.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                cleanTag = cleanTag.Substring(1);

            string tagBase = cleanTag;
            string tagSuffix = "";
            int dash = cleanTag.IndexOf('-');
            if (dash >= 0)
            {
                tagBase = cleanTag.Substring(0, dash);
                tagSuffix = cleanTag.Substring(dash + 1);
            }

            Version curV, relV;
            if (!TryParseLooseVersion(currentVersion, out curV) || !TryParseLooseVersion(tagBase, out relV))
                return false;

            int cmp = relV.CompareTo(curV);
            if (cmp > 0) return true;
            if (cmp < 0) return false;
            // Same numeric version: check git-<sha> tag mismatch if present
            if (!string.IsNullOrEmpty(tagSuffix) && tagSuffix.StartsWith("git-", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(currentBuildId) && currentBuildId.StartsWith("git-", StringComparison.OrdinalIgnoreCase))
            {
                return !string.Equals(tagSuffix, currentBuildId, StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        internal static bool TryParseLooseVersion(string text, out Version version)
        {
            version = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string s = text.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            int dash = s.IndexOf('-');
            if (dash >= 0) s = s.Substring(0, dash);
            string[] parts = s.Split('.');
            if (parts.Length == 1) s = s + ".0.0";
            else if (parts.Length == 2) s = s + ".0";
            return Version.TryParse(s, out version);
        }

        internal static string BuildSwapScript(int pid, string targetExe, string stagedExe)
        {
            return
                "@echo off\r\n" +
                "chcp 65001 >nul\r\n" +
                "setlocal\r\n" +
                "set \"PID=" + pid + "\"\r\n" +
                "set \"DST=" + targetExe + "\"\r\n" +
                "set \"SRC=" + stagedExe + "\"\r\n" +
                "for /L %%w in (1,1,20) do (\r\n" +
                "  tasklist /FI \"PID eq %PID%\" 2>nul | find \"%PID%\" >nul || goto swap\r\n" +
                "  timeout /t 1 /nobreak >nul\r\n" +
                ")\r\n" +
                ":swap\r\n" +
                "for /L %%i in (1,1,10) do (\r\n" +
                "  move /Y \"%SRC%\" \"%DST%\" >nul 2>&1 && goto launch\r\n" +
                "  timeout /t 1 /nobreak >nul\r\n" +
                ")\r\n" +
                "del /F /Q \"%SRC%\" >nul 2>&1\r\n" +
                "start \"\" \"%DST%\" --update-failed\r\n" +
                "del /F /Q \"%~f0\" >nul 2>&1\r\n" +
                "exit /b 1\r\n" +
                ":launch\r\n" +
                "start \"\" \"%DST%\"\r\n" +
                "del /F /Q \"%~f0\" >nul 2>&1\r\n";
        }

        private static void LaunchSwapAndRestart(int pid, string targetExe, string stagedExe)
        {
            string scriptPath = Path.Combine(Path.GetTempPath(), "vitals_update_" + Guid.NewGuid().ToString("N") + ".cmd");
            string script = BuildSwapScript(pid, targetExe, stagedExe);

            File.WriteAllText(scriptPath, script, new UTF8Encoding(false));
            Process.Start(new ProcessStartInfo("cmd.exe", "/c \"" + scriptPath + "\"")
            {
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
    }
}
