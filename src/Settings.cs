using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace TempPulse
{
    public enum TrayDisplayMode
    {
        Highest = 0,
        Cpu = 1,
        Gpu = 2
    }

    public enum OverlayCorner
    {
        TopRight = 0,
        TopLeft = 1,
        BottomRight = 2,
        BottomLeft = 3,
        TopCenter = 4,
        Custom = 5
    }

    public enum OverlayLayout
    {
        Box = 0,
        Strip = 1
    }

    public enum HudSection
    {
        Perf = 0,
        Gpu = 1,
        Cpu = 2,
        Vram = 3,
        Ram = 4,
        Pch = 5,
        GpuFan = 6,
        CpuFan = 7,
        Device = 8
    }

    public enum Ddr5RamWakeMode
    {
        Auto = 0,
        Enabled = 1,
        Disabled = 2
    }

    public sealed class AppSettings
    {
        public static readonly int[] AllowedWarnThresholds = { 70, 75, 80, 85, 90, 95, 96, 97, 98, 99 };
        private static readonly HudSection[] DefaultHudOrder =
        {
            HudSection.Perf,
            HudSection.Gpu,
            HudSection.GpuFan,
            HudSection.Cpu,
            HudSection.CpuFan,
            HudSection.Vram,
            HudSection.Ram,
            HudSection.Pch,
            HudSection.Device
        };

        public TrayDisplayMode TrayMode { get; set; }
        public bool English { get; set; }
        public UiThemeId UiTheme { get; set; }
        public TrayIconStyle TrayStyle { get; set; }
        public PanelUiStyle PanelUi { get; set; }
        public int PanelWidth { get; set; }
        public int PanelHeight { get; set; }
        public bool TrayShowHighest { get; set; }
        public bool TrayShowCpu { get; set; }
        public bool TrayShowGpu { get; set; }
        public bool TrayShowRam { get; set; }
        public bool TrayShowFps { get; set; }
        public bool TaskbarWidgetEnabled { get; set; }
        public int TaskbarWidgetOffsetX { get; set; }

        public OverlayCorner HudCorner { get; set; }
        public int HudCustomX { get; set; }
        public int HudCustomY { get; set; }
        public OverlayLayout HudLayout { get; set; }
        internal const int DefaultHudBgOpacity = 75;
        internal const uint HotkeyModAlt = 0x0001u;
        internal const uint HotkeyModControl = 0x0002u;
        internal const uint HotkeyModShift = 0x0004u;
        internal const uint DefaultHudHotkeyModifiers = HotkeyModAlt;
        internal const uint DefaultHudHotkeyKey = 0x4Fu; // VK_O
        public int HudScalePercent { get; set; }
        public int HudBgOpacityPercent { get; set; }
        public uint HudHotkeyModifiers { get; set; }
        public uint HudHotkeyKey { get; set; }
        public string ActiveHudProfile { get; set; }
        public int PollIntervalMs { get; set; }
        public int WarnThresholdC { get; set; }
        public bool AlertsEnabled { get; set; }
        public bool OverlayEnabled { get; set; }
        public bool StartWithWindows { get; set; }
        public bool StartMinimized { get; set; }
        public bool CloseToTray { get; set; }
        public bool SkipAdminPrompt { get; set; }
        public Ddr5RamWakeMode Ddr5RamWakeMode { get; set; }
        public string Ddr5RamWakeHostId { get; set; }

        // Granular HUD metric visibility toggles (Default: ONLY FPS on fresh start)
        public bool ShowFps { get; set; }
        public bool ShowFps1Percent { get; set; }
        public bool ShowFrametimeGraph { get; set; }
        public bool ShowFrametimeMs { get; set; }

        public bool ShowGpuTemp { get; set; }
        public bool ShowGpuHotSpot { get; set; }
        public bool ShowGpuVramTemp { get; set; }
        public bool ShowGpuLoad { get; set; }
        public bool ShowGpuClock { get; set; }
        public bool ShowGpuWatt { get; set; }
        public bool ShowGpuFan { get; set; }

        public bool ShowCpuTemp { get; set; }
        public bool ShowCpuLoad { get; set; }
        public bool ShowCpuClock { get; set; }
        public bool ShowCpuWatt { get; set; }
        public bool ShowCpuFan { get; set; }

        public bool ShowVram { get; set; }
        public bool ShowVramClock { get; set; }
        public bool ShowRam { get; set; }
        public bool ShowRamTemp { get; set; }
        public bool ShowPchTemp { get; set; }
        public bool ShowGpuName { get; set; }
        public bool ShowCpuName { get; set; }
        public bool ShowDeviceName { get; set; }

        public List<HudSection> HudOrder { get; private set; }

        private static readonly string SettingsDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Vitals");
        private static readonly string LegacySettingsDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TempPulse");
        private static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.ini");
        private static readonly string LegacySettingsPath = Path.Combine(LegacySettingsDir, "settings.ini");
        private const string RunRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppName = "Vitals";
        private const string LegacyAppName = "TempPulse";

        public AppSettings()
        {
            TrayMode = TrayDisplayMode.Highest;
            UiTheme = UiThemeId.Obsidian;
            TrayStyle = TrayIconStyle.CleanDigit;
            PanelUi = PanelUiStyle.VitalsStudio;
            PanelWidth = 880;
            PanelHeight = 582;
            TrayShowHighest = true;
            TrayShowCpu = false;
            TrayShowGpu = false;
            TrayShowRam = false;
            TrayShowFps = false;
            TaskbarWidgetEnabled = false;
            TaskbarWidgetOffsetX = -1;

            HudCorner = OverlayCorner.TopRight;
            HudCustomX = int.MinValue;
            HudCustomY = int.MinValue;
            HudLayout = OverlayLayout.Strip;
            HudScalePercent = 100;
            HudBgOpacityPercent = DefaultHudBgOpacity;
            HudHotkeyModifiers = DefaultHudHotkeyModifiers;
            HudHotkeyKey = DefaultHudHotkeyKey;
            ActiveHudProfile = "";
            PollIntervalMs = 100;
            WarnThresholdC = 85;
            AlertsEnabled = true;
            OverlayEnabled = true;
            StartWithWindows = IsStartupEnabled();
            StartMinimized = false;
            CloseToTray = true;
            SkipAdminPrompt = false;
            Ddr5RamWakeMode = Ddr5RamWakeMode.Auto;
            Ddr5RamWakeHostId = "";

            // Fresh start: ONLY FPS enabled by default
            HudOrder = new List<HudSection>(9);
            ResetHudOrder();
            ApplyHudPreset(0);
        }

        public static bool IsValidHudHotkey(uint modifiers, uint vk)
        {
            if ((modifiers & ~(HotkeyModAlt | HotkeyModControl | HotkeyModShift)) != 0)
                return false;

            // F1..F11 (F12 / 0x7B is reserved by Windows for debugger use per RegisterHotKey docs)
            bool isFuncKey = (vk >= 0x70u && vk <= 0x7Au);
            bool isAlphaNum = (vk >= 0x30u && vk <= 0x39u) || (vk >= 0x41u && vk <= 0x5Au); // 0..9, A..Z
            bool isNumpad = (vk >= 0x60u && vk <= 0x69u);
            bool isNavSpecial = vk == 0x2Du || vk == 0x24u || vk == 0x23u || vk == 0x21u || vk == 0x22u ||
                                vk == 0x13u || vk == 0x91u || vk == 0xC0u; // Ins, Home, End, PgUp, PgDn, Pause, Scroll, `~

            if (!isFuncKey && !isAlphaNum && !isNumpad && !isNavSpecial)
                return false;

            // Non-function keys require Alt or Ctrl so normal typing / Shift+letter is never hijacked
            if (!isFuncKey && (modifiers & (HotkeyModAlt | HotkeyModControl)) == 0)
                return false;

            return true;
        }

        public static string FormatHudHotkey(uint modifiers, uint vk)
        {
            if (!IsValidHudHotkey(modifiers, vk))
                return "Alt+O";
            var sb = new StringBuilder(24);
            if ((modifiers & HotkeyModControl) != 0) sb.Append("Ctrl+");
            if ((modifiers & HotkeyModAlt) != 0) sb.Append("Alt+");
            if ((modifiers & HotkeyModShift) != 0) sb.Append("Shift+");
            if (vk >= 0x70u && vk <= 0x7Bu) sb.Append('F').Append((vk - 0x70u + 1u).ToString());
            else if (vk >= 0x30u && vk <= 0x39u) sb.Append((char)vk);
            else if (vk >= 0x41u && vk <= 0x5Au) sb.Append((char)vk);
            else if (vk >= 0x60u && vk <= 0x69u) sb.Append("Num").Append((vk - 0x60u).ToString());
            else if (vk == 0x2Du) sb.Append("Ins");
            else if (vk == 0x24u) sb.Append("Home");
            else if (vk == 0x23u) sb.Append("End");
            else if (vk == 0x21u) sb.Append("PgUp");
            else if (vk == 0x22u) sb.Append("PgDn");
            else if (vk == 0x13u) sb.Append("Pause");
            else if (vk == 0x91u) sb.Append("ScrLk");
            else if (vk == 0xC0u) sb.Append('~');
            else sb.Append("0x").Append(vk.ToString("X2"));
            return sb.ToString();
        }

        public string HudHotkeyText
        {
            get { return FormatHudHotkey(HudHotkeyModifiers, HudHotkeyKey); }
        }

        public void ResetHudOrder()
        {
            if (HudOrder == null)
                HudOrder = new List<HudSection>(9);
            HudOrder.Clear();
            for (int i = 0; i < DefaultHudOrder.Length; i++)
                HudOrder.Add(DefaultHudOrder[i]);
        }

        public void NormalizeHudOrder()
        {
            if (HudOrder == null)
            {
                ResetHudOrder();
                return;
            }

            // The HUD checks the order on every pass. A valid permutation needs no rebuild.
            if (HudOrder.Count == DefaultHudOrder.Length)
            {
                int seen = 0;
                for (int i = 0; i < HudOrder.Count; ++i)
                {
                    int value = (int)HudOrder[i];
                    if (value < 0 || value >= DefaultHudOrder.Length) break;
                    seen |= 1 << value;
                }
                if (seen == (1 << DefaultHudOrder.Length) - 1) return;
            }
            var clean = new List<HudSection>(9);
            for (int i = 0; i < HudOrder.Count; i++)
            {
                HudSection sec = HudOrder[i];
                int v = (int)sec;
                if (v >= 0 && v <= 8 && !clean.Contains(sec))
                    clean.Add(sec);
            }
            for (int i = 0; i < DefaultHudOrder.Length; i++)
            {
                HudSection sec = DefaultHudOrder[i];
                if (!clean.Contains(sec))
                    clean.Add(sec);
            }
            HudOrder.Clear();
            HudOrder.AddRange(clean);
        }

        public bool IsSectionActive(HudSection sec)
        {
            switch (sec)
            {
                case HudSection.Perf:
                    return ShowFps || ShowFps1Percent || ShowFrametimeGraph || ShowFrametimeMs;
                case HudSection.Gpu:
                    return ShowGpuTemp || ShowGpuHotSpot || ShowGpuLoad || ShowGpuClock || ShowGpuWatt || ShowGpuName;
                case HudSection.GpuFan:
                    return ShowGpuFan;
                case HudSection.Cpu:
                    return ShowCpuTemp || ShowCpuLoad || ShowCpuClock || ShowCpuWatt || ShowCpuName;
                case HudSection.CpuFan:
                    return ShowCpuFan;
                case HudSection.Vram:
                    return ShowVram || ShowVramClock || ShowGpuVramTemp;
                case HudSection.Ram:
                    return ShowRam || ShowRamTemp;
                case HudSection.Pch:
                    return ShowPchTemp;
                case HudSection.Device:
                    return ShowDeviceName;
                default:
                    return false;
            }
        }

        public void EnsureAtLeastOneTrayIcon()
        {
            if (!TrayShowHighest && !TrayShowCpu && !TrayShowGpu && !TrayShowRam && !TrayShowFps)
                TrayShowHighest = true;
        }

        public void MoveSectionToActiveEnd(HudSection sec)
        {
            NormalizeHudOrder();
            HudOrder.Remove(sec);
            int insertAt = 0;
            for (int i = 0; i < HudOrder.Count; i++)
            {
                if (IsSectionActive(HudOrder[i]))
                    insertAt = i + 1;
            }
            HudOrder.Insert(insertAt, sec);
        }

        public void ToggleMetric(HudSection sec, Action flip)
        {
            bool wasActive = IsSectionActive(sec);
            if (flip != null) flip();
            EnsureAtLeastOneHudMetric();
            bool isNowActive = IsSectionActive(sec);
            if (!wasActive && isNowActive)
                MoveSectionToActiveEnd(sec);
        }

        public bool MoveSection(HudSection sec, int delta)
        {
            NormalizeHudOrder();
            int idx = HudOrder.IndexOf(sec);
            if (idx < 0) return false;
            int target = idx + delta;
            if (target < 0 || target >= HudOrder.Count) return false;

            HudSection tmp = HudOrder[idx];
            HudOrder[idx] = HudOrder[target];
            HudOrder[target] = tmp;
            return true;
        }

        /// <summary>
        /// 0 = Sadece FPS, 1 = FPS Detay (%1 + Frametime), 2 = Oyun (Temel), 3 = Hepsi
        /// </summary>
        public void ApplyHudPreset(int preset)
        {
            ActiveHudProfile = "";
            ShowFps = true;
            ShowFps1Percent = (preset >= 1);
            ShowFrametimeGraph = (preset == 1 || preset >= 3);
            ShowFrametimeMs = (preset >= 1);

            ShowGpuTemp = (preset >= 2);
            ShowGpuHotSpot = false;
            ShowGpuVramTemp = false;
            ShowGpuLoad = (preset >= 2);
            ShowGpuClock = (preset >= 3);
            ShowGpuWatt = (preset >= 2);
            ShowGpuFan = (preset >= 3);

            ShowCpuTemp = (preset >= 2);
            ShowCpuLoad = (preset >= 2);
            ShowCpuClock = (preset >= 3);
            ShowCpuWatt = (preset >= 2);
            ShowCpuFan = (preset >= 3);

            ShowVram = (preset >= 2);
            ShowVramClock = (preset >= 3);
            ShowRam = (preset >= 2);
            ShowRamTemp = (preset >= 3);
            ShowPchTemp = (preset >= 3);
            ShowGpuName = false;
            ShowCpuName = false;
            ShowDeviceName = false;

            ResetHudOrder();
        }

        public bool HasAnyHudMetric()
        {
            return ShowFps || ShowFps1Percent || ShowFrametimeGraph || ShowFrametimeMs ||
                   ShowGpuTemp || ShowGpuHotSpot || ShowGpuVramTemp || ShowGpuLoad || ShowGpuClock || ShowGpuWatt || ShowGpuFan || ShowGpuName ||
                   ShowCpuTemp || ShowCpuLoad || ShowCpuClock || ShowCpuWatt || ShowCpuFan || ShowCpuName ||
                   ShowVram || ShowVramClock || ShowRam || ShowRamTemp || ShowPchTemp || ShowDeviceName;
        }

        public void EnsureAtLeastOneHudMetric()
        {
            if (!HasAnyHudMetric())
                ShowFps = true;
        }

        internal static volatile bool DiagnosticsEnabled;
        private static readonly Dictionary<string, DateTime> NextLog = new Dictionary<string, DateTime>();

        // Local only. Do not persist exception messages, file paths or stack traces.
        internal static void LogError(string area, Exception ex)
        {
            WriteDiagnostic(area, ex.GetType().Name, 60);
        }

        internal static void LogThermal(string area, string details)
        {
            WriteDiagnostic(area, details, 15);
        }

        internal static void LogGpu(string sample)
        {
            WriteDiagnostic("GPU", sample, 2);
        }

        // Rare user-driven events (admin restart and its failure). Not throttled.
        internal static void LogEvent(string area, string details)
        {
            WriteDiagnostic(area, details, 0);
        }

        // One line per wake hold window; not throttled with the periodic GPU sample.
        internal static void LogGpuSettle(string details)
        {
            WriteDiagnostic("GPU.Settle", details, 0);
        }

        private static void WriteDiagnostic(string area, string details, int seconds)
        {
            if (!DiagnosticsEnabled) return;
            try
            {
                lock (NextLog)
                {
                    DateTime now = DateTime.UtcNow;
                    DateTime next;
                    if (NextLog.TryGetValue(area, out next) && now < next) return;
                    NextLog[area] = now.AddSeconds(seconds);
                    Directory.CreateDirectory(SettingsDir);
                    string path = Path.Combine(SettingsDir, "diagnostics.log");
                    string line = now.ToString("o") + " " + area + " " + details + Environment.NewLine;
                    AppendBoundedLog(path, line, DiagnosticsLogLimit);
                }
            }
            catch { } // Diagnostics must also work with a read-only profile.
        }

        internal const long DiagnosticsLogLimit = 65536;

        // File.Replace with no backup can fail after deleting the archive (ERROR_UNABLE_TO_MOVE_REPLACEMENT, 1176);
        // the full log is then the only copy, so move it into the archive slot once before truncating it.
        // The caller starts a new file either way.
        private static bool TryMoveAfterLostArchive(string path)
        {
            try
            {
                string rotated = RotatedLogPath(path);
                if (File.Exists(rotated) || !File.Exists(path)) return false;
                File.Move(path, rotated);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal static string RotatedLogPath(string path)
        {
            return Path.Combine(Path.GetDirectoryName(path),
                Path.GetFileNameWithoutExtension(path) + ".1" + Path.GetExtension(path));
        }

        // Appends one line. When the line would push the log past the limit, the current log
        // replaces the single rotated copy (name.1.ext) and a fresh log starts, so older lines
        // survive one rotation and the two files together never exceed 2 * limit bytes.
        // If the rotation fails (a file is locked or read-only) the log is truncated as before,
        // so logging never stalls on a full log.
        internal static void AppendBoundedLog(string path, string line, long limit)
        {
            long lineBytes = Encoding.UTF8.GetByteCount(line);
            if (lineBytes > limit) return;
            bool append = true;
            var info = new FileInfo(path);
            if (info.Exists && info.Length + lineBytes > limit)
            {
                try
                {
                    // One step: a failed rotation leaves the previous archive in place (Neon/Astra: active log
                    // held open without delete sharing deleted .1 first, then failed the move).
                    string rotated = RotatedLogPath(path);
                    if (File.Exists(rotated)) File.Replace(path, rotated, null);
                    else File.Move(path, rotated);
                }
                catch (IOException) { TryMoveAfterLostArchive(path); append = false; }
                catch (UnauthorizedAccessException) { TryMoveAfterLostArchive(path); append = false; }
            }
            using (var writer = new StreamWriter(path, append, new UTF8Encoding(false)))
                writer.Write(line);
        }

        internal static TrayIconStyle MigrateLegacyTrayStyle(int legacyStyle)
        {
            switch (legacyStyle)
            {
                case 4: return TrayIconStyle.OpenArc;    // Legacy ArcGauge -> OpenArc
                case 5: return TrayIconStyle.StackedTag; // Legacy SplitTag -> StackedTag
                case 3:                                  // Legacy CornerBracket -> PureColor
                case 6:                                  // Legacy CrispOutline -> PureColor
                case 9: return TrayIconStyle.PureColor;  // Legacy SolidBadge -> PureColor
                case 1:                                  // Legacy GlassPill -> DotNumber
                case 8: return TrayIconStyle.DotNumber;  // Legacy VerticalMeter -> DotNumber
                case 0:                                  // Legacy Precision -> CleanDigit
                case 2:                                  // Legacy TelemetryBar -> CleanDigit
                case 7:                                  // Legacy MinimalText -> CleanDigit
                default: return TrayIconStyle.CleanDigit;
            }
        }

        public static AppSettings Load()
        {
            string sourcePath = SettingsPath;
            bool migratedFromLegacy = false;
            // Only the backup is left when Windows stopped between the two renames of a save.
            if (!File.Exists(sourcePath) && TryReadUsable(sourcePath + ".bak") == null)
            {
                if (File.Exists(LegacySettingsPath))
                {
                    sourcePath = LegacySettingsPath;
                    migratedFromLegacy = true;
                }
                else
                {
                    var fresh = new AppSettings();
                    fresh.English = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "tr";
                    fresh.Save();
                    return fresh;
                }
            }
            return LoadFrom(sourcePath, migratedFromLegacy, true);
        }

        internal static AppSettings LoadFrom(string sourcePath, bool migratedFromLegacy, bool saveOnUpgrade)
        {
            var s = new AppSettings();
            int version = 1;
            bool hasMultiTrayKeys = false;
            bool hasExplicitWakeMode = false;
            int rawTrayStyle = -1;
            try
            {
                if (string.IsNullOrEmpty(sourcePath) || (!File.Exists(sourcePath) && !File.Exists(sourcePath + ".bak")))
                    return s;

                bool fromBackup;
                string[] lines = ReadSettings(sourcePath, out fromBackup, out s._unreadPath);
                if (lines == null)
                {
                    s.English = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "tr";
                    s.StartWithWindows = IsStartupEnabled();
                    return s;
                }

                foreach (string rawLine in lines)
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();

                    int intVal;
                    uint uintVal;
                    bool boolVal;
                    if (key == "Version" && int.TryParse(val, out intVal))
                        version = intVal;
                    else if (key == "Diagnostics" && bool.TryParse(val, out boolVal))
                        DiagnosticsEnabled = boolVal;
                    else if (key == "Language")
                        s.English = string.Equals(val, "en", StringComparison.OrdinalIgnoreCase);
                    else if (key == "UiTheme" && int.TryParse(val, out intVal) && intVal >= 0 && intVal < VitalsThemes.All.Length)
                        s.UiTheme = (UiThemeId)intVal;
                    else if (key == "TrayStyle" && int.TryParse(val, out intVal))
                        rawTrayStyle = intVal;
                    else if (key == "PanelUi" && int.TryParse(val, out intVal) && intVal >= 0 && intVal < VitalsThemes.PanelUiNames.Length)
                        s.PanelUi = (PanelUiStyle)intVal;
                    else if (key == "PanelWidth" && int.TryParse(val, out intVal) && intVal >= 720 && intVal <= 1280)
                        s.PanelWidth = intVal;
                    else if (key == "PanelHeight" && int.TryParse(val, out intVal) && intVal >= 520 && intVal <= 880)
                        s.PanelHeight = intVal;
                    else if (key == "TrayMode" && int.TryParse(val, out intVal) && intVal >= 0 && intVal <= 2)
                        s.TrayMode = (TrayDisplayMode)intVal;
                    else if (key == "TrayShowHighest" && bool.TryParse(val, out boolVal))
                    {
                        s.TrayShowHighest = boolVal;
                        hasMultiTrayKeys = true;
                    }
                    else if (key == "TrayShowCpu" && bool.TryParse(val, out boolVal))
                    {
                        s.TrayShowCpu = boolVal;
                        hasMultiTrayKeys = true;
                    }
                    else if (key == "TrayShowGpu" && bool.TryParse(val, out boolVal))
                    {
                        s.TrayShowGpu = boolVal;
                        hasMultiTrayKeys = true;
                    }
                    else if (key == "TrayShowRam" && bool.TryParse(val, out boolVal))
                    {
                        s.TrayShowRam = boolVal;
                        hasMultiTrayKeys = true;
                    }
                    else if (key == "TrayShowFps" && bool.TryParse(val, out boolVal))
                    {
                        s.TrayShowFps = boolVal;
                        hasMultiTrayKeys = true;
                    }
                    else if (key == "TaskbarWidgetEnabled" && bool.TryParse(val, out boolVal))
                        s.TaskbarWidgetEnabled = boolVal;
                    else if (key == "TaskbarWidgetOffsetX" && int.TryParse(val, out intVal) && intVal >= -1 && intVal <= 16000)
                        s.TaskbarWidgetOffsetX = intVal;
                    else if (key == "HudCorner" && int.TryParse(val, out intVal) && intVal >= 0 && intVal <= 5)
                        s.HudCorner = (OverlayCorner)intVal;
                    else if (key == "HudCustomX" && int.TryParse(val, out intVal) && intVal >= -16000 && intVal <= 16000)
                        s.HudCustomX = intVal;
                    else if (key == "HudCustomY" && int.TryParse(val, out intVal) && intVal >= -16000 && intVal <= 16000)
                        s.HudCustomY = intVal;
                    else if (key == "HudLayout" && int.TryParse(val, out intVal) && intVal >= 0 && intVal <= 1)
                        s.HudLayout = (OverlayLayout)intVal;
                    else if (key == "HudScalePercent" && int.TryParse(val, out intVal) && intVal >= 70 && intVal <= 200)
                        s.HudScalePercent = intVal;
                    else if (key == "HudBgOpacityPercent" && int.TryParse(val, out intVal))
                        s.HudBgOpacityPercent = Math.Max(0, Math.Min(100, intVal));
                    else if (key == "HudHotkeyModifiers" && uint.TryParse(val, out uintVal))
                        s.HudHotkeyModifiers = uintVal;
                    else if (key == "HudHotkeyKey" && uint.TryParse(val, out uintVal))
                        s.HudHotkeyKey = uintVal;
                    else if (key == "ActiveHudProfile")
                        s.ActiveHudProfile = val ?? "";
                    else if (key == "PollIntervalMs" && int.TryParse(val, out intVal) && intVal >= 100 && intVal <= 2000)
                        s.PollIntervalMs = intVal;
                    else if (key == "WarnThresholdC" && int.TryParse(val, out intVal))
                    {
                        if (intVal < 70) intVal = 70;
                        if (intVal > 99) intVal = 99;
                        s.WarnThresholdC = intVal;
                    }
                    else if (key == "AlertsEnabled" && bool.TryParse(val, out boolVal))
                        s.AlertsEnabled = boolVal;
                    else if (key == "OverlayEnabled" && bool.TryParse(val, out boolVal))
                        s.OverlayEnabled = boolVal;
                    else if (key == "StartMinimized" && bool.TryParse(val, out boolVal))
                        s.StartMinimized = boolVal;
                    else if (key == "CloseToTray" && bool.TryParse(val, out boolVal))
                        s.CloseToTray = boolVal;
                    else if (key == "SkipAdminPrompt" && bool.TryParse(val, out boolVal))
                        s.SkipAdminPrompt = boolVal;
                    else if (key == "Ddr5RamWakeMode")
                    {
                        Ddr5RamWakeMode wm;
                        if (Enum.TryParse(val, true, out wm) && (wm == Ddr5RamWakeMode.Auto || wm == Ddr5RamWakeMode.Enabled || wm == Ddr5RamWakeMode.Disabled))
                        {
                            s.Ddr5RamWakeMode = wm;
                            hasExplicitWakeMode = true;
                        }
                    }
                    else if (key == "Ddr5RamWakeHostId")
                    {
                        s.Ddr5RamWakeHostId = (val ?? "").Trim();
                    }
                    else if (key == "AllowDdr5Mr11Reset" && !hasExplicitWakeMode && bool.TryParse(val, out boolVal))
                    {
                        // v0.8.5 wrote AllowDdr5Mr11Reset=False by default; treat False as Auto so verified hosts keep working.
                        if (boolVal) s.Ddr5RamWakeMode = Ddr5RamWakeMode.Enabled;
                    }
                    else if (key == "ShowFps" && bool.TryParse(val, out boolVal))
                        s.ShowFps = boolVal;
                    else if (key == "ShowFps1Percent" && bool.TryParse(val, out boolVal))
                        s.ShowFps1Percent = boolVal;
                    else if (key == "ShowFrametimeGraph" && bool.TryParse(val, out boolVal))
                        s.ShowFrametimeGraph = boolVal;
                    else if (key == "ShowFrametimeMs" && bool.TryParse(val, out boolVal))
                        s.ShowFrametimeMs = boolVal;
                    else if (key == "ShowGpuTemp" && bool.TryParse(val, out boolVal))
                        s.ShowGpuTemp = boolVal;
                    else if (key == "ShowGpuHotSpot" && bool.TryParse(val, out boolVal))
                        s.ShowGpuHotSpot = boolVal;
                    else if (key == "ShowGpuVramTemp" && bool.TryParse(val, out boolVal))
                        s.ShowGpuVramTemp = boolVal;
                    else if (key == "ShowGpuLoad" && bool.TryParse(val, out boolVal))
                        s.ShowGpuLoad = boolVal;
                    else if (key == "ShowGpuClock" && bool.TryParse(val, out boolVal))
                        s.ShowGpuClock = boolVal;
                    else if (key == "ShowGpuWatt" && bool.TryParse(val, out boolVal))
                        s.ShowGpuWatt = boolVal;
                    else if (key == "ShowGpuFan" && bool.TryParse(val, out boolVal))
                        s.ShowGpuFan = boolVal;
                    else if (key == "ShowCpuTemp" && bool.TryParse(val, out boolVal))
                        s.ShowCpuTemp = boolVal;
                    else if (key == "ShowCpuLoad" && bool.TryParse(val, out boolVal))
                        s.ShowCpuLoad = boolVal;
                    else if (key == "ShowCpuClock" && bool.TryParse(val, out boolVal))
                        s.ShowCpuClock = boolVal;
                    else if (key == "ShowCpuWatt" && bool.TryParse(val, out boolVal))
                        s.ShowCpuWatt = boolVal;
                    else if (key == "ShowCpuFan" && bool.TryParse(val, out boolVal))
                        s.ShowCpuFan = boolVal;
                    else if (key == "ShowVram" && bool.TryParse(val, out boolVal))
                        s.ShowVram = boolVal;
                    else if (key == "ShowVramClock" && bool.TryParse(val, out boolVal))
                        s.ShowVramClock = boolVal;
                    else if (key == "ShowRam" && bool.TryParse(val, out boolVal))
                        s.ShowRam = boolVal;
                    else if (key == "ShowRamTemp" && bool.TryParse(val, out boolVal))
                        s.ShowRamTemp = boolVal;
                    else if (key == "ShowPchTemp" && bool.TryParse(val, out boolVal))
                        s.ShowPchTemp = boolVal;
                    else if (key == "ShowGpuName" && bool.TryParse(val, out boolVal))
                        s.ShowGpuName = boolVal;
                    else if (key == "ShowCpuName" && bool.TryParse(val, out boolVal))
                        s.ShowCpuName = boolVal;
                    else if (key == "ShowDeviceName" && bool.TryParse(val, out boolVal))
                        s.ShowDeviceName = boolVal;
                    else if (key == "HudOrder")
                    {
                        s.HudOrder.Clear();
                        string[] parts = val.Split(',');
                        for (int p = 0; p < parts.Length; p++)
                        {
                            int secInt;
                            if (int.TryParse(parts[p].Trim(), out secInt) && secInt >= 0 && secInt <= 8)
                                s.HudOrder.Add((HudSection)secInt);
                        }
                        s.NormalizeHudOrder();
                    }
                }
                if (!IsValidHudHotkey(s.HudHotkeyModifiers, s.HudHotkeyKey))
                {
                    s.HudHotkeyModifiers = DefaultHudHotkeyModifiers;
                    s.HudHotkeyKey = DefaultHudHotkeyKey;
                }
                s.NormalizeHudOrder();

                if (!hasMultiTrayKeys)
                {
                    s.TrayShowHighest = (s.TrayMode == TrayDisplayMode.Highest);
                    s.TrayShowCpu = (s.TrayMode == TrayDisplayMode.Cpu);
                    s.TrayShowGpu = (s.TrayMode == TrayDisplayMode.Gpu);
                    s.TrayShowRam = false;
                    s.TrayShowFps = false;
                }
                s.EnsureAtLeastOneTrayIcon();

                // Upgrade to v4/v5: preserve user HUD & tray preferences on v4->v5 while activating Vitals Studio
                bool needsSave = migratedFromLegacy || (fromBackup && s._unreadPath == null);
                if (version < 4)
                {
                    if (version < 3) s.PollIntervalMs = 100;
                    s.ApplyHudPreset(0);
                    needsSave = true;
                }
                if (version < 5)
                {
                    s.PanelUi = PanelUiStyle.VitalsStudio;
                    if (s.PanelWidth < 880) s.PanelWidth = 880;
                    needsSave = true;
                }
                if (version < 6)
                {
                    if (rawTrayStyle >= 0)
                        s.TrayStyle = MigrateLegacyTrayStyle(rawTrayStyle);
                    needsSave = true;
                }
                else if (rawTrayStyle >= 0 && rawTrayStyle < VitalsThemes.TrayStyleNames.Length)
                {
                    s.TrayStyle = (TrayIconStyle)rawTrayStyle;
                }
                s.EnsureAtLeastOneHudMetric();
                if (needsSave && saveOnUpgrade)
                    s.SaveTo(migratedFromLegacy ? SettingsPath : sourcePath);
            }
            catch (Exception ex)
            {
                LogError("Settings.Load", ex);
            }
            s.StartWithWindows = IsStartupEnabled();
            return s;
        }

        // Set when settings.ini exists but could not be read: its content must survive the next save.
        private string _unreadPath;

        private static HashSet<string> _knownKeys;

        private static bool IsKnownKey(string key)
        {
            if (_knownKeys == null)
            {
                var keys = new HashSet<string> { "HudCustomX", "HudCustomY", "AllowDdr5Mr11Reset" };
                foreach (string line in new AppSettings().BuildContent().Split('\n'))
                    if (line.IndexOf('=') > 0) keys.Add(line.Substring(0, line.IndexOf('=')));
                _knownKeys = keys;
            }
            return _knownKeys.Contains(key);
        }

        // A settings file as text. After a power cut it can be empty, full of zeros or end in the middle.
        private sealed class FileState
        {
            internal string[] Lines;
            internal int Version;      // 0 without a version line: the first format, or not ours
            internal bool OldFormat;
            internal bool Usable;      // at least one setting of ours
            internal bool Complete;    // HudOrder is the last line every version since v0.5.3 writes

            internal FileState(string text)
            {
                Lines = text.Replace("\r", "").Split('\n');
                if (text.IndexOf('\0') >= 0) return;
                int sections = 0;
                foreach (string line in Lines)
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0 || eq == line.Length - 1) continue;
                    string key = line.Substring(0, eq).Trim();
                    if (!IsKnownKey(key)) continue;
                    Usable = true;
                    if (key == "Version") int.TryParse(line.Substring(eq + 1).Trim(), out Version);
                    if (key == "HudOrder") sections = line.Split(',').Length;
                    if (key == "AllowDdr5Mr11Reset") OldFormat = true; // v0.8.5 only
                }
                // Version 6 always writes all of them: fewer means a cut inside the last line.
                Complete = Version > 0 && (Version >= 6 ? sections == DefaultHudOrder.Length : sections > 0);
            }
        }

        private static FileState TryReadUsable(string path)
        {
            try
            {
                var file = new FileState(File.ReadAllText(path));
                return file.Usable ? file : null;
            }
            catch { return null; }
        }

        // The settings, else the state before the last change, else null.
        private static string[] ReadSettings(string path, out bool fromBackup, out string unread)
        {
            fromBackup = false;
            unread = null;
            FileState file = null;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    file = new FileState(File.ReadAllText(path));
                    break;
                }
                catch (FileNotFoundException) { break; }
                catch (Exception ex)
                {
                    if (attempt < 4) { System.Threading.Thread.Sleep(50); continue; }
                    LogError("Settings.Load", ex);
                    unread = path;
                    break;
                }
            }
            if (file != null && file.Complete) return file.Lines;

            FileState backup = TryReadUsable(path + ".bak");
            if (file == null || !file.Usable)
            {
                fromBackup = backup != null;
                return backup != null ? backup.Lines : null;
            }
            // Cut off in the first saves after an upgrade: the numbering of the older format does not mix, so all of it counts.
            if (backup != null && backup.Complete && !file.OldFormat && backup.Version < file.Version)
            {
                fromBackup = true;
                return backup.Lines;
            }
            // An older format may never have had the last line.
            if (backup == null || !backup.Complete || backup.Version != file.Version || file.OldFormat) return file.Lines;

            // Cut off, or lines removed by hand: what is there counts, the backup fills the gaps.
            // The last line has no line break, so it may be half a value.
            fromBackup = true;
            var merged = new List<string>(backup.Lines);
            for (int i = 0; i < file.Lines.Length - 1; i++) merged.Add(file.Lines[i]);
            return merged.ToArray();
        }
        public bool Save()
        {
            return SaveTo(SettingsPath);
        }

        private string BuildContent()
        {
            return
                    "Version=6" + Environment.NewLine +
                    "Diagnostics=" + DiagnosticsEnabled + Environment.NewLine +
                    "Language=" + (English ? "en" : "tr") + Environment.NewLine +
                    "UiTheme=" + (int)UiTheme + Environment.NewLine +
                    "TrayStyle=" + (int)TrayStyle + Environment.NewLine +
                    "PanelUi=" + (int)PanelUi + Environment.NewLine +
                    "PanelWidth=" + PanelWidth + Environment.NewLine +
                    "PanelHeight=" + PanelHeight + Environment.NewLine +
                    "TrayMode=" + (int)TrayMode + Environment.NewLine +
                    "TrayShowHighest=" + TrayShowHighest + Environment.NewLine +
                    "TrayShowCpu=" + TrayShowCpu + Environment.NewLine +
                    "TrayShowGpu=" + TrayShowGpu + Environment.NewLine +
                    "TrayShowRam=" + TrayShowRam + Environment.NewLine +
                    "TrayShowFps=" + TrayShowFps + Environment.NewLine +
                    "TaskbarWidgetEnabled=" + TaskbarWidgetEnabled + Environment.NewLine +
                    "TaskbarWidgetOffsetX=" + TaskbarWidgetOffsetX + Environment.NewLine +
                    "HudCorner=" + (int)HudCorner + Environment.NewLine +
                    (HudCustomX != int.MinValue ? ("HudCustomX=" + HudCustomX + Environment.NewLine) : "") +
                    (HudCustomY != int.MinValue ? ("HudCustomY=" + HudCustomY + Environment.NewLine) : "") +
                    "HudLayout=" + (int)HudLayout + Environment.NewLine +
                    "HudScalePercent=" + HudScalePercent + Environment.NewLine +
                    "HudBgOpacityPercent=" + Math.Max(0, Math.Min(100, HudBgOpacityPercent)) + Environment.NewLine +
                    "HudHotkeyModifiers=" + HudHotkeyModifiers + Environment.NewLine +
                    "HudHotkeyKey=" + HudHotkeyKey + Environment.NewLine +
                    "ActiveHudProfile=" + (ActiveHudProfile ?? "") + Environment.NewLine +
                    "PollIntervalMs=" + PollIntervalMs + Environment.NewLine +
                    "WarnThresholdC=" + WarnThresholdC + Environment.NewLine +
                    "AlertsEnabled=" + AlertsEnabled + Environment.NewLine +
                    "OverlayEnabled=" + OverlayEnabled + Environment.NewLine +
                    "StartMinimized=" + StartMinimized + Environment.NewLine +
                    "CloseToTray=" + CloseToTray + Environment.NewLine +
                    "SkipAdminPrompt=" + SkipAdminPrompt + Environment.NewLine +
                    "Ddr5RamWakeMode=" + Ddr5RamWakeMode + Environment.NewLine +
                    "Ddr5RamWakeHostId=" + (Ddr5RamWakeHostId ?? "") + Environment.NewLine +
                    "ShowFps=" + ShowFps + Environment.NewLine +
                    "ShowFps1Percent=" + ShowFps1Percent + Environment.NewLine +
                    "ShowFrametimeGraph=" + ShowFrametimeGraph + Environment.NewLine +
                    "ShowFrametimeMs=" + ShowFrametimeMs + Environment.NewLine +
                    "ShowGpuTemp=" + ShowGpuTemp + Environment.NewLine +
                    "ShowGpuHotSpot=" + ShowGpuHotSpot + Environment.NewLine +
                    "ShowGpuVramTemp=" + ShowGpuVramTemp + Environment.NewLine +
                    "ShowGpuLoad=" + ShowGpuLoad + Environment.NewLine +
                    "ShowGpuClock=" + ShowGpuClock + Environment.NewLine +
                    "ShowGpuWatt=" + ShowGpuWatt + Environment.NewLine +
                    "ShowGpuFan=" + ShowGpuFan + Environment.NewLine +
                    "ShowCpuTemp=" + ShowCpuTemp + Environment.NewLine +
                    "ShowCpuLoad=" + ShowCpuLoad + Environment.NewLine +
                    "ShowCpuClock=" + ShowCpuClock + Environment.NewLine +
                    "ShowCpuWatt=" + ShowCpuWatt + Environment.NewLine +
                    "ShowCpuFan=" + ShowCpuFan + Environment.NewLine +
                    "ShowVram=" + ShowVram + Environment.NewLine +
                    "ShowVramClock=" + ShowVramClock + Environment.NewLine +
                    "ShowRam=" + ShowRam + Environment.NewLine +
                    "ShowRamTemp=" + ShowRamTemp + Environment.NewLine +
                    "ShowPchTemp=" + ShowPchTemp + Environment.NewLine +
                    "ShowGpuName=" + ShowGpuName + Environment.NewLine +
                    "ShowCpuName=" + ShowCpuName + Environment.NewLine +
                    "ShowDeviceName=" + ShowDeviceName + Environment.NewLine +
                    "HudOrder=" + FormatHudOrder() + Environment.NewLine;
        }

        internal bool SaveTo(string settingsPath)
        {
            try
            {
                EnsureAtLeastOneHudMetric();
                EnsureAtLeastOneTrayIcon();
                string dir = Path.GetDirectoryName(settingsPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                string content = BuildContent();

                if (_unreadPath == settingsPath && File.Exists(settingsPath))
                    File.Copy(settingsPath, settingsPath + ".old", true);
                _unreadPath = null;
                string tmpPath = settingsPath + ".tmp";
                using (var file = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] data = new UTF8Encoding(false).GetBytes(content);
                    file.Write(data, 0, data.Length);
                    file.Flush(true); // on the disk before it takes the place of the good file
                }
                if (File.Exists(settingsPath))
                {
                    // A damaged or cut file must not push out a good backup.
                    FileState current = TryReadUsable(settingsPath), kept = TryReadUsable(settingsPath + ".bak");
                    bool worthKeeping = current != null && (current.Complete || kept == null || !kept.Complete);
                    string backup = worthKeeping ? settingsPath + ".bak" : null;
                    try { File.Replace(tmpPath, settingsPath, backup); }
                    catch { File.Copy(tmpPath, settingsPath, true); try { File.Delete(tmpPath); } catch { } }
                }
                else
                {
                    File.Move(tmpPath, settingsPath);
                }
                return true;
            }
            catch (Exception ex)
            {
                LogError("Settings.Save", ex);
                return false;
            }
        }

        private string FormatHudOrder()
        {
            NormalizeHudOrder();
            var sb = new StringBuilder(16);
            for (int i = 0; i < HudOrder.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append((int)HudOrder[i]);
            }
            return sb.ToString();
        }

        public static bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegKey, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(AppName);
                    if (val != null && !string.IsNullOrEmpty(val.ToString()))
                        return true;
                    object leg = key.GetValue(LegacyAppName);
                    return leg != null && !string.IsNullOrEmpty(leg.ToString());
                }
            }
            catch
            {
                return false;
            }
        }

        public static void MigrateLegacyStartup(string exePath)
        {
            if (string.IsNullOrEmpty(exePath)) return;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegKey, false))
                {
                    if (key == null) return;
                    object cur = key.GetValue(AppName);
                    if (cur != null && !string.IsNullOrEmpty(cur.ToString()))
                        return;
                    object leg = key.GetValue(LegacyAppName);
                    if (leg == null || string.IsNullOrEmpty(leg.ToString()))
                        return;
                }
                SetStartupEnabled(true, exePath);
            }
            catch
            {
                // Non-fatal
            }
        }

        public static bool SetStartupEnabled(bool enable, string exePath)
        {
            if (enable && string.IsNullOrEmpty(exePath)) return false;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegKey, true))
                {
                    if (key == null) return false;
                    if (key.GetValue(LegacyAppName) != null)
                        key.DeleteValue(LegacyAppName, false);
                    if (enable)
                        key.SetValue(AppName, "\"" + exePath + "\"");
                    else if (key.GetValue(AppName) != null)
                        key.DeleteValue(AppName, false);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }
    }

    public sealed class HudProfile
    {
        public string Name { get; set; }
        public OverlayLayout HudLayout { get; set; }
        public OverlayCorner HudCorner { get; set; }
        public int HudCustomX { get; set; }
        public int HudCustomY { get; set; }
        public int HudScalePercent { get; set; }
        public int HudBgOpacityPercent { get; set; }
        public string HudOrderCsv { get; set; }

        public bool ShowFps { get; set; }
        public bool ShowFps1Percent { get; set; }
        public bool ShowFrametimeGraph { get; set; }
        public bool ShowFrametimeMs { get; set; }
        public bool ShowGpuTemp { get; set; }
        public bool ShowGpuHotSpot { get; set; }
        public bool ShowGpuVramTemp { get; set; }
        public bool ShowGpuLoad { get; set; }
        public bool ShowGpuClock { get; set; }
        public bool ShowGpuWatt { get; set; }
        public bool ShowGpuFan { get; set; }
        public bool ShowCpuTemp { get; set; }
        public bool ShowCpuLoad { get; set; }
        public bool ShowCpuClock { get; set; }
        public bool ShowCpuWatt { get; set; }
        public bool ShowCpuFan { get; set; }
        public bool ShowVram { get; set; }
        public bool ShowVramClock { get; set; }
        public bool ShowRam { get; set; }
        public bool ShowRamTemp { get; set; }
        public bool ShowPchTemp { get; set; }
        public bool ShowGpuName { get; set; }
        public bool ShowCpuName { get; set; }
        public bool ShowDeviceName { get; set; }

        public HudProfile()
        {
            Name = "";
            HudLayout = OverlayLayout.Strip;
            HudCorner = OverlayCorner.TopRight;
            HudCustomX = int.MinValue;
            HudCustomY = int.MinValue;
            HudScalePercent = 100;
            HudBgOpacityPercent = AppSettings.DefaultHudBgOpacity;
            HudOrderCsv = "0,1,6,2,7,3,4,5,8";
            ShowFps = true;
        }

        public static HudProfile CaptureFrom(string name, AppSettings s)
        {
            s.NormalizeHudOrder();
            var sb = new StringBuilder(24);
            for (int i = 0; i < s.HudOrder.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append((int)s.HudOrder[i]);
            }

            return new HudProfile
            {
                Name = HudProfileStore.SanitizeName(name),
                HudLayout = s.HudLayout,
                HudCorner = s.HudCorner,
                HudCustomX = s.HudCustomX,
                HudCustomY = s.HudCustomY,
                HudScalePercent = s.HudScalePercent,
                HudBgOpacityPercent = Math.Max(0, Math.Min(100, s.HudBgOpacityPercent)),
                HudOrderCsv = sb.ToString(),
                ShowFps = s.ShowFps,
                ShowFps1Percent = s.ShowFps1Percent,
                ShowFrametimeGraph = s.ShowFrametimeGraph,
                ShowFrametimeMs = s.ShowFrametimeMs,
                ShowGpuTemp = s.ShowGpuTemp,
                ShowGpuHotSpot = s.ShowGpuHotSpot,
                ShowGpuVramTemp = s.ShowGpuVramTemp,
                ShowGpuLoad = s.ShowGpuLoad,
                ShowGpuClock = s.ShowGpuClock,
                ShowGpuWatt = s.ShowGpuWatt,
                ShowGpuFan = s.ShowGpuFan,
                ShowCpuTemp = s.ShowCpuTemp,
                ShowCpuLoad = s.ShowCpuLoad,
                ShowCpuClock = s.ShowCpuClock,
                ShowCpuWatt = s.ShowCpuWatt,
                ShowCpuFan = s.ShowCpuFan,
                ShowVram = s.ShowVram,
                ShowVramClock = s.ShowVramClock,
                ShowRam = s.ShowRam,
                ShowRamTemp = s.ShowRamTemp,
                ShowPchTemp = s.ShowPchTemp,
                ShowGpuName = s.ShowGpuName,
                ShowCpuName = s.ShowCpuName,
                ShowDeviceName = s.ShowDeviceName
            };
        }

        public void ApplyTo(AppSettings s)
        {
            if (s == null) return;
            s.HudLayout = HudLayout;
            s.HudCorner = HudCorner;
            s.HudCustomX = HudCustomX;
            s.HudCustomY = HudCustomY;
            s.HudScalePercent = Math.Max(70, Math.Min(200, HudScalePercent));
            s.HudBgOpacityPercent = Math.Max(0, Math.Min(100, HudBgOpacityPercent));
            s.ShowFps = ShowFps;
            s.ShowFps1Percent = ShowFps1Percent;
            s.ShowFrametimeGraph = ShowFrametimeGraph;
            s.ShowFrametimeMs = ShowFrametimeMs;
            s.ShowGpuTemp = ShowGpuTemp;
            s.ShowGpuHotSpot = ShowGpuHotSpot;
            s.ShowGpuVramTemp = ShowGpuVramTemp;
            s.ShowGpuLoad = ShowGpuLoad;
            s.ShowGpuClock = ShowGpuClock;
            s.ShowGpuWatt = ShowGpuWatt;
            s.ShowGpuFan = ShowGpuFan;
            s.ShowCpuTemp = ShowCpuTemp;
            s.ShowCpuLoad = ShowCpuLoad;
            s.ShowCpuClock = ShowCpuClock;
            s.ShowCpuWatt = ShowCpuWatt;
            s.ShowCpuFan = ShowCpuFan;
            s.ShowVram = ShowVram;
            s.ShowVramClock = ShowVramClock;
            s.ShowRam = ShowRam;
            s.ShowRamTemp = ShowRamTemp;
            s.ShowPchTemp = ShowPchTemp;
            s.ShowGpuName = ShowGpuName;
            s.ShowCpuName = ShowCpuName;
            s.ShowDeviceName = ShowDeviceName;

            if (!string.IsNullOrEmpty(HudOrderCsv))
            {
                s.HudOrder.Clear();
                string[] parts = HudOrderCsv.Split(',');
                for (int i = 0; i < parts.Length; i++)
                {
                    int secInt;
                    if (int.TryParse(parts[i].Trim(), out secInt) && secInt >= 0 && secInt <= 8)
                        s.HudOrder.Add((HudSection)secInt);
                }
            }
            s.NormalizeHudOrder();
            s.EnsureAtLeastOneHudMetric();
            s.ActiveHudProfile = Name ?? "";
        }
    }

    public static class HudProfileStore
    {
        private static readonly string ProfilesDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Vitals");
        private static readonly string ProfilesPath = Path.Combine(ProfilesDir, "hud_profiles.ini");

        public static string SanitizeName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string clean = raw.Replace("[", "").Replace("]", "").Replace("=", "").Replace("\r", "").Replace("\n", "").Trim();
            if (clean.Length > 22) clean = clean.Substring(0, char.IsHighSurrogate(clean[21]) ? 21 : 22).Trim();
            return clean;
        }

        public static List<HudProfile> LoadAll()
        {
            List<HudProfile> list;
            return TryLoad(out list) ? list : new List<HudProfile>();
        }

        private static bool TryLoad(out List<HudProfile> list)
        {
            return TryLoadFrom(ProfilesPath, out list);
        }

        // Comments, so versions before v0.9.2 read the file too. With the first line and without the last, a file is cut off.
        private const string FirstLine = "# Vitals HUD profiles 2";
        private const string LastLine = "# end";

        // Null when there is no such file. A file that cannot be read now throws: that is not an empty list.
        private static string ReadFile(string path, out bool whole)
        {
            whole = false;
            string text;
            try { text = File.ReadAllText(path, new UTF8Encoding(false, true)); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (DecoderFallbackException) { return "?"; } // damaged, nothing of it is used
            string[] lines = text.TrimEnd().Split('\n');
            string last = lines[lines.Length - 1];
            bool flag;
            if (text.IndexOf('\0') >= 0 || Array.Exists(lines, IsDamaged)) return text;
            if (lines[0].Trim() == FirstLine) whole = Array.Exists(lines, l => l.Trim() == LastLine);
            else whole = last.StartsWith("ShowDeviceName=") && bool.TryParse(last.Substring(15), out flag); // v0.5.0 to v0.9.1
            return text;
        }

        // Neither blank, a comment, "[name]" nor "key=value": a damaged section line would take its whole profile with it.
        private static bool IsDamaged(string raw)
        {
            string line = raw.Trim(), name;
            if (line.Length == 0 || line[0] == '#' || line[0] == ';') return false;
            return IsSection(line, out name) ? name.Length == 0 : line.IndexOf('=') <= 0;
        }

        // An empty name: a section line that cannot be used.
        private static bool IsSection(string line, out string name)
        {
            bool open = line.StartsWith("["), close = line.EndsWith("]") && (open || line.IndexOf('=') < 0);
            name = open && close ? SanitizeName(line) : "";
            return open || close;
        }

        // The file when it is whole, else the backup, else what is left of either.
        private static string ReadBest(string path)
        {
            bool whole;
            string text = ReadFile(path, out whole);
            if (whole) return text;
            string backup = ReadFile(path + ".bak", out whole);
            bool hasProfile = text != null && text.IndexOf('[') >= 0;
            return (whole || !hasProfile ? backup : null) ?? text ?? "";
        }

        internal static bool TryLoadFrom(string path, out List<HudProfile> list)
        {
            list = new List<HudProfile>();
            try
            {
                string[] lines = ReadBest(path).Split('\n');
                HudProfile cur = null;
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";"))
                        continue;

                    string name;
                    if (IsSection(line, out name))
                    {
                        if (name.Length > 0)
                        {
                            cur = new HudProfile { Name = name };
                            list.Add(cur);
                        }
                        else
                        {
                            cur = null;
                        }
                        continue;
                    }

                    if (cur == null) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    int intVal;
                    bool boolVal;

                    if (key == "HudLayout" && int.TryParse(val, out intVal) && intVal >= 0 && intVal <= 1)
                        cur.HudLayout = (OverlayLayout)intVal;
                    else if (key == "HudCorner" && int.TryParse(val, out intVal) && intVal >= 0 && intVal <= 5)
                        cur.HudCorner = (OverlayCorner)intVal;
                    else if (key == "HudCustomX" && int.TryParse(val, out intVal) && intVal >= -16000 && intVal <= 16000)
                        cur.HudCustomX = intVal;
                    else if (key == "HudCustomY" && int.TryParse(val, out intVal) && intVal >= -16000 && intVal <= 16000)
                        cur.HudCustomY = intVal;
                    else if (key == "HudScalePercent" && int.TryParse(val, out intVal) && intVal >= 70 && intVal <= 200)
                        cur.HudScalePercent = intVal;
                    else if (key == "HudBgOpacityPercent" && int.TryParse(val, out intVal))
                        cur.HudBgOpacityPercent = Math.Max(0, Math.Min(100, intVal));
                    else if (key == "HudOrder")
                        cur.HudOrderCsv = val;
                    else if (key == "ShowFps" && bool.TryParse(val, out boolVal)) cur.ShowFps = boolVal;
                    else if (key == "ShowFps1Percent" && bool.TryParse(val, out boolVal)) cur.ShowFps1Percent = boolVal;
                    else if (key == "ShowFrametimeGraph" && bool.TryParse(val, out boolVal)) cur.ShowFrametimeGraph = boolVal;
                    else if (key == "ShowFrametimeMs" && bool.TryParse(val, out boolVal)) cur.ShowFrametimeMs = boolVal;
                    else if (key == "ShowGpuTemp" && bool.TryParse(val, out boolVal)) cur.ShowGpuTemp = boolVal;
                    else if (key == "ShowGpuHotSpot" && bool.TryParse(val, out boolVal)) cur.ShowGpuHotSpot = boolVal;
                    else if (key == "ShowGpuVramTemp" && bool.TryParse(val, out boolVal)) cur.ShowGpuVramTemp = boolVal;
                    else if (key == "ShowGpuLoad" && bool.TryParse(val, out boolVal)) cur.ShowGpuLoad = boolVal;
                    else if (key == "ShowGpuClock" && bool.TryParse(val, out boolVal)) cur.ShowGpuClock = boolVal;
                    else if (key == "ShowGpuWatt" && bool.TryParse(val, out boolVal)) cur.ShowGpuWatt = boolVal;
                    else if (key == "ShowGpuFan" && bool.TryParse(val, out boolVal)) cur.ShowGpuFan = boolVal;
                    else if (key == "ShowCpuTemp" && bool.TryParse(val, out boolVal)) cur.ShowCpuTemp = boolVal;
                    else if (key == "ShowCpuLoad" && bool.TryParse(val, out boolVal)) cur.ShowCpuLoad = boolVal;
                    else if (key == "ShowCpuClock" && bool.TryParse(val, out boolVal)) cur.ShowCpuClock = boolVal;
                    else if (key == "ShowCpuWatt" && bool.TryParse(val, out boolVal)) cur.ShowCpuWatt = boolVal;
                    else if (key == "ShowCpuFan" && bool.TryParse(val, out boolVal)) cur.ShowCpuFan = boolVal;
                    else if (key == "ShowVram" && bool.TryParse(val, out boolVal)) cur.ShowVram = boolVal;
                    else if (key == "ShowVramClock" && bool.TryParse(val, out boolVal)) cur.ShowVramClock = boolVal;
                    else if (key == "ShowRam" && bool.TryParse(val, out boolVal)) cur.ShowRam = boolVal;
                    else if (key == "ShowRamTemp" && bool.TryParse(val, out boolVal)) cur.ShowRamTemp = boolVal;
                    else if (key == "ShowPchTemp" && bool.TryParse(val, out boolVal)) cur.ShowPchTemp = boolVal;
                    else if (key == "ShowGpuName" && bool.TryParse(val, out boolVal)) cur.ShowGpuName = boolVal;
                    else if (key == "ShowCpuName" && bool.TryParse(val, out boolVal)) cur.ShowCpuName = boolVal;
                    else if (key == "ShowDeviceName" && bool.TryParse(val, out boolVal)) cur.ShowDeviceName = boolVal;
                }
            }
            catch (Exception ex)
            {
                AppSettings.LogError("Profiles.Load", ex);
                return false;
            }
            return true;
        }

        private static bool SaveAll(List<HudProfile> profiles)
        {
            return SaveAllTo(ProfilesPath, profiles);
        }

        internal static bool SaveAllTo(string path, List<HudProfile> profiles)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var sb = new StringBuilder();
                sb.AppendLine(FirstLine);
                if (profiles != null)
                {
                    for (int i = 0; i < profiles.Count; i++)
                    {
                        HudProfile p = profiles[i];
                        string name = SanitizeName(p != null ? p.Name : "");
                        if (name.Length == 0) continue;

                        sb.Append('[').Append(name).AppendLine("]");
                        sb.Append("HudLayout=").AppendLine(((int)p.HudLayout).ToString());
                        sb.Append("HudCorner=").AppendLine(((int)p.HudCorner).ToString());
                        if (p.HudCustomX != int.MinValue) sb.Append("HudCustomX=").AppendLine(p.HudCustomX.ToString());
                        if (p.HudCustomY != int.MinValue) sb.Append("HudCustomY=").AppendLine(p.HudCustomY.ToString());
                        sb.Append("HudScalePercent=").AppendLine(p.HudScalePercent.ToString());
                        sb.Append("HudBgOpacityPercent=").AppendLine(Math.Max(0, Math.Min(100, p.HudBgOpacityPercent)).ToString());
                        sb.Append("HudOrder=").AppendLine(p.HudOrderCsv ?? "0,1,6,2,7,3,4,5,8");
                        sb.Append("ShowFps=").AppendLine(p.ShowFps.ToString());
                        sb.Append("ShowFps1Percent=").AppendLine(p.ShowFps1Percent.ToString());
                        sb.Append("ShowFrametimeGraph=").AppendLine(p.ShowFrametimeGraph.ToString());
                        sb.Append("ShowFrametimeMs=").AppendLine(p.ShowFrametimeMs.ToString());
                        sb.Append("ShowGpuTemp=").AppendLine(p.ShowGpuTemp.ToString());
                        sb.Append("ShowGpuHotSpot=").AppendLine(p.ShowGpuHotSpot.ToString());
                        sb.Append("ShowGpuVramTemp=").AppendLine(p.ShowGpuVramTemp.ToString());
                        sb.Append("ShowGpuLoad=").AppendLine(p.ShowGpuLoad.ToString());
                        sb.Append("ShowGpuClock=").AppendLine(p.ShowGpuClock.ToString());
                        sb.Append("ShowGpuWatt=").AppendLine(p.ShowGpuWatt.ToString());
                        sb.Append("ShowGpuFan=").AppendLine(p.ShowGpuFan.ToString());
                        sb.Append("ShowCpuTemp=").AppendLine(p.ShowCpuTemp.ToString());
                        sb.Append("ShowCpuLoad=").AppendLine(p.ShowCpuLoad.ToString());
                        sb.Append("ShowCpuClock=").AppendLine(p.ShowCpuClock.ToString());
                        sb.Append("ShowCpuWatt=").AppendLine(p.ShowCpuWatt.ToString());
                        sb.Append("ShowCpuFan=").AppendLine(p.ShowCpuFan.ToString());
                        sb.Append("ShowVram=").AppendLine(p.ShowVram.ToString());
                        sb.Append("ShowVramClock=").AppendLine(p.ShowVramClock.ToString());
                        sb.Append("ShowRam=").AppendLine(p.ShowRam.ToString());
                        sb.Append("ShowRamTemp=").AppendLine(p.ShowRamTemp.ToString());
                        sb.Append("ShowPchTemp=").AppendLine(p.ShowPchTemp.ToString());
                        sb.Append("ShowGpuName=").AppendLine(p.ShowGpuName.ToString());
                        sb.Append("ShowCpuName=").AppendLine(p.ShowCpuName.ToString());
                        sb.Append("ShowDeviceName=").AppendLine(p.ShowDeviceName.ToString());
                        sb.AppendLine();
                    }
                }
                sb.AppendLine(LastLine);

                bool whole, backupWhole;
                string text = ReadFile(path, out whole);
                if (!whole)
                {
                    string backup = ReadFile(path + ".bak", out backupWhole);
                    KeepDamaged(path, text);
                    if (!backupWhole) KeepDamaged(path + ".bak", backup);
                }
                WriteFile(path, sb.ToString());
                // The same list again, never a copy of the file: a damaged file cannot get into the backup, and a deleted profile is in neither.
                try { WriteFile(path + ".bak", sb.ToString()); }
                catch (Exception ex) { AppSettings.LogError("Profiles.Backup", ex); }
                return true;
            }
            catch (Exception ex)
            {
                AppSettings.LogError("Profiles.Save", ex);
                return false;
            }
        }

        private static void KeepDamaged(string path, string text)
        {
            if (!string.IsNullOrEmpty(text)) File.Copy(path, path + ".old", true);
        }

        private static void WriteFile(string path, string content)
        {
            string tmpPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(file, Encoding.UTF8))
                {
                    writer.Write(content);
                    writer.Flush();
                    file.Flush(true); // on the disk before it takes the place of the good file
                }
                if (File.Exists(path)) File.Replace(tmpPath, path, null);
                else File.Move(tmpPath, path);
            }
            finally
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }

        public static bool TrySaveOrUpdate(HudProfile profile, out List<HudProfile> list, out bool full)
        {
            full = false;
            if (!TryLoad(out list)) return false;
            string clean = SanitizeName(profile != null ? profile.Name : "");
            if (clean.Length == 0) return false;
            profile.Name = clean;

            int existing = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].Name, clean, StringComparison.OrdinalIgnoreCase))
                {
                    existing = i;
                    break;
                }
            }
            if (existing >= 0) list[existing] = profile;
            else if (list.Count < 12) list.Add(profile);
            else { full = true; return false; }
            return SaveAll(list);
        }

        internal static string SuggestName(string prefix, List<HudProfile> list)
        {
            // The first free number: with the count, a deleted profile made the name of an existing one the suggestion.
            for (int n = 1; ; n++)
            {
                string name = prefix + n;
                if (list == null || !list.Exists(p => p != null && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))) return name;
            }
        }

        public static bool TryDelete(string name, out List<HudProfile> list)
        {
            if (!TryLoad(out list)) return false;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (string.Equals(list[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    list.RemoveAt(i);
            }
            return SaveAll(list);
        }
    }
}
