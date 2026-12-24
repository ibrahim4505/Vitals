using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TempPulse
{
    public enum HotkeyChangeResult
    {
        Success,
        Conflict,
        SaveFailedReverted,
        SaveFailedRevertFailed
    }

    internal static class Program
    {
        private const string MutexName = @"Local\Vitals_SingleInstance_Mutex_v1";
        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);
        internal static readonly int WakeMessageId = RegisterWindowMessage("Vitals_WakeMainWindow_v1");

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegisterWindowMessage(string lpString);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private static void ShowUpdateFailure(string reason)
        {
            bool en = true;
            try { en = AppSettings.Load().English; } catch { }
            MessageBox.Show(
                UpdateInstaller.FailureMessage(reason, en),
                en ? "Vitals PC — Update failed" : "Vitals PC — Güncelleme başarısız",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }

        [STAThread]
        private static void Main(string[] args)
        {
            // Before everything else, and without loading what only the window needs.
            if (NvidiaHelperServer.TryRun(args)) return;
            RunApp(args);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void RunApp(string[] args)
        {
            // The update helper runs before the mutex, the settings and any window.
            int helperExit;
            if (UpdateInstaller.TryRunHelper(args, out helperExit))
            {
                Environment.ExitCode = helperExit;
                return;
            }

            bool isRestart = false;
            bool forceMinimized = false;
            bool updateFailed = false;
            string updateFailedReason = null;
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == "--restart") isRestart = true;
                    else if (args[i] == "--minimized") forceMinimized = true;
                    else if (UpdateInstaller.ParseFailedReason(args[i]) != null)
                    {
                        updateFailed = true;
                        updateFailedReason = UpdateInstaller.ParseFailedReason(args[i]);
                    }
                }
            }

            if (updateFailed)
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                ShowUpdateFailure(updateFailedReason);
            }

            bool createdNew = false;
            Mutex mutex = null;
            bool accessDenied = false;
            try
            {
                mutex = new Mutex(true, MutexName, out createdNew);
            }
            catch (UnauthorizedAccessException)
            {
                // An elevated (admin) Vitals.exe already owns the named mutex.
                accessDenied = true;
            }

            if (accessDenied || mutex == null)
            {
                if (WakeMessageId != 0)
                {
                    try { PostMessage(HWND_BROADCAST, WakeMessageId, IntPtr.Zero, IntPtr.Zero); } catch { }
                }
                return;
            }

            using (mutex)
            {
                bool hasHandle = createdNew;
                if (!hasHandle && isRestart)
                {
                    // Wait cleanly for the previous non-admin instance to exit & release the mutex
                    try { hasHandle = mutex.WaitOne(AdminRestartPolicy.RestartMutexWaitMs, false); }
                    catch (AbandonedMutexException) { hasHandle = true; }
                }

                if (!hasHandle)
                {
                    // Wake & show the existing running Vitals window when user launches Vitals.exe again
                    if (WakeMessageId != 0)
                    {
                        try { PostMessage(HWND_BROADCAST, WakeMessageId, IntPtr.Zero, IntPtr.Zero); } catch { }
                    }
                    return;
                }

                try
                {
                    // Restores the previous version when an unconfirmed update keeps failing to start.
                    UpdateStartup startup = UpdateInstaller.OnStartup(!updateFailed);
                    if (startup == UpdateStartup.RollbackStarted) return;

                    try
                    {
                        if (!SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                            SetProcessDPIAware();
                    }
                    catch
                    {
                        try { SetProcessDPIAware(); } catch { }
                    }

                    if (!updateFailed)
                    {
                        Application.EnableVisualStyles();
                        Application.SetCompatibleTextRenderingDefault(false);
                    }

                    if (startup == UpdateStartup.RestoreBlocked) ShowUpdateFailure("rollback");
                    UpdateInstaller.GuardUiExceptions();
                    using (var ctx = new TempPulseAppContext(forceMinimized))
                    {
                        Application.Run(ctx);
                    }
                }
                finally
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }
        }
    }

    internal sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        private const int WM_HOTKEY = 0x0312;
        private const int HOTKEY_ID_A = 0x5450; // "TP"
        private const int HOTKEY_ID_B = 0x5451;
        private const uint MOD_NOREPEAT = 0x4000;

        private readonly Action _onHotkey;
        private readonly Action _onWakeApp;
        private bool _registered;
        private int _activeId = HOTKEY_ID_A;
        private uint _activeModifiers;
        private uint _activeVk;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint msg, uint action, IntPtr changeInfo);

        public bool IsRegistered { get { return _registered; } }

        public HotkeyWindow(Action onHotkey, Action onWakeApp, uint modifiers, uint vk)
        {
            _onHotkey = onHotkey;
            _onWakeApp = onWakeApp;
            CreateHandle(new CreateParams());
            try
            {
                // Allow non-elevated second instance of Vitals.exe to wake an elevated (Admin) instance past UIPI
                if (Program.WakeMessageId != 0)
                    ChangeWindowMessageFilterEx(Handle, (uint)Program.WakeMessageId, 1 /* MSGFLT_ALLOW */, IntPtr.Zero);
            }
            catch { }
            TryUpdateHotkey(modifiers, vk);
        }

        public bool TryUpdateHotkey(uint modifiers, uint vk)
        {
            if (Handle == IntPtr.Zero || !AppSettings.IsValidHudHotkey(modifiers, vk))
                return false;

            if (_registered && _activeModifiers == modifiers && _activeVk == vk)
                return true;

            // Atomic swap: register new ID BEFORE unregistering the current ID so a conflict never drops the previous hotkey.
            int nextId = (_activeId == HOTKEY_ID_A) ? HOTKEY_ID_B : HOTKEY_ID_A;
            bool ok = false;
            try
            {
                ok = RegisterHotKey(Handle, nextId, modifiers | MOD_NOREPEAT, vk);
            }
            catch
            {
                ok = false;
            }
            if (!ok) return false;

            if (_registered)
            {
                try { UnregisterHotKey(Handle, _activeId); } catch { }
            }
            _activeId = nextId;
            _activeModifiers = modifiers;
            _activeVk = vk;
            _registered = true;
            return true;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && _registered && m.WParam == (IntPtr)_activeId)
            {
                if (_onHotkey != null) _onHotkey();
            }
            else if (Program.WakeMessageId != 0 && m.Msg == Program.WakeMessageId)
            {
                if (_onWakeApp != null) _onWakeApp();
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (_registered && Handle != IntPtr.Zero)
            {
                try { UnregisterHotKey(Handle, _activeId); } catch { }
                _registered = false;
            }
            if (Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }
    }

    internal sealed class TempPulseAppContext : ApplicationContext
    {
        private sealed class TraySlot : IDisposable
        {
            public readonly NotifyIcon Icon;
            public readonly TrayIconRenderer Renderer;

            public TraySlot(ContextMenuStrip menu, Action onLeftClick)
            {
                Renderer = new TrayIconRenderer();
                Icon = new NotifyIcon
                {
                    Visible = false,
                    Text = "Vitals",
                    ContextMenuStrip = menu
                };
                Icon.MouseUp += (s, e) =>
                {
                    if (e.Button == MouseButtons.Left && onLeftClick != null)
                        onLeftClick();
                };
            }

            public void Dispose()
            {
                try { Icon.Visible = false; } catch { }
                try { Icon.Dispose(); } catch { }
                try { Renderer.Dispose(); } catch { }
            }
        }

        private readonly AppSettings _settings;
        private readonly NativeSensorEngine _engine;
        private readonly FpsTracker _fpsTracker;
        private readonly GameSessionTracker _sessionTracker;
        private ContextMenuStrip _contextMenu;
        private Font _menuFont;
        private readonly TraySlot _trayHighest;
        private readonly TraySlot _trayCpu;
        private readonly TraySlot _trayGpu;
        private readonly TraySlot _trayRam;
        private readonly TraySlot _trayFps;
        private readonly MiniPanelForm _panel;
        private readonly OverlayForm _overlay;
        private readonly TaskbarWidgetForm _taskbarWidget;
        private readonly HotkeyWindow _hotkeyWindow;
        private readonly SynchronizationContext _uiContext;
        private readonly ManualResetEventSlim _stopEvent = new ManualResetEventSlim(false);
        private readonly Thread _pollThread;

        private static readonly Color TrayAccentCpu = Color.FromArgb(255, 56, 189, 248);  // #38BDF8 Sky Blue
        private static readonly Color TrayAccentGpu = Color.FromArgb(255, 52, 211, 153);  // #34D399 Emerald
        private static readonly Color TrayAccentRam = Color.FromArgb(255, 167, 139, 250); // #A78BFA Soft Violet
        private static readonly Color TrayAccentFps = Color.FromArgb(255, 251, 191, 36);  // #FBBF24 Warm Amber

        private DateTime _lastAlertUtc = DateTime.MinValue;
        private int _tickCount;
        private int _drawnGpuClears;
        private int _uiUpdatePending;
        private volatile bool _exiting;

        [DllImport("kernel32.dll")]
        private static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

        public TempPulseAppContext(bool forceMinimized)
        {
            _uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            _settings = AppSettings.Load();
            UiText.English = _settings.English;
            AppSettings.MigrateLegacyStartup(Application.ExecutablePath);
            _engine = new NativeSensorEngine(_settings.Ddr5RamWakeMode, _settings.Ddr5RamWakeHostId);
            _fpsTracker = new FpsTracker();
            _sessionTracker = new GameSessionTracker();
            _fpsTracker.RawFrameRecorded = _sessionTracker.RecordRawFrame;

            _overlay = new OverlayForm(_engine, _settings, () => { if (!_exiting) _panel.RefreshData(); });
            _panel = new MiniPanelForm(
                _engine,
                _settings,
                OnSettingsChanged,
                ToggleOverlay,
                RestartAsAdmin,
                InstallPawnIo,
                ExitApp,
                () => _overlay.IsMoveMode,
                () => { if (!_exiting) _overlay.SetMoveMode(!_overlay.IsMoveMode); },
                TryChangeHudHotkey,
                _sessionTracker);

            _contextMenu = BuildContextMenu();
            _taskbarWidget = new TaskbarWidgetForm(
                _engine,
                _settings,
                () => { if (!_exiting) _panel.TogglePopup(); },
                pt => { if (!_exiting) _contextMenu.Show(pt); },
                () => { if (!_exiting) _settings.Save(); });

            _hotkeyWindow = new HotkeyWindow(
                ToggleOverlay,
                () => { if (!_exiting) _panel.ShowAndActivate(); },
                _settings.HudHotkeyModifiers,
                _settings.HudHotkeyKey);
            if (!_hotkeyWindow.IsRegistered)
                _panel.SetHotkeyStartupConflict();

            _trayHighest = new TraySlot(_contextMenu, () => { if (!_exiting) _panel.TogglePopup(); });
            _trayCpu = new TraySlot(_contextMenu, () => { if (!_exiting) _panel.TogglePopup(); });
            _trayGpu = new TraySlot(_contextMenu, () => { if (!_exiting) _panel.TogglePopup(); });
            _trayRam = new TraySlot(_contextMenu, () => { if (!_exiting) _panel.TogglePopup(); });
            _trayFps = new TraySlot(_contextMenu, () => { if (!_exiting) _panel.TogglePopup(); });

            // Immediate first sample
            _engine.Poll();
            UpdateFpsSnapshot();
            UpdateTrayVisuals();
            _overlay.SetOverlayVisible(_settings.OverlayEnabled);
            _taskbarWidget.SetWidgetVisible(_settings.TaskbarWidgetEnabled);

            // Real desktop app startup: open main window unless user enabled "Arka Planda Başlat"
            if (!forceMinimized && !_settings.StartMinimized)
            {
                _panel.ShowAndActivate();
                if (!_engine.Snapshot.IsAdmin && !_settings.SkipAdminPrompt)
                {
                    _uiContext.Post(_ =>
                    {
                        if (!_exiting && !_engine.Snapshot.IsAdmin && !_settings.SkipAdminPrompt)
                            ShowAdminStartupPrompt();
                    }, null);
                }
            }

            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionEnded += OnSessionEnded;

            _pollThread = new Thread(PollLoop)
            {
                IsBackground = true,
                Name = "Vitals_SensorWorker",
                Priority = ThreadPriority.Normal
            };
            _pollThread.Start();

            TrimMemory();
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private static void ApplySharpMenuCorners(ToolStripDropDown dropDown)
        {
            if (dropDown == null) return;
            dropDown.HandleCreated += (s, e) =>
            {
                try
                {
                    int pref = 1; // DWMWCP_DONOTROUND -> 1-to-1 identical sharp corners on Win10 & Win11
                    DwmSetWindowAttribute(dropDown.Handle, 33, ref pref, sizeof(int));
                }
                catch { }
            };
        }

        private ContextMenuStrip BuildContextMenu()
        {
            if (_menuFont == null) _menuFont = new Font("Consolas", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);
            UiThemePalette initTheme = VitalsThemes.Get(_settings.UiTheme);
            var menu = new ContextMenuStrip
            {
                Renderer = new DarkMenuRenderer(_settings),
                ShowImageMargin = true,
                ShowCheckMargin = false,
                BackColor = initTheme.BgHeader,
                ForeColor = initTheme.TextPrimary,
                Font = _menuFont,
                Padding = new Padding(3, 5, 3, 5)
            };
            ApplySharpMenuCorners(menu);

            var hudItem = new ToolStripMenuItem(UiText.Get("OYUN İÇİ HUD") + "  [" + _settings.HudHotkeyText.ToUpperInvariant() + "]") { Padding = new Padding(0, 3, 0, 3) };
            hudItem.Click += (s, e) => ToggleOverlay();
            menu.Items.Add(hudItem);

            var layoutMenu = new ToolStripMenuItem(UiText.Get("HUD GÖRÜNÜMÜ")) { Padding = new Padding(0, 3, 0, 3) };
            ApplySharpMenuCorners(layoutMenu.DropDown);
            var lBox = new ToolStripMenuItem(UiText.Get("KUTU (DİKEY)")) { Tag = OverlayLayout.Box, Padding = new Padding(0, 3, 0, 3) };
            var lStrip = new ToolStripMenuItem(UiText.Get("ŞERİT (TEK SATIR)")) { Tag = OverlayLayout.Strip, Padding = new Padding(0, 3, 0, 3) };
            EventHandler layoutClick = (s, e) =>
            {
                var item = (ToolStripMenuItem)s;
                _settings.HudLayout = (OverlayLayout)item.Tag;
                _settings.Save();
                OnSettingsChanged();
            };
            lBox.Click += layoutClick;
            lStrip.Click += layoutClick;
            layoutMenu.DropDownItems.AddRange(new ToolStripItem[] { lBox, lStrip });
            menu.Items.Add(layoutMenu);

            var scaleMenu = new ToolStripMenuItem(UiText.Get("HUD BOYUTU")) { Padding = new Padding(0, 3, 0, 3) };
            ApplySharpMenuCorners(scaleMenu.DropDown);
            int[] menuScales = { 70, 75, 80, 85, 90, 95, 100, 110, 120, 125, 135, 150, 160, 175, 190, 200 };
            var scaleItems = new ToolStripMenuItem[menuScales.Length];
            EventHandler scaleClick = (s, e) =>
            {
                var item = (ToolStripMenuItem)s;
                _settings.HudScalePercent = (int)item.Tag;
                _settings.Save();
                OnSettingsChanged();
            };
            for (int i = 0; i < menuScales.Length; i++)
            {
                int sc = menuScales[i];
                string lbl = sc == 100 ? UiText.Get("%100 (NORMAL)") : UiText.Percent(sc);
                var si = new ToolStripMenuItem(lbl) { Tag = sc, Padding = new Padding(0, 2, 0, 2) };
                si.Click += scaleClick;
                scaleItems[i] = si;
                scaleMenu.DropDownItems.Add(si);
            }
            menu.Items.Add(scaleMenu);

            var cornerMenu = new ToolStripMenuItem(UiText.Get("HUD KONUMU")) { Padding = new Padding(0, 3, 0, 3) };
            ApplySharpMenuCorners(cornerMenu.DropDown);
            var cTR = new ToolStripMenuItem(UiText.Get("SAĞ ÜST")) { Tag = OverlayCorner.TopRight, Padding = new Padding(0, 3, 0, 3) };
            var cTC = new ToolStripMenuItem(UiText.Get("ÜST ORTA")) { Tag = OverlayCorner.TopCenter, Padding = new Padding(0, 3, 0, 3) };
            var cTL = new ToolStripMenuItem(UiText.Get("SOL ÜST")) { Tag = OverlayCorner.TopLeft, Padding = new Padding(0, 3, 0, 3) };
            var cBR = new ToolStripMenuItem(UiText.Get("SAĞ ALT")) { Tag = OverlayCorner.BottomRight, Padding = new Padding(0, 3, 0, 3) };
            var cBL = new ToolStripMenuItem(UiText.Get("SOL ALT")) { Tag = OverlayCorner.BottomLeft, Padding = new Padding(0, 3, 0, 3) };
            EventHandler cornerClick = (s, e) =>
            {
                var item = (ToolStripMenuItem)s;
                if (_overlay.IsMoveMode) _overlay.SetMoveMode(false);
                _settings.HudCorner = (OverlayCorner)item.Tag;
                _settings.Save();
                OnSettingsChanged();
            };
            cTR.Click += cornerClick;
            cTC.Click += cornerClick;
            cTL.Click += cornerClick;
            cBR.Click += cornerClick;
            cBL.Click += cornerClick;
            var cFree = new ToolStripMenuItem(UiText.Get("SERBEST KONUM (SÜRÜKLE / KİLİTLE)")) { Padding = new Padding(0, 3, 0, 3) };
            cFree.Click += (s, e) =>
            {
                if (!_exiting) _overlay.SetMoveMode(!_overlay.IsMoveMode);
            };
            cornerMenu.DropDownItems.AddRange(new ToolStripItem[] { cTL, cTC, cTR, cBL, cBR, new ToolStripSeparator(), cFree });
            menu.Items.Add(cornerMenu);

            var profilesMenu = new ToolStripMenuItem(UiText.Get("ÖZEL HUD PROFİLLERİ")) { Padding = new Padding(0, 3, 0, 3) };
            ApplySharpMenuCorners(profilesMenu.DropDown);
            menu.Items.Add(profilesMenu);

            var itemsMenu = new ToolStripMenuItem(UiText.Get("HUD ÖĞELERİ")) { Padding = new Padding(0, 3, 0, 3) };
            ApplySharpMenuCorners(itemsMenu.DropDown);

            var p0 = new ToolStripMenuItem(UiText.Get("HAZIR: SADECE FPS")) { Padding = new Padding(0, 3, 0, 3) };
            var p1 = new ToolStripMenuItem(UiText.Get("HAZIR: FPS + %1 + ms")) { Padding = new Padding(0, 3, 0, 3) };
            var p2 = new ToolStripMenuItem(UiText.Get("HAZIR: OYUN (TEMEL)")) { Padding = new Padding(0, 3, 0, 3) };
            var p3 = new ToolStripMenuItem(UiText.Get("HAZIR: TÜMÜNÜ AÇ")) { Padding = new Padding(0, 3, 0, 3) };
            p0.Click += (s, e) => { _settings.ApplyHudPreset(0); _settings.Save(); OnSettingsChanged(); };
            p1.Click += (s, e) => { _settings.ApplyHudPreset(1); _settings.Save(); OnSettingsChanged(); };
            p2.Click += (s, e) => { _settings.ApplyHudPreset(2); _settings.Save(); OnSettingsChanged(); };
            p3.Click += (s, e) => { _settings.ApplyHudPreset(3); _settings.Save(); OnSettingsChanged(); };

            var itFps = MakeHudToggleItem("FPS", HudSection.Perf, () => { _settings.ShowFps = !_settings.ShowFps; });
            var it1p = MakeHudToggleItem(UiText.Get("%1 FPS"), HudSection.Perf, () => { _settings.ShowFps1Percent = !_settings.ShowFps1Percent; });
            var itFtg = MakeHudToggleItem(UiText.Get("KARE GRAFİĞİ"), HudSection.Perf, () => { _settings.ShowFrametimeGraph = !_settings.ShowFrametimeGraph; });
            var itFtm = MakeHudToggleItem(UiText.Get("KARE SÜRESİ (ms)"), HudSection.Perf, () => { _settings.ShowFrametimeMs = !_settings.ShowFrametimeMs; });
            var itGTemp = MakeHudToggleItem(UiText.Get("GPU SICAKLIĞI (°C)"), HudSection.Gpu, () => { _settings.ShowGpuTemp = !_settings.ShowGpuTemp; });
            var itGLoad = MakeHudToggleItem(UiText.Get("GPU KULLANIMI (%)"), HudSection.Gpu, () => { _settings.ShowGpuLoad = !_settings.ShowGpuLoad; });
            var itGClk = MakeHudToggleItem(UiText.Get("GPU MHz"), HudSection.Gpu, () => { _settings.ShowGpuClock = !_settings.ShowGpuClock; });
            var itGWatt = MakeHudToggleItem(UiText.Get("GPU GÜCÜ"), HudSection.Gpu, () => { _settings.ShowGpuWatt = !_settings.ShowGpuWatt; });
            var itGFan = MakeHudToggleItem(UiText.Get("GPU FAN HIZI"), HudSection.GpuFan, () => { _settings.ShowGpuFan = !_settings.ShowGpuFan; });
            var itGName = MakeHudToggleItem(UiText.Get("GPU ADI"), HudSection.Gpu, () => { _settings.ShowGpuName = !_settings.ShowGpuName; });
            var itCTemp = MakeHudToggleItem(UiText.Get("CPU SICAKLIĞI (°C)"), HudSection.Cpu, () => { _settings.ShowCpuTemp = !_settings.ShowCpuTemp; });
            var itCLoad = MakeHudToggleItem(UiText.Get("CPU KULLANIMI (%)"), HudSection.Cpu, () => { _settings.ShowCpuLoad = !_settings.ShowCpuLoad; });
            var itCClk = MakeHudToggleItem(UiText.Get("CPU MHz"), HudSection.Cpu, () => { _settings.ShowCpuClock = !_settings.ShowCpuClock; });
            var itCWatt = MakeHudToggleItem(UiText.Get("CPU GÜCÜ"), HudSection.Cpu, () => { _settings.ShowCpuWatt = !_settings.ShowCpuWatt; });
            var itCFan = MakeHudToggleItem(UiText.Get("CPU FAN HIZI"), HudSection.CpuFan, () => { _settings.ShowCpuFan = !_settings.ShowCpuFan; });
            var itCName = MakeHudToggleItem(UiText.Get("CPU ADI"), HudSection.Cpu, () => { _settings.ShowCpuName = !_settings.ShowCpuName; });
            var itVram = MakeHudToggleItem("VRAM (GB)", HudSection.Vram, () => { _settings.ShowVram = !_settings.ShowVram; });
            var itVramClk = MakeHudToggleItem(UiText.Get("VRAM MHz"), HudSection.Vram, () => { _settings.ShowVramClock = !_settings.ShowVramClock; });
            var itRam = MakeHudToggleItem("RAM (GB)", HudSection.Ram, () => { _settings.ShowRam = !_settings.ShowRam; });
            var itRamTemp = MakeHudToggleItem(UiText.Get("RAM SICAKLIĞI (°C)"), HudSection.Ram, () => { _settings.ShowRamTemp = !_settings.ShowRamTemp; });
            var itDevName = MakeHudToggleItem(UiText.Get("CİHAZ ADI"), HudSection.Device, () => { _settings.ShowDeviceName = !_settings.ShowDeviceName; });
            var itPchTemp = MakeHudToggleItem(UiText.Get("ANAKART / PCH (°C)"), HudSection.Pch, () => { _settings.ShowPchTemp = !_settings.ShowPchTemp; });

            var resetOrderItem = new ToolStripMenuItem(UiText.Get("HUD SIRASINI SIFIRLA")) { Padding = new Padding(0, 3, 0, 3) };
            resetOrderItem.Click += (s, e) => { _settings.ResetHudOrder(); _settings.Save(); OnSettingsChanged(); };

            itemsMenu.DropDownItems.AddRange(new ToolStripItem[]
            {
                p0, p1, p2, p3,
                new ToolStripSeparator(),
                itFps, it1p, itFtg, itFtm,
                new ToolStripSeparator(),
                itGTemp, itGLoad, itGClk, itGWatt, itGFan, itGName,
                new ToolStripSeparator(),
                itCTemp, itCLoad, itCClk, itCWatt, itCFan, itCName,
                new ToolStripSeparator(),
                itVram, itVramClk, itRam, itRamTemp, itDevName, itPchTemp,
                new ToolStripSeparator(),
                resetOrderItem
            });
            menu.Items.Add(itemsMenu);

            menu.Items.Add(new ToolStripSeparator());

            var openItem = new ToolStripMenuItem(UiText.Get("PANELİ AÇ / KAPAT")) { Padding = new Padding(0, 3, 0, 3) };
            openItem.Click += (s, e) => _panel.TogglePopup();
            menu.Items.Add(openItem);

            var resetItem = new ToolStripMenuItem(UiText.Get("MİN / MAKS SIFIRLA")) { Padding = new Padding(0, 3, 0, 3) };
            resetItem.Click += (s, e) =>
            {
                _engine.ResetMinMax();
                _panel.RefreshData();
            };
            menu.Items.Add(resetItem);

            var modeMenu = new ToolStripMenuItem(UiText.Get("TEPSİ SENSÖRLERİ (ÇOKLU)")) { Padding = new Padding(0, 3, 0, 3) };
            ApplySharpMenuCorners(modeMenu.DropDown);
            var mHigh = new ToolStripMenuItem(UiText.Get("EN YÜKSEK (°C)")) { Padding = new Padding(0, 3, 0, 3) };
            var mCpu = new ToolStripMenuItem("CPU (°C)") { Padding = new Padding(0, 3, 0, 3) };
            var mGpu = new ToolStripMenuItem("GPU (°C)") { Padding = new Padding(0, 3, 0, 3) };
            var mRam = new ToolStripMenuItem("RAM (%)") { Padding = new Padding(0, 3, 0, 3) };
            var mFps = new ToolStripMenuItem("FPS") { Padding = new Padding(0, 3, 0, 3) };
            var mTaskbar = new ToolStripMenuItem(UiText.Get("GÖREV ÇUBUĞUNDA GÖSTER")) { Padding = new Padding(0, 3, 0, 3) };

            mHigh.Click += (s, e) => { _settings.TrayShowHighest = !_settings.TrayShowHighest; _settings.EnsureAtLeastOneTrayIcon(); _settings.Save(); OnSettingsChanged(); };
            mCpu.Click += (s, e) => { _settings.TrayShowCpu = !_settings.TrayShowCpu; _settings.EnsureAtLeastOneTrayIcon(); _settings.Save(); OnSettingsChanged(); };
            mGpu.Click += (s, e) => { _settings.TrayShowGpu = !_settings.TrayShowGpu; _settings.EnsureAtLeastOneTrayIcon(); _settings.Save(); OnSettingsChanged(); };
            mRam.Click += (s, e) => { _settings.TrayShowRam = !_settings.TrayShowRam; _settings.EnsureAtLeastOneTrayIcon(); _settings.Save(); OnSettingsChanged(); };
            mFps.Click += (s, e) => { _settings.TrayShowFps = !_settings.TrayShowFps; _settings.EnsureAtLeastOneTrayIcon(); _settings.Save(); OnSettingsChanged(); };
            mTaskbar.Click += (s, e) => { _settings.TaskbarWidgetEnabled = !_settings.TaskbarWidgetEnabled; _settings.Save(); OnSettingsChanged(); };

            modeMenu.DropDownItems.AddRange(new ToolStripItem[]
            {
                mHigh, mCpu, mGpu, mRam, mFps,
                new ToolStripSeparator(),
                mTaskbar
            });
            menu.Items.Add(modeMenu);

            var panelUiMenu = new ToolStripMenuItem(UiText.Get("PANEL UI TÜRÜ (10)")) { Padding = new Padding(0, 3, 0, 3) };
            ApplySharpMenuCorners(panelUiMenu.DropDown);
            var panelUiItems = new ToolStripMenuItem[VitalsThemes.PanelUiNames.Length];
            for (int i = 0; i < VitalsThemes.PanelUiNames.Length; i++)
            {
                PanelUiStyle ps = (PanelUiStyle)i;
                var pi = new ToolStripMenuItem(VitalsThemes.GetPanelUiName(ps)) { Tag = ps, Padding = new Padding(0, 2, 0, 2) };
                pi.Click += (s, e) =>
                {
                    _settings.PanelUi = (PanelUiStyle)((ToolStripMenuItem)s).Tag;
                    _settings.Save();
                    OnSettingsChanged();
                };
                panelUiItems[i] = pi;
                panelUiMenu.DropDownItems.Add(pi);
            }
            menu.Items.Add(panelUiMenu);

            var panelWidthMenu = new ToolStripMenuItem(UiText.Get("PENCERE BOYUTU")) { Padding = new Padding(0, 3, 0, 3) };
            ApplySharpMenuCorners(panelWidthMenu.DropDown);
            int[] menuPanelWidths = { 760, 880, 1040, 1200 };
            int[] menuPanelHeights = { 540, 582, 660, 740 };
            string[] menuPanelWidthNames = { UiText.Get("KOMPAKT (760×540)"), "NORMAL (880×582)", UiText.Get("GENİŞ (1040×660)"), "ULTRA (1200×740)" };
            var panelWidthItems = new ToolStripMenuItem[menuPanelWidths.Length];
            for (int i = 0; i < menuPanelWidths.Length; i++)
            {
                int idx = i;
                var pwi = new ToolStripMenuItem(menuPanelWidthNames[i]) { Tag = menuPanelWidths[i], Padding = new Padding(0, 2, 0, 2) };
                pwi.Click += (s, e) =>
                {
                    _settings.PanelWidth = menuPanelWidths[idx];
                    _settings.PanelHeight = menuPanelHeights[idx];
                    _settings.Save();
                    OnSettingsChanged();
                };
                panelWidthItems[i] = pwi;
                panelWidthMenu.DropDownItems.Add(pwi);
            }
            menu.Items.Add(panelWidthMenu);

            var startupMenu = new ToolStripMenuItem(UiText.Get("BAŞLANGIÇ VE PENCERE")) { Padding = new Padding(0, 3, 0, 3) };
            ApplySharpMenuCorners(startupMenu.DropDown);
            var stWin = new ToolStripMenuItem(UiText.Get("WINDOWS İLE BAŞLAT")) { Padding = new Padding(0, 2, 0, 2) };
            var stMin = new ToolStripMenuItem(UiText.Get("ARKA PLANDA (TEPSİDE) BAŞLAT")) { Padding = new Padding(0, 2, 0, 2) };
            var stClose = new ToolStripMenuItem(UiText.Get("KAPATIRKEN TEPSİYE KÜÇÜLT")) { Padding = new Padding(0, 2, 0, 2) };
            stWin.Click += (s, e) =>
            {
                bool next = !_settings.StartWithWindows;
                if (AppSettings.SetStartupEnabled(next, Application.ExecutablePath))
                    _settings.StartWithWindows = next;
                OnSettingsChanged();
            };
            stMin.Click += (s, e) => { _settings.StartMinimized = !_settings.StartMinimized; _settings.Save(); OnSettingsChanged(); };
            stClose.Click += (s, e) => { _settings.CloseToTray = !_settings.CloseToTray; _settings.Save(); OnSettingsChanged(); };
            startupMenu.DropDownItems.AddRange(new ToolStripItem[] { stWin, stMin, stClose });
            menu.Items.Add(startupMenu);

            var uiThemeMenu = new ToolStripMenuItem(UiText.Get("RENK TEMASI (10)")) { Padding = new Padding(0, 3, 0, 3) };
            ApplySharpMenuCorners(uiThemeMenu.DropDown);
            var uiThemeItems = new ToolStripMenuItem[VitalsThemes.All.Length];
            for (int i = 0; i < VitalsThemes.All.Length; i++)
            {
                UiThemePalette pal = VitalsThemes.All[i];
                var ti = new ToolStripMenuItem(pal.Name) { Tag = pal.Id, Padding = new Padding(0, 2, 0, 2) };
                ti.Click += (s, e) =>
                {
                    _settings.UiTheme = (UiThemeId)((ToolStripMenuItem)s).Tag;
                    _settings.Save();
                    OnSettingsChanged();
                };
                uiThemeItems[i] = ti;
                uiThemeMenu.DropDownItems.Add(ti);
            }
            menu.Items.Add(uiThemeMenu);

            var trayStyleMenu = new ToolStripMenuItem(UiText.Get("TEPSİ GÖRÜNÜMÜ (6)")) { Padding = new Padding(0, 3, 0, 3) };
            ApplySharpMenuCorners(trayStyleMenu.DropDown);
            var trayStyleItems = new ToolStripMenuItem[VitalsThemes.TrayStyleNames.Length];
            for (int i = 0; i < VitalsThemes.TrayStyleNames.Length; i++)
            {
                TrayIconStyle st = (TrayIconStyle)i;
                var si = new ToolStripMenuItem(VitalsThemes.GetTrayStyleName(st)) { Tag = st, Padding = new Padding(0, 2, 0, 2) };
                si.Click += (s, e) =>
                {
                    _settings.TrayStyle = (TrayIconStyle)((ToolStripMenuItem)s).Tag;
                    _settings.Save();
                    OnSettingsChanged();
                };
                trayStyleItems[i] = si;
                trayStyleMenu.DropDownItems.Add(si);
            }
            menu.Items.Add(trayStyleMenu);

            var warnMenu = new ToolStripMenuItem(UiText.Get("ALARM EŞİĞİ")) { Padding = new Padding(0, 3, 0, 3) };
            ApplySharpMenuCorners(warnMenu.DropDown);
            var warnItems = new ToolStripMenuItem[AppSettings.AllowedWarnThresholds.Length];
            for (int i = 0; i < AppSettings.AllowedWarnThresholds.Length; i++)
            {
                int wVal = AppSettings.AllowedWarnThresholds[i];
                var wi = new ToolStripMenuItem(wVal + "°C") { Tag = wVal, Padding = new Padding(0, 2, 0, 2) };
                wi.Click += (s, e) =>
                {
                    _settings.WarnThresholdC = (int)((ToolStripMenuItem)s).Tag;
                    _settings.Save();
                    OnSettingsChanged();
                };
                warnItems[i] = wi;
                warnMenu.DropDownItems.Add(wi);
            }
            menu.Items.Add(warnMenu);

            var pawnItem = new ToolStripMenuItem(UiText.Get("PAWNIO KUR (CPU W / FAN)"))
            {
                ForeColor = Color.FromArgb(255, 107, 26),
                Padding = new Padding(0, 3, 0, 3)
            };
            pawnItem.Click += (s, e) => InstallPawnIo();
            menu.Items.Add(pawnItem);

            if (!_engine.Snapshot.IsAdmin)
            {
                var adminItem = new ToolStripMenuItem(UiText.Get("YÖNETİCİ OLARAK AÇ (FPS)")) { Padding = new Padding(0, 3, 0, 3) };
                adminItem.Click += (s, e) => RestartAsAdmin("tray");
                menu.Items.Add(adminItem);
            }

            menu.Items.Add(new ToolStripSeparator());

            var exitItem = new ToolStripMenuItem(UiText.Get("ÇIKIŞ"))
            {
                ForeColor = Color.FromArgb(255, 85, 85),
                Padding = new Padding(0, 3, 0, 3)
            };
            exitItem.Click += (s, e) => ExitApp();
            menu.Items.Add(exitItem);

            menu.Opening += (s, e) =>
            {
                UiThemePalette curT = VitalsThemes.Get(_settings.UiTheme);
                menu.BackColor = curT.BgHeader;
                menu.ForeColor = curT.TextPrimary;
                hudItem.Checked = _settings.OverlayEnabled;
                pawnItem.Visible = !_engine.Snapshot.PawnIoInstalled;
                lBox.Checked = _settings.HudLayout == OverlayLayout.Box;
                lStrip.Checked = _settings.HudLayout == OverlayLayout.Strip;
                for (int i = 0; i < scaleItems.Length; i++)
                    scaleItems[i].Checked = (_settings.HudScalePercent == (int)scaleItems[i].Tag);
                for (int i = 0; i < panelUiItems.Length; i++)
                    panelUiItems[i].Checked = (_settings.PanelUi == (PanelUiStyle)panelUiItems[i].Tag);
                for (int i = 0; i < panelWidthItems.Length; i++)
                    panelWidthItems[i].Checked = (_settings.PanelWidth == (int)panelWidthItems[i].Tag && _settings.PanelHeight == menuPanelHeights[i]);
                stWin.Checked = _settings.StartWithWindows;
                stMin.Checked = _settings.StartMinimized;
                stClose.Checked = _settings.CloseToTray;
                for (int i = 0; i < uiThemeItems.Length; i++)
                    uiThemeItems[i].Checked = (_settings.UiTheme == (UiThemeId)uiThemeItems[i].Tag);
                for (int i = 0; i < trayStyleItems.Length; i++)
                    trayStyleItems[i].Checked = (_settings.TrayStyle == (TrayIconStyle)trayStyleItems[i].Tag);
                for (int i = 0; i < warnItems.Length; i++)
                    warnItems[i].Checked = (_settings.WarnThresholdC == (int)warnItems[i].Tag);
                cTR.Checked = _settings.HudCorner == OverlayCorner.TopRight;
                cTC.Checked = _settings.HudCorner == OverlayCorner.TopCenter;
                cTL.Checked = _settings.HudCorner == OverlayCorner.TopLeft;
                cBR.Checked = _settings.HudCorner == OverlayCorner.BottomRight;
                cBL.Checked = _settings.HudCorner == OverlayCorner.BottomLeft;
                cFree.Text = _overlay.IsMoveMode ? UiText.Get("KONUMU KİLİTLE (SÜRÜKLENİYOR)") : UiText.Get("SERBEST KONUM (SÜRÜKLE)");
                cFree.Checked = _overlay.IsMoveMode || _settings.HudCorner == OverlayCorner.Custom;

                // Refresh custom HUD profiles submenu dynamically (dispose previous items to avoid component leaks)
                while (profilesMenu.DropDownItems.Count > 0)
                {
                    ToolStripItem oldItem = profilesMenu.DropDownItems[0];
                    profilesMenu.DropDownItems.RemoveAt(0);
                    oldItem.Dispose();
                }
                var savedProfiles = HudProfileStore.LoadAll();
                if (savedProfiles.Count == 0)
                {
                    var emptyP = new ToolStripMenuItem(UiText.Get("(Kayıtlı profil yok)")) { Enabled = false, Padding = new Padding(0, 2, 0, 2) };
                    profilesMenu.DropDownItems.Add(emptyP);
                }
                else
                {
                    for (int pi = 0; pi < savedProfiles.Count; pi++)
                    {
                        HudProfile pr = savedProfiles[pi];
                        var pItem = new ToolStripMenuItem(pr.Name.Replace("&", "&&"))
                        {
                            Checked = string.Equals(_settings.ActiveHudProfile, pr.Name, StringComparison.OrdinalIgnoreCase),
                            Padding = new Padding(0, 2, 0, 2)
                        };
                        pItem.Click += (ps, pe) =>
                        {
                            if (_overlay.IsMoveMode) _overlay.SetMoveMode(false);
                            pr.ApplyTo(_settings);
                            _settings.Save();
                            OnSettingsChanged();
                        };
                        profilesMenu.DropDownItems.Add(pItem);
                    }
                }
                mHigh.Checked = _settings.TrayShowHighest;
                mCpu.Checked = _settings.TrayShowCpu;
                mGpu.Checked = _settings.TrayShowGpu;
                mRam.Checked = _settings.TrayShowRam;
                mFps.Checked = _settings.TrayShowFps;
                mTaskbar.Checked = _settings.TaskbarWidgetEnabled;

                itFps.Checked = _settings.ShowFps;
                it1p.Checked = _settings.ShowFps1Percent;
                itFtg.Checked = _settings.ShowFrametimeGraph;
                itFtm.Checked = _settings.ShowFrametimeMs;
                itGTemp.Checked = _settings.ShowGpuTemp;
                itGLoad.Checked = _settings.ShowGpuLoad;
                itGClk.Checked = _settings.ShowGpuClock;
                itGWatt.Checked = _settings.ShowGpuWatt;
                itGFan.Checked = _settings.ShowGpuFan;
                itGName.Checked = _settings.ShowGpuName;
                itCTemp.Checked = _settings.ShowCpuTemp;
                itCLoad.Checked = _settings.ShowCpuLoad;
                itCClk.Checked = _settings.ShowCpuClock;
                itCWatt.Checked = _settings.ShowCpuWatt;
                itCFan.Checked = _settings.ShowCpuFan;
                itCName.Checked = _settings.ShowCpuName;
                itVram.Checked = _settings.ShowVram;
                itVramClk.Checked = _settings.ShowVramClock;
                itRam.Checked = _settings.ShowRam;
                itRamTemp.Checked = _settings.ShowRamTemp;
                itDevName.Checked = _settings.ShowDeviceName;
                itPchTemp.Checked = _settings.ShowPchTemp;
            };

            return menu;
        }

        private ToolStripMenuItem MakeHudToggleItem(string label, HudSection sec, Action flip)
        {
            var item = new ToolStripMenuItem(label) { Padding = new Padding(0, 2, 0, 2) };
            item.Click += (s, e) =>
            {
                _settings.ToggleMetric(sec, flip);
                _settings.Save();
                OnSettingsChanged();
            };
            return item;
        }

        private void RebuildContextMenu()
        {
            ContextMenuStrip previous = _contextMenu;
            _contextMenu = BuildContextMenu();
            foreach (TraySlot slot in new[] { _trayHighest, _trayCpu, _trayGpu, _trayRam, _trayFps })
                slot.Icon.ContextMenuStrip = _contextMenu;
            if (previous != null) previous.Dispose();
        }

        internal static HotkeyChangeResult ApplyHudHotkeyChange(
            AppSettings settings,
            uint modifiers,
            uint vk,
            Func<uint, uint, bool> registerHotkey,
            Func<bool> saveSettings)
        {
            if (settings == null || registerHotkey == null || saveSettings == null)
                return HotkeyChangeResult.Conflict;

            uint prevMods = settings.HudHotkeyModifiers;
            uint prevVk = settings.HudHotkeyKey;
            if (!registerHotkey(modifiers, vk))
                return HotkeyChangeResult.Conflict;

            settings.HudHotkeyModifiers = modifiers;
            settings.HudHotkeyKey = vk;
            if (!saveSettings())
            {
                if (registerHotkey(prevMods, prevVk))
                {
                    settings.HudHotkeyModifiers = prevMods;
                    settings.HudHotkeyKey = prevVk;
                    return HotkeyChangeResult.SaveFailedReverted;
                }
                // Rollback failed (another app grabbed the old hotkey); keep settings synced with the live active hotkey
                settings.HudHotkeyModifiers = modifiers;
                settings.HudHotkeyKey = vk;
                return HotkeyChangeResult.SaveFailedRevertFailed;
            }
            return HotkeyChangeResult.Success;
        }

        private HotkeyChangeResult TryChangeHudHotkey(uint modifiers, uint vk)
        {
            if (_exiting || _hotkeyWindow == null) return HotkeyChangeResult.Conflict;
            HotkeyChangeResult res = ApplyHudHotkeyChange(_settings, modifiers, vk, _hotkeyWindow.TryUpdateHotkey, _settings.Save);
            if (res == HotkeyChangeResult.Success || res == HotkeyChangeResult.SaveFailedRevertFailed)
                RebuildContextMenu();
            return res;
        }

        private void ToggleOverlay()
        {
            if (_exiting) return;
            _settings.OverlayEnabled = !_settings.OverlayEnabled;
            _settings.Save();
            _overlay.SetOverlayVisible(_settings.OverlayEnabled);
            _panel.RefreshData();
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (_exiting) return;
            try
            {
                _uiContext.Post(_ =>
                {
                    if (!_exiting)
                    {
                        _overlay.OnDisplayChanged();
                        _taskbarWidget.OnDisplayChanged();
                    }
                }, null);
            }
            catch { }
        }

        private void OnSessionEnded(object sender, SessionEndedEventArgs e)
        {
            // SessionEnded fires only after shutdown/logoff is committed (never on cancelled shutdown).
            // Dispatch to UI thread so FpsTracker's owner mutex is released on the thread that acquired it.
            try
            {
                _uiContext.Post(_ =>
                {
                    try { if (_fpsTracker != null) _fpsTracker.Dispose(); } catch { }
                }, null);
            }
            catch { }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (_exiting || e == null || e.Mode != PowerModes.Resume) return;
            try
            {
                _engine.OnSystemResume();
                _uiContext.Post(_ =>
                {
                    if (!_exiting)
                    {
                        if (_fpsTracker != null) _fpsTracker.OnSystemResume();
                        _overlay.OnDisplayChanged();
                        _taskbarWidget.OnDisplayChanged();
                        UpdateTrayVisuals();
                    }
                }, null);
            }
            catch { }
        }

        private void OnSettingsChanged()
        {
            if (_exiting) return;
            if (UiText.English != _settings.English)
            {
                UiText.English = _settings.English;
                // All tray icons share one menu. Replace the cached captions together.
                ContextMenuStrip previous = _contextMenu;
                _contextMenu = BuildContextMenu();
                foreach (TraySlot slot in new[] { _trayHighest, _trayCpu, _trayGpu, _trayRam, _trayFps })
                    slot.Icon.ContextMenuStrip = _contextMenu;
                previous.Dispose();
            }
            UpdateTrayVisuals();
            _panel.RefreshData();
            _overlay.RefreshData();
            _taskbarWidget.SetWidgetVisible(_settings.TaskbarWidgetEnabled);
        }

        private void UpdateFpsSnapshot()
        {
            var snap = _engine.Snapshot;
            int fps = _fpsTracker.GetCurrentFps();
            snap.Fps = fps;
            snap.LastFpsGap = _fpsTracker.LastFpsGap;
            snap.FpsTrackingActive = _fpsTracker.IsRunning;
            snap.FpsRequiresAdmin = _fpsTracker.RequiresAdmin;
            snap.EtwFilterStatus = _fpsTracker.IsRunning ? _fpsTracker.EtwFilterStatus : null;
            snap.EtwLossStatus = _fpsTracker.IsRunning ? _fpsTracker.LossStatus : null;
            int ftCount;
            float ftMs;
            int lowFps;
            lock (snap.FrameTimeHistory)
            {
                _fpsTracker.CopyFrameTimes(snap.FrameTimeHistory, out ftCount, out ftMs, out lowFps, fps);
                snap.FrameTimeHistoryCount = ftCount;
            }
            snap.FrameTimeMs = ftMs;
            snap.FpsOnePercentLow = lowFps;
            _sessionTracker.Observe(_fpsTracker.ActiveTargetPid, snap);
        }

        private void PollLoop()
        {
            while (!_exiting)
            {
                int waitMs = _settings.PollIntervalMs;
                if (waitMs < 100) waitMs = 100;
                try
                {
                    int lead = _engine.GpuReadLeadMs(waitMs);
                    if (WaitForPoll(waitMs - lead)) break;
                    if (lead > 0)
                    {
                        try { _engine.BeginGpuRead(lead); }
                        catch (Exception ex) { AppSettings.LogError("Poll", ex); }
                        if (WaitForPoll(lead)) break;
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (_exiting) break;

                try
                {
                    _engine.Poll();
                    if (_exiting) break;
                    UpdateFpsSnapshot();

                    PostUiRefresh();
                }
                catch (Exception ex)
                {
                    AppSettings.LogError("Poll", ex);
                }
            }
        }

        // True when Vitals is closing. A GPU signal is handled inside the wait and does not move the next poll.
        private bool WaitForPoll(int waitMs)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                int left = (int)Math.Max(0, waitMs - clock.ElapsedMilliseconds);
                WaitHandle gpu = _engine.GpuAttention;
                if (gpu == null) return _stopEvent.Wait(left);
                int hit = WaitHandle.WaitAny(new[] { _stopEvent.WaitHandle, gpu }, left);
                if (hit == 0) return true;
                if (hit == WaitHandle.WaitTimeout) return false;
                try
                {
                    _engine.ServiceGpu();
                    PostUiRefresh();
                }
                catch (Exception ex)
                {
                    AppSettings.LogError("Poll", ex);
                }
            }
        }

        private void PostUiRefresh()
        {
            if (Interlocked.CompareExchange(ref _uiUpdatePending, 1, 0) != 0) return;
            try { _uiContext.Post(OnUiRefresh, null); }
            catch
            {
                Interlocked.Exchange(ref _uiUpdatePending, 0);
                throw;
            }
        }

        private void OnUiRefresh(object state)
        {
            Interlocked.Exchange(ref _uiUpdatePending, 0);
            if (_exiting) return;

            try
            {
                if (!_fpsTracker.IsRunning) _fpsTracker.RecoverExitedTrace(System.Diagnostics.Stopwatch.GetTimestamp());

                // Instant HUD, Taskbar Widget & Panel repaint
                _overlay.RefreshData();
                _taskbarWidget.RefreshData();
                _panel.RefreshData();

                // Update Windows tray icons & alerts every ~1s to avoid Explorer shell spam
                _tickCount++;
                int trayEvery = Math.Max(1, 1000 / Math.Max(100, _settings.PollIntervalMs));
                int clears = _engine.GpuClears;
                bool due = _tickCount % trayEvery == 0;
                if (due || clears != _drawnGpuClears) UpdateTrayVisuals();
                _drawnGpuClears = clears;
                if (due) CheckOverheatAlert();
                UpdateInstaller.OnUiRefreshed();
            }
            catch (Exception ex)
            {
                AppSettings.LogError("Refresh", ex);
            }
        }

        private static bool ShouldRenderTray(TraySlot slot, bool visible)
        {
            if (!visible && slot.Icon.Visible) slot.Icon.Visible = false;
            return visible;
        }

        private void UpdateTraySlot(
            TraySlot slot, string text, string sensorTag,
            Color valueColor, Color accentColor, float fillRatio, bool isCritical, string tip)
        {
            UiThemePalette th = VitalsThemes.Get(_settings.UiTheme);
            bool iconChanged;
            Icon ico = slot.Renderer.RenderMetricIfChanged(
                text, sensorTag, valueColor, accentColor, fillRatio, isCritical,
                _settings.TrayStyle, th, out iconChanged);
            if (iconChanged && ico != null)
            {
                slot.Icon.Icon = ico;
                slot.Renderer.ReleasePendingPreviousIcon();
            }

            if (tip.Length > 63) tip = tip.Substring(0, 63);
            if (slot.Icon.Text != tip)
                slot.Icon.Text = tip;

            if (!slot.Icon.Visible)
                slot.Icon.Visible = true;
        }

        private void UpdateTrayVisuals()
        {
            _settings.EnsureAtLeastOneTrayIcon();
            var snap = _engine.Snapshot;
            int warn = _settings.WarnThresholdC;
            UiThemePalette th = VitalsThemes.Get(_settings.UiTheme);
            Color baseTxt = th.TrayText;

            // 1. Highest Temp Slot
            if (ShouldRenderTray(_trayHighest, _settings.TrayShowHighest))
            {
                string highLbl;
                float highT = _engine.GetPrimaryTemperature(TrayDisplayMode.Highest, out highLbl);
                string highTxt = highT >= 0f ? Math.Min(199, (int)Math.Round(highT)).ToString() : "--";
                bool highCrit = highT >= warn;
                float highFill = highT >= 0f ? Math.Max(0.05f, Math.Min(1f, (highT - 25f) / Math.Max(30f, warn - 25f))) : 0f;
                string cpuPart = snap.Cpu.Available ? "CPU " + CpuTempSources.Format(snap, "{0:0}°") : "CPU --";
                string gpuPart = snap.Gpu.Available ? string.Format("GPU {0:0}°", snap.Gpu.CurrentC) : "GPU --";
                string fpsPart = snap.Fps >= 0 ? string.Format(" | {0} FPS", snap.Fps) : "";
                string highTip = string.Format("Vitals | {0} | {1}{2}", cpuPart, gpuPart, fpsPart);
                UpdateTraySlot(_trayHighest, highTxt, "MAX", baseTxt, th.Accent, highFill, highCrit, highTip);
            }

            // 2. CPU Temp Slot
            if (ShouldRenderTray(_trayCpu, _settings.TrayShowCpu))
            {
                string cpuTxt = snap.Cpu.Available ? Math.Min(199, (int)Math.Round(snap.Cpu.CurrentC)).ToString() : "--";
                bool cpuCrit = snap.Cpu.Available && snap.Cpu.CurrentC >= warn;
                float cpuFill = snap.Cpu.Available ? Math.Max(0.05f, Math.Min(1f, (snap.Cpu.CurrentC - 25f) / Math.Max(30f, warn - 25f))) : 0f;
                string cpuTip = string.Format(UiText.Get("Vitals CPU | {0} | %{1:0}{2}"),
                    snap.Cpu.Available ? CpuTempSources.Format(snap, "{0:0}°C") : "--",
                    snap.CpuLoadPercent,
                    snap.CpuPowerAvailable ? " | " + snap.FormatCpuPower("{0:0}W") : "");
                UpdateTraySlot(_trayCpu, cpuTxt, "CPU", baseTxt, TrayAccentCpu, cpuFill, cpuCrit, cpuTip);
            }

            // 3. GPU Temp Slot
            if (ShouldRenderTray(_trayGpu, _settings.TrayShowGpu))
            {
                string gpuTxt = snap.Gpu.Available ? Math.Min(199, (int)Math.Round(snap.Gpu.CurrentC)).ToString() : "--";
                bool gpuCrit = snap.Gpu.Available && snap.Gpu.CurrentC >= warn;
                float gpuFill = snap.Gpu.Available ? Math.Max(0.05f, Math.Min(1f, (snap.Gpu.CurrentC - 25f) / Math.Max(30f, warn - 25f))) : 0f;
                string gpuTip = string.Format("Vitals GPU | {0}{1}{2}",
                    snap.Gpu.Available ? string.Format("{0:0}°C", snap.Gpu.CurrentC) : "--",
                    snap.GpuLoadAvailable ? string.Format(UiText.Get(" | %{0:0}"), snap.GpuLoadPercent) : "",
                    snap.GpuPowerAvailable ? string.Format(" | {0:0}W", snap.GpuPowerWatts) : "");
                UpdateTraySlot(_trayGpu, gpuTxt, "GPU", baseTxt, TrayAccentGpu, gpuFill, gpuCrit, gpuTip);
            }

            // 4. RAM % Slot
            if (ShouldRenderTray(_trayRam, _settings.TrayShowRam))
            {
                string ramTxt = snap.RamTotalGb > 0.1f ? Math.Min(99, (int)Math.Round(snap.RamPercent)).ToString() : "--";
                bool ramCrit = snap.RamPercent >= 95f;
                float ramFill = snap.RamTotalGb > 0.1f ? Math.Max(0.05f, Math.Min(1f, snap.RamPercent / 100f)) : 0f;
                string ramTip = snap.RamTotalGb > 0.1f
                    ? string.Format(UiText.Get("Vitals RAM | {0:0.0}/{1:0.0} GB (%{2:0})"), snap.RamUsedGb, snap.RamTotalGb, snap.RamPercent)
                    : "Vitals RAM | --";
                UpdateTraySlot(_trayRam, ramTxt, "RAM", baseTxt, TrayAccentRam, ramFill, ramCrit, ramTip);
            }

            // 5. FPS Slot
            if (ShouldRenderTray(_trayFps, _settings.TrayShowFps))
            {
                string fpsTxt = snap.Fps >= 0 ? Math.Min(999, snap.Fps).ToString() : "--";
                Color fpsValCol = snap.Fps >= 60 ? th.StatusCool : (snap.Fps >= 30 ? th.StatusWarm : (snap.Fps >= 0 ? th.StatusCritical : baseTxt));
                float fpsFill = snap.Fps >= 0 ? Math.Max(0.08f, Math.Min(1f, snap.Fps / 144f)) : 0f;
                string fpsTip = snap.Fps >= 0
                    ? (snap.FpsOnePercentLow > 0
                        ? string.Format(UiText.Get("Vitals FPS | {0} (%1: {1}) | {2} ms"), snap.Fps, snap.FpsOnePercentLow, UiText.FrameMs(snap.FrameTimeMs))
                        : string.Format("Vitals FPS | {0}", snap.Fps))
                    : UiText.Get("Vitals FPS | Oyun bekleniyor");
                UpdateTraySlot(_trayFps, fpsTxt, "FPS", fpsValCol, TrayAccentFps, fpsFill, false, fpsTip);
            }
        }

        private NotifyIcon GetFirstVisibleTrayIcon()
        {
            if (_trayHighest.Icon.Visible) return _trayHighest.Icon;
            if (_trayCpu.Icon.Visible) return _trayCpu.Icon;
            if (_trayGpu.Icon.Visible) return _trayGpu.Icon;
            if (_trayRam.Icon.Visible) return _trayRam.Icon;
            if (_trayFps.Icon.Visible) return _trayFps.Icon;
            return _trayHighest.Icon;
        }

        private void CheckOverheatAlert()
        {
            if (!_settings.AlertsEnabled) return;
            if ((DateTime.UtcNow - _lastAlertUtc).TotalSeconds < 60) return;

            string hotName = null;
            float hotTemp = 0f;

            if (_engine.Snapshot.Cpu.Available && _engine.Snapshot.Cpu.CurrentC >= _settings.WarnThresholdC)
            {
                hotName = CpuTempSources.IsApproximate(_engine.Snapshot.CpuTempSource) ? "CPU (~ACPI)" : "CPU";
                hotTemp = _engine.Snapshot.Cpu.CurrentC;
            }
            if (_engine.Snapshot.Gpu.Available && _engine.Snapshot.Gpu.CurrentC >= _settings.WarnThresholdC &&
                _engine.Snapshot.Gpu.CurrentC > hotTemp)
            {
                hotName = "GPU";
                hotTemp = _engine.Snapshot.Gpu.CurrentC;
            }

            if (hotName != null)
            {
                _lastAlertUtc = DateTime.UtcNow;
                NotifyIcon target = GetFirstVisibleTrayIcon();
                if (target != null && target.Visible)
                {
                    target.ShowBalloonTip(
                        4000,
                        UiText.Get("Vitals — Aşırı Isınma Uyarısı!"),
                        string.Format(UiText.Get("{0} sıcaklığı {1:0}°C seviyesine ulaştı (Eşik: {2}°C)."),
                            hotName, hotTemp, _settings.WarnThresholdC),
                        ToolTipIcon.Warning);
                }
            }
        }

        private void InstallPawnIo()
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c winget install -e --id namazso.PawnIO --accept-source-agreements --accept-package-agreements || start https://pawnio.eu/",
                    UseShellExecute = true,
                    Verb = "runas"
                };
                using (Process p = Process.Start(psi)) { }
            }
            catch
            {
                // User cancelled UAC prompt
            }
        }

        private void ShowAdminStartupPrompt()
        {
            Button btnYes, btnNo;
            CheckBox chkSkip;
            System.Windows.Forms.Timer guard;
            using (Form dlg = BuildAdminPrompt(VitalsThemes.Get(_settings.UiTheme), out btnYes, out btnNo, out chkSkip, out guard))
            {
                DialogResult res = _panel.Visible ? dlg.ShowDialog(_panel) : dlg.ShowDialog();
                if (_exiting) return;
                if (chkSkip.Checked)
                {
                    _settings.SkipAdminPrompt = true;
                    _settings.Save();
                }
                if (res == DialogResult.Yes)
                {
                    RestartAsAdmin("startup_prompt");
                }
            }
        }

        // Builds the startup admin prompt without showing it. The fonts are disposed with the dialog.
        // guard: the timer that enables "Yes" after PromptInputGuardMs; it starts when the dialog is shown.
        internal static Form BuildAdminPrompt(UiThemePalette th, out Button btnYes, out Button btnNo, out CheckBox chkSkip,
            out System.Windows.Forms.Timer guard)
        {
            var dlg = new Form();
            var fTitle = new Font("Segoe UI", 14.5f, FontStyle.Bold, GraphicsUnit.Pixel);
            var fBody = new Font("Segoe UI", 13.0f, FontStyle.Regular, GraphicsUnit.Pixel);
            var fBtn = new Font("Segoe UI", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
            dlg.Disposed += (s, e) => { fTitle.Dispose(); fBody.Dispose(); fBtn.Dispose(); };
            {
                dlg.Text = UiText.Get("Vitals — Yönetici İzni");
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.StartPosition = FormStartPosition.CenterScreen;
                dlg.MinimizeBox = false;
                dlg.MaximizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.TopMost = true;
                dlg.ClientSize = new Size(428, 184);
                dlg.BackColor = th.BgCanvas;
                dlg.ForeColor = th.TextPrimary;

                var hdr = new Label
                {
                    Text = UiText.Get("Vitals yönetici olarak çalıştırılmadı"),
                    Left = 20, Top = 16, Width = 388, Height = 24,
                    ForeColor = th.Accent,
                    BackColor = Color.Transparent,
                    Font = fTitle
                };

                var body = new Label
                {
                    Text = UiText.Get("FPS ve bazı sensörler için yönetici izni gerekebilir. Vitals PC yönetici olarak çalıştırılsın mı?"),
                    Left = 20, Top = 46, Width = 388, Height = 58,
                    ForeColor = th.TextPrimary,
                    BackColor = Color.Transparent,
                    Font = fBody
                };

                chkSkip = new CheckBox
                {
                    Text = UiText.Get("Bir daha sorma"),
                    Left = 20, Top = 110, Width = 200, Height = 22,
                    ForeColor = th.TextMuted,
                    BackColor = Color.Transparent,
                    Font = fBody
                };

                btnNo = new Button
                {
                    Text = UiText.Get("Şimdi Değil"),
                    DialogResult = DialogResult.No,
                    Left = 178, Top = 140, Width = 104, Height = 32,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = th.BgSubBar,
                    ForeColor = th.TextMuted,
                    Font = fBody
                };
                btnNo.FlatAppearance.BorderColor = th.BorderOuter;

                btnYes = new Button
                {
                    Text = UiText.Get("Evet, çalıştır"),
                    DialogResult = DialogResult.Yes,
                    Left = 290, Top = 140, Width = 118, Height = 32,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = th.Accent,
                    ForeColor = th.AccentText,
                    Font = fBtn
                };
                btnYes.FlatAppearance.BorderSize = 0;

                dlg.Controls.AddRange(new Control[] { hdr, body, chkSkip, btnNo, btnYes });
                // Enter and Esc both mean "Not now": elevation needs a deliberate click on "Yes".
                dlg.AcceptButton = btnNo;
                dlg.CancelButton = btnNo;
                dlg.ActiveControl = btnNo;

                // A click aimed at the panel underneath must not land on "Yes" as the prompt appears.
                Button yes = btnYes;
                yes.Enabled = false;
                var timer = new System.Windows.Forms.Timer { Interval = AdminRestartPolicy.PromptInputGuardMs };
                timer.Tick += (s, e) => { timer.Stop(); if (!yes.IsDisposed) yes.Enabled = true; };
                dlg.Shown += (s, e) => timer.Start();
                dlg.Disposed += (s, e) => timer.Dispose();
                guard = timer;
            }
            return dlg;
        }

        private void RestartAsAdmin()
        {
            RestartAsAdmin("panel");
        }

        private void RestartAsAdmin(string source)
        {
            AppSettings.LogEvent("Admin.Restart", "source=" + source);
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = Application.ExecutablePath,
                    Arguments = "--restart",
                    UseShellExecute = true,
                    Verb = "runas"
                };
                using (Process p = Process.Start(psi)) { }
                ExitApp();
            }
            catch (Exception ex)
            {
                // Usually the user cancelled the UAC prompt (Win32Exception 1223); keep running unelevated.
                var w = ex as System.ComponentModel.Win32Exception;
                AppSettings.LogEvent("Admin.Restart", "failed " + ex.GetType().Name + (w != null ? " " + w.NativeErrorCode : ""));
            }
        }

        private static void TrimMemory()
        {
            try
            {
                using (Process cur = Process.GetCurrentProcess())
                    SetProcessWorkingSetSize(cur.Handle, new IntPtr(-1), new IntPtr(-1));
            }
            catch
            {
                // Non-fatal
            }
        }

        private void ExitApp()
        {
            if (_exiting) return;
            _exiting = true;
            UpdateInstaller.OnCleanExit();

            try { _hotkeyWindow.Dispose(); } catch { }
            _stopEvent.Set();
            _trayHighest.Icon.Visible = false;
            _trayCpu.Icon.Visible = false;
            _trayGpu.Icon.Visible = false;
            _trayRam.Icon.Visible = false;
            _trayFps.Icon.Visible = false;
            _taskbarWidget.Close();
            _overlay.Close();
            _panel.ForceClose();
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _exiting = true;
                SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                SystemEvents.SessionEnded -= OnSessionEnded;
                _stopEvent.Set();
                bool pollJoined = true;
                try
                {
                    if (_pollThread != null && _pollThread.IsAlive)
                        pollJoined = _pollThread.Join(1000);
                }
                catch { pollJoined = false; }
                if (pollJoined)
                {
                    try { _stopEvent.Dispose(); } catch { }
                }
                _hotkeyWindow.Dispose();
                _trayHighest.Dispose();
                _trayCpu.Dispose();
                _trayGpu.Dispose();
                _trayRam.Dispose();
                _trayFps.Dispose();
                _contextMenu.Dispose();
                if (_menuFont != null) { _menuFont.Dispose(); _menuFont = null; }
                _taskbarWidget.Dispose();
                _overlay.Dispose();
                _panel.Dispose();
                _engine.Dispose();
                _fpsTracker.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Dynamically theme-aware precision renderer for the Vitals system tray ContextMenuStrip.
    /// Adapts cleanly to all 10 UI themes (including light Titanium Light) with identical sharp corners on Win10 & Win11.
    /// </summary>
    internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly AppSettings _settings;
        private UiThemePalette T { get { return VitalsThemes.Get(_settings != null ? _settings.UiTheme : UiThemeId.Obsidian); } }

        public DarkMenuRenderer(AppSettings settings) : base(new DynamicColorTable(settings))
        {
            _settings = settings;
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(T.BgHeader))
                e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            Rectangle r = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            using (Pen p = new Pen(T.BorderOuter, 1f))
                e.Graphics.DrawRectangle(p, r);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(T.BgHeader))
                e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            Rectangle r = new Rectangle(3, 1, e.Item.Width - 6, e.Item.Height - 2);
            if (e.Item.Selected && e.Item.Enabled)
            {
                using (SolidBrush b = new SolidBrush(T.BgHover))
                    e.Graphics.FillRectangle(b, r);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (e.Item.ForeColor == Color.FromArgb(255, 85, 85))
                e.TextColor = T.Danger;
            else if (e.Item.ForeColor == Color.FromArgb(255, 107, 26))
                e.TextColor = T.Accent;
            else
                e.TextColor = T.TextPrimary;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Rectangle r = e.ImageRectangle;
            int sz = 7;
            int cx = r.X + (r.Width - sz) / 2;
            int cy = r.Y + (r.Height - sz) / 2;
            using (SolidBrush b = new SolidBrush(T.Accent))
                e.Graphics.FillRectangle(b, cx, cy, sz, sz);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = T.TextMicro;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (Pen p = new Pen(T.Hairline, 1f))
                e.Graphics.DrawLine(p, 8, y, e.Item.Width - 8, y);
        }

        private sealed class DynamicColorTable : ProfessionalColorTable
        {
            private readonly AppSettings _settings;
            private UiThemePalette T { get { return VitalsThemes.Get(_settings != null ? _settings.UiTheme : UiThemeId.Obsidian); } }

            public DynamicColorTable(AppSettings settings) { _settings = settings; }

            public override Color ToolStripDropDownBackground { get { return T.BgHeader; } }
            public override Color ImageMarginGradientBegin { get { return T.BgHeader; } }
            public override Color ImageMarginGradientMiddle { get { return T.BgHeader; } }
            public override Color ImageMarginGradientEnd { get { return T.BgHeader; } }
            public override Color MenuBorder { get { return T.BorderOuter; } }
            public override Color MenuItemBorder { get { return Color.Transparent; } }
            public override Color MenuItemSelected { get { return T.BgHover; } }
            public override Color MenuItemSelectedGradientBegin { get { return T.BgHover; } }
            public override Color MenuItemSelectedGradientEnd { get { return T.BgHover; } }
            public override Color SeparatorDark { get { return T.Hairline; } }
            public override Color SeparatorLight { get { return T.Hairline; } }
        }
    }
}
