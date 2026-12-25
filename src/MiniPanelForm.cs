using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TempPulse
{
    /// <summary>
    /// Vitals Studio Command Center Window:
    /// Sleek rounded modern dark/light control center with top device/brand/HUD bar,
    /// collapsible left navigation sidebar (Ana Sayfa, HUD Ayarları, Uygulama Ayarları, Hakkında),
    /// 2x2 rounded card live telemetry dashboard, 10 color themes, 10 tray styles,
    /// 10 dashboard layouts, smooth dragging & resizing, and identical Win10/Win11 rendering.
    /// </summary>
    public sealed class MiniPanelForm : Form
    {
        private readonly StringFormat _typographic = StringFormat.GenericTypographic;
        private readonly NativeSensorEngine _engine;
        private readonly AppSettings _settings;
        private readonly Action _onSettingsChanged;
        private readonly Action _onToggleOverlay;
        private readonly Action _onRestartAsAdmin;
        private readonly Action _onInstallPawnIo;
        private readonly Action _onExitRequested;
        private readonly Func<bool> _getHudMoveMode;
        private readonly Action _toggleHudMoveMode;
        private readonly Func<uint, uint, HotkeyChangeResult> _tryChangeHudHotkey;
        private readonly GameSessionTracker _sessionTracker;
        private bool _capturingHotkey;
        private bool _hotkeyStartupConflict;
        private string _hotkeyError = "";
        private DateTime _sessionCopiedUntilUtc = DateTime.MinValue;
        private List<HudProfile> _hudProfiles = new List<HudProfile>();

        private enum PanelView
        {
            Dashboard = 0,
            HudItems = 1,
            Settings = 2,
            About = 3
        }

        private const int MinWinWidth = 720;
        private const int MaxWinWidth = 1280;
        private const int MinWinHeight = 520;
        private const int MaxWinHeight = 880;
        private const int DefaultWinHeight = 582;
        private const int HeaderH = 50;
        private const int SidebarExpandedW = 194;
        private const int SidebarCollapsedW = 60;
        private const float CornerRadius = 12f;

        private readonly PanelDashboardRenderer _dashRenderer = new PanelDashboardRenderer();
        private readonly UpdateChecker _updater = new UpdateChecker();
        private readonly Timer _fanAnimTimer;
        private readonly Stopwatch _animClock = Stopwatch.StartNew();
        private double _lastAnimSec;
        private float _cpuFanAngle;
        private float _gpuFanAngle;
        private PanelView _view = PanelView.Dashboard;
        private bool _sidebarCollapsed;
        private bool _hasPositioned;
        private bool _allowRealClose;
        private volatile bool _ramCleaning;
        private string _ramCleanStatus;
        private DateTime _ramCleanMsgUntilUtc = DateTime.MinValue;

        // Scroll, drag-move, drag-resize & scale slider state
        private int _scrollY;
        private int _contentHeight;
        private Rectangle _scaleTrackScreenRect;
        private bool _draggingScale;
        private Rectangle _opacityTrackScreenRect;
        private bool _draggingOpacity;
        private bool _draggingWindow;
        private Point _dragStartMouse;
        private Point _dragStartForm;
        private bool _resizingWindow;
        private Point _resizeStartMouse;
        private Size _resizeStartSize;
        private int _appliedSettingsWidth;
        private int _appliedSettingsHeight;
        private Icon _windowIcon;

        // Desktop-grade fixed-pixel typography guarantees crisp legibility across Win10 & Win11 DPIs
        private readonly Font _fBrand = new Font("Segoe UI", 14.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fNav = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fMicro = new Font("Segoe UI", 12.0f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fTiny = new Font("Segoe UI", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        private readonly Font _fVal = new Font("Consolas", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fSub = new Font("Segoe UI", 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        private readonly Font _fUi = new Font("Segoe UI", 13.0f, FontStyle.Regular, GraphicsUnit.Pixel);
        private readonly Font _fUiBold = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fTitle = new Font("Segoe UI", 18.0f, FontStyle.Bold, GraphicsUnit.Pixel);

        private readonly List<HitButton> _buttons = new List<HitButton>();
        private string _hoveredButtonId;
        private Size _lastRegionSize = Size.Empty;

        private sealed class HitButton
        {
            public string Id;
            public Rectangle Bounds;
            public bool IsContent;
            public Action OnClick;
        }

        private UiThemePalette T { get { return VitalsThemes.Get(_settings.UiTheme); } }
        private Color BgCanvas { get { return T.BgCanvas; } }
        private Color BgCard { get { return T.BgHeader; } }
        private Color BgSidebar { get { return T.BgTabBar; } }
        private Color BgSub { get { return T.BgSubBar; } }
        private Color BgHover { get { return T.BgHover; } }
        private Color BorderCol { get { return T.BorderOuter; } }
        private Color Hairline { get { return T.Hairline; } }
        private Color SegEmpty { get { return T.SegEmpty; } }
        private Color TextPrimary { get { return T.TextPrimary; } }
        private Color TextMuted { get { return T.TextMuted; } }
        private Color TextMicro { get { return T.TextMicro; } }
        private Color Accent { get { return T.Accent; } }
        private Color AccentFg { get { return T.AccentText; } }
        private Color DangerRed { get { return T.Danger; } }

        private Color DotCpu { get { return T.IsLight ? Color.FromArgb(0, 130, 175) : Color.FromArgb(0, 212, 255); } }
        private Color DotGpu { get { return T.IsLight ? Color.FromArgb(14, 148, 86) : Color.FromArgb(0, 255, 136); } }
        private Color DotRam { get { return T.IsLight ? Color.FromArgb(118, 72, 200) : Color.FromArgb(179, 136, 255); } }
        private Color DotFps { get { return T.IsLight ? Color.FromArgb(190, 118, 0) : Color.FromArgb(255, 224, 0); } }

        private int SidebarW { get { return _sidebarCollapsed ? SidebarCollapsedW : SidebarExpandedW; } }

        private int TargetPanelWidth
        {
            get
            {
                int w = _settings.PanelWidth;
                if (w < MinWinWidth) w = 880;
                if (w > MaxWinWidth) w = MaxWinWidth;
                return w;
            }
        }

        private int TargetPanelHeight
        {
            get
            {
                int h = _settings.PanelHeight;
                if (h < MinWinHeight) h = DefaultWinHeight;
                if (h > MaxWinHeight) h = MaxWinHeight;
                return h;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WIN_RECT { public int Left, Top, Right, Bottom; }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out WIN_RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        private long _lastBgRepaintTicks;

        public MiniPanelForm(
            NativeSensorEngine engine,
            AppSettings settings,
            Action onSettingsChanged,
            Action onToggleOverlay,
            Action onRestartAsAdmin,
            Action onInstallPawnIo,
            Action onExitRequested,
            Func<bool> getHudMoveMode = null,
            Action toggleHudMoveMode = null,
            Func<uint, uint, HotkeyChangeResult> tryChangeHudHotkey = null,
            GameSessionTracker sessionTracker = null)
        {
            _engine = engine;
            _settings = settings;
            _onSettingsChanged = onSettingsChanged;
            _onToggleOverlay = onToggleOverlay;
            _onRestartAsAdmin = onRestartAsAdmin;
            _onInstallPawnIo = onInstallPawnIo;
            _onExitRequested = onExitRequested;
            _getHudMoveMode = getHudMoveMode;
            _toggleHudMoveMode = toggleHudMoveMode;
            _tryChangeHudHotkey = tryChangeHudHotkey;
            _sessionTracker = sessionTracker;
            _hudProfiles = HudProfileStore.LoadAll();

            Text = "Vitals PC";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = true;
            TopMost = false;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = BgCanvas;
            Width = TargetPanelWidth;
            Height = TargetPanelHeight;
            _appliedSettingsWidth = TargetPanelWidth;
            _appliedSettingsHeight = TargetPanelHeight;
            try
            {
                _windowIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (_windowIcon != null) Icon = _windowIcon;
            }
            catch { }

            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer, true);
            UpdateStyles();

            _fanAnimTimer = new Timer();
            _fanAnimTimer.Interval = 33; // ~30 FPS smooth fan rotation, runs ONLY while Dashboard is visible
            _fanAnimTimer.Tick += OnFanAnimTick;

            // Silent background update check on startup (delayed 3s, zero UI/startup impact)
            _updater.CheckAsync(true, SafeRefreshUpdateUi);
        }

        private void SafeRefreshUpdateUi()
        {
            if (IsDisposed) return;
            try
            {
                if (IsHandleCreated)
                    BeginInvoke((Action)(() => { if (!IsDisposed) Invalidate(); }));
            }
            catch { }
        }

        private static float ComputeFanAngularVelocity(bool available, int rpm, int percent)
        {
            if (!available) return 0f;
            if (rpm > 0)
            {
                // Smooth visually legible spin (rad/sec) scaled proportionally by real RPM without wagon-wheel aliasing
                float norm = Math.Min(6000f, (float)rpm) / 6000f;
                return 1.8f + norm * 8.2f;
            }
            if (rpm == 0) return 0f;
            if (percent > 0)
            {
                float norm = Math.Min(100f, (float)percent) / 100f;
                return 1.8f + norm * 8.2f;
            }
            return 0f;
        }

        internal static bool IsRectFullyCoveredBy(int pL, int pT, int pR, int pB, int fgL, int fgT, int fgR, int fgB)
        {
            if (pL >= pR || pT >= pB || fgL >= fgR || fgT >= fgB) return false;
            return fgL <= pL && fgT <= pT && fgR >= pR && fgB >= pB;
        }

        internal static bool ShouldRunFanAnimation(bool visible, bool minimized, bool isDashboard, bool isFocused)
        {
            return visible && !minimized && isDashboard && isFocused;
        }

        private bool IsPanelFocused()
        {
            return IsHandleCreated && GetForegroundWindow() == Handle;
        }

        private bool IsOccludedByForegroundWindow()
        {
            if (!IsHandleCreated) return false;
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == Handle || IsIconic(fg)) return false;

            WIN_RECT pRect, fgRect;
            if (!GetWindowRect(Handle, out pRect) || !GetWindowRect(fg, out fgRect))
                return false;

            return IsRectFullyCoveredBy(
                pRect.Left, pRect.Top, pRect.Right, pRect.Bottom,
                fgRect.Left, fgRect.Top, fgRect.Right, fgRect.Bottom);
        }

        private void SyncFanAnimTimer()
        {
            if (_fanAnimTimer == null || IsDisposed) return;
            bool shouldRun = ShouldRunFanAnimation(
                Visible,
                WindowState == FormWindowState.Minimized,
                _view == PanelView.Dashboard,
                IsPanelFocused());
            if (shouldRun)
            {
                var snap = _engine.Snapshot;
                shouldRun = ComputeFanAngularVelocity(snap.CpuFanAvailable, snap.CpuFanRpm, -1) > 0 ||
                            ComputeFanAngularVelocity(snap.GpuFanAvailable, snap.GpuFanRpm, snap.GpuFanPercent) > 0;
            }
            if (shouldRun)
            {
                if (!_fanAnimTimer.Enabled)
                {
                    _lastAnimSec = _animClock.Elapsed.TotalSeconds;
                    _fanAnimTimer.Start();
                }
            }
            else if (_fanAnimTimer.Enabled)
            {
                _fanAnimTimer.Stop();
            }
        }

        private void OnFanAnimTick(object sender, EventArgs e)
        {
            if (!ShouldRunFanAnimation(Visible, WindowState == FormWindowState.Minimized, _view == PanelView.Dashboard, IsPanelFocused()) || IsDisposed)
            {
                _fanAnimTimer.Stop();
                return;
            }

            double now = _animClock.Elapsed.TotalSeconds;
            float dt = (float)(now - _lastAnimSec);
            _lastAnimSec = now;
            if (dt <= 0f) return;
            if (dt > 0.1f) dt = 0.1f;

            SystemSnapshot snap = _engine.Snapshot;
            float cpuVel = ComputeFanAngularVelocity(snap.CpuFanAvailable, snap.CpuFanRpm, -1);
            float gpuVel = ComputeFanAngularVelocity(snap.GpuFanAvailable, snap.GpuFanRpm, snap.GpuFanPercent);
            if (cpuVel <= 0f && gpuVel <= 0f) return;

            const float TwoPi = 6.2831853f;
            if (cpuVel > 0f)
            {
                _cpuFanAngle += cpuVel * dt;
                if (_cpuFanAngle >= TwoPi) _cpuFanAngle -= TwoPi;
            }
            if (gpuVel > 0f)
            {
                _gpuFanAngle += gpuVel * dt;
                if (_gpuFanAngle >= TwoPi) _gpuFanAngle -= TwoPi;
            }

            Rectangle fans = StudioAnimationArea();
            if (!fans.IsEmpty)
            {
                Invalidate(fans);
                return;
            }
            // Other layouts use inline fans, so retain the normal paint path.
            Invalidate(new Rectangle(SidebarW + 1, HeaderH + 1, Math.Max(1, Width - SidebarW - 2), Math.Max(1, Height - HeaderH - 2)));
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            SyncFanAnimTimer();
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            _lastBgRepaintTicks = 0;
            SyncFanAnimTimer();
            Invalidate();
        }

        private const int WM_MOUSEACTIVATE = 0x0021;
        private readonly PanelClickGate _clickGate = new PanelClickGate();
        private int _activationTick;

        protected override void WndProc(ref Message m)
        {
            // Mark the left press in the client area that only brings the panel to the front; guarded buttons ignore it.
            if (m.Msg == WM_MOUSEACTIVATE && Form.ActiveForm != this && PanelClickGate.IsLeftClientActivation(m.LParam))
                _activationTick = PanelClickGate.MarkTick(Environment.TickCount);
            base.WndProc(ref m);
        }

        private HitButton FindButton(Point p)
        {
            for (int i = _buttons.Count - 1; i >= 0; i--)
            {
                var btn = _buttons[i];
                if (btn.IsContent && (p.Y < HeaderH || p.X < SidebarW))
                    continue;
                if (btn.Bounds.Contains(p))
                    return btn;
            }
            return null;
        }

        private void FireButton(HitButton btn)
        {
            if (btn == null) return;
            var action = btn.OnClick;
            if (action != null) action();
            Invalidate();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            _clickGate.Cancel();
            if (_capturingHotkey)
            {
                _capturingHotkey = false;
                Invalidate();
            }
            SyncFanAnimTimer();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (_capturingHotkey)
            {
                Keys keyCode = keyData & Keys.KeyCode;
                if (keyCode == Keys.Escape)
                {
                    _capturingHotkey = false;
                    if (!_hotkeyStartupConflict) _hotkeyError = "";
                    Invalidate();
                    return true;
                }
                if (keyCode == Keys.ControlKey || keyCode == Keys.ShiftKey || keyCode == Keys.Menu ||
                    keyCode == Keys.LWin || keyCode == Keys.RWin)
                {
                    return true;
                }

                uint mods = 0;
                if ((keyData & Keys.Alt) != 0) mods |= AppSettings.HotkeyModAlt;
                if ((keyData & Keys.Control) != 0) mods |= AppSettings.HotkeyModControl;
                if ((keyData & Keys.Shift) != 0) mods |= AppSettings.HotkeyModShift;
                uint vk = (uint)keyCode;

                if (!AppSettings.IsValidHudHotkey(mods, vk))
                {
                    _hotkeyError = UiText.Get("Geçersiz tuş (Alt/Ctrl + tuş veya F1–F11)");
                    Invalidate();
                    return true;
                }

                _capturingHotkey = false;
                HotkeyChangeResult res = _tryChangeHudHotkey == null
                    ? HotkeyChangeResult.Success
                    : _tryChangeHudHotkey(mods, vk);
                if (res == HotkeyChangeResult.Success)
                    _hotkeyStartupConflict = false;
                _hotkeyError = FormatHotkeyChangeError(res);
                Invalidate();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        internal void ToggleHotkeyCapture()
        {
            _capturingHotkey = !_capturingHotkey;
            if (!_hotkeyStartupConflict) _hotkeyError = "";
        }

        public void SetHotkeyStartupConflict()
        {
            _hotkeyStartupConflict = true;
            _hotkeyError = UiText.Get("Başlangıçta kısayol çakıştı — başka tuş seçin");
        }

        private static string FormatHotkeyChangeError(HotkeyChangeResult res)
        {
            switch (res)
            {
                case HotkeyChangeResult.Success:
                    return "";
                case HotkeyChangeResult.SaveFailedReverted:
                    return UiText.Get("Ayar kaydedilemedi — önceki korundu");
                case HotkeyChangeResult.SaveFailedRevertFailed:
                    return UiText.Get("Ayar kaydedilemedi — yeni kısayol geçici etkin");
                default:
                    return UiText.Get("Kısayol çakışıyor — önceki korundu");
            }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style |= 0x00020000;      // WS_MINIMIZEBOX -> smooth Taskbar click minimize/restore
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int pref = 2; // DWMWCP_ROUND on Windows 11
                DwmSetWindowAttribute(Handle, 33, ref pref, sizeof(int));
            }
            catch { }
            ApplyRoundedRegion();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (WindowState == FormWindowState.Minimized)
            {
                SyncFanAnimTimer();
                return;
            }
            ApplyRoundedRegion();
            SyncFanAnimTimer();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowRealClose)
            {
                if (e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    HandleCloseButton();
                    return;
                }
                if (e.CloseReason == CloseReason.WindowsShutDown ||
                    e.CloseReason == CloseReason.TaskManagerClosing)
                {
                    if (_onExitRequested != null) _onExitRequested();
                }
            }
            base.OnFormClosing(e);
        }

        public void ForceClose()
        {
            _allowRealClose = true;
            Close();
        }

        private void HandleCloseButton()
        {
            if (_settings.CloseToTray)
            {
                Hide();
            }
            else if (_onExitRequested != null)
            {
                _onExitRequested();
            }
            else
            {
                ForceClose();
            }
        }

        private void ApplyRoundedRegion()
        {
            if (Width <= 0 || Height <= 0) return;
            if (_lastRegionSize.Width == Width && _lastRegionSize.Height == Height) return;
            _lastRegionSize = new Size(Width, Height);
            try
            {
                using (GraphicsPath gp = PanelDashboardRenderer.MakeRoundPath(new RectangleF(0, 0, Width, Height), CornerRadius))
                {
                    Region old = Region;
                    Region = new Region(gp);
                    if (old != null) old.Dispose();
                }
            }
            catch { }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                if (_settings.CloseToTray) Hide();
                else WindowState = FormWindowState.Minimized;
                e.Handled = true;
            }
        }

        public void ShowAndActivate()
        {
            BackColor = BgCanvas;
            RecalculateSizeAndPosition(_hasPositioned);
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            if (!Visible)
                Show();
            Activate();
            try { SetForegroundWindow(Handle); } catch { }
            SyncFanAnimTimer();
            Invalidate();
        }

        public void TogglePopup()
        {
            if (Visible && WindowState != FormWindowState.Minimized)
            {
                Hide();
            }
            else
            {
                ShowAndActivate();
            }
        }

        public void RefreshData()
        {
            if (!Visible || WindowState == FormWindowState.Minimized) return;
            SyncFanAnimTimer();
            if (BackColor != BgCanvas) BackColor = BgCanvas;
            if (!_draggingWindow && !_resizingWindow &&
                (_appliedSettingsWidth != TargetPanelWidth || _appliedSettingsHeight != TargetPanelHeight))
            {
                RecalculateSizeAndPosition(true);
            }

            if (!IsPanelFocused())
            {
                // Skip GDI repaints completely while fully covered by a fullscreen/maximized game on the same monitor.
                if (IsOccludedByForegroundWindow())
                    return;

                // Preserve live visibility on a second monitor or side-by-side layout at a lightweight 1Hz cadence.
                long nowTicks = Stopwatch.GetTimestamp();
                if (_lastBgRepaintTicks != 0 && (nowTicks - _lastBgRepaintTicks) < Stopwatch.Frequency)
                    return;
                _lastBgRepaintTicks = nowTicks;
            }

            Invalidate();
        }

        private int DrawGameSessionCard(Graphics g, int cx, int cw, int y, GameSessionSummary s)
        {
            int pad = 16;
            int cardW = Math.Max(220, cw - pad * 2);
            int cardH = 82;
            Rectangle card = new Rectangle(pad, y, cardW, cardH);
            PanelDashboardRenderer.FillRoundRect(g, card, 12f, BgCard, Accent, 1f);

            int ix = card.X + 14;
            int iy = card.Y + 10;
            int rx = card.Right - 14;

            // Dismiss button (×)
            Rectangle closeR = new Rectangle(rx - 22, iy - 2, 22, 20);
            bool closeHov = _hoveredButtonId == "sess_close";
            PanelDashboardRenderer.FillRoundRect(g, closeR, 5f, closeHov ? BgHover : BgSub, closeHov ? Accent : BorderCol, 1f);
            using (SolidBrush cb = new SolidBrush(closeHov ? Accent : TextMuted))
            using (StringFormat sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("×", _fMicro, cb, closeR, sfC);
            _buttons.Add(new HitButton
            {
                Id = "sess_close",
                Bounds = new Rectangle(closeR.X + cx, closeR.Y, closeR.Width, closeR.Height),
                IsContent = true,
                OnClick = () => { if (_sessionTracker != null) _sessionTracker.DismissLastCompleted(); }
            });
            rx -= 28;

            // Copy button
            bool copied = DateTime.UtcNow < _sessionCopiedUntilUtc;
            string copyTxt = copied ? UiText.Get("KOPYALANDI") : UiText.Get("KOPYALA");
            int copyW = copied ? 82 : 66;
            Rectangle copyR = new Rectangle(rx - copyW, iy - 2, copyW, 20);
            bool copyHov = _hoveredButtonId == "sess_copy";
            PanelDashboardRenderer.FillRoundRect(g, copyR, 5f, (copied || copyHov) ? Color.FromArgb(36, Accent) : BgSub, (copied || copyHov) ? Accent : BorderCol, 1f);
            using (SolidBrush cpb = new SolidBrush((copied || copyHov) ? Accent : TextPrimary))
            using (StringFormat sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(copyTxt, _fTiny, cpb, copyR, sfC);
            _buttons.Add(new HitButton
            {
                Id = "sess_copy",
                Bounds = new Rectangle(copyR.X + cx, copyR.Y, copyR.Width, copyR.Height),
                IsContent = true,
                OnClick = () =>
                {
                    try { Clipboard.SetText(s.FormatText(UiText.English)); _sessionCopiedUntilUtc = DateTime.UtcNow.AddSeconds(2); }
                    catch { }
                }
            });
            rx -= copyW + 8;

            // Header: SON OYUN OTURUMU · VALORANT   01:24:36
            string header = UiText.Get("SON OYUN OTURUMU") + "  ·  " + s.GameName + "   " + s.FormatDuration();
            using (SolidBrush hb = new SolidBrush(Accent))
            using (StringFormat sfH = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(header, _fMicro, hb, new Rectangle(ix, iy, Math.Max(80, rx - ix), 18), sfH);

            // Line 1: FPS summary
            string fpsLine = string.Format(
                UiText.English ? "Avg FPS: {0}  ·  1% Low: {1}  ·  0.1% Low: {2}" : "Ort. FPS: {0}  ·  %1 Low: {1}  ·  %0.1 Low: {2}",
                s.AvgFps,
                s.OnePercentLowFps > 0 ? s.OnePercentLowFps.ToString() : "--",
                s.PointOnePercentLowFps > 0 ? s.PointOnePercentLowFps.ToString() : "--");
            using (SolidBrush fb = new SolidBrush(TextPrimary))
            using (StringFormat sfL = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(fpsLine, _fVal, fb, new Rectangle(ix, iy + 22, cardW - 28, 18), sfL);

            // Line 2: Thermal & memory peaks
            var parts = new System.Collections.Generic.List<string>(5);
            if (s.HasCpuTemp) parts.Add(string.Format(s.CpuTempApproximate ? "CPU ~{0:0}°/~{1:0}°" : "CPU {0:0}°/{1:0}°", s.CpuAvgC, s.CpuMaxC));
            if (s.HasGpuTemp) parts.Add(string.Format("GPU {0:0}°/{1:0}°", s.GpuAvgC, s.GpuMaxC) + (s.HasGpuHotSpot ? string.Format(" (HS {0:0}°)", s.GpuHotSpotMaxC) : ""));
            if (s.HasVram) parts.Add(string.Format("VRAM {0:0.0} GB", s.MaxVramGb));
            if (s.HasRam) parts.Add(string.Format("RAM {0:0.0} GB", s.MaxRamGb));
            if (parts.Count > 0)
            {
                using (SolidBrush mb = new SolidBrush(TextMuted))
                using (StringFormat sfM = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(string.Join("  ·  ", parts.ToArray()), _fTiny, mb, new Rectangle(ix, iy + 44, cardW - 28, 18), sfM);
            }

            return cardH;
        }

        private bool HasAvailableDrive()
        {
            for (int i = 0; i < _engine.Snapshot.Drives.Count; i++)
            {
                if (_engine.Snapshot.Drives[i].Available || _engine.Snapshot.Drives[i].HasDiskCapacity) return true;
            }
            return false;
        }

        private void SwitchView(PanelView next)
        {
            if (_view == next) return;
            _view = next;
            _scrollY = 0;
            _draggingScale = false;
            _draggingOpacity = false;
            _capturingHotkey = false;
            if (!_hotkeyStartupConflict) _hotkeyError = "";
            SyncFanAnimTimer();
            Invalidate();
        }

        private int ViewportHeight
        {
            get { return Math.Max(200, Height - HeaderH - 1); }
        }

        private void ClampScroll()
        {
            int maxScroll = Math.Max(0, _contentHeight - ViewportHeight);
            if (_scrollY < 0) _scrollY = 0;
            if (_scrollY > maxScroll) _scrollY = maxScroll;
        }

        private void RecalculateSizeAndPosition(bool keepCurrentLocation)
        {
            if (WindowState == FormWindowState.Minimized) return;

            // Keep window on its current monitor when already open (never teleport across multi-monitors on cursor move!)
            Rectangle wa = (keepCurrentLocation && _hasPositioned)
                ? Screen.FromControl(this).WorkingArea
                : Screen.FromPoint(Cursor.Position).WorkingArea;
            if (wa.Width <= 0 || wa.Height <= 0)
                wa = Screen.PrimaryScreen.WorkingArea;

            int maxW = Math.Max(MinWinWidth, Math.Min(MaxWinWidth, wa.Width - 20));
            int targetW = Math.Min(TargetPanelWidth, maxW);
            int maxH = Math.Max(MinWinHeight, Math.Min(MaxWinHeight, wa.Height - 20));
            int targetH = Math.Min(TargetPanelHeight, maxH);

            _appliedSettingsWidth = TargetPanelWidth;
            _appliedSettingsHeight = TargetPanelHeight;
            if (Width != targetW) Width = targetW;
            if (Height != targetH) Height = targetH;
            ClampScroll();

            if (!keepCurrentLocation || !_hasPositioned)
            {
                // Center smoothly on the active screen like a full desktop application
                int x = wa.Left + (wa.Width - Width) / 2;
                int y = wa.Top + (wa.Height - Height) / 2;
                if (x < wa.Left + 8) x = wa.Left + 8;
                if (y < wa.Top + 8) y = wa.Top + 8;
                Location = new Point(x, y);
                _hasPositioned = true;
            }
            else
            {
                // Keep window inside screen bounds if size changed from Settings
                int x = Location.X;
                int y = Location.Y;
                if (x + Width > wa.Right - 6) x = wa.Right - Width - 6;
                if (x < wa.Left + 6) x = wa.Left + 6;
                if (y + Height > wa.Bottom - 6) y = wa.Bottom - Height - 6;
                if (y < wa.Top + 6) y = wa.Top + 6;
                if (Location.X != x || Location.Y != y)
                    Location = new Point(x, y);
            }
        }

        private bool IsInResizeCorner(Point pt)
        {
            return pt.X >= Width - 18 && pt.Y >= Height - 18;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_contentHeight <= ViewportHeight) return;
            int step = 42;
            _scrollY -= (e.Delta > 0 ? step : -step);
            ClampScroll();
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_draggingWindow)
            {
                Point cur = Cursor.Position;
                Location = new Point(_dragStartForm.X + (cur.X - _dragStartMouse.X),
                                     _dragStartForm.Y + (cur.Y - _dragStartMouse.Y));
                return;
            }

            if (_resizingWindow)
            {
                Point cur = Cursor.Position;
                Rectangle wa = Screen.FromControl(this).WorkingArea;
                int maxW = Math.Max(MinWinWidth, Math.Min(MaxWinWidth, wa.Width - 20));
                int maxH = Math.Max(MinWinHeight, Math.Min(MaxWinHeight, wa.Height - 20));
                int nw = Math.Max(MinWinWidth, Math.Min(maxW, _resizeStartSize.Width + (cur.X - _resizeStartMouse.X)));
                int nh = Math.Max(MinWinHeight, Math.Min(maxH, _resizeStartSize.Height + (cur.Y - _resizeStartMouse.Y)));
                if (nw != Width || nh != Height)
                {
                    _settings.PanelWidth = nw;
                    _settings.PanelHeight = nh;
                    _appliedSettingsWidth = nw;
                    _appliedSettingsHeight = nh;
                    Width = nw;
                    Height = nh;
                    ClampScroll();
                    Invalidate();
                }
                return;
            }

            if (_draggingScale)
            {
                UpdateScaleFromMouseX(e.X);
                return;
            }
            if (_draggingOpacity)
            {
                UpdateOpacityFromMouseX(e.X);
                return;
            }

            if (IsInResizeCorner(e.Location))
            {
                if (Cursor != Cursors.SizeNWSE) Cursor = Cursors.SizeNWSE;
                if (_hoveredButtonId != null)
                {
                    _hoveredButtonId = null;
                    Invalidate();
                }
                return;
            }

            string found = FindButtonAt(e.Location);
            Cursor nextCur = (found != null || (_view == PanelView.HudItems && IsInsideScaleTrack(e.Location)))
                ? Cursors.Hand
                : Cursors.Default;
            if (Cursor != nextCur) Cursor = nextCur;
            if (found != _hoveredButtonId)
            {
                _hoveredButtonId = found;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!_draggingScale && !_draggingOpacity && !_draggingWindow && !_resizingWindow)
            {
                if (Cursor != Cursors.Default) Cursor = Cursors.Default;
                if (_hoveredButtonId != null)
                {
                    _hoveredButtonId = null;
                    Invalidate();
                }
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            bool activationClick = PanelClickGate.IsRecentActivation(Environment.TickCount, _activationTick);
            _activationTick = 0;
            if (e.Button != MouseButtons.Left) return;

            if (IsInResizeCorner(e.Location))
            {
                _resizingWindow = true;
                _resizeStartMouse = Cursor.Position;
                _resizeStartSize = Size;
                Capture = true;
                return;
            }

            if (_view == PanelView.HudItems && IsInsideScaleTrack(e.Location))
            {
                _draggingScale = true;
                Capture = true;
                UpdateScaleFromMouseX(e.X);
                return;
            }
            if (_view == PanelView.HudItems && IsInsideOpacityTrack(e.Location))
            {
                _draggingOpacity = true;
                Capture = true;
                UpdateOpacityFromMouseX(e.X);
                return;
            }

            var pressed = FindButton(e.Location);
            if (pressed != null)
            {
                // Buttons fire on release (OnMouseUp), never here.
                _clickGate.Press(pressed.Id, AdminRestartPolicy.IsGuardedAction(pressed.Id, !_settings.CloseToTray), activationClick);
                return;
            }
            _clickGate.Cancel();

            // Drag window from top header bar
            if (e.Y < HeaderH)
            {
                _draggingWindow = true;
                _dragStartMouse = Cursor.Position;
                _dragStartForm = Location;
                Capture = true;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && !_draggingWindow && !_resizingWindow && !_draggingScale && !_draggingOpacity)
            {
                var released = FindButton(e.Location);
                if (_clickGate.Release(released != null ? released.Id : null) != null)
                    FireButton(released);
            }
            if (_draggingWindow && e.Button == MouseButtons.Left)
            {
                _draggingWindow = false;
                Capture = false;
            }
            if (_resizingWindow && e.Button == MouseButtons.Left)
            {
                _resizingWindow = false;
                Capture = false;
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            }
            if (_draggingScale && e.Button == MouseButtons.Left)
            {
                _draggingScale = false;
                Capture = false;
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            }
            if (_draggingOpacity && e.Button == MouseButtons.Left)
            {
                _draggingOpacity = false;
                Capture = false;
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            // WinForms releases capture after OnMouseUp; losing it earlier means the press was taken away.
            if (!Capture) _clickGate.Cancel();
            if (!Capture && (_draggingWindow || _resizingWindow || _draggingScale || _draggingOpacity))
            {
                bool shouldSave = _resizingWindow || _draggingScale || _draggingOpacity;
                _draggingWindow = false;
                _resizingWindow = false;
                _draggingScale = false;
                _draggingOpacity = false;
                if (shouldSave)
                {
                    _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                }
            }
        }

        private bool IsInsideOpacityTrack(Point pt)
        {
            if (_opacityTrackScreenRect.Width <= 0) return false;
            if (pt.Y < HeaderH || pt.X < SidebarW) return false;
            return _opacityTrackScreenRect.Contains(pt);
        }

        private void UpdateOpacityFromMouseX(int mouseX)
        {
            if (_opacityTrackScreenRect.Width <= 0) return;
            double ratio = (double)(mouseX - _opacityTrackScreenRect.X) / _opacityTrackScreenRect.Width;
            if (ratio < 0.0) ratio = 0.0;
            if (ratio > 1.0) ratio = 1.0;

            int newOp = (int)Math.Round(ratio * 100.0);
            newOp = Math.Max(0, Math.Min(100, newOp));
            if (newOp != _settings.HudBgOpacityPercent)
            {
                _settings.HudBgOpacityPercent = newOp;
                if (_onSettingsChanged != null) _onSettingsChanged();
                Invalidate();
            }
        }

        private bool IsInsideScaleTrack(Point pt)
        {
            if (_scaleTrackScreenRect.Width <= 0) return false;
            if (pt.Y < HeaderH || pt.X < SidebarW) return false;
            return _scaleTrackScreenRect.Contains(pt);
        }

        private void UpdateScaleFromMouseX(int mouseX)
        {
            if (_scaleTrackScreenRect.Width <= 0) return;
            double ratio = (double)(mouseX - _scaleTrackScreenRect.X) / _scaleTrackScreenRect.Width;
            if (ratio < 0.0) ratio = 0.0;
            if (ratio > 1.0) ratio = 1.0;

            int stepIdx = (int)Math.Round(ratio * 26.0);
            int nextScale = 70 + stepIdx * 5;
            if (nextScale != _settings.HudScalePercent)
            {
                _settings.HudScalePercent = nextScale;
                if (_onSettingsChanged != null) _onSettingsChanged();
                Invalidate();
            }
        }

        private string FindButtonAt(Point pt)
        {
            for (int i = _buttons.Count - 1; i >= 0; i--)
            {
                var btn = _buttons[i];
                if (btn.IsContent && (pt.Y < HeaderH || pt.X < SidebarW))
                    continue;
                if (btn.Bounds.Contains(pt))
                    return btn.Id;
            }
            return null;
        }

        private string GetActiveRamCleanStatus()
        {
            if (string.IsNullOrEmpty(_ramCleanStatus)) return null;
            if (DateTime.UtcNow > _ramCleanMsgUntilUtc)
            {
                _ramCleanStatus = null;
                return null;
            }
            return _ramCleanStatus;
        }

        private void ResetAllStats()
        {
            _engine.ResetMinMax();
            Invalidate();
        }

        private void TriggerRamClean()
        {
            if (_ramCleaning) return;
            _ramCleaning = true;
            _ramCleanStatus = null;
            Invalidate();

            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                bool standbyOk;
                float freedMb;
                try { freedMb = RamCleaner.CleanRam(out standbyOk); }
                catch (Exception ex)
                {
                    AppSettings.LogError("RAM.Clean", ex);
                    freedMb = -1f;
                }
                string msg;
                if (freedMb >= 1024f)
                    msg = string.Format(UiText.Get("{0:0.0} GB boşaldı"), freedMb / 1024f);
                else if (freedMb >= 0.5f)
                    msg = string.Format(UiText.Get("{0:0} MB boşaldı"), freedMb);
                else
                    msg = freedMb < 0 ? UiText.Get("Ölçüm yok") : UiText.Get("Değişim yok");

                try
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke((Action)(() =>
                        {
                            if (IsDisposed) return;
                            _ramCleaning = false;
                            _ramCleanStatus = msg;
                            _ramCleanMsgUntilUtc = DateTime.UtcNow.AddSeconds(5);
                            Invalidate();
                        }));
                    }
                    else
                    {
                        _ramCleaning = false;
                    }
                }
                catch
                {
                    _ramCleaning = false;
                }
            });
        }

        private Rectangle StudioAnimationArea()
        {
            if (_view != PanelView.Dashboard || _settings.PanelUi != PanelUiStyle.VitalsStudio ||
                _resizingWindow || T.BgHeader.A != 255) return Rectangle.Empty;
            Rectangle area = _dashRenderer.StudioFanBounds;
            if (area.IsEmpty) return Rectangle.Empty;
            area.Offset(SidebarW + 1, 0);
            area.Inflate(2, 2);
            if (area.Top <= HeaderH || area.Bottom >= Height - 12 || area.Right >= Width - 12)
                return Rectangle.Empty;
            return area;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            // Coalesced input, layout and data invalidations need a full paint and fresh hit targets.
            Rectangle fans = StudioAnimationArea();
            if (!fans.IsEmpty && e.ClipRectangle == fans)
            {
                using (var bg = new SolidBrush(T.BgHeader)) g.FillRectangle(bg, fans);
                GraphicsState saved = g.Save();
                g.TranslateTransform(SidebarW + 1, 0);
                _dashRenderer.SetFanAngles(_cpuFanAngle, _gpuFanAngle);
                _dashRenderer.DrawStudioFans(g, T, _engine.Snapshot);
                g.Restore(saved);
                return;
            }

            _buttons.Clear();
            _scaleTrackScreenRect = Rectangle.Empty;
            _opacityTrackScreenRect = Rectangle.Empty;

            g.Clear(BgCanvas);

            DrawHeader(g);
            DrawSidebar(g);

            // Clipped scrollable main content area right of sidebar
            int cx = SidebarW + 1;
            int cw = Math.Max(200, Width - cx - 1);
            Rectangle viewport = new Rectangle(cx, HeaderH + 1, cw, Math.Max(100, Height - HeaderH - 2));

            GraphicsState state = g.Save();
            g.SetClip(viewport);

            if (_view == PanelView.Dashboard)
            {
                g.TranslateTransform(cx, 0);
                _dashRenderer.SetFanAngles(_cpuFanAngle, _gpuFanAngle);
                _dashRenderer.SetActionContext(TriggerRamClean, ResetAllStats, GetActiveRamCleanStatus(), _ramCleaning);
                _contentHeight = _dashRenderer.Render(
                    g,
                    _settings.PanelUi,
                    T,
                    _engine.Snapshot,
                    _settings,
                    cw,
                    HeaderH + 1 - _scrollY,
                    HasAvailableDrive(),
                    _hoveredButtonId,
                    (id, bounds, onClick) => _buttons.Add(new HitButton
                    {
                        Id = id,
                        Bounds = new Rectangle(bounds.X + cx, bounds.Y, bounds.Width, bounds.Height),
                        IsContent = true,
                        OnClick = onClick
                    }),
                    _onRestartAsAdmin,
                    viewport.Height);

                var lastSession = _sessionTracker != null ? _sessionTracker.LastCompleted : null;
                if (lastSession != null)
                {
                    int sessY = (HeaderH + 1 - _scrollY) + _contentHeight + 6;
                    int sessH = DrawGameSessionCard(g, cx, cw, sessY, lastSession);
                    _contentHeight += sessH + 14;
                }
            }
            else if (_view == PanelView.HudItems)
            {
                _contentHeight = DrawHudSettingsPage(g, cx, HeaderH + 1 - _scrollY, cw);
            }
            else if (_view == PanelView.Settings)
            {
                _contentHeight = DrawAppSettingsPage(g, cx, HeaderH + 1 - _scrollY, cw);
            }
            else
            {
                _contentHeight = DrawAboutPage(g, cx, HeaderH + 1 - _scrollY, cw);
            }

            g.Restore(state);
            int prevScroll = _scrollY;
            ClampScroll();
            if (_scrollY != prevScroll)
                BeginInvoke((Action)(() => { if (!IsDisposed) Invalidate(); }));

            if (_contentHeight > ViewportHeight)
                DrawScrollbar(g, viewport);

            // Subtle bottom-right resize handle grip
            DrawResizeCornerGrip(g);

            // Crisp rounded outer shell border
            SmoothingMode prevSm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath gp = PanelDashboardRenderer.MakeRoundPath(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), CornerRadius))
            using (Pen bp = new Pen(BorderCol, 1f))
                g.DrawPath(bp, gp);
            g.SmoothingMode = prevSm;
        }

        private void DrawResizeCornerGrip(Graphics g)
        {
            using (Pen p = new Pen(_resizingWindow ? Accent : TextMicro, 1.2f))
            {
                g.DrawLine(p, Width - 12, Height - 5, Width - 5, Height - 12);
                g.DrawLine(p, Width - 8, Height - 5, Width - 5, Height - 8);
            }
        }

        private void DrawScrollbar(Graphics g, Rectangle viewport)
        {
            int trackX = Width - 7;
            int trackY = viewport.Y + 8;
            int trackH = viewport.Height - 24;
            if (trackH < 24) return;

            PanelDashboardRenderer.FillRoundRect(g, new Rectangle(trackX, trackY, 4, trackH), 2f, T.ScrollTrack, Color.Transparent, 0f);
            int maxScroll = Math.Max(1, _contentHeight - viewport.Height);
            int thumbH = Math.Max(30, (int)((long)trackH * viewport.Height / _contentHeight));
            int thumbY = trackY + (int)((long)(trackH - thumbH) * _scrollY / maxScroll);
            PanelDashboardRenderer.FillRoundRect(g, new Rectangle(trackX, thumbY, 4, thumbH), 2f, T.ScrollThumb, Color.Transparent, 0f);
        }

        #region Header & Collapsible Sidebar

        private void DrawHeader(Graphics g)
        {
            using (SolidBrush bg = new SolidBrush(BgSidebar))
                g.FillRectangle(bg, 0, 0, Width, HeaderH);

            // Left: Uppercase Device Name
            string devName = (!string.IsNullOrEmpty(_engine.Snapshot.DeviceName)
                ? _engine.Snapshot.DeviceName
                : Environment.MachineName).ToUpperInvariant();
            using (SolidBrush db = new SolidBrush(TextMuted))
            using (StringFormat sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(devName, _fMicro, db, new Rectangle(18, 0, Width / 2 - 90, HeaderH), sf);

            int centerX = (Width - 130) / 2;
            VitalsBranding.DrawVLogo(g, new RectangleF(centerX, 0, 33, HeaderH));
            using (SolidBrush vb = new SolidBrush(TextPrimary))
            using (StringFormat sf = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString("VITALS PC", _fBrand, vb, new Rectangle(centerX + 39, 0, 100, HeaderH), sf);

            // Right: HUD Açık / Kapalı fixed-width rounded pill + Minimize (—) + Close (✕)
            bool hudOn = _settings.OverlayEnabled;
            Rectangle hudBtn = new Rectangle(Width - 190, 11, 104, 28);
            bool hudHover = _hoveredButtonId == "hud_toggle";
            Color hudBg = hudOn ? Color.FromArgb(36, Accent) : (hudHover ? BgHover : BgCard);
            Color hudBorder = hudOn ? Accent : BorderCol;
            Color hudTxt = hudOn ? TextPrimary : TextMuted;
            PanelDashboardRenderer.FillRoundRect(g, hudBtn, 8f, hudBg, hudBorder, 1f);

            SmoothingMode prevSm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (SolidBrush dot = new SolidBrush(hudOn ? T.StatusCool : TextMicro))
                g.FillEllipse(dot, hudBtn.X + 11, hudBtn.Y + 10, 7, 7);
            g.SmoothingMode = prevSm;

            using (SolidBrush tb = new SolidBrush(hudTxt))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
                g.DrawString(hudOn ? UiText.Get("HUD Açık") : UiText.Get("HUD Kapalı"), _fMicro, tb, new Rectangle(hudBtn.X + 24, hudBtn.Y, hudBtn.Width - 28, hudBtn.Height), sf);

            _buttons.Add(new HitButton
            {
                Id = "hud_toggle",
                Bounds = hudBtn,
                IsContent = false,
                OnClick = () => { if (_onToggleOverlay != null) _onToggleOverlay(); }
            });

            // Minimize to Taskbar button (rounded square with crisp vector bar)
            Rectangle minR = new Rectangle(Width - 76, 11, 28, 28);
            bool minHover = _hoveredButtonId == "minimize";
            PanelDashboardRenderer.FillRoundRect(g, minR, 7f, minHover ? BgHover : BgCard, minHover ? TextMuted : BorderCol, 1f);
            using (Pen mp = new Pen(minHover ? TextPrimary : TextMuted, 1.6f))
                g.DrawLine(mp, minR.X + 9, minR.Y + 15, minR.Right - 9, minR.Y + 15);
            _buttons.Add(new HitButton { Id = "minimize", Bounds = minR, IsContent = false, OnClick = () => { WindowState = FormWindowState.Minimized; } });

            // Close button (rounded square — minimizes to tray or exits according to CloseToTray setting)
            Rectangle closeR = new Rectangle(Width - 42, 11, 28, 28);
            bool closeHover = _hoveredButtonId == "close";
            PanelDashboardRenderer.FillRoundRect(g, closeR, 7f, closeHover ? Color.FromArgb(40, DangerRed) : BgCard, closeHover ? DangerRed : BorderCol, 1f);
            using (SolidBrush cb = new SolidBrush(closeHover ? DangerRed : TextMuted))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("✕", _fUiBold, cb, closeR, sf);
            _buttons.Add(new HitButton { Id = "close", Bounds = closeR, IsContent = false, OnClick = HandleCloseButton });

            using (Pen hp = new Pen(Hairline, 1f))
                g.DrawLine(hp, 1, HeaderH, Width - 2, HeaderH);
        }

        private void DrawSidebar(Graphics g)
        {
            int sw = SidebarW;
            using (SolidBrush sb = new SolidBrush(BgSidebar))
                g.FillRectangle(sb, 1, HeaderH + 1, sw - 1, Height - HeaderH - 2);
            using (Pen hp = new Pen(Hairline, 1f))
                g.DrawLine(hp, sw, HeaderH + 1, sw, Height - 2);

            // Hamburger collapse/expand button
            Rectangle hamR = new Rectangle(12, HeaderH + 14, 34, 32);
            bool hamHover = _hoveredButtonId == "nav_collapse";
            PanelDashboardRenderer.FillRoundRect(g, hamR, 8f, hamHover ? BgHover : BgCard, hamHover ? Accent : BorderCol, 1f);
            using (Pen p = new Pen(hamHover ? TextPrimary : TextMuted, 1.6f))
            {
                g.DrawLine(p, hamR.X + 10, hamR.Y + 11, hamR.Right - 10, hamR.Y + 11);
                g.DrawLine(p, hamR.X + 10, hamR.Y + 16, hamR.Right - 10, hamR.Y + 16);
                g.DrawLine(p, hamR.X + 10, hamR.Y + 21, hamR.Right - 10, hamR.Y + 21);
            }
            _buttons.Add(new HitButton
            {
                Id = "nav_collapse",
                Bounds = hamR,
                IsContent = false,
                OnClick = () => { _sidebarCollapsed = !_sidebarCollapsed; }
            });

            // 4 Sidebar Nav Items
            string[] labels = { UiText.Get("Ana Sayfa"), UiText.Get("HUD Ayarları"), UiText.Get("Uygulama Ayarları"), UiText.Get("Hakkında") };
            PanelView[] views = { PanelView.Dashboard, PanelView.HudItems, PanelView.Settings, PanelView.About };
            int navY = HeaderH + 62;

            for (int i = 0; i < 4; i++)
            {
                PanelView v = views[i];
                string id = "nav_" + i;
                Rectangle nr = new Rectangle(12, navY + i * 44, sw - 24, 36);
                bool active = (_view == v);
                bool hover = (_hoveredButtonId == id);

                if (active)
                {
                    PanelDashboardRenderer.FillRoundRect(g, nr, 8f, Color.FromArgb(28, Accent), Color.FromArgb(170, Accent), 1f);
                }
                else if (hover)
                {
                    PanelDashboardRenderer.FillRoundRect(g, nr, 8f, BgHover, Hairline, 1f);
                }

                Color icCol = active ? Accent : (hover ? TextPrimary : TextMuted);
                int icX = _sidebarCollapsed ? (nr.X + (nr.Width - 16) / 2) : (nr.X + 12);
                DrawNavIcon(g, i, new Rectangle(icX, nr.Y + 10, 16, 16), icCol);

                if (!_sidebarCollapsed)
                {
                    using (SolidBrush tb = new SolidBrush(active ? TextPrimary : (hover ? TextPrimary : TextMuted)))
                    using (StringFormat sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString(labels[i], _fNav, tb, new Rectangle(nr.X + 36, nr.Y, nr.Width - 40, nr.Height), sf);
                }
                if (v == PanelView.About && _updater.HasUpdate)
                {
                    SmoothingMode smPrev = g.SmoothingMode;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    int dotX = _sidebarCollapsed ? (nr.Right - 10) : (nr.Right - 16);
                    using (SolidBrush ub = new SolidBrush(Accent))
                        g.FillEllipse(ub, dotX, nr.Y + 14, 7, 7);
                    g.SmoothingMode = smPrev;
                }

                _buttons.Add(new HitButton { Id = id, Bounds = nr, IsContent = false, OnClick = () => SwitchView(v) });
            }

            // Bottom status footer inside sidebar ("100MS · RAPL   BETA")
            int footY = Height - 38;
            using (Pen hp = new Pen(Hairline, 1f))
                g.DrawLine(hp, 12, footY, sw - 12, footY);

            if (!_sidebarCollapsed)
            {
                string mode = _engine.Snapshot.CpuPowerEstimated ? UiText.Get("TAHMİN") : (_engine.Snapshot.CpuPowerFromPawnIo ? "RAPL" : UiText.Get("CANLI"));
                using (SolidBrush mb = new SolidBrush(TextMuted))
                    g.DrawString(string.Format("{0} ms · {1}", _settings.PollIntervalMs, mode), _fTiny, mb, 14, footY + 11);

                Rectangle betaPill = new Rectangle(sw - 60, footY + 8, 48, 20);
                PanelDashboardRenderer.FillRoundRect(g, betaPill, 5f, Color.FromArgb(26, Accent), Color.FromArgb(140, Accent), 1f);
                using (SolidBrush vb = new SolidBrush(Accent))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("BETA", _fTiny, vb, betaPill, sf);
            }
            else
            {
                using (SolidBrush vb = new SolidBrush(Accent))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center })
                    g.DrawString("BETA", _fTiny, vb, new Rectangle(4, footY + 11, sw - 8, 16), sf);
            }
        }

        private static void DrawNavIcon(Graphics g, int idx, Rectangle r, Color col)
        {
            SmoothingMode prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen p = new Pen(col, 1.5f))
            {
                switch (idx)
                {
                    case 0: // Home
                        g.DrawLines(p, new[] {
                            new Point(r.X + 2, r.Y + 8),
                            new Point(r.X + 8, r.Y + 2),
                            new Point(r.X + 14, r.Y + 8)
                        });
                        g.DrawRectangle(p, r.X + 4, r.Y + 8, 8, 6);
                        break;
                    case 1: // HUD Grid
                        g.DrawRectangle(p, r.X + 2, r.Y + 2, 12, 12);
                        g.DrawLine(p, r.X + 6, r.Y + 2, r.X + 6, r.Y + 14);
                        break;
                    case 2: // Gear / Settings
                        g.DrawEllipse(p, r.X + 5, r.Y + 5, 6, 6);
                        g.DrawEllipse(p, r.X + 2, r.Y + 2, 12, 12);
                        break;
                    default: // Info circle
                        g.DrawEllipse(p, r.X + 2, r.Y + 2, 12, 12);
                        g.DrawLine(p, r.X + 8, r.Y + 7, r.X + 8, r.Y + 11);
                        using (SolidBrush b = new SolidBrush(col))
                            g.FillEllipse(b, r.X + 7, r.Y + 4, 2, 2);
                        break;
                }
            }
            g.SmoothingMode = prev;
        }

        #endregion

        #region Page 1: HUD Ayarları

        private int DrawHudSettingsPage(Graphics g, int startX, int startY, int areaW)
        {
            int pad = 16;
            int x = startX + pad;
            int fullW = areaW - pad * 2 - 6;
            int y = startY + 14;

            // CARD 1: HUD GENEL, ÖZEL PROFİLLER, KONUM & BOYUT
            int iw = fullW - 32;
            // Measure how many rows saved custom profiles need
            int profRows = 1;
            if (_hudProfiles != null && _hudProfiles.Count > 0)
            {
                int simX = 0;
                for (int pi = 0; pi < _hudProfiles.Count; pi++)
                {
                    int pw = Math.Max(72, Math.Min(172, (int)Math.Ceiling(g.MeasureString(_hudProfiles[pi].Name, _fMicro, 160, _typographic).Width) + 22));
                    if (simX > 0 && simX + pw > iw)
                    {
                        profRows++;
                        simX = 0;
                    }
                    simX += pw + 8;
                }
            }
            int profSectionH = 26 + profRows * 32 + 6;
            bool stackPosition = iw < 580;
            int c1H = 356 + profSectionH + (stackPosition ? 52 : 0);
            Rectangle c1 = new Rectangle(x, y, fullW, c1H);
            PanelDashboardRenderer.FillRoundRect(g, c1, 12f, BgCard, BorderCol, 1f);

            int ix = c1.X + 16;
            int iy = c1.Y + 14;

            DrawSectionLabel(g, UiText.Get("Hazır modlar"), ix, iy);
            iy += 18;
            DrawChoiceRow(g, ix, iw, iy, new[] { UiText.Get("SADECE FPS"), UiText.Get("DETAYLI FPS"), UiText.Get("OYUN (TEMEL)"), UiText.Get("HEPSİ") }, DetectActivePreset(), idx =>
            {
                _settings.ApplyHudPreset(idx);
                _settings.ActiveHudProfile = "";
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });
            iy += 36;

            // CUSTOM HUD PROFILES SECTION
            DrawSectionLabel(g, UiText.Get("Özel HUD profillerim"), ix, iy + 2);
            Rectangle saveProfR = new Rectangle(ix + iw - 126, iy - 3, 126, 23);
            bool saveProfHov = _hoveredButtonId == "hud_prof_save";
            PanelDashboardRenderer.FillRoundRect(g, saveProfR, 6f, saveProfHov ? Color.FromArgb(46, Accent) : Color.FromArgb(26, Accent), Accent, 1f);
            using (SolidBrush spb = new SolidBrush(Accent))
            using (StringFormat sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(UiText.Get("+ PROFİL KAYDET"), _fTiny, spb, saveProfR, sfC);
            _buttons.Add(new HitButton
            {
                Id = "hud_prof_save",
                Bounds = saveProfR,
                IsContent = true,
                OnClick = () => PromptAndSaveHudProfile()
            });

            // Dedicated SİL button right next to + PROFİL KAYDET (only shown when an active saved profile is selected)
            HudProfile activeProf = null;
            if (_hudProfiles != null && !string.IsNullOrEmpty(_settings.ActiveHudProfile))
            {
                for (int pi = 0; pi < _hudProfiles.Count; pi++)
                {
                    if (string.Equals(_hudProfiles[pi].Name, _settings.ActiveHudProfile, StringComparison.OrdinalIgnoreCase))
                    {
                        activeProf = _hudProfiles[pi];
                        break;
                    }
                }
            }
            if (activeProf != null)
            {
                Rectangle delProfR = new Rectangle(saveProfR.X - 78, iy - 3, 70, 23);
                bool delProfHov = _hoveredButtonId == "hud_prof_del_active";
                PanelDashboardRenderer.FillRoundRect(g, delProfR, 6f, delProfHov ? Color.FromArgb(42, DangerRed) : Color.FromArgb(18, DangerRed), DangerRed, 1f);
                using (SolidBrush dpb = new SolidBrush(DangerRed))
                using (StringFormat sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(UiText.Get("SİL"), _fTiny, dpb, delProfR, sfC);
                string delTargetName = activeProf.Name;
                _buttons.Add(new HitButton
                {
                    Id = "hud_prof_del_active",
                    Bounds = delProfR,
                    IsContent = true,
                    OnClick = () => ConfirmAndDeleteHudProfile(delTargetName)
                });
            }
            iy += 26;

            if (_hudProfiles == null || _hudProfiles.Count == 0)
            {
                Rectangle emptyR = new Rectangle(ix, iy, iw, 26);
                PanelDashboardRenderer.FillRoundRect(g, emptyR, 7f, BgSub, Hairline, 1f);
                using (SolidBrush eb = new SolidBrush(TextMicro))
                using (StringFormat sfL = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(UiText.Get("İlk profiliniz için + PROFİL KAYDET düğmesine tıklayın."), _fTiny, eb, new Rectangle(emptyR.X + 10, emptyR.Y, emptyR.Width - 20, emptyR.Height), sfL);
                iy += 32 + 6;
            }
            else
            {
                int px = ix;
                int py = iy;
                for (int pi = 0; pi < _hudProfiles.Count; pi++)
                {
                    HudProfile prof = _hudProfiles[pi];
                    int pw = Math.Max(72, Math.Min(172, (int)Math.Ceiling(g.MeasureString(prof.Name, _fMicro, 160, _typographic).Width) + 22));
                    if (px > ix && px + pw > ix + iw)
                    {
                        px = ix;
                        py += 32;
                    }
                    Rectangle pillR = new Rectangle(px, py, pw, 26);

                    bool isAct = string.Equals(_settings.ActiveHudProfile, prof.Name, StringComparison.OrdinalIgnoreCase);
                    string applyId = "hud_prof_apply_" + pi;
                    bool hovApply = _hoveredButtonId == applyId;

                    Color pBg = isAct ? Color.FromArgb(30, Accent) : (hovApply ? BgHover : BgSub);
                    Color pBdr = isAct ? Accent : (hovApply ? TextMuted : BorderCol);
                    PanelDashboardRenderer.FillRoundRect(g, pillR, 7f, pBg, pBdr, 1f);

                    using (SolidBrush nb = new SolidBrush(isAct ? Accent : TextPrimary))
                    using (StringFormat sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString(prof.Name, _fMicro, nb, new Rectangle(pillR.X + 8, pillR.Y, Math.Max(20, pillR.Width - 16), pillR.Height), sfC);

                    HudProfile captured = prof;
                    _buttons.Add(new HitButton
                    {
                        Id = applyId,
                        Bounds = pillR,
                        IsContent = true,
                        OnClick = () =>
                        {
                            if (_getHudMoveMode != null && _getHudMoveMode() && _toggleHudMoveMode != null)
                                _toggleHudMoveMode();
                            captured.ApplyTo(_settings);
                            _settings.Save();
                            if (_onSettingsChanged != null) _onSettingsChanged();
                        }
                    });
                    px += pw + 8;
                }
                iy = py + 32 + 6;
            }

            // Layout + Corner side-by-side on wide canvas
            int leftW = stackPosition ? iw : (int)(iw * 0.26f);
            int rightX = stackPosition ? ix : ix + leftW + 12;
            int rightW = stackPosition ? iw : iw - leftW - 12;
            DrawSectionLabel(g, UiText.Get("HUD görünümü"), ix, iy);
            DrawSectionLabel(g, UiText.Get("HUD konumu"), rightX, iy + (stackPosition ? 52 : 0));
            iy += 18;
            DrawChoiceRow(g, ix, leftW, iy, new[] { UiText.Get("KUTU"), UiText.Get("ŞERİT") }, (int)_settings.HudLayout, idx =>
            {
                _settings.HudLayout = (OverlayLayout)idx;
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });
            if (stackPosition) iy += 52;
            OverlayCorner[] allCorners = { OverlayCorner.TopLeft, OverlayCorner.TopCenter, OverlayCorner.TopRight, OverlayCorner.BottomLeft, OverlayCorner.BottomRight };
            int cIdx = Array.IndexOf(allCorners, _settings.HudCorner);
            string[] corners = UiText.English && rightW < 525
                ? new[] { "Top left", "Top center", "Top right", "Bottom left", "Bottom right" }
                : new[] { UiText.Get("SOL ÜST"), UiText.Get("ÜST ORTA"), UiText.Get("SAĞ ÜST"), UiText.Get("SOL ALT"), UiText.Get("SAĞ ALT") };
            DrawChoiceRow(g, rightX, rightW, iy, corners, cIdx, idx =>
            {
                if (_getHudMoveMode != null && _getHudMoveMode() && _toggleHudMoveMode != null)
                    _toggleHudMoveMode();
                _settings.HudCorner = allCorners[idx];
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });
            iy += 34;

            // Free-drag HUD positioning bar
            bool movingNow = _getHudMoveMode != null && _getHudMoveMode();
            bool isCustomPos = _settings.HudCorner == OverlayCorner.Custom && _settings.HudCustomX != int.MinValue;
            Rectangle moveBtnR = new Rectangle(ix, iy, iw, 28);
            bool moveHov = _hoveredButtonId == "hud_free_move";
            Color mvBg = movingNow ? Accent : (isCustomPos ? Color.FromArgb(24, Accent) : (moveHov ? BgHover : BgSub));
            Color mvBdr = (movingNow || isCustomPos) ? Accent : (moveHov ? TextMuted : BorderCol);
            Color mvFg = movingNow ? AccentFg : (isCustomPos ? Accent : TextPrimary);
            PanelDashboardRenderer.FillRoundRect(g, moveBtnR, 7f, mvBg, mvBdr, 1f);
            string moveText = movingNow
                ? UiText.Get("✓ KONUMU KİLİTLE  (HUD'u fareyle sürükle · Sağ tık / Esc ile kilitle)")
                : (isCustomPos
                    ? string.Format(UiText.Get("✥ SERBEST KONUM AKTİF (X:{0}, Y:{1}) — Yeniden taşımak için tıkla"), _settings.HudCustomX, _settings.HudCustomY)
                    : UiText.Get("✥ SERBEST KONUM (HUD'u fareyle ekranda istediğin yere sürükle)"));
            using (SolidBrush mvb = new SolidBrush(mvFg))
            using (StringFormat sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(moveText, _fMicro, mvb, new Rectangle(moveBtnR.X + 8, moveBtnR.Y, moveBtnR.Width - 16, moveBtnR.Height), sfC);
            _buttons.Add(new HitButton
            {
                Id = "hud_free_move",
                Bounds = moveBtnR,
                IsContent = true,
                OnClick = () => { if (_toggleHudMoveMode != null) _toggleHudMoveMode(); }
            });
            iy += 38;

            // Granular HUD Scale (70..200%)
            DrawSectionLabel(g, UiText.Get("HUD boyutu (%70 – %200)"), ix, iy);
            using (SolidBrush sb = new SolidBrush(Accent))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(UiText.Percent(_settings.HudScalePercent), _fVal, sb, new Rectangle(ix + iw - 60, iy - 2, 60, 16), sf);
            iy += 19;
            DrawHudScaleStepperAndBar(g, ix, iw, iy);
            iy += 32;
            int[] quickScales = { 75, 90, 100, 125, 150, 175, 200 };
            int qIdx = Array.IndexOf(quickScales, _settings.HudScalePercent);
            DrawChoiceRow(g, ix, iw, iy, new[] { UiText.Percent(75), UiText.Percent(90), UiText.Percent(100), UiText.Percent(125), UiText.Percent(150), UiText.Percent(175), UiText.Percent(200) }, qIdx, idx =>
            {
                _settings.HudScalePercent = quickScales[idx];
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });
            iy += 36;

            // HUD Background Opacity (0..100%)
            DrawSectionLabel(g, UiText.Get("ARKA PLAN OPAKLIĞI"), ix, iy);
            using (SolidBrush sb = new SolidBrush(Accent))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(UiText.Percent(_settings.HudBgOpacityPercent), _fVal, sb, new Rectangle(ix + iw - 60, iy - 2, 60, 16), sf);
            iy += 19;
            DrawHudOpacityStepperAndBar(g, ix, iw, iy);
            iy += 32;
            int[] quickOpacities = { 0, 25, 50, 75, 100 };
            int oIdx = Array.IndexOf(quickOpacities, _settings.HudBgOpacityPercent);
            DrawChoiceRow(g, ix, iw, iy, new[] { UiText.Percent(0), UiText.Percent(25), UiText.Percent(50), UiText.Percent(75), UiText.Percent(100) }, oIdx, idx =>
            {
                _settings.HudBgOpacityPercent = quickOpacities[idx];
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });

            y += c1H + 14;

            // CARD 2: HUD ÖĞELERİ & BAĞIMSIZ SIRALAMA (9 Grouped Banded Sections — zero eye-drift!)
            int c2StartY = y;
            // Each section: top gray header band (30) + top pad (8) + rows*(32) + bottom pad (8) + gap between sections (10)
            // Rows: Perf(2), Gpu(4), GpuFan(1), Cpu(3), CpuFan(1), Vram(1), Ram(1), Pch(1), Device(1) = 15 rows total
            int c2H = 44 + 9 * (30 + 14 + 10) + 15 * 32 + 10;
            Rectangle c2 = new Rectangle(x, y, fullW, c2H);
            PanelDashboardRenderer.FillRoundRect(g, c2, 12f, BgCard, BorderCol, 1f);

            iy = c2.Y + 14;
            DrawSectionLabel(g, UiText.Get("HUD öğeleri ve sıralama"), ix, iy);

            Rectangle resetR = new Rectangle(c2.Right - 144, iy - 4, 128, 24);
            bool resetHov = _hoveredButtonId == "hud_order_reset";
            PanelDashboardRenderer.FillRoundRect(g, resetR, 6f, resetHov ? BgHover : BgSub, resetHov ? Accent : BorderCol, 1f);
            using (SolidBrush rb = new SolidBrush(resetHov ? Accent : TextMuted))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(UiText.Get("SIRAYI SIFIRLA"), _fTiny, rb, resetR, sf);
            _buttons.Add(new HitButton
            {
                Id = "hud_order_reset",
                Bounds = resetR,
                IsContent = true,
                OnClick = () => { _settings.ResetHudOrder(); _settings.Save(); if (_onSettingsChanged != null) _onSettingsChanged(); }
            });
            iy += 30;

            int innerPad = 10;
            int secColW = (iw - innerPad * 2 - 10) / 2;
            int secCol1X = ix + innerPad;
            int secCol2X = secCol1X + secColW + 10;
            int secFullW = iw - innerPad * 2;
            _settings.NormalizeHudOrder();
            int count = _settings.HudOrder.Count;

            for (int i = 0; i < count; i++)
            {
                HudSection sec = _settings.HudOrder[i];
                int rowCount = (sec == HudSection.Gpu || sec == HudSection.Cpu) ? 3 : ((sec == HudSection.Perf || sec == HudSection.Vram) ? 2 : 1);
                string secTitle = GetHudSectionTitle(sec);
                int boxH = 30 + 8 + rowCount * 32 + 6;
                Rectangle secBox = new Rectangle(ix, iy, iw, boxH);
                DrawReorderableSectionGroup(g, secBox, sec, i, count, secTitle);

                int ty = secBox.Y + 38;
                switch (sec)
                {
                    case HudSection.Perf:
                        DrawHudTile(g, "hud_fps", new Rectangle(secCol1X, ty, secColW, 28), "FPS", _settings.ShowFps,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowFps = !_settings.ShowFps; }));
                        DrawHudTile(g, "hud_1p", new Rectangle(secCol2X, ty, secColW, 28), UiText.Get("%1 FPS"), _settings.ShowFps1Percent,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowFps1Percent = !_settings.ShowFps1Percent; }));
                        ty += 32;
                        DrawHudTile(g, "hud_ftg", new Rectangle(secCol1X, ty, secColW, 28), UiText.Get("KARE GRAFİĞİ"), _settings.ShowFrametimeGraph,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowFrametimeGraph = !_settings.ShowFrametimeGraph; }));
                        DrawHudTile(g, "hud_ftm", new Rectangle(secCol2X, ty, secColW, 28), UiText.Get("KARE SÜRESİ (ms)"), _settings.ShowFrametimeMs,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowFrametimeMs = !_settings.ShowFrametimeMs; }));
                        break;

                    case HudSection.Gpu:
                        DrawHudTile(g, "hud_gtemp", new Rectangle(secCol1X, ty, secColW, 28), UiText.Get("SICAKLIK (°C)"), _settings.ShowGpuTemp,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowGpuTemp = !_settings.ShowGpuTemp; }));
                        DrawHudTile(g, "hud_gload", new Rectangle(secCol2X, ty, secColW, 28), UiText.Get("KULLANIM (%)"), _settings.ShowGpuLoad,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowGpuLoad = !_settings.ShowGpuLoad; }));
                        ty += 32;
                        DrawHudTile(g, "hud_gclk", new Rectangle(secCol1X, ty, secColW, 28), UiText.Get("FREKANS (MHz)"), _settings.ShowGpuClock,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowGpuClock = !_settings.ShowGpuClock; }));
                        DrawHudTile(g, "hud_gwatt", new Rectangle(secCol2X, ty, secColW, 28), UiText.Get("GÜÇ (W)"), _settings.ShowGpuWatt,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowGpuWatt = !_settings.ShowGpuWatt; }));
                        ty += 32;
                        DrawHudTile(g, "hud_ghotspot", new Rectangle(secCol1X, ty, secColW, 28), UiText.Get("HOT SPOT (°C)"), _settings.ShowGpuHotSpot,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowGpuHotSpot = !_settings.ShowGpuHotSpot; }));
                        DrawHudTile(g, "hud_gname", new Rectangle(secCol2X, ty, secColW, 28), UiText.Get("GPU ADI"), _settings.ShowGpuName,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowGpuName = !_settings.ShowGpuName; }));
                        break;

                    case HudSection.GpuFan:
                        DrawHudTile(g, "hud_gfan", new Rectangle(secCol1X, ty, secFullW, 28), "GPU FAN (RPM / %)", _settings.ShowGpuFan,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowGpuFan = !_settings.ShowGpuFan; }));
                        break;

                    case HudSection.Cpu:
                        DrawHudTile(g, "hud_ctemp", new Rectangle(secCol1X, ty, secColW, 28), UiText.Get("SICAKLIK (°C)"), _settings.ShowCpuTemp,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowCpuTemp = !_settings.ShowCpuTemp; }));
                        DrawHudTile(g, "hud_cload", new Rectangle(secCol2X, ty, secColW, 28), UiText.Get("KULLANIM (%)"), _settings.ShowCpuLoad,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowCpuLoad = !_settings.ShowCpuLoad; }));
                        ty += 32;
                        DrawHudTile(g, "hud_cclk", new Rectangle(secCol1X, ty, secColW, 28), UiText.Get("FREKANS (MHz)"), _settings.ShowCpuClock,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowCpuClock = !_settings.ShowCpuClock; }));
                        DrawHudTile(g, "hud_cwatt", new Rectangle(secCol2X, ty, secColW, 28), UiText.Get("GÜÇ (W)"), _settings.ShowCpuWatt,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowCpuWatt = !_settings.ShowCpuWatt; }));
                        ty += 32;
                        DrawHudTile(g, "hud_cname", new Rectangle(secCol1X, ty, secFullW, 28), UiText.Get("CPU ADI"), _settings.ShowCpuName,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowCpuName = !_settings.ShowCpuName; }));
                        break;

                    case HudSection.CpuFan:
                        DrawHudTile(g, "hud_cfan", new Rectangle(secCol1X, ty, secFullW, 28), "CPU FAN (RPM)", _settings.ShowCpuFan,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowCpuFan = !_settings.ShowCpuFan; }));
                        break;

                    case HudSection.Vram:
                        DrawHudTile(g, "hud_vram", new Rectangle(secCol1X, ty, secColW, 28), "VRAM (GB)", _settings.ShowVram,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowVram = !_settings.ShowVram; }));
                        DrawHudTile(g, "hud_vramclk", new Rectangle(secCol2X, ty, secColW, 28), UiText.Get("VRAM MHz"), _settings.ShowVramClock,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowVramClock = !_settings.ShowVramClock; }));
                        ty += 32;
                        DrawHudTile(g, "hud_gvramt", new Rectangle(secCol1X, ty, secFullW, 28), UiText.Get("VRAM SICAKLIĞI"), _settings.ShowGpuVramTemp,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowGpuVramTemp = !_settings.ShowGpuVramTemp; }));
                        break;

                    case HudSection.Ram:
                        DrawHudTile(g, "hud_ram", new Rectangle(secCol1X, ty, secColW, 28), "RAM (GB)", _settings.ShowRam,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowRam = !_settings.ShowRam; }));
                        DrawHudTile(g, "hud_ramtemp", new Rectangle(secCol2X, ty, secColW, 28), UiText.Get("RAM SICAKLIĞI (°C)"), _settings.ShowRamTemp,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowRamTemp = !_settings.ShowRamTemp; }));
                        break;

                    case HudSection.Pch:
                        DrawHudTile(g, "hud_pch", new Rectangle(secCol1X, ty, secFullW, 28), UiText.Get("PCH SICAKLIĞI (°C)"), _settings.ShowPchTemp,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowPchTemp = !_settings.ShowPchTemp; }));
                        break;

                    case HudSection.Device:
                        DrawHudTile(g, "hud_devname", new Rectangle(secCol1X, ty, secFullW, 28), UiText.Get("CİHAZ ADI"), _settings.ShowDeviceName,
                            () => ToggleHudSectionMetric(sec, () => { _settings.ShowDeviceName = !_settings.ShowDeviceName; }));
                        break;
                }

                iy += boxH + 10;
            }

            y = c2StartY + c2H + 18;
            return y - startY;
        }

        #endregion

        #region Page 2: Uygulama Ayarları

        private int DrawAppSettingsPage(Graphics g, int startX, int startY, int areaW)
        {
            int pad = 16;
            int x = startX + pad;
            int fullW = areaW - pad * 2 - 6;
            int y = startY + 14;
            int gap = 14;

            Rectangle languageRow = new Rectangle(x, y, fullW, 54);
            PanelDashboardRenderer.FillRoundRect(g, languageRow, 12f, BgCard, BorderCol, 1f);
            DrawSectionLabel(g, UiText.Get("Dil"), x + 16, y + 20);
            DrawChoiceRow(g, languageRow.Right - 224, 208, y + 14,
                new[] { "Türkçe", "English" }, _settings.English ? 1 : 0, index =>
            {
                if (_settings.English == (index == 1)) return;
                _settings.English = index == 1;
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
                Invalidate();
            });
            y += languageRow.Height + gap;

            // CARD 1: RENK TEMASI (10 TEMA)
            int tileColumns = Math.Max(2, Math.Min(5, (fullW - 32) / 144));
            int tileRows = (10 + tileColumns - 1) / tileColumns;
            int c1H = 46 + tileRows * 36;
            Rectangle c1 = new Rectangle(x, y, fullW, c1H);
            PanelDashboardRenderer.FillRoundRect(g, c1, 12f, BgCard, BorderCol, 1f);
            int ix = c1.X + 16;
            int iw = c1.Width - 32;
            int iy = c1.Y + 14;
            DrawSectionLabel(g, UiText.Get("Renk teması (10 tema)"), ix, iy);
            iy += 22;
            int tGap = 6;
            int tColW = (iw + tGap) / tileColumns - tGap;
            for (int r = 0; r < tileRows; r++)
            {
                for (int c = 0; c < tileColumns; c++)
                {
                    int idx = r * tileColumns + c;
                    if (idx >= 10) break;
                    int bx = ix + c * (tColW + tGap);
                    int bw = c == tileColumns - 1 ? ix + iw - bx : tColW;
                    DrawThemeSwatchTile(g, new Rectangle(bx, iy + r * 36, bw, 30), VitalsThemes.All[idx]);
                }
            }
            y += c1H + gap;

            // CARD 2: TEPSİ İKONU GÖRÜNÜMÜ (6 ÖZGÜN STİL — CANLI ÖNİZLEME)
            int trayCols = tileColumns >= 3 ? 3 : 2;
            int trayRows = (VitalsThemes.TrayStyleNames.Length + trayCols - 1) / trayCols;
            int trayColW = (iw + tGap) / trayCols - tGap;
            int c2H = 48 + trayRows * 40;
            Rectangle c2 = new Rectangle(x, y, fullW, c2H);
            PanelDashboardRenderer.FillRoundRect(g, c2, 12f, BgCard, BorderCol, 1f);
            iy = c2.Y + 14;
            DrawSectionLabel(g, UiText.Get("Tepsi simgesi (6 stil)"), ix, iy);
            iy += 22;
            for (int r = 0; r < trayRows; r++)
            {
                for (int c = 0; c < trayCols; c++)
                {
                    int idx = r * trayCols + c;
                    if (idx >= VitalsThemes.TrayStyleNames.Length) break;
                    int bx = ix + c * (trayColW + tGap);
                    int bw = c == trayCols - 1 ? ix + iw - bx : trayColW;
                    DrawTrayStyleTile(g, new Rectangle(bx, iy + r * 40, bw, 34), (TrayIconStyle)idx);
                }
            }
            y += c2H + gap;

            // CARD 3: TEPSİ SENSÖRLERİ & GÖREV ÇUBUĞU GÖMME (wraps 5 tiles to 3+2 on narrow widths)
            bool wrapTrayTiles = iw < 430;
            int c3H = (_settings.TaskbarWidgetEnabled ? 132 : 104) + (wrapTrayTiles ? 33 : 0);
            Rectangle c3 = new Rectangle(x, y, fullW, c3H);
            PanelDashboardRenderer.FillRoundRect(g, c3, 12f, BgCard, BorderCol, 1f);
            iy = c3.Y + 14;
            DrawSectionLabel(g, UiText.Get("Tepsi sensörleri ve görev çubuğu"), ix, iy);
            iy += 20;
            if (!wrapTrayTiles)
            {
                int sColW = (iw - tGap * 4) / 5;
                DrawTraySensorTile(g, "tray_high", new Rectangle(ix, iy, sColW, 27), UiText.Get("En yüksek"), Accent, _settings.TrayShowHighest, () =>
                {
                    _settings.TrayShowHighest = !_settings.TrayShowHighest;
                    _settings.EnsureAtLeastOneTrayIcon(); _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                });
                DrawTraySensorTile(g, "tray_cpu", new Rectangle(ix + (sColW + tGap), iy, sColW, 27), "CPU °C", DotCpu, _settings.TrayShowCpu, () =>
                {
                    _settings.TrayShowCpu = !_settings.TrayShowCpu;
                    _settings.EnsureAtLeastOneTrayIcon(); _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                });
                DrawTraySensorTile(g, "tray_gpu", new Rectangle(ix + (sColW + tGap) * 2, iy, sColW, 27), "GPU °C", DotGpu, _settings.TrayShowGpu, () =>
                {
                    _settings.TrayShowGpu = !_settings.TrayShowGpu;
                    _settings.EnsureAtLeastOneTrayIcon(); _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                });
                DrawTraySensorTile(g, "tray_ram", new Rectangle(ix + (sColW + tGap) * 3, iy, sColW, 27), "RAM %", DotRam, _settings.TrayShowRam, () =>
                {
                    _settings.TrayShowRam = !_settings.TrayShowRam;
                    _settings.EnsureAtLeastOneTrayIcon(); _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                });
                int fpsX = ix + (sColW + tGap) * 4;
                DrawTraySensorTile(g, "tray_fps", new Rectangle(fpsX, iy, ix + iw - fpsX, 27), "FPS", DotFps, _settings.TrayShowFps, () =>
                {
                    _settings.TrayShowFps = !_settings.TrayShowFps;
                    _settings.EnsureAtLeastOneTrayIcon(); _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                });
                iy += 35;
            }
            else
            {
                int w3 = (iw - tGap * 2) / 3;
                DrawTraySensorTile(g, "tray_high", new Rectangle(ix, iy, w3, 27), UiText.Get("En yüksek"), Accent, _settings.TrayShowHighest, () =>
                {
                    _settings.TrayShowHighest = !_settings.TrayShowHighest;
                    _settings.EnsureAtLeastOneTrayIcon(); _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                });
                DrawTraySensorTile(g, "tray_cpu", new Rectangle(ix + w3 + tGap, iy, w3, 27), "CPU °C", DotCpu, _settings.TrayShowCpu, () =>
                {
                    _settings.TrayShowCpu = !_settings.TrayShowCpu;
                    _settings.EnsureAtLeastOneTrayIcon(); _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                });
                int g3X = ix + (w3 + tGap) * 2;
                DrawTraySensorTile(g, "tray_gpu", new Rectangle(g3X, iy, ix + iw - g3X, 27), "GPU °C", DotGpu, _settings.TrayShowGpu, () =>
                {
                    _settings.TrayShowGpu = !_settings.TrayShowGpu;
                    _settings.EnsureAtLeastOneTrayIcon(); _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                });
                iy += 33;
                int w2 = (iw - tGap) / 2;
                DrawTraySensorTile(g, "tray_ram", new Rectangle(ix, iy, w2, 27), "RAM %", DotRam, _settings.TrayShowRam, () =>
                {
                    _settings.TrayShowRam = !_settings.TrayShowRam;
                    _settings.EnsureAtLeastOneTrayIcon(); _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                });
                int f2X = ix + w2 + tGap;
                DrawTraySensorTile(g, "tray_fps", new Rectangle(f2X, iy, ix + iw - f2X, 27), "FPS", DotFps, _settings.TrayShowFps, () =>
                {
                    _settings.TrayShowFps = !_settings.TrayShowFps;
                    _settings.EnsureAtLeastOneTrayIcon(); _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                });
                iy += 35;
            }
            DrawToggleRow(g, "set_tb_embed", ix, iw, UiText.Get("Tepsi verilerini görev çubuğunda göster"), _settings.TaskbarWidgetEnabled, iy, () =>
            {
                _settings.TaskbarWidgetEnabled = !_settings.TaskbarWidgetEnabled;
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });
            if (_settings.TaskbarWidgetEnabled)
            {
                iy += 30;
                Rectangle resetTb = new Rectangle(ix, iy, iw, 24);
                bool hTb = _hoveredButtonId == "reset_tb_pos";
                PanelDashboardRenderer.FillRoundRect(g, resetTb, 7f, hTb ? BgHover : BgSub, hTb ? Accent : BorderCol, 1f);
                using (SolidBrush tb = new SolidBrush(hTb ? TextPrimary : TextMuted))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
                    g.DrawString(UiText.Get("Görev çubuğu konumunu sıfırla (sürüklenebilir)"), _fMicro, tb, resetTb, sf);
                _buttons.Add(new HitButton
                {
                    Id = "reset_tb_pos",
                    Bounds = resetTb,
                    IsContent = true,
                    OnClick = () => { _settings.TaskbarWidgetOffsetX = -1; _settings.Save(); if (_onSettingsChanged != null) _onSettingsChanged(); }
                });
            }
            y += c3H + gap;

            // CARD 4: ANA SAYFA DÜZENİ (10 STİL — VITALS STUDIO VARSAYILAN)
            int c4H = 278;
            Rectangle c4 = new Rectangle(x, y, fullW, c4H);
            PanelDashboardRenderer.FillRoundRect(g, c4, 12f, BgCard, BorderCol, 1f);
            iy = c4.Y + 14;
            DrawSectionLabel(g, UiText.Get("Ana sayfa düzeni (10 görünüm)"), ix, iy);
            iy += 22;
            int uiColW = (iw - 8) / 2;
            for (int r = 0; r < 5; r++)
            {
                for (int c = 0; c < 2; c++)
                {
                    int idx = r * 2 + c;
                    int bx = ix + c * (uiColW + 8);
                    int bw = (c == 1) ? (ix + iw - bx) : uiColW;
                    DrawPanelUiTile(g, new Rectangle(bx, iy + r * 46, bw, 40), (PanelUiStyle)idx);
                }
            }
            y += c4H + gap;

            // CARD 5: PERFORMANS, ALARM EŞİĞİ & SİSTEM
            bool wakeActiveForHost = _engine != null &&
                _settings.Ddr5RamWakeMode == Ddr5RamWakeMode.Enabled &&
                !string.IsNullOrEmpty(_settings.Ddr5RamWakeHostId) &&
                string.Equals(_settings.Ddr5RamWakeHostId, _engine.Ddr5HostFingerprint, StringComparison.OrdinalIgnoreCase);
            bool showRamWakeOffer = _engine != null && _engine.CanOfferDdr5RamSensorWake && !wakeActiveForHost;
            bool showRamWakeDisable = wakeActiveForHost;
            int c5H = 428 + (string.IsNullOrEmpty(_hotkeyError) ? 0 : 18) + (showRamWakeOffer ? 40 : (showRamWakeDisable ? 32 : 0));
            Rectangle c5 = new Rectangle(x, y, fullW, c5H);
            PanelDashboardRenderer.FillRoundRect(g, c5, 12f, BgCard, BorderCol, 1f);
            iy = c5.Y + 14;

            int pollW = (int)(iw * 0.38f);
            int sizeX = ix + pollW + 12;
            int sizeW = iw - pollW - 12;
            DrawSectionLabel(g, UiText.Get("Yenileme aralığı"), ix, iy);
            DrawSectionLabel(g, UiText.Get("Pencere boyutu (orantılı)"), sizeX, iy);
            iy += 18;
            int pollIdx = Array.IndexOf(new[] { 100, 250, 500 }, _settings.PollIntervalMs);
            DrawChoiceRow(g, ix, pollW, iy, new[] { "100 ms", "250 ms", "500 ms" }, pollIdx, idx =>
            {
                _settings.PollIntervalMs = idx == 0 ? 100 : (idx == 1 ? 250 : 500);
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });
            int[] wPresets = { 760, 880, 1040, 1200 };
            int[] hPresets = { 540, 582, 660, 740 };
            int wIdx = Array.IndexOf(wPresets, TargetPanelWidth);
            if (wIdx >= 0 && hPresets[wIdx] != TargetPanelHeight) wIdx = -1;
            DrawChoiceRow(g, sizeX, sizeW, iy, new[] { "760×540", "880×582", "1040×660", "1200×740" }, wIdx, idx =>
            {
                _settings.PanelWidth = wPresets[idx];
                _settings.PanelHeight = hPresets[idx];
                _settings.Save();
                RecalculateSizeAndPosition(true);
                if (_onSettingsChanged != null) _onSettingsChanged();
            });
            iy += 38;

            DrawSectionLabel(g, UiText.Get("Alarm eşiği (70°C – 99°C)"), ix, iy);
            iy += 18;
            int[] allWarn = AppSettings.AllowedWarnThresholds;
            string[] warnLbls = { "70°", "75°", "80°", "85°", "90°", "95°", "96°", "97°", "98°", "99°" };
            int wrIdx = Array.IndexOf(allWarn, _settings.WarnThresholdC);
            DrawChoiceRow(g, ix, iw, iy, warnLbls, wrIdx, idx =>
            {
                _settings.WarnThresholdC = allWarn[idx];
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });
            iy += 40;

            DrawToggleRow(g, "set_startup", ix, iw, UiText.Get("Windows ile otomatik başlat"), _settings.StartWithWindows, iy, () =>
            {
                bool next = !_settings.StartWithWindows;
                if (AppSettings.SetStartupEnabled(next, Application.ExecutablePath))
                {
                    _settings.StartWithWindows = next;
                    _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                }
            });
            iy += 32;
            DrawToggleRow(g, "set_startmin", ix, iw, UiText.Get("Arka planda (tepside) başlat"), _settings.StartMinimized, iy, () =>
            {
                _settings.StartMinimized = !_settings.StartMinimized;
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });
            iy += 32;
            DrawToggleRow(g, "set_closetray", ix, iw, UiText.Get("Kapatırken tepsiye küçült"), _settings.CloseToTray, iy, () =>
            {
                _settings.CloseToTray = !_settings.CloseToTray;
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });
            iy += 32;
            DrawToggleRow(g, "set_alert", ix, iw, UiText.Get("Aşırı ısınma bildirimi"), _settings.AlertsEnabled, iy, () =>
            {
                _settings.AlertsEnabled = !_settings.AlertsEnabled;
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });
            iy += 32;
            DrawToggleRow(g, "set_hud_a", ix, iw, UiText.Get("Oyun içi HUD aktif") + " (" + _settings.HudHotkeyText + ")", _settings.OverlayEnabled, iy, () =>
            {
                if (_onToggleOverlay != null) _onToggleOverlay();
            });
            iy += 32;
            DrawHudHotkeyRow(g, ix, iw, iy);
            iy += string.IsNullOrEmpty(_hotkeyError) ? 36 : 54;
            DrawToggleRow(g, "set_admin_prompt", ix, iw, UiText.Get("Yönetici değilse açılışta uyarı göster"), !_settings.SkipAdminPrompt, iy, () =>
            {
                _settings.SkipAdminPrompt = !_settings.SkipAdminPrompt;
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });

            iy += 32;
            DrawToggleRow(g, "set_diagnostics", ix, iw, UiText.Get("Yerel hata kaydı"), AppSettings.DiagnosticsEnabled, iy, () =>
            {
                AppSettings.DiagnosticsEnabled = !AppSettings.DiagnosticsEnabled;
                _settings.Save();
                Invalidate();
            });
            if (showRamWakeOffer)
            {
                iy += 36;
                Rectangle wakeR = new Rectangle(ix, iy, iw, 30);
                bool wakeHov = _hoveredButtonId == "set_ram_wake";
                PanelDashboardRenderer.FillRoundRect(g, wakeR, 8f,
                    wakeHov ? BgHover : BgSub,
                    wakeHov ? Accent : BorderCol, 1f);
                using (SolidBrush wb = new SolidBrush(wakeHov ? Accent : TextPrimary))
                using (StringFormat wsf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(UiText.Get("RAM sıcaklık sensörünü etkinleştirmeyi dene"), _fUi, wb, wakeR, wsf);
                _buttons.Add(new HitButton
                {
                    Id = "set_ram_wake",
                    Bounds = wakeR,
                    IsContent = true,
                    OnClick = () =>
                    {
                        bool en = UiText.English;
                        string msg = en
                            ? "Your DDR5 memory temperature sensor appears to be hidden by default.\n\nVitals can apply a safe page switch to make the sensor readable and save this preference for this PC. RAM frequency, voltage, and timings are never changed. You can turn it off anytime in Settings.\n\nEnable it?"
                            : "DDR5 bellek modülünün sıcaklık sensörü varsayılan olarak gizli görünüyor.\n\nVitals, sensörü görünür hâle getirmek için güvenli bir okuma sayfası geçişi uygulayabilir ve bu tercihi bu bilgisayar için kaydeder. RAM frekansı, voltajı veya zamanlamaları değişmez. İstediğin zaman Ayarlar'dan kapatabilirsin.\n\nEtkinleştirilsin mi?";
                        if (MessageBox.Show(this, msg, UiText.Get("RAM sıcaklık sensörünü etkinleştirmeyi dene"),
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                        _settings.Ddr5RamWakeMode = Ddr5RamWakeMode.Enabled;
                        _settings.Ddr5RamWakeHostId = _engine != null ? _engine.Ddr5HostFingerprint : "";
                        _settings.Save();
                        if (_engine != null) _engine.SetDdr5RamWakeMode(Ddr5RamWakeMode.Enabled, _settings.Ddr5RamWakeHostId);
                        if (_onSettingsChanged != null) _onSettingsChanged();
                        Invalidate();
                    }
                });
            }
            else if (showRamWakeDisable)
            {
                iy += 32;
                DrawToggleRow(g, "set_ram_wake_toggle", ix, iw, UiText.Get("RAM sıcaklık sensörü erişimi"), true, iy, () =>
                {
                    _settings.Ddr5RamWakeMode = Ddr5RamWakeMode.Disabled;
                    _settings.Ddr5RamWakeHostId = "";
                    _settings.Save();
                    if (_engine != null) _engine.SetDdr5RamWakeMode(Ddr5RamWakeMode.Disabled, "");
                    if (_onSettingsChanged != null) _onSettingsChanged();
                    Invalidate();
                });
            }

            y += c5H + 18;
            return y - startY;
        }

        #endregion

        #region Page 3: Hakkında & Sistem Tanılama

        private int DrawAboutPage(Graphics g, int startX, int startY, int areaW)
        {
            var snap = _engine.Snapshot;
            int pad = 16;
            int x = startX + pad;
            int fullW = areaW - pad * 2 - 6;
            int y = startY + 14;
            int gap = 14;

            // CARD 1: VITALS BRAND HERO + QUICK ACTIONS (collision-free flow-wrap at any width)
            UpdateState updState = _updater.State;
            UpdateInfo updInfo = _updater.Available;
            string updLabel = updState == UpdateState.Available && updInfo != null
                ? (UiText.English ? ("Update (" + updInfo.Tag + ")") : ("Güncelle (" + updInfo.Tag + ")"))
                : updState == UpdateState.Checking ? (UiText.English ? "Checking..." : "Kontrol ediliyor...")
                : updState == UpdateState.Downloading ? (UiText.English ? ("Downloading " + _updater.DownloadPercent + "%") : ("İndiriliyor %" + _updater.DownloadPercent))
                : updState == UpdateState.Applying ? (UiText.English ? "Restarting..." : "Uygulanıyor...")
                : (UiText.English ? "Check updates" : "Güncelleme kontrol et");
            int updBtnW = Math.Max(148, (int)Math.Ceiling(g.MeasureString(updLabel, _fMicro).Width) + 22);
            if (updBtnW > 220) updBtnW = 220;

            bool needsPawnRepair = snap.PawnIoInstalled && !snap.PawnIoActive && snap.IsAdmin;
            int pawnBtnW = !snap.PawnIoInstalled ? 176 : (needsPawnRepair ? 124 : 0);
            int availBtnW = Math.Max(160, fullW - 40);
            int simX = 0, actionRows = 1;
            int[] leftWidths = { 126, updBtnW, pawnBtnW, !snap.IsAdmin ? 152 : 0 };
            for (int i = 0; i < leftWidths.Length; i++)
            {
                if (leftWidths[i] == 0) continue;
                if (simX > 0 && simX + leftWidths[i] > availBtnW) { actionRows++; simX = 0; }
                simX += leftWidths[i] + 10;
            }
            int exitW = 122;
            bool exitOwnRow = simX + exitW > availBtnW;
            if (exitOwnRow) actionRows++;

            string updStatusMsg = _updater.StatusMessage;
            bool hasUpdStatus = !string.IsNullOrEmpty(updStatusMsg);
            int c1H = (hasUpdStatus ? 128 : 112) + actionRows * 36;
            Rectangle c1 = new Rectangle(x, y, fullW, c1H);
            PanelDashboardRenderer.FillRoundRect(g, c1, 12f, BgCard, BorderCol, 1f);

            VitalsBranding.DrawVLogo(g, new RectangleF(c1.X + 16, c1.Y + 16, 55, 54));

            using (SolidBrush tb = new SolidBrush(TextPrimary))
                g.DrawString("VITALS PC  v" + UpdateChecker.CurrentVersion, _fTitle, tb, c1.X + 82, c1.Y + 18);

            Rectangle aboutBeta = new Rectangle(c1.X + 244, c1.Y + 20, 52, 21);
            PanelDashboardRenderer.FillRoundRect(g, aboutBeta, 5f, Color.FromArgb(30, Accent), Accent, 1f);
            using (SolidBrush bb = new SolidBrush(Accent))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("BETA", _fTiny, bb, aboutBeta, sf);

            int descMaxW = Math.Max(120, c1.Width - 98);
            using (StringFormat sfEll = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                using (SolidBrush sb = new SolidBrush(TextMuted))
                    g.DrawString(UiText.Get("Windows 10/11 için donanım ve oyun içi FPS takibi."), _fUi, sb, new Rectangle(c1.X + 82, c1.Y + 46, descMaxW, 20), sfEll);
                using (SolidBrush mb = new SolidBrush(TextMicro))
                    g.DrawString(UiText.Get("Veri kaynakları · NVML / ADL2 / IGCL / ETW / PawnIO"), _fMicro, mb, new Rectangle(c1.X + 82, c1.Y + 68, descMaxW, 18), sfEll);
                if (hasUpdStatus)
                {
                    Color stCol = updState == UpdateState.Available ? Accent : (updState == UpdateState.UpToDate ? T.StatusCool : TextMuted);
                    using (SolidBrush ub = new SolidBrush(stCol))
                        g.DrawString(updStatusMsg, _fTiny, ub, new Rectangle(c1.X + 82, c1.Y + 88, descMaxW, 18), sfEll);
                }
            }

            // Action button row(s) inside card — guaranteed non-overlapping hitboxes
            int curBx = c1.X + 20;
            int curBy = c1.Y + (hasUpdStatus ? 118 : 104);
            int maxRight = c1.Right - 20;

            DrawActionPill(g, "about_reset", new Rectangle(curBx, curBy, 126, 28), UiText.Get("Min/Maks sıfırla"), TextPrimary, BorderCol, () => _engine.ResetMinMax());
            curBx += 136;

            if (curBx + updBtnW > maxRight) { curBx = c1.X + 20; curBy += 36; }
            bool highlightUpd = updState == UpdateState.Available || updState == UpdateState.Downloading || updState == UpdateState.Applying;
            DrawActionPill(g, "about_update", new Rectangle(curBx, curBy, updBtnW, 28), updLabel,
                highlightUpd ? Accent : TextPrimary, highlightUpd ? Accent : BorderCol, () =>
                {
                    if (_updater.HasUpdate)
                        _updater.DownloadAndApplyAsync(SafeRefreshUpdateUi, () =>
                        {
                            if (!IsDisposed && IsHandleCreated)
                                BeginInvoke((Action)(() => { if (_onExitRequested != null) _onExitRequested(); }));
                        });
                    else
                        _updater.CheckAsync(false, SafeRefreshUpdateUi);
                });
            curBx += updBtnW + 10;

            if (!snap.PawnIoInstalled)
            {
                if (curBx + 176 > maxRight) { curBx = c1.X + 20; curBy += 36; }
                DrawActionPill(g, "about_pawnio", new Rectangle(curBx, curBy, 176, 28), UiText.Get("PawnIO kur (CPU W / Fan)"), Accent, Accent, () => { if (_onInstallPawnIo != null) _onInstallPawnIo(); });
                curBx += 186;
            }
            else if (needsPawnRepair)
            {
                if (curBx + 124 > maxRight) { curBx = c1.X + 20; curBy += 36; }
                DrawActionPill(g, "about_pawnio_repair", new Rectangle(curBx, curBy, 124, 28), UiText.Get("PawnIO onar"), Accent, Accent, () =>
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://pawnio.eu/") { UseShellExecute = true }); }
                    catch { }
                });
                curBx += 134;
            }
            if (!snap.IsAdmin)
            {
                if (curBx + 152 > maxRight) { curBx = c1.X + 20; curBy += 36; }
                DrawActionPill(g, "about_admin", new Rectangle(curBx, curBy, 152, 28), UiText.Get("Yönetici olarak aç"), Accent, Accent, () => { if (_onRestartAsAdmin != null) _onRestartAsAdmin(); });
                curBx += 162;
            }

            int exitY = exitOwnRow ? (curBy + 36) : curBy;
            int exitX = Math.Max(c1.X + 20, maxRight - exitW);
            DrawActionPill(g, "about_exit", new Rectangle(exitX, exitY, exitW, 28), UiText.Get("Uygulamadan çık"), DangerRed, DangerRed, () => { if (_onExitRequested != null) _onExitRequested(); });

            y += c1H + gap;

            // CARD 2: SİSTEM & SÜRÜCÜ TANILAMA (2-line SSD rows on narrow widths)
            int driveRows = 0;
            for (int i = 0; i < snap.Drives.Count; i++)
                if (snap.Drives[i].Available || snap.Drives[i].HasDiskCapacity) driveRows++;

            string modules = snap.RamDetails;
            bool stackDriveRows = (fullW - 36) < 540;
            int driveStride = stackDriveRows ? 54 : 34;
            int c2H = 56 + (6 + (modules == null ? 0 : 1)) * 34 + driveRows * driveStride + 14;
            Rectangle c2 = new Rectangle(x, y, fullW, c2H);
            PanelDashboardRenderer.FillRoundRect(g, c2, 12f, BgCard, BorderCol, 1f);

            int ix = c2.X + 18;
            int iw = c2.Width - 36;
            int iy = c2.Y + 14;
            DrawSectionLabel(g, UiText.Get("Canlı sistem ve sensör tanılama"), ix, iy);
            DrawActionPill(g, "about_report", new Rectangle(ix + iw - 148, iy - 5, 148, 28),
                UiText.English ? "Hardware report" : "Donanım raporu", Accent, Accent, ShowHardwareReport);
            iy += 36;

            iy = DrawDiagRow(g, ix, iw, iy, UiText.Get("Cihaz"), snap.DeviceName + (snap.IsDesktop ? UiText.Get(" (Masaüstü)") : " (Laptop)"), TextPrimary);
            iy = DrawDiagRow(g, ix, iw, iy, UiText.Get("İşlemci (CPU)"), snap.Cpu != null ? snap.Cpu.Name : "--", TextPrimary);
            iy = DrawDiagRow(g, ix, iw, iy, UiText.Get("Ekran Kartı (GPU)"), snap.Gpu != null ? snap.Gpu.Name : "--", TextPrimary);
            string access = snap.IsAdmin ? UiText.Get("Yönetici") : UiText.Get("Standart kullanıcı");
            string tracking = snap.FpsTrackingActive ? UiText.Get("Etkin") :
                (snap.FpsRequiresAdmin ? UiText.Get("İzin gerekli") : UiText.Get("Devre dışı"));
            iy = DrawDiagRow(g, ix, iw, iy, UiText.Get("Yönetici / ETW FPS"), access + " · " + tracking, snap.FpsTrackingActive ? T.StatusCool : T.StatusWarm);
            iy = DrawDiagRow(g, ix, iw, iy, UiText.Get("PawnIO Donanım Sürücüsü"), snap.PawnIoActive ? UiText.Get("Etkin (RAPL)") : (snap.PawnIoInstalled ? UiText.Get("Kurulu · RAPL etkin değil") : UiText.Get("Kurulu değil")), snap.PawnIoActive ? T.StatusCool : T.StatusWarm);
            iy = DrawDiagRow(g, ix, iw, iy, UiText.Get("Bellek (RAM)"),
                (snap.RamTotalGb > 0.1f ? string.Format(UiText.Get("{0:0.0} / {1:0.0} GB (%{2:0})"), snap.RamUsedGb, snap.RamTotalGb, snap.RamPercent) : "--") +
                (!string.IsNullOrEmpty(snap.RamSpecLabel) && snap.RamSpecLabel != "RAM · PCH" ? ("  ·  " + snap.RamSpecLabel) : ""), TextPrimary, 112);

            if (modules != null)
                iy = DrawDiagRow(g, ix, iw, iy, UiText.Get("RAM sıcaklığı (°C)"), modules, TextPrimary, 158);

            for (int i = 0; i < snap.Drives.Count; i++)
            {
                var d = snap.Drives[i];
                if (!d.Available && !d.HasDiskCapacity) continue;
                string dKey = UiText.Get("Depolama · ") + (!string.IsNullOrEmpty(d.DriveLetters) ? (d.DriveLetters + " ") : "") + d.Name;
                string dVal = (d.HasDiskCapacity ? string.Format(UiText.Get("{0:0}/{1:0} GB (%{2:0})"), d.DiskUsedGb, d.DiskTotalGb, d.DiskUsedPercent) : "") +
                              (d.HasDiskCapacity && d.Available ? "  ·  " : "") +
                              (d.Available ? string.Format(UiText.Get("{0:0}°C (Min {1:0}° / Maks {2:0}°)"), d.CurrentC, d.MinC, d.MaxC) : "");
                Color dCol = d.Available ? T.GetTempColor(d.CurrentC, _settings.WarnThresholdC) : TextPrimary;
                iy = stackDriveRows ? DrawDiagRowStacked(g, ix, iw, iy, dKey, dVal, dCol) : DrawDiagRow(g, ix, iw, iy, dKey, dVal, dCol);
            }

            y += c2H + 18;
            return y - startY;
        }

        private void ShowHardwareReport()
        {
            string report = _engine.CreateHardwareReport();
            if (report == null)
            {
                MessageBox.Show(this, UiText.English ? "Sensors are busy. Please try again." :
                    "Sensörler meşgul. Lütfen tekrar deneyin.", "Vitals PC", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (var dialog = new HardwareReportDialog(report, T))
                dialog.ShowDialog(this);
        }

        private int DrawDiagRowStacked(Graphics g, int x, int w, int y, string key, string val, Color valCol)
        {
            Rectangle r = new Rectangle(x, y, w, 48);
            PanelDashboardRenderer.FillRoundRect(g, r, 7f, BgSub, Hairline, 1f);
            using (SolidBrush kb = new SolidBrush(TextMuted))
            using (StringFormat sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(key, _fUi, kb, new Rectangle(r.X + 12, r.Y + 4, r.Width - 24, 19), sf);
            using (SolidBrush vb = new SolidBrush(valCol))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(val, _fSub, vb, new Rectangle(r.X + 12, r.Y + 24, r.Width - 24, 19), sf);
            return y + 54;
        }

        private int DrawDiagRow(Graphics g, int x, int w, int y, string key, string val, Color valCol, int split = 210)
        {
            Rectangle r = new Rectangle(x, y, w, 28);
            PanelDashboardRenderer.FillRoundRect(g, r, 7f, BgSub, Hairline, 1f);
            using (SolidBrush kb = new SolidBrush(TextMuted))
            using (StringFormat sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(key, _fUi, kb, new Rectangle(r.X + 12, r.Y, split - 14, r.Height), sf);
            using (SolidBrush vb = new SolidBrush(valCol))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(val, _fSub, vb, new Rectangle(r.X + split, r.Y, r.Width - split - 12, r.Height), sf);
            return y + 34;
        }

        private void DrawActionPill(Graphics g, string id, Rectangle rect, string text, Color fg, Color border, Action onClick)
        {
            bool hov = _hoveredButtonId == id;
            PanelDashboardRenderer.FillRoundRect(g, rect, 7f, hov ? Color.FromArgb(34, border) : BgSub, hov ? border : BorderCol, 1f);
            using (SolidBrush tb = new SolidBrush(fg))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(text, _fMicro, tb, rect, sf);
            _buttons.Add(new HitButton { Id = id, Bounds = rect, IsContent = true, OnClick = onClick });
        }

        #endregion

        #region Reusable Controls (Rounded Studio Styling)

        private void ConfirmAndDeleteHudProfile(string profileName)
        {
            if (string.IsNullOrEmpty(profileName)) return;
            UiThemePalette th = T;
            using (var dlg = new Form())
            {
                dlg.Text = UiText.Get("HUD Profilini Sil");
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.MinimizeBox = false;
                dlg.MaximizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.ClientSize = new Size(348, 124);
                dlg.BackColor = th.BgCanvas;
                dlg.ForeColor = th.TextPrimary;

                var lbl = new Label
                {
                    UseMnemonic = false,
                    Text = string.Format(UiText.Get("\"{0}\" HUD profilini silmek istediğinize emin misiniz?"), profileName),
                    Left = 18, Top = 18, Width = 312, Height = 42,
                    ForeColor = th.TextPrimary,
                    BackColor = Color.Transparent,
                    Font = _fUi
                };

                var btnCancel = new Button
                {
                    Text = UiText.Get("İptal"),
                    DialogResult = DialogResult.Cancel,
                    Left = 158, Top = 76, Width = 82, Height = 30,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = th.BgSubBar,
                    ForeColor = th.TextMuted,
                    Font = _fUi
                };
                btnCancel.FlatAppearance.BorderColor = th.BorderOuter;

                var btnDel = new Button
                {
                    Text = UiText.Get("Sil"),
                    DialogResult = DialogResult.Yes,
                    Left = 248, Top = 76, Width = 82, Height = 30,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = th.Danger,
                    ForeColor = Color.White,
                    Font = _fUiBold
                };
                btnDel.FlatAppearance.BorderSize = 0;

                dlg.Controls.AddRange(new Control[] { lbl, btnCancel, btnDel });
                dlg.AcceptButton = btnCancel;
                dlg.CancelButton = btnCancel;

                if (dlg.ShowDialog(this) == DialogResult.Yes)
                {
                    List<HudProfile> updated;
                    if (!HudProfileStore.TryDelete(profileName, out updated))
                    {
                        MessageBox.Show(this, UiText.Get("Profil silinemedi."), "Vitals PC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    _hudProfiles = updated;
                    if (string.Equals(_settings.ActiveHudProfile, profileName, StringComparison.OrdinalIgnoreCase))
                    {
                        _settings.ActiveHudProfile = "";
                        _settings.Save();
                    }
                    if (_onSettingsChanged != null) _onSettingsChanged();
                    Invalidate();
                }
            }
        }

        private void PromptAndSaveHudProfile()
        {
            UiThemePalette th = T;
            string initial = !string.IsNullOrEmpty(_settings.ActiveHudProfile) ? _settings.ActiveHudProfile : HudProfileStore.SuggestName(UiText.Get("Profil "), _hudProfiles);
            using (var dlg = new Form())
            {
                dlg.Text = UiText.Get("HUD Profilini Kaydet");
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.MinimizeBox = false;
                dlg.MaximizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.ClientSize = new Size(340, 142);
                dlg.BackColor = th.BgCanvas;
                dlg.ForeColor = th.TextPrimary;

                var lbl = new Label
                {
                    Text = UiText.Get("Mevcut HUD ayarları (öğeler, sıra, boyut, konum) için isim girin:"),
                    Left = 16, Top = 14, Width = 308, Height = 38,
                    ForeColor = th.TextMuted,
                    BackColor = Color.Transparent,
                    Font = _fUi
                };
                var txt = new TextBox
                {
                    Text = initial,
                    Left = 16, Top = 56, Width = 308,
                    MaxLength = 22,
                    BackColor = th.BgSubBar,
                    ForeColor = th.TextPrimary,
                    BorderStyle = BorderStyle.FixedSingle,
                    Font = _fUiBold
                };
                txt.SelectAll();

                var btnCancel = new Button
                {
                    Text = UiText.Get("İptal"),
                    DialogResult = DialogResult.Cancel,
                    Left = 152, Top = 98, Width = 80, Height = 30,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = th.BgSubBar,
                    ForeColor = th.TextMuted,
                    Font = _fUi
                };
                btnCancel.FlatAppearance.BorderColor = th.BorderOuter;

                var btnOk = new Button
                {
                    Text = UiText.Get("Kaydet"),
                    DialogResult = DialogResult.OK,
                    Left = 240, Top = 98, Width = 84, Height = 30,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = th.Accent,
                    ForeColor = th.AccentText,
                    Font = _fUiBold
                };
                btnOk.FlatAppearance.BorderSize = 0;

                dlg.Controls.AddRange(new Control[] { lbl, txt, btnCancel, btnOk });
                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;

                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    string clean = HudProfileStore.SanitizeName(txt.Text);
                    if (clean.Length == 0)
                    {
                        MessageBox.Show(this, UiText.Get("Geçerli bir profil adı girin."), "Vitals PC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    // Saving the active profile again is the normal way to change it. Any other existing name is asked first.
                    if (!string.Equals(clean, _settings.ActiveHudProfile, StringComparison.OrdinalIgnoreCase) &&
                        HudProfileStore.LoadAll().Exists(q => string.Equals(q.Name, clean, StringComparison.OrdinalIgnoreCase)) &&
                        MessageBox.Show(this, string.Format(UiText.Get("\"{0}\" adlı profil zaten var. Üzerine yazılsın mı?"), clean), "Vitals PC",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                        return;
                    HudProfile p = HudProfile.CaptureFrom(clean, _settings);
                    List<HudProfile> updated;
                    bool full;
                    if (!HudProfileStore.TrySaveOrUpdate(p, out updated, out full))
                    {
                        string error = full ? UiText.Get("En fazla 12 profil kaydedebilirsiniz.") : UiText.Get("Profil kaydedilemedi.");
                        MessageBox.Show(this, error, "Vitals PC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    _hudProfiles = updated;
                    _settings.ActiveHudProfile = p.Name;
                    _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                    Invalidate();
                }
            }
        }

        private int DetectActivePreset()
        {
            var s = _settings;
            if (!s.ShowFps || s.ShowGpuName || s.ShowCpuName || s.ShowDeviceName || s.ShowGpuHotSpot || s.ShowGpuVramTemp) return -1;
            bool noExtras = !s.ShowGpuTemp && !s.ShowGpuLoad && !s.ShowGpuClock && !s.ShowGpuWatt && !s.ShowGpuFan &&
                            !s.ShowCpuTemp && !s.ShowCpuLoad && !s.ShowCpuClock && !s.ShowCpuWatt && !s.ShowCpuFan &&
                            !s.ShowVram && !s.ShowVramClock && !s.ShowRam && !s.ShowRamTemp && !s.ShowPchTemp;
            if (noExtras && !s.ShowFps1Percent && !s.ShowFrametimeGraph && !s.ShowFrametimeMs) return 0;
            if (noExtras && s.ShowFps1Percent && s.ShowFrametimeGraph && s.ShowFrametimeMs) return 1;
            if (s.ShowFps1Percent && !s.ShowFrametimeGraph && s.ShowFrametimeMs &&
                s.ShowGpuTemp && s.ShowGpuLoad && !s.ShowGpuClock && s.ShowGpuWatt && !s.ShowGpuFan &&
                s.ShowCpuTemp && s.ShowCpuLoad && !s.ShowCpuClock && s.ShowCpuWatt && !s.ShowCpuFan &&
                s.ShowVram && !s.ShowVramClock && s.ShowRam && !s.ShowRamTemp && !s.ShowPchTemp) return 2;
            if (s.ShowFps1Percent && s.ShowFrametimeGraph && s.ShowFrametimeMs &&
                s.ShowGpuTemp && s.ShowGpuLoad && s.ShowGpuClock && s.ShowGpuWatt && s.ShowGpuFan &&
                s.ShowCpuTemp && s.ShowCpuLoad && s.ShowCpuClock && s.ShowCpuWatt && s.ShowCpuFan &&
                s.ShowVram && s.ShowVramClock && s.ShowRam && s.ShowRamTemp && s.ShowPchTemp) return 3;
            return -1;
        }

        private void DrawHudScaleStepperAndBar(Graphics g, int x, int fullW, int y)
        {
            int btnW = 36;
            Rectangle minusR = new Rectangle(x, y, btnW, 26);
            Rectangle plusR = new Rectangle(x + fullW - btnW, y, btnW, 26);
            Rectangle trackR = new Rectangle(x + btnW + 8, y, fullW - btnW * 2 - 16, 26);
            _scaleTrackScreenRect = trackR;

            DrawStepButton(g, "scale_minus", minusR, "-5", _settings.HudScalePercent > 70, () =>
            {
                _settings.HudScalePercent = Math.Max(70, _settings.HudScalePercent - 5);
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });
            DrawStepButton(g, "scale_plus", plusR, "+5", _settings.HudScalePercent < 200, () =>
            {
                _settings.HudScalePercent = Math.Min(200, _settings.HudScalePercent + 5);
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });

            PanelDashboardRenderer.FillRoundRect(g, trackR, 7f, BgSub, _draggingScale ? Accent : BorderCol, 1f);
            int innerX = trackR.X + 8;
            int innerW = trackR.Width - 16;
            double ratio = Math.Max(0.0, Math.Min(1.0, (_settings.HudScalePercent - 70.0) / 130.0));
            int fillW = Math.Max(6, (int)Math.Round(innerW * ratio));

            PanelDashboardRenderer.FillRoundRect(g, new Rectangle(innerX, trackR.Y + 9, innerW, 8), 4f, SegEmpty, Color.Transparent, 0f);
            PanelDashboardRenderer.FillRoundRect(g, new Rectangle(innerX, trackR.Y + 9, fillW, 8), 4f, Accent, Color.Transparent, 0f);

            int handleX = innerX + fillW - 4;
            PanelDashboardRenderer.FillRoundRect(g, new Rectangle(handleX, trackR.Y + 5, 8, 16), 3f, TextPrimary, Color.Transparent, 0f);
        }

        private void DrawHudOpacityStepperAndBar(Graphics g, int x, int fullW, int y)
        {
            int btnW = 36;
            Rectangle minusR = new Rectangle(x, y, btnW, 26);
            Rectangle plusR = new Rectangle(x + fullW - btnW, y, btnW, 26);
            Rectangle trackR = new Rectangle(x + btnW + 8, y, fullW - btnW * 2 - 16, 26);
            _opacityTrackScreenRect = trackR;

            DrawStepButton(g, "opacity_minus", minusR, "-10", _settings.HudBgOpacityPercent > 0, () =>
            {
                _settings.HudBgOpacityPercent = Math.Max(0, _settings.HudBgOpacityPercent - 10);
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });
            DrawStepButton(g, "opacity_plus", plusR, "+10", _settings.HudBgOpacityPercent < 100, () =>
            {
                _settings.HudBgOpacityPercent = Math.Min(100, _settings.HudBgOpacityPercent + 10);
                _settings.Save();
                if (_onSettingsChanged != null) _onSettingsChanged();
            });

            PanelDashboardRenderer.FillRoundRect(g, trackR, 7f, BgSub, _draggingOpacity ? Accent : BorderCol, 1f);
            int innerX = trackR.X + 8;
            int innerW = trackR.Width - 16;
            double ratio = Math.Max(0.0, Math.Min(1.0, _settings.HudBgOpacityPercent / 100.0));
            int fillW = Math.Max(0, (int)Math.Round(innerW * ratio));

            PanelDashboardRenderer.FillRoundRect(g, new Rectangle(innerX, trackR.Y + 9, innerW, 8), 4f, SegEmpty, Color.Transparent, 0f);
            if (fillW > 0)
                PanelDashboardRenderer.FillRoundRect(g, new Rectangle(innerX, trackR.Y + 9, Math.Max(6, fillW), 8), 4f, Accent, Color.Transparent, 0f);

            int handleX = innerX + fillW - 4;
            if (handleX < innerX) handleX = innerX;
            if (handleX > innerX + innerW - 8) handleX = innerX + innerW - 8;
            PanelDashboardRenderer.FillRoundRect(g, new Rectangle(handleX, trackR.Y + 5, 8, 16), 3f, TextPrimary, Color.Transparent, 0f);
        }

        private void DrawStepButton(Graphics g, string id, Rectangle rect, string label, bool enabled, Action onClick)
        {
            bool hov = enabled && (_hoveredButtonId == id);
            PanelDashboardRenderer.FillRoundRect(g, rect, 7f, hov ? BgHover : BgSub, hov ? Accent : BorderCol, 1f);
            Color fg = !enabled ? Hairline : (hov ? Accent : TextPrimary);
            using (SolidBrush tb = new SolidBrush(fg))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(label, _fMicro, tb, rect, sf);
            if (enabled)
                _buttons.Add(new HitButton { Id = id, Bounds = rect, IsContent = true, OnClick = onClick });
        }

        private void ToggleHudSectionMetric(HudSection sec, Action flip)
        {
            _settings.ToggleMetric(sec, flip);
            _settings.Save();
            if (_onSettingsChanged != null) _onSettingsChanged();
        }

        private static string GetHudSectionTitle(HudSection sec)
        {
            switch (sec)
            {
                case HudSection.Perf: return UiText.Get("PERFORMANS");
                case HudSection.Gpu: return "GPU";
                case HudSection.GpuFan: return UiText.Get("GPU FAN HIZI");
                case HudSection.Cpu: return "CPU";
                case HudSection.CpuFan: return UiText.Get("CPU FAN HIZI");
                case HudSection.Vram: return "VRAM";
                case HudSection.Ram: return "RAM";
                case HudSection.Pch: return UiText.Get("ANAKART / PCH");
                case HudSection.Device: return UiText.Get("SİSTEM / CİHAZ ADI");
                default: return UiText.Get("BÖLÜM");
            }
        }

        private void DrawReorderableSectionGroup(Graphics g, Rectangle box, HudSection sec, int orderIdx, int count, string title)
        {
            // Subtle bordered container around the entire section so rows never blur together
            PanelDashboardRenderer.FillRoundRect(g, box, 9f, Color.FromArgb(14, BorderCol), BorderCol, 1f);

            // Full-width tinted gray header strip connecting title (#N) on left directly to ▲ ▼ on right!
            Rectangle band = new Rectangle(box.X + 1, box.Y + 1, box.Width - 2, 29);
            PanelDashboardRenderer.FillRoundRect(g, band, 8f, BgSub, Color.Transparent, 0f);
            using (Pen hp = new Pen(BorderCol, 1f))
                g.DrawLine(hp, box.X + 1, box.Y + 30, box.Right - 2, box.Y + 30);

            // Order badge (#1..#9)
            Rectangle numBadge = new Rectangle(band.X + 8, band.Y + 5, 24, 19);
            PanelDashboardRenderer.FillRoundRect(g, numBadge, 5f, Color.FromArgb(26, Accent), Color.FromArgb(110, Accent), 1f);
            using (SolidBrush nb = new SolidBrush(Accent))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("#" + (orderIdx + 1), _fTiny, nb, numBadge, sf);

            using (SolidBrush tb = new SolidBrush(TextPrimary))
            using (StringFormat sf = new StringFormat { LineAlignment = StringAlignment.Center })
                g.DrawString(title, _fMicro, tb, new Rectangle(numBadge.Right + 8, band.Y, band.Width - 110, band.Height), sf);

            DrawOrderArrowButton(g, "ord_up_" + (int)sec, new Rectangle(band.Right - 60, band.Y + 4, 25, 21), "▲", orderIdx > 0, () =>
            {
                if (_settings.MoveSection(sec, -1))
                {
                    _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                }
            });
            DrawOrderArrowButton(g, "ord_dn_" + (int)sec, new Rectangle(band.Right - 31, band.Y + 4, 25, 21), "▼", orderIdx < count - 1, () =>
            {
                if (_settings.MoveSection(sec, 1))
                {
                    _settings.Save();
                    if (_onSettingsChanged != null) _onSettingsChanged();
                }
            });
        }

        private void DrawOrderArrowButton(Graphics g, string id, Rectangle rect, string glyph, bool enabled, Action onClick)
        {
            bool hov = enabled && (_hoveredButtonId == id);
            PanelDashboardRenderer.FillRoundRect(g, rect, 5f, hov ? BgHover : BgCard, hov ? Accent : BorderCol, 1f);
            Color fg = !enabled ? Hairline : (hov ? Accent : TextPrimary);
            using (SolidBrush tb = new SolidBrush(fg))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(glyph, _fTiny, tb, rect, sf);
            if (enabled)
                _buttons.Add(new HitButton { Id = id, Bounds = rect, IsContent = true, OnClick = onClick });
        }

        private void DrawHudTile(Graphics g, string id, Rectangle rect, string label, bool active, Action onClick)
        {
            bool hov = _hoveredButtonId == id;
            PanelDashboardRenderer.FillRoundRect(g, rect, 7f, hov ? BgHover : BgSub, active ? Accent : Hairline, 1f);
            Rectangle sq = new Rectangle(rect.X + 9, rect.Y + 9, 8, 8);
            if (active)
                PanelDashboardRenderer.FillRoundRect(g, sq, 2f, Accent, Color.Transparent, 0f);
            else
                PanelDashboardRenderer.FillRoundRect(g, sq, 2f, Color.Transparent, BorderCol, 1f);

            using (SolidBrush tb = new SolidBrush(active ? TextPrimary : TextMuted))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center })
                g.DrawString(label, _fMicro, tb, new Rectangle(rect.X + 24, rect.Y, rect.Width - 28, rect.Height), sf);
            _buttons.Add(new HitButton { Id = id, Bounds = rect, IsContent = true, OnClick = onClick });
        }

        private void DrawTraySensorTile(Graphics g, string id, Rectangle rect, string label, Color dotColor, bool active, Action onClick)
        {
            bool hov = _hoveredButtonId == id;
            PanelDashboardRenderer.FillRoundRect(g, rect, 7f, hov ? BgHover : BgSub, active ? dotColor : Hairline, 1f);
            Rectangle sq = new Rectangle(rect.X + 8, rect.Y + 9, 8, 8);
            if (active)
                PanelDashboardRenderer.FillRoundRect(g, sq, 2f, dotColor, Color.Transparent, 0f);
            else
                PanelDashboardRenderer.FillRoundRect(g, sq, 2f, Color.Transparent, BorderCol, 1f);

            using (SolidBrush tb = new SolidBrush(active ? TextPrimary : TextMuted))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(label, _fMicro, tb, new Rectangle(rect.X + 21, rect.Y, rect.Width - 24, rect.Height), sf);
            _buttons.Add(new HitButton { Id = id, Bounds = rect, IsContent = true, OnClick = onClick });
        }

        private void DrawPanelUiTile(Graphics g, Rectangle rect, PanelUiStyle style)
        {
            string id = "panel_ui_" + (int)style;
            bool active = (_settings.PanelUi == style);
            bool hov = (_hoveredButtonId == id);
            PanelDashboardRenderer.FillRoundRect(g, rect, 8f, active ? Color.FromArgb(24, Accent) : (hov ? BgHover : BgSub), active ? Accent : Hairline, active ? 1.2f : 1f);

            Rectangle schem = new Rectangle(rect.X + 8, rect.Y + 9, 24, 22);
            PanelDashboardRenderer.DrawStyleSchematic(g, schem, style, T, active);

            using (SolidBrush tb = new SolidBrush(active ? TextPrimary : TextMuted))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(VitalsThemes.GetPanelUiName(style), _fMicro, tb, new Rectangle(rect.X + 38, rect.Y + 5, rect.Width - 44, 15), sf);

            using (SolidBrush sb = new SolidBrush(TextMicro))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(VitalsThemes.GetPanelUiDescription(style), _fTiny, sb, new Rectangle(rect.X + 38, rect.Y + 21, rect.Width - 44, 15), sf);

            _buttons.Add(new HitButton
            {
                Id = id,
                Bounds = rect,
                IsContent = true,
                OnClick = () => { _settings.PanelUi = style; _settings.Save(); if (_onSettingsChanged != null) _onSettingsChanged(); }
            });
        }

        private void DrawThemeSwatchTile(Graphics g, Rectangle rect, UiThemePalette pal)
        {
            string id = "ui_theme_" + (int)pal.Id;
            bool active = (_settings.UiTheme == pal.Id);
            bool hov = (_hoveredButtonId == id);
            PanelDashboardRenderer.FillRoundRect(g, rect, 7f, active ? Color.FromArgb(24, Accent) : (hov ? BgHover : BgSub), active ? Accent : Hairline, active ? 1.2f : 1f);

            Rectangle sw = new Rectangle(rect.X + 6, rect.Y + 7, 13, 13);
            using (SolidBrush cL = new SolidBrush(pal.BgCanvas))
                g.FillRectangle(cL, sw.X, sw.Y, 6, sw.Height);
            using (SolidBrush cR = new SolidBrush(pal.Accent))
                g.FillRectangle(cR, sw.X + 6, sw.Y, 7, sw.Height);
            using (Pen sp = new Pen(pal.BorderOuter, 1f))
                g.DrawRectangle(sp, sw);

            using (SolidBrush tb = new SolidBrush(active ? TextPrimary : TextMuted))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(pal.Name, _fTiny, tb, new Rectangle(rect.X + 24, rect.Y, rect.Width - 27, rect.Height), sf);

            _buttons.Add(new HitButton
            {
                Id = id,
                Bounds = rect,
                IsContent = true,
                OnClick = () =>
                {
                    _settings.UiTheme = pal.Id;
                    _settings.Save();
                    BackColor = BgCanvas;
                    if (_onSettingsChanged != null) _onSettingsChanged();
                }
            });
        }

        private void DrawTrayStyleTile(Graphics g, Rectangle rect, TrayIconStyle style)
        {
            string id = "tray_style_" + (int)style;
            bool active = (_settings.TrayStyle == style);
            bool hov = (_hoveredButtonId == id);
            PanelDashboardRenderer.FillRoundRect(g, rect, 7f, active ? Color.FromArgb(24, Accent) : (hov ? BgHover : BgSub), active ? Accent : Hairline, active ? 1.2f : 1f);

            Rectangle prevR = new Rectangle(rect.X + 5, rect.Y + 5, 21, 21);
            TrayIconRenderer.DrawPreview(g, prevR, style, T, "42", "CPU", Accent, 0.62f);

            using (SolidBrush tb = new SolidBrush(active ? TextPrimary : TextMuted))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(VitalsThemes.GetTrayStyleName(style), _fTiny, tb, new Rectangle(rect.X + 30, rect.Y, rect.Width - 33, rect.Height), sf);

            _buttons.Add(new HitButton
            {
                Id = id,
                Bounds = rect,
                IsContent = true,
                OnClick = () => { _settings.TrayStyle = style; _settings.Save(); if (_onSettingsChanged != null) _onSettingsChanged(); }
            });
        }

        private void DrawSectionLabel(Graphics g, string text, int x, int y)
        {
            using (SolidBrush sb = new SolidBrush(TextMuted))
                g.DrawString(text, _fMicro, sb, x, y);
        }

        private void DrawChoiceRow(Graphics g, int x, int totalW, int y, string[] labels, int selectedIdx, Action<int> onSelect)
        {
            int gap = 5;
            int btnW = (totalW - gap * (labels.Length - 1)) / labels.Length;

            for (int i = 0; i < labels.Length; i++)
            {
                int idx = i;
                int bx = x + i * (btnW + gap);
                int bw = (i == labels.Length - 1) ? (x + totalW - bx) : btnW;
                Rectangle r = new Rectangle(bx, y, bw, 26);
                string id = "choice_" + x + "_" + y + "_" + i;
                bool active = i == selectedIdx;
                bool hov = _hoveredButtonId == id;

                Color bg = active ? Accent : (hov ? BgHover : BgSub);
                Color border = active ? Accent : Hairline;
                Color fg = active ? AccentFg : TextPrimary;
                PanelDashboardRenderer.FillRoundRect(g, r, 7f, bg, border, 1f);

                using (SolidBrush tb = new SolidBrush(fg))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(labels[i], _fMicro, tb, r, sf);

                _buttons.Add(new HitButton { Id = id, Bounds = r, IsContent = true, OnClick = () => onSelect(idx) });
            }
        }

        private void DrawHudHotkeyRow(Graphics g, int x, int fullW, int y)
        {
            using (SolidBrush tb = new SolidBrush(TextPrimary))
                g.DrawString(UiText.Get("HUD kısayolu"), _fUi, tb, x, y + 4);

            bool isDefault = _settings.HudHotkeyModifiers == AppSettings.DefaultHudHotkeyModifiers &&
                             _settings.HudHotkeyKey == AppSettings.DefaultHudHotkeyKey;
            int rx = x + fullW;

            if (!isDefault)
            {
                int resetW = 64;
                Rectangle resetR = new Rectangle(rx - resetW, y + 1, resetW, 24);
                bool resetHov = _hoveredButtonId == "set_hotkey_reset";
                PanelDashboardRenderer.FillRoundRect(g, resetR, 6f, resetHov ? BgHover : BgSub, resetHov ? Accent : BorderCol, 1f);
                using (SolidBrush rb = new SolidBrush(resetHov ? Accent : TextMuted))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(UiText.Get("SIFIRLA"), _fTiny, rb, resetR, sf);
                _buttons.Add(new HitButton
                {
                    Id = "set_hotkey_reset",
                    Bounds = resetR,
                    IsContent = true,
                    OnClick = () =>
                    {
                        _capturingHotkey = false;
                        HotkeyChangeResult res = _tryChangeHudHotkey == null
                            ? HotkeyChangeResult.Success
                            : _tryChangeHudHotkey(AppSettings.DefaultHudHotkeyModifiers, AppSettings.DefaultHudHotkeyKey);
                        if (res == HotkeyChangeResult.Success)
                            _hotkeyStartupConflict = false;
                        _hotkeyError = FormatHotkeyChangeError(res);
                    }
                });
                rx -= resetW + 6;
            }

            string capText = _capturingHotkey ? UiText.Get("TUŞA BASIN (ESC)") : UiText.Get("DEĞİŞTİR");
            int capW = _capturingHotkey ? 132 : 80;
            Rectangle capR = new Rectangle(rx - capW, y + 1, capW, 24);
            bool capHov = _hoveredButtonId == "set_hotkey_cap";
            PanelDashboardRenderer.FillRoundRect(g, capR, 6f, _capturingHotkey ? Color.FromArgb(46, Accent) : (capHov ? BgHover : BgSub), (_capturingHotkey || capHov) ? Accent : BorderCol, 1f);
            using (SolidBrush cb = new SolidBrush(_capturingHotkey ? Accent : TextPrimary))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(capText, _fTiny, cb, capR, sf);
            _buttons.Add(new HitButton
            {
                Id = "set_hotkey_cap",
                Bounds = capR,
                IsContent = true,
                OnClick = ToggleHotkeyCapture
            });
            rx -= capW + 8;

            string curKey = _settings.HudHotkeyText;
            int badgeW = Math.Max(54, (int)Math.Ceiling(g.MeasureString(curKey, _fMicro, 160, _typographic).Width) + 18);
            Rectangle badgeR = new Rectangle(rx - badgeW, y + 1, badgeW, 24);
            PanelDashboardRenderer.FillRoundRect(g, badgeR, 6f, BgSub, BorderCol, 1f);
            using (SolidBrush kb = new SolidBrush(Accent))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(curKey, _fMicro, kb, badgeR, sf);

            if (!string.IsNullOrEmpty(_hotkeyError))
            {
                using (SolidBrush eb = new SolidBrush(Color.FromArgb(255, 255, 95, 95)))
                    g.DrawString(_hotkeyError, _fTiny, eb, x, y + 29);
            }
        }

        private void DrawToggleRow(Graphics g, string id, int x, int totalW, string label, bool isOn, int y, Action onToggle)
        {
            Rectangle rowRect = new Rectangle(x, y, totalW, 24);
            using (SolidBrush tb = new SolidBrush(TextPrimary))
                g.DrawString(label, _fUi, tb, rowRect.X, rowRect.Y + 3);

            Rectangle sw = new Rectangle(rowRect.Right - 40, rowRect.Y + 3, 40, 18);
            PanelDashboardRenderer.FillRoundRect(g, sw, 9f, isOn ? Accent : SegEmpty, isOn ? Accent : BorderCol, 1f);

            int knobX = isOn ? sw.Right - 16 : sw.X + 2;
            PanelDashboardRenderer.FillRoundRect(g, new Rectangle(knobX, sw.Y + 2, 14, 14), 7f, isOn ? AccentFg : TextMuted, Color.Transparent, 0f);

            _buttons.Add(new HitButton { Id = id, Bounds = rowRect, IsContent = true, OnClick = onToggle });
        }

        #endregion

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_fanAnimTimer != null)
                {
                    _fanAnimTimer.Stop();
                    _fanAnimTimer.Dispose();
                }
                _dashRenderer.Dispose();
                _typographic.Dispose();
                _fBrand.Dispose();
                _fNav.Dispose();
                _fMicro.Dispose();
                _fTiny.Dispose();
                _fVal.Dispose();
                _fSub.Dispose();
                _fUi.Dispose();
                _fUiBold.Dispose();
                _fTitle.Dispose();
                if (_windowIcon != null) { _windowIcon.Dispose(); _windowIcon = null; }
                Region r = Region;
                if (r != null) { Region = null; r.Dispose(); }
            }
            base.Dispose(disposing);
        }
    }
}
