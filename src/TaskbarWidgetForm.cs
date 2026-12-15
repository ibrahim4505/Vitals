using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TempPulse
{
    /// <summary>
    /// Optional Windows 10 & Windows 11 taskbar-docked live sensor strip (UpdateLayeredWindow).
    /// Mirrors the user's selected tray sensors (MAX, CPU, GPU, RAM, FPS) directly inside the taskbar
    /// area beside TrayNotifyWnd without invasive Explorer injection. Supports horizontal drag,
    /// double-click auto-snap reset, left-click panel toggle, right-click menu, and automatic
    /// hiding when any fullscreen game or video covers the taskbar.
    /// </summary>
    public sealed class TaskbarWidgetForm : Form
    {
        private readonly StringFormat _typographic = StringFormat.GenericTypographic;
        private readonly NativeSensorEngine _engine;
        private readonly AppSettings _settings;
        private readonly Action _onLeftClick;
        private readonly Action<Point> _onRightClick;
        private readonly Action _onPositionChanged;
        private readonly uint _currentPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;

        private Bitmap _surface;
        private int _surfaceW;
        private int _surfaceH;
        private readonly Bitmap _measureBmp = new Bitmap(1, 1);

        private readonly Font _fLbl = new Font("Segoe UI", 9.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fVal = new Font("Segoe UI", 13.0f, FontStyle.Bold, GraphicsUnit.Pixel);

        private bool _dragging;
        private bool _dragMoved;
        private int _dragStartMouseX;
        private int _dragStartWinX;
        private int _lastX;
        private int _lastY;
        private bool _hiddenForFullscreen;
        private long _lastTopMostTicks;

        private UiThemePalette ActiveTheme { get { return VitalsThemes.Get(_settings.UiTheme); } }
        private Color BgTaskbar { get { return ActiveTheme.TaskbarBg; } }
        private Color BorderColor { get { return ActiveTheme.TaskbarBorder; } }
        private Color DividerColor { get { return ActiveTheme.TaskbarDivider; } }
        private Color AccentOrange { get { return ActiveTheme.Accent; } }
        private Color LabelColor { get { return ActiveTheme.TaskbarLabel; } }
        private Color CpuAccent { get { return ActiveTheme.IsLight ? Color.FromArgb(255, 2, 132, 199) : Color.FromArgb(255, 56, 189, 248); } }
        private Color GpuAccent { get { return ActiveTheme.IsLight ? Color.FromArgb(255, 5, 150, 105) : Color.FromArgb(255, 52, 211, 153); } }
        private Color RamAccent { get { return ActiveTheme.IsLight ? Color.FromArgb(255, 124, 58, 237) : Color.FromArgb(255, 167, 139, 250); } }
        private Color FpsAccent { get { return ActiveTheme.IsLight ? Color.FromArgb(255, 180, 118, 8) : Color.FromArgb(255, 251, 191, 36); } }

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_NOOWNERZORDER = 0x0200;
        private const uint SWP_NOSENDCHANGING = 0x0400;
        private const int SW_SHOWNOACTIVATE = 4;
        private const int ULW_ALPHA = 0x02;
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;
        private const uint MONITOR_DEFAULTTOPRIMARY = 1;

        public TaskbarWidgetForm(
            NativeSensorEngine engine,
            AppSettings settings,
            Action onLeftClick,
            Action<Point> onRightClick,
            Action onPositionChanged)
        {
            _engine = engine;
            _settings = settings;
            _onLeftClick = onLeftClick;
            _onRightClick = onRightClick;
            _onPositionChanged = onPositionChanged;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Cursor = Cursors.Hand;
            Width = 140;
            Height = 30;
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
                return cp;
            }
        }

        private const int SW_HIDE = 0;

        private void HideWidgetWindow()
        {
            if (IsHandleCreated && IsWindowVisible(Handle))
                ShowWindow(Handle, SW_HIDE);
        }

        public void SetWidgetVisible(bool visible)
        {
            if (IsDisposed) return;
            if (visible)
            {
                _hiddenForFullscreen = false;
                if (!IsHandleCreated) Show();
                if (!IsWindowVisible(Handle)) ShowWindow(Handle, SW_SHOWNOACTIVATE);
                RefreshData();
            }
            else
            {
                HideWidgetWindow();
            }
        }

        public void OnDisplayChanged()
        {
            if (IsDisposed) return;
            if (_settings.TaskbarWidgetEnabled && IsHandleCreated)
                RefreshData();
        }

        public void RefreshData()
        {
            if (IsDisposed) return;
            if (!_settings.TaskbarWidgetEnabled)
            {
                HideWidgetWindow();
                return;
            }

            if (IsFullscreenAppActive())
            {
                if (!_hiddenForFullscreen)
                {
                    _hiddenForFullscreen = true;
                    HideWidgetWindow();
                }
                return;
            }

            if (_hiddenForFullscreen)
            {
                _hiddenForFullscreen = false;
            }

            if (!IsHandleCreated)
                Show();
            if (!IsWindowVisible(Handle))
                ShowWindow(Handle, SW_SHOWNOACTIVATE);

            Rectangle trayRect, notifyRect;
            GetTaskbarBounds(out trayRect, out notifyRect);

            int targetH = Math.Max(28, Math.Min(36, trayRect.Height - 6));
            int targetW = MeasureWidth();

            EnsureSurface(targetW, targetH);
            using (Graphics g = Graphics.FromImage(_surface))
            {
                g.CompositingMode = CompositingMode.SourceOver;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                // Modern glass capsule surface with subtle depth gradient & crisp top highlight
                float rad = Math.Min(9f, (targetH - 2f) * 0.34f);
                RectangleF pillR = new RectangleF(0.5f, 0.5f, targetW - 1f, targetH - 1f);
                Color bgBase = BgTaskbar;
                int topShift = ActiveTheme.IsLight ? 8 : 10;
                int botShift = ActiveTheme.IsLight ? -6 : -4;
                Color bgTop = Color.FromArgb(bgBase.A,
                    Math.Max(0, Math.Min(255, bgBase.R + topShift)),
                    Math.Max(0, Math.Min(255, bgBase.G + topShift)),
                    Math.Max(0, Math.Min(255, bgBase.B + topShift)));
                Color bgBot = Color.FromArgb(bgBase.A,
                    Math.Max(0, Math.Min(255, bgBase.R + botShift)),
                    Math.Max(0, Math.Min(255, bgBase.G + botShift)),
                    Math.Max(0, Math.Min(255, bgBase.B + botShift)));

                using (GraphicsPath gp = CreatePillPath(pillR.X, pillR.Y, pillR.Width, pillR.Height, rad))
                {
                    using (LinearGradientBrush bg = new LinearGradientBrush(pillR, bgTop, bgBot, LinearGradientMode.Vertical))
                        g.FillPath(bg, gp);
                    using (Pen bp = new Pen(BorderColor, 1f))
                        g.DrawPath(bp, gp);
                }

                // Subtle top specular line for native Windows 11 Mica/Acrylic depth
                using (Pen gloss = new Pen(Color.FromArgb(ActiveTheme.IsLight ? 140 : 42, 255, 255, 255), 1f))
                    g.DrawLine(gloss, rad, 1.5f, targetW - rad, 1.5f);

                // Signature mini Vitals V mark on the left + subtle separator
                float logoSz = Math.Min(15f, targetH - 12f);
                VitalsBranding.DrawVLogo(g, new RectangleF(8f, (targetH - logoSz) * 0.5f, logoSz, logoSz));
                using (Pen sep = new Pen(DividerColor, 1f))
                    g.DrawLine(sep, 28f, 7f, 28f, targetH - 7f);

                LayoutMetrics(g, targetH, true);
            }

            int maxRight = (notifyRect.Width > 0 && notifyRect.Left > trayRect.Left + targetW + 16)
                ? (notifyRect.Left - 8)
                : (trayRect.Right - 180);
            if (maxRight < trayRect.Left + targetW + 8)
                maxRight = trayRect.Right - 8;

            int x;
            if (_settings.TaskbarWidgetOffsetX >= 0)
            {
                // Offset relative to trayRect.Left (works on negative-X monitors left of primary too)
                x = trayRect.Left + _settings.TaskbarWidgetOffsetX;
                if (x > trayRect.Right - targetW - 4) x = trayRect.Right - targetW - 4;
                if (x < trayRect.Left + 4) x = trayRect.Left + 4;
            }
            else
            {
                x = maxRight - targetW;
                if (x < trayRect.Left + 4) x = trayRect.Left + 4;
            }

            int y = trayRect.Top + (trayRect.Height - targetH) / 2;
            _lastX = x;
            _lastY = y;

            PresentLayeredBitmap(_surface, x, y, targetW, targetH);

            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_lastTopMostTicks == 0 || (now - _lastTopMostTicks) >= System.Diagnostics.Stopwatch.Frequency)
            {
                _lastTopMostTicks = now;
                SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                if (e.Clicks >= 2) return;
                _dragging = true;
                _dragMoved = false;
                _dragStartMouseX = Cursor.Position.X;
                _dragStartWinX = _lastX;
                Capture = true;
            }
            else if (e.Button == MouseButtons.Right)
            {
                if (IsHandleCreated)
                    try { SetForegroundWindow(Handle); } catch { }
                if (_onRightClick != null)
                    _onRightClick(Cursor.Position);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging) return;

            int dx = Cursor.Position.X - _dragStartMouseX;
            if (!_dragMoved && Math.Abs(dx) < 4) return;
            _dragMoved = true;

            Rectangle trayRect, notifyRect;
            GetTaskbarBounds(out trayRect, out notifyRect);
            int nextX = _dragStartWinX + dx;
            if (nextX < trayRect.Left + 4) nextX = trayRect.Left + 4;
            if (nextX > trayRect.Right - _surfaceW - 4) nextX = trayRect.Right - _surfaceW - 4;

            _settings.TaskbarWidgetOffsetX = Math.Max(0, nextX - trayRect.Left);
            _lastX = nextX;
            if (_surface != null)
                PresentLayeredBitmap(_surface, _lastX, _lastY, _surfaceW, _surfaceH);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || !_dragging) return;
            _dragging = false;
            Capture = false;

            if (_dragMoved)
            {
                if (_onPositionChanged != null) _onPositionChanged();
            }
            else
            {
                if (_onLeftClick != null) _onLeftClick();
            }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (_dragging && !Capture)
            {
                bool moved = _dragMoved;
                _dragging = false;
                _dragMoved = false;
                if (moved && _onPositionChanged != null)
                    _onPositionChanged();
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button == MouseButtons.Left)
            {
                _settings.TaskbarWidgetOffsetX = -1;
                if (_onPositionChanged != null) _onPositionChanged();
                RefreshData();
            }
        }

        private int MeasureWidth()
        {
            using (Graphics g = Graphics.FromImage(_measureBmp))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                return LayoutMetrics(g, 30, false);
            }
        }

        private static GraphicsPath CreatePillPath(float x, float y, float w, float h, float r)
        {
            GraphicsPath gp = new GraphicsPath();
            float d = Math.Min(r * 2f, Math.Min(w, h));
            gp.AddArc(x, y, d, d, 180, 90);
            gp.AddArc(x + w - d, y, d, d, 270, 90);
            gp.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            gp.AddArc(x, y + h - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        private int LayoutMetrics(Graphics g, int height, bool draw)
        {
            var snap = _engine.Snapshot;
            int warn = _settings.WarnThresholdC;
            int x = 35;
            bool hasItem = false;

            UiThemePalette th = ActiveTheme;
            if (_settings.TrayShowHighest)
            {
                string lbl;
                float t = _engine.GetPrimaryTemperature(TrayDisplayMode.Highest, out lbl);
                string txt = t >= 0f ? string.Format("{0:0}°", t) : "--";
                Color col = t >= 0f ? th.GetTempColor(t, warn) : LabelColor;
                float ratio = t >= 0f ? Math.Max(0f, Math.Min(1f, (t - 25f) / Math.Max(25f, warn - 25f))) : 0f;
                x = DrawChip(g, lbl, AccentOrange, txt, col, ratio, x, height, 28, ref hasItem, draw);
            }

            if (_settings.TrayShowCpu)
            {
                string txt = snap.Cpu.Available ? string.Format("{0:0}°", snap.Cpu.CurrentC) : "--";
                Color col = snap.Cpu.Available ? th.GetTempColor(snap.Cpu.CurrentC, warn) : LabelColor;
                float ratio = snap.Cpu.Available ? Math.Max(0f, Math.Min(1f, (snap.Cpu.CurrentC - 25f) / Math.Max(25f, warn - 25f))) : 0f;
                x = DrawChip(g, "CPU", CpuAccent, txt, col, ratio, x, height, 28, ref hasItem, draw);
            }

            if (_settings.TrayShowGpu)
            {
                string txt = snap.Gpu.Available ? string.Format("{0:0}°", snap.Gpu.CurrentC) : "--";
                Color col = snap.Gpu.Available ? th.GetTempColor(snap.Gpu.CurrentC, warn) : LabelColor;
                float ratio = snap.Gpu.Available ? Math.Max(0f, Math.Min(1f, (snap.Gpu.CurrentC - 25f) / Math.Max(25f, warn - 25f))) : 0f;
                x = DrawChip(g, "GPU", GpuAccent, txt, col, ratio, x, height, 28, ref hasItem, draw);
            }

            if (_settings.TrayShowRam)
            {
                string txt = snap.RamTotalGb > 0.1f ? string.Format(UiText.Get("%{0:0}"), snap.RamPercent) : "--";
                Color col = snap.RamPercent >= 90f ? th.StatusCritical : (snap.RamPercent >= 75f ? th.StatusWarm : th.TextPrimary);
                float ratio = snap.RamTotalGb > 0.1f ? Math.Max(0f, Math.Min(1f, snap.RamPercent / 100f)) : 0f;
                x = DrawChip(g, "RAM", RamAccent, txt, col, ratio, x, height, 32, ref hasItem, draw);
            }

            if (_settings.TrayShowFps)
            {
                string txt = snap.Fps >= 0 ? snap.Fps.ToString() : "--";
                Color col = snap.Fps >= 60 ? th.StatusCool : (snap.Fps >= 30 ? th.StatusWarm : (snap.Fps >= 0 ? th.StatusCritical : LabelColor));
                float ratio = snap.Fps >= 0 ? Math.Max(0f, Math.Min(1f, snap.Fps / 144f)) : 0f;
                x = DrawChip(g, "FPS", FpsAccent, txt, col, ratio, x, height, 30, ref hasItem, draw);
            }

            if (!hasItem)
            {
                string txt = snap.Cpu.Available ? string.Format("{0:0}°", snap.Cpu.CurrentC) : "--";
                Color col = snap.Cpu.Available ? th.GetTempColor(snap.Cpu.CurrentC, warn) : LabelColor;
                float ratio = snap.Cpu.Available ? Math.Max(0f, Math.Min(1f, (snap.Cpu.CurrentC - 25f) / Math.Max(25f, warn - 25f))) : 0f;
                x = DrawChip(g, "CPU", CpuAccent, txt, col, ratio, x, height, 28, ref hasItem, draw);
            }

            return Math.Max(94, x + 8);
        }

        private int DrawChip(
            Graphics g, string label, Color accentCol, string value, Color valColor, float fillRatio,
            int x, int height, int fixedValW, ref bool hasItem, bool draw)
        {
            if (hasItem)
            {
                if (draw)
                {
                    using (Pen p = new Pen(DividerColor, 1f))
                        g.DrawLine(p, x + 3, 7, x + 3, height - 7);
                }
                x += 11;
            }

            int chipStartX = x;
            // Live colored status dot
            float dotSz = 5f;
            float dotY = (height - 4f - dotSz) * 0.5f;
            if (draw)
            {
                using (SolidBrush db = new SolidBrush(accentCol))
                    g.FillEllipse(db, x, dotY, dotSz, dotSz);
            }
            x += 8;

            SizeF lblSz = g.MeasureString(label, _fLbl, 120, _typographic);
            int lw = (int)Math.Ceiling(lblSz.Width);
            float yLbl = (height - 4f - lblSz.Height) * 0.5f + 0.5f;
            if (draw)
            {
                using (SolidBrush lb = new SolidBrush(LabelColor))
                    g.DrawString(label, _fLbl, lb, x, yLbl, _typographic);
            }
            x += lw + 5;

            SizeF valSz = g.MeasureString(value, _fVal, 120, _typographic);
            int vw = Math.Max(fixedValW, (int)Math.Ceiling(valSz.Width));
            float yVal = (height - 4f - valSz.Height) * 0.5f - 0.5f;
            if (draw)
            {
                using (SolidBrush vb = new SolidBrush(valColor))
                    g.DrawString(value, _fVal, vb, x, yVal, _typographic);
            }
            x += vw + 2;

            // Signature ultra-slim live telemetry micro-bar along the bottom of each chip
            if (draw)
            {
                int barW = Math.Max(16, x - chipStartX - 2);
                int barY = height - 4;
                using (SolidBrush tr = new SolidBrush(Color.FromArgb(ActiveTheme.IsLight ? 55 : 70, ActiveTheme.TextMuted)))
                    g.FillRectangle(tr, chipStartX, barY, barW, 2);
                if (fillRatio > 0.01f)
                {
                    int fw = Math.Max(3, (int)Math.Round(barW * fillRatio));
                    using (SolidBrush fl = new SolidBrush(accentCol))
                        g.FillRectangle(fl, chipStartX, barY, fw, 2);
                }
            }

            hasItem = true;
            return x;
        }

        private bool IsFullscreenAppActive()
        {
            try
            {
                int state;
                if (SHQueryUserNotificationState(out state) == 0)
                {
                    // 2 = QUNS_BUSY (fullscreen app), 3 = QUNS_RUNNING_D3D_FULL_SCREEN
                    if (state == 2 || state == 3)
                        return true;
                }

                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero || (IsHandleCreated && fg == Handle)) return false;

                uint pid;
                GetWindowThreadProcessId(fg, out pid);
                if (pid == _currentPid) return false;

                IntPtr shellTray = FindWindow("Shell_TrayWnd", null);
                IntPtr desktop = GetDesktopWindow();
                IntPtr shell = GetShellWindow();
                if (fg == shellTray || fg == desktop || fg == shell) return false;

                RECT fgRc;
                if (!GetWindowRect(fg, out fgRc)) return false;

                Rectangle mon = GetPrimaryMonitorRect();
                if (mon.Width > 0 && mon.Height > 0 &&
                    fgRc.Left <= mon.Left && fgRc.Top <= mon.Top &&
                    fgRc.Right >= mon.Right && fgRc.Bottom >= mon.Bottom)
                {
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static Rectangle GetPrimaryMonitorRect()
        {
            try
            {
                IntPtr hMon = MonitorFromPoint(new POINT { x = 0, y = 0 }, MONITOR_DEFAULTTOPRIMARY);
                if (hMon != IntPtr.Zero)
                {
                    MONITORINFO mi = new MONITORINFO();
                    mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
                    if (GetMonitorInfo(hMon, ref mi))
                        return Rectangle.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom);
                }
            }
            catch { }
            Screen primary = Screen.PrimaryScreen;
            return primary != null ? primary.Bounds : new Rectangle(0, 0, 1920, 1080);
        }

        private static void GetTaskbarBounds(out Rectangle trayRect, out Rectangle notifyRect)
        {
            trayRect = Rectangle.Empty;
            notifyRect = Rectangle.Empty;
            try
            {
                IntPtr tray = FindWindow("Shell_TrayWnd", null);
                if (tray != IntPtr.Zero)
                {
                    RECT rt;
                    if (GetWindowRect(tray, out rt))
                    {
                        Rectangle r = Rectangle.FromLTRB(rt.Left, rt.Top, rt.Right, rt.Bottom);
                        if (r.Width > r.Height && r.Height >= 24 && r.Height <= 120)
                        {
                            trayRect = r;
                            IntPtr notify = FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", null);
                            if (notify != IntPtr.Zero)
                            {
                                RECT rn;
                                if (GetWindowRect(notify, out rn))
                                    notifyRect = Rectangle.FromLTRB(rn.Left, rn.Top, rn.Right, rn.Bottom);
                            }
                            return;
                        }
                    }
                }
            }
            catch { }

            Screen primary = Screen.PrimaryScreen;
            Rectangle b = primary != null ? primary.Bounds : new Rectangle(0, 0, 1920, 1080);
            Rectangle wa = primary != null ? primary.WorkingArea : new Rectangle(0, 0, 1920, 1040);
            int barH = b.Bottom - wa.Bottom;
            if (barH < 28 || barH > 100) barH = 40;
            trayRect = new Rectangle(b.Left, b.Bottom - barH, b.Width, barH);
            notifyRect = new Rectangle(b.Right - 180, b.Bottom - barH, 180, barH);
        }

        private void EnsureSurface(int w, int h)
        {
            if (_surface != null && _surfaceW == w && _surfaceH == h)
                return;
            if (_surface != null) { _surface.Dispose(); _surface = null; }
            _surface = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            _surfaceW = w;
            _surfaceH = h;
        }

        private void PresentLayeredBitmap(Bitmap bitmap, int x, int y, int width, int height)
        {
            IntPtr screenDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;

            try
            {
                screenDc = GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) return;
                memDc = CreateCompatibleDC(screenDc);
                if (memDc == IntPtr.Zero) return;
                hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
                if (hBitmap == IntPtr.Zero) return;
                oldBitmap = SelectObject(memDc, hBitmap);

                SIZE size = new SIZE { cx = width, cy = height };
                POINT ptSrc = new POINT { x = 0, y = 0 };
                POINT ptDst = new POINT { x = x, y = y };
                BLENDFUNCTION blend = new BLENDFUNCTION
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = AC_SRC_ALPHA
                };

                UpdateLayeredWindow(Handle, screenDc, ref ptDst, ref size, memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                if (oldBitmap != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldBitmap);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_surface != null) { _surface.Dispose(); _surface = null; }
                _measureBmp.Dispose();
                _typographic.Dispose();
                _fLbl.Dispose();
                _fVal.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Win32 P/Invoke

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int cx; public int cy; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(
            IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string lclassName, string windowTitle);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetShellWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int pquns);

        #endregion
    }
}
