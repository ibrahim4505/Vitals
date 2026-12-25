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
    /// Per-pixel ARGB hardware-composited (UpdateLayeredWindow) in-game HUD.
    /// Background is sleek translucent glass (~58% alpha) while all text, numbers,
    /// and the frametime graph render at 100% solid vibrant alpha with bold fonts.
    /// Click-through, non-activating, flush-corner seated, and zero-interference with 3DMark/games.
    /// </summary>
    public sealed class OverlayForm : Form
    {
        // Point-based drawing uses the supplied coordinates as the top-left corner.
        // Keep layout independent of centered text formats used by icons and other controls.
        internal static StringFormat CreateHudFormat(StringAlignment alignment)
        {
            return new StringFormat(StringFormatFlags.NoWrap | StringFormatFlags.NoClip | StringFormatFlags.FitBlackBox)
            {
                Alignment = alignment,
                LineAlignment = StringAlignment.Near,
                Trimming = StringTrimming.None
            };
        }
        private readonly NativeSensorEngine _engine;
        private readonly AppSettings _settings;
        private readonly uint _currentPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        private long _lastReSeatTicks;
        private bool _internalZOrderAdjust;

        // Reusable offscreen premultiplied ARGB surface (recreated only on size change -> zero GC churn)
        private Bitmap _surface;
        private IntPtr _memDc;
        private IntPtr _dibSection;
        private IntPtr _oldDib;
        private IntPtr _dibBits;
        private int _surfaceW;
        private int _surfaceH;
        private readonly Bitmap _measureBmp = new Bitmap(1, 1);

        // Dynamic vector-crisp fonts rebuilt when HudScalePercent (75/100/125/150) changes
        private int _appliedScalePercent;
        private float _scale = 1.0f;
        private Font _fLabel;
        private Font _fFpsVal;
        private Font _fVal;
        private Font _fSubBold;
        private Font _fTinyBold;

        // Dynamic active Vitals UI theme surface palette (scaled by HudBgOpacityPercent; text stays 100% crisp)
        private UiThemePalette ActiveTheme { get { return VitalsThemes.Get(_settings.UiTheme); } }
        private Color BgGlass { get { return ApplyHudBgOpacity(ActiveTheme.HudBgGlass, _settings.HudBgOpacityPercent); } }
        private Color BgGraph { get { return ApplyHudBgOpacity(ActiveTheme.HudBgGraph, _settings.HudBgOpacityPercent); } }
        private Color BorderGlass { get { return ApplyHudBgOpacity(ActiveTheme.HudBorder, _settings.HudBgOpacityPercent); } }
        private Color DividerGlass { get { return ActiveTheme.HudDivider; } }

        internal static Color ApplyHudBgOpacity(Color themeColor, int opacityPercent)
        {
            int p = Math.Max(0, Math.Min(100, opacityPercent));
            if (p == 0) return Color.FromArgb(0, themeColor.R, themeColor.G, themeColor.B);
            if (p == AppSettings.DefaultHudBgOpacity) return themeColor;
            int alpha;
            if (p < AppSettings.DefaultHudBgOpacity)
                alpha = (int)Math.Round(themeColor.A * (p / (double)AppSettings.DefaultHudBgOpacity));
            else
                alpha = (int)Math.Round(themeColor.A + (255 - themeColor.A) * ((p - AppSettings.DefaultHudBgOpacity) / (double)(100 - AppSettings.DefaultHudBgOpacity)));
            alpha = Math.Max(0, Math.Min(255, alpha));
            return Color.FromArgb(alpha, themeColor.R, themeColor.G, themeColor.B);
        }

        // 100% solid (255 alpha) refined high-legibility HUD foreground colors
        private Color LabelColor { get { return ActiveTheme.HudLabel; } }
        private Color ValueColor { get { return ActiveTheme.HudValue; } }
        private static readonly Color VividGreen = Color.FromArgb(255, 52, 211, 153);   // #34D399 Emerald
        private static readonly Color VividYellow = Color.FromArgb(255, 250, 204, 21);  // #FACC15 Amber-Gold
        private static readonly Color VividOrange = Color.FromArgb(255, 251, 146, 60);  // #FB923C Signal Orange
        private static readonly Color VividRed = Color.FromArgb(255, 244, 63, 94);      // #F43F5E Crisp Crimson
        private static readonly Color WattColor = Color.FromArgb(255, 251, 191, 36);    // #FBBF24 Warm Power Gold
        private static readonly Color FanColor = Color.FromArgb(255, 56, 189, 248);     // #38BDF8 Sky Cyan
        private Color ShadowColor { get { return ActiveTheme.HudShadow; } }
        private readonly StringFormat _leftFormat;
        private readonly StringFormat _rightFormat;
        private readonly SolidBrush _shadowBrush = new SolidBrush(Color.Black);
        private readonly SolidBrush _textBrush = new SolidBrush(Color.White);

        // Bounded by position, never by the number of distinct FPS or clock values.
        private struct TokenWidth
        {
            public string Text;
            public Font Font;
            public int Width;
        }
        private readonly TokenWidth[] _stripWidths = new TokenWidth[48];
        private int _tokenIndex;

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_NOOWNERZORDER = 0x0200;
        private const uint SWP_NOSENDCHANGING = 0x0400;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const int SW_SHOWNOACTIVATE = 4;
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const uint GW_HWNDPREV = 3;
        private const uint MONITOR_DEFAULTTOPRIMARY = 1;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_WINDOWPOSCHANGING = 0x0046;
        private const int WM_DPICHANGED = 0x02E0;
        private const int ULW_ALPHA = 0x02;
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;

        private bool _moveMode;
        private readonly float[] _graphSamples = new float[FpsTracker.FrameTimeHistoryCapacity];
        private PointF[] _graphPoints;
        private bool _draggingHud;
        private Point _dragStartMouse;
        private Point _dragStartHud;
        private Point _lastPresentedPos;
        private Action _onMoveModeChanged;

        public bool IsMoveMode { get { return _moveMode; } }

        public OverlayForm(NativeSensorEngine engine, AppSettings settings, Action onMoveModeChanged = null)
        {
            _leftFormat = CreateHudFormat(StringAlignment.Near);
            _rightFormat = CreateHudFormat(StringAlignment.Far);
            _engine = engine;
            _settings = settings;
            _onMoveModeChanged = onMoveModeChanged;

            EnsureFonts();

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            Width = 212;
            Height = 138;
        }

        public void SetMoveMode(bool enabled)
        {
            if (_moveMode == enabled) return;
            _moveMode = enabled;
            _draggingHud = false;
            Capture = false;

            if (_moveMode)
            {
                if (!_settings.OverlayEnabled)
                {
                    _settings.OverlayEnabled = true;
                    _settings.Save();
                }
                if (!IsHandleCreated) Show();
                if (!IsWindowVisible(Handle)) ShowWindow(Handle, SW_SHOWNOACTIVATE);

                int ex = GetWindowLong(Handle, GWL_EXSTYLE);
                ex &= ~(WS_EX_TRANSPARENT | WS_EX_NOACTIVATE);
                ex |= (WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST);
                SetWindowLong(Handle, GWL_EXSTYLE, ex);
                SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_FRAMECHANGED);
                Activate();
                Cursor = Cursors.SizeAll;
            }
            else
            {
                Cursor = Cursors.Default;
                if (IsHandleCreated)
                {
                    int ex = GetWindowLong(Handle, GWL_EXSTYLE);
                    ex |= (WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST);
                    SetWindowLong(Handle, GWL_EXSTYLE, ex);
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                }
            }

            if (_settings.OverlayEnabled && IsHandleCreated)
            {
                RenderAndPosition();
                EnsureOverlayTopMost(true);
            }
            if (_onMoveModeChanged != null) _onMoveModeChanged();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!_moveMode) return;
            if (e.Button == MouseButtons.Right)
            {
                SetMoveMode(false);
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                _draggingHud = true;
                _dragStartMouse = Cursor.Position;
                _dragStartHud = _lastPresentedPos;
                Capture = true;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_moveMode || !_draggingHud || _surface == null) return;

            Point cur = Cursor.Position;
            int nx = _dragStartHud.X + (cur.X - _dragStartMouse.X);
            int ny = _dragStartHud.Y + (cur.Y - _dragStartMouse.Y);

            Rectangle mon = Screen.FromPoint(cur).Bounds;
            if (mon.Width <= 0 || mon.Height <= 0)
                mon = Screen.PrimaryScreen.Bounds;
            if (nx > mon.Right - _surfaceW) nx = mon.Right - _surfaceW;
            if (ny > mon.Bottom - _surfaceH) ny = mon.Bottom - _surfaceH;
            if (nx < mon.Left) nx = mon.Left;
            if (ny < mon.Top) ny = mon.Top;

            _settings.HudCorner = OverlayCorner.Custom;
            _settings.HudCustomX = nx;
            _settings.HudCustomY = ny;
            _lastPresentedPos = new Point(nx, ny);
            // Move layered window without re-allocating/uploading HBITMAP on every mouse pixel
            if (IsHandleCreated)
            {
                SetWindowPos(Handle, IntPtr.Zero, nx, ny, 0, 0,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_draggingHud && e.Button == MouseButtons.Left)
            {
                _draggingHud = false;
                Capture = false;
                _settings.Save();
                if (_onMoveModeChanged != null) _onMoveModeChanged();
            }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (_draggingHud && !Capture)
            {
                _draggingHud = false;
                _settings.Save();
                if (_onMoveModeChanged != null) _onMoveModeChanged();
            }
        }

        private bool _allowRealClose;

        // Alt+F4 while the HUD is being moved only ends the move. Without its window every later refresh would fail.
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowRealClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                SetMoveMode(false);
                return;
            }
            base.OnFormClosing(e);
        }

        public void ForceClose()
        {
            _allowRealClose = true;
            Close();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (_moveMode && e.KeyCode == Keys.Escape)
            {
                SetMoveMode(false);
            }
        }

        private int S(int px)
        {
            return Math.Max(1, (int)Math.Round(px * _scale));
        }

        private int S0(int px)
        {
            return (int)Math.Round(px * _scale);
        }

        private void EnsureFonts()
        {
            int targetScale = _settings.HudScalePercent;
            if (targetScale < 70) targetScale = 70;
            if (targetScale > 200) targetScale = 200;

            if (_appliedScalePercent == targetScale && _fLabel != null)
                return;

            Array.Clear(_stripWidths, 0, _stripWidths.Length);
            DisposeFonts();
            _appliedScalePercent = targetScale;
            _scale = targetScale / 100f;

            _fLabel = new Font("Segoe UI", 12.0f * _scale, FontStyle.Bold, GraphicsUnit.Pixel);
            _fFpsVal = new Font("Segoe UI", 17.0f * _scale, FontStyle.Bold, GraphicsUnit.Pixel);
            _fVal = new Font("Segoe UI", 13.8f * _scale, FontStyle.Bold, GraphicsUnit.Pixel);
            _fSubBold = new Font("Segoe UI", 13.0f * _scale, FontStyle.Bold, GraphicsUnit.Pixel);
            _fTinyBold = new Font("Segoe UI", 11.5f * _scale, FontStyle.Bold, GraphicsUnit.Pixel);
        }

        private void DisposeFonts()
        {
            if (_fLabel != null) { _fLabel.Dispose(); _fLabel = null; }
            if (_fFpsVal != null) { _fFpsVal.Dispose(); _fFpsVal = null; }
            if (_fVal != null) { _fVal.Dispose(); _fVal = null; }
            if (_fSubBold != null) { _fSubBold.Dispose(); _fSubBold = null; }
            if (_fTinyBold != null) { _fTinyBold.Dispose(); _fTinyBold = null; }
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
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED (required for UpdateLayeredWindow)
                cp.ExStyle |= 0x00000020; // WS_EX_TRANSPARENT (click-through)
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW (hide from Alt+Tab)
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE (never steal focus)
                cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
                return cp;
            }
        }

        internal static bool HasVisibleHudContent(AppSettings s, SystemSnapshot snap, bool moveMode)
        {
            if (s == null || snap == null) return false;
            if (s.ShowFps || s.ShowFps1Percent || s.ShowFrametimeGraph || s.ShowFrametimeMs ||
                s.ShowGpuTemp || s.ShowGpuLoad || s.ShowGpuClock || s.ShowGpuWatt || s.ShowGpuFan || s.ShowGpuName ||
                s.ShowCpuTemp || s.ShowCpuLoad || s.ShowCpuClock || s.ShowCpuWatt || s.ShowCpuFan || s.ShowCpuName ||
                s.ShowVram || s.ShowVramClock || s.ShowRam || s.ShowRamTemp || s.ShowPchTemp || s.ShowDeviceName)
                return true;

            bool gpuAwake = snap.Gpu != null && snap.Gpu.Available;
            if (s.ShowGpuHotSpot && (snap.GpuHotSpotAvailable || !gpuAwake || moveMode)) return true;
            if (s.ShowGpuVramTemp && (snap.GpuVramTempAvailable || !gpuAwake || moveMode)) return true;
            return false;
        }

        public void SetOverlayVisible(bool visible)
        {
            if (visible && HasVisibleHudContent(_settings, _engine.Snapshot, _moveMode))
            {
                if (!Visible)
                {
                    Show();
                }
                if (!IsWindowVisible(Handle))
                {
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                }
                RenderAndPosition();
                EnsureOverlayTopMost(true);
            }
            else
            {
                if (_moveMode && !visible)
                {
                    SetMoveMode(false);
                }
                if (Visible)
                {
                    Hide();
                }
            }
        }

        public void OnDisplayChanged()
        {
            if (_settings.OverlayEnabled && IsHandleCreated)
            {
                RenderAndPosition();
                EnsureOverlayTopMost(true);
            }
        }

        public void RefreshData()
        {
            if (!_settings.OverlayEnabled || !HasVisibleHudContent(_settings, _engine.Snapshot, _moveMode))
            {
                if (Visible) Hide();
                return;
            }

            if (!IsHandleCreated)
            {
                Show();
            }

            if (!IsWindowVisible(Handle))
            {
                int ex = GetWindowLong(Handle, GWL_EXSTYLE);
                int desired = _moveMode
                    ? ((ex | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST) & ~(WS_EX_TRANSPARENT | WS_EX_NOACTIVATE))
                    : (ex | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST);
                if (ex != desired)
                {
                    SetWindowLong(Handle, GWL_EXSTYLE, desired);
                }
                ShowWindow(Handle, SW_SHOWNOACTIVATE);
            }

            RenderAndPosition();
            EnsureOverlayTopMost(false);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_WINDOWPOSCHANGING && !_internalZOrderAdjust && _settings.OverlayEnabled && IsHandleCreated && m.LParam != IntPtr.Zero)
            {
                try
                {
                    WINDOWPOS wp = (WINDOWPOS)Marshal.PtrToStructure(m.LParam, typeof(WINDOWPOS));
                    if ((wp.flags & SWP_NOZORDER) == 0 && wp.hwndInsertAfter != HWND_TOPMOST && wp.hwndInsertAfter != IntPtr.Zero)
                    {
                        bool isOwnWindow = false;
                        if (wp.hwndInsertAfter != HWND_NOTOPMOST && wp.hwndInsertAfter.ToInt64() > 0)
                        {
                            uint insertPid;
                            GetWindowThreadProcessId(wp.hwndInsertAfter, out insertPid);
                            isOwnWindow = (insertPid == _currentPid);
                        }
                        if (!isOwnWindow)
                        {
                            wp.hwndInsertAfter = HWND_TOPMOST;
                            Marshal.StructureToPtr(wp, m.LParam, false);
                        }
                    }
                }
                catch { }
            }

            base.WndProc(ref m);

            if ((m.Msg == WM_DISPLAYCHANGE || m.Msg == WM_DPICHANGED) && _settings.OverlayEnabled && IsHandleCreated)
            {
                RenderAndPosition();
                EnsureOverlayTopMost(true);
            }
        }

        internal static bool RectsOverlap(int l1, int t1, int r1, int b1, int l2, int t2, int r2, int b2)
        {
            if (l1 >= r1 || t1 >= b1 || l2 >= r2 || t2 >= b2) return false;
            return l1 < r2 && r1 > l2 && t1 < b2 && b1 > t2;
        }

        private bool IsCoveredByExternalWindow()
        {
            RECT hudRect;
            if (!GetWindowRect(Handle, out hudRect) || hudRect.Right <= hudRect.Left || hudRect.Bottom <= hudRect.Top)
                return false;

            IntPtr cur = Handle;
            for (int i = 0; i < 24; i++)
            {
                cur = GetWindow(cur, GW_HWNDPREV);
                if (cur == IntPtr.Zero) return false;
                if (!IsWindowVisible(cur)) continue;

                uint pid;
                GetWindowThreadProcessId(cur, out pid);
                if (pid == 0 || pid == _currentPid) continue;

                RECT rc;
                if (GetWindowRect(cur, out rc) &&
                    RectsOverlap(hudRect.Left, hudRect.Top, hudRect.Right, hudRect.Bottom, rc.Left, rc.Top, rc.Right, rc.Bottom))
                {
                    return true;
                }
            }
            return false;
        }

        private void EnsureOverlayTopMost(bool force)
        {
            if (!IsHandleCreated) return;
            try
            {
                bool lostTopMost = (GetWindowLong(Handle, GWL_EXSTYLE) & WS_EX_TOPMOST) == 0;
                bool covered = IsCoveredByExternalWindow();
                if (!force && !lostTopMost && !covered)
                    return;

                SetWindowPos(
                    Handle,
                    HWND_TOPMOST,
                    0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING);

                if (IsCoveredByExternalWindow())
                {
                    long now = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (_lastReSeatTicks == 0 || (now - _lastReSeatTicks) >= System.Diagnostics.Stopwatch.Frequency / 2)
                    {
                        _lastReSeatTicks = now;
                        _internalZOrderAdjust = true;
                        try
                        {
                            SetWindowPos(
                                Handle,
                                HWND_NOTOPMOST,
                                0, 0, 0, 0,
                                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING);
                            SetWindowPos(
                                Handle,
                                HWND_TOPMOST,
                                0, 0, 0, 0,
                                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING);
                        }
                        finally
                        {
                            _internalZOrderAdjust = false;
                        }
                    }
                }
            }
            catch
            {
                // Non-fatal
            }
        }

        private void RenderAndPosition()
        {
            if (!IsHandleCreated) return;

            Rectangle area = HudArea();
            Bitmap frame = RenderFrame(area.Size, _moveMode);
            Point pos = _draggingHud ? _lastPresentedPos : ComputeCornerPosition(area, frame.Width, frame.Height);
            _lastPresentedPos = pos;
            PresentLayeredBitmap(frame, pos.X, pos.Y, frame.Width, frame.Height);
        }

        // The overlay owns the reusable bitmap. Tests use the same paint path as the live window.
        internal Bitmap RenderFrame(Size available, bool moving)
        {
            EnsureFonts();
            _settings.EnsureAtLeastOneHudMetric();
            bool isStrip = _settings.HudLayout == OverlayLayout.Strip;
            int targetW;
            int targetH;

            if (isStrip)
            {
                targetH = S(30);
                targetW = MeasureStripWidth();
            }
            else
            {
                ComputeBoxSize(out targetW, out targetH);
            }

            Size fit = FitHud(targetW, targetH, available);
            EnsureSurface(fit.Width, fit.Height);

            using (Graphics g = Graphics.FromImage(_surface))
            {
                g.CompositingMode = CompositingMode.SourceOver;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                if (fit.Width != targetW || fit.Height != targetH)
                    g.ScaleTransform((float)fit.Width / targetW, (float)fit.Height / targetH);

                // Translucent dark glass background + subtle 1px border (omitted cleanly at 0% opacity;
                // keep a faint 24-alpha hit-test fill during Move Mode so 0% opacity HUD remains draggable)
                Color bgGlass = BgGlass;
                if (moving && bgGlass.A < 24)
                    bgGlass = Color.FromArgb(24, bgGlass.R, bgGlass.G, bgGlass.B);
                if (bgGlass.A > 0)
                {
                    using (SolidBrush bg = new SolidBrush(bgGlass))
                        g.FillRectangle(bg, 0, 0, targetW, targetH);
                }
                Color borderGlass = BorderGlass;
                if (borderGlass.A > 0)
                {
                    using (Pen border = new Pen(borderGlass, 1f))
                        g.DrawRectangle(border, 0, 0, targetW - 1, targetH - 1);
                }

                if (isStrip)
                    PaintStripMode(g, targetW, targetH);
                else
                    PaintBoxMode(g, targetW, targetH);

                // Clear visual indicator while unlocked in Free-Drag Move Mode
                if (moving)
                {
                    using (Pen movePen = new Pen(ActiveTheme.Accent, 2f))
                    {
                        movePen.DashStyle = DashStyle.Dash;
                        g.DrawRectangle(movePen, 1, 1, targetW - 3, targetH - 3);
                    }
                }
            }

            return _surface;
        }

        private void EnsureSurface(int w, int h)
        {
            if (_surface != null && _surfaceW == w && _surfaceH == h)
                return;

            ReleaseSurface();

            try
            {
                IntPtr screenDc = GetDC(IntPtr.Zero);
                try
                {
                    if (screenDc != IntPtr.Zero)
                        _memDc = CreateCompatibleDC(screenDc);
                }
                finally
                {
                    if (screenDc != IntPtr.Zero)
                        ReleaseDC(IntPtr.Zero, screenDc);
                }

                if (_memDc != IntPtr.Zero)
                {
                    BITMAPINFOHEADER bih = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                        biWidth = w,
                        biHeight = -h, // top-down DIB matching GDI+ scanline order
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0 // BI_RGB
                    };
                    IntPtr bits;
                    _dibSection = CreateDIBSection(_memDc, ref bih, 0, out bits, IntPtr.Zero, 0);
                    if (_dibSection != IntPtr.Zero && bits != IntPtr.Zero)
                    {
                        _dibBits = bits;
                        _oldDib = SelectObject(_memDc, _dibSection);
                        if (_oldDib != IntPtr.Zero)
                        {
                            _surface = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, _dibBits);
                            _surfaceW = w;
                            _surfaceH = h;
                            return;
                        }
                    }
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }

            ReleaseSurface();
            _surface = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            _surfaceW = w;
            _surfaceH = h;
        }

        private void ReleaseSurface()
        {
            if (_surface != null)
            {
                _surface.Dispose();
                _surface = null;
            }
            if (_oldDib != IntPtr.Zero && _memDc != IntPtr.Zero)
            {
                SelectObject(_memDc, _oldDib);
                _oldDib = IntPtr.Zero;
            }
            if (_dibSection != IntPtr.Zero)
            {
                DeleteObject(_dibSection);
                _dibSection = IntPtr.Zero;
            }
            if (_memDc != IntPtr.Zero)
            {
                DeleteDC(_memDc);
                _memDc = IntPtr.Zero;
            }
            _dibBits = IntPtr.Zero;
            _surfaceW = 0;
            _surfaceH = 0;
        }

        internal bool HasPersistentDib { get { return _memDc != IntPtr.Zero && _dibSection != IntPtr.Zero; } }
        internal Bitmap EnsureSurfaceForTest(int w, int h) { EnsureSurface(w, h); return _surface; }

        private static void GetPrimaryMonitorBounds(out Rectangle bounds, out Rectangle workArea)
        {
            try
            {
                IntPtr hMon = MonitorFromPoint(new POINT { x = 0, y = 0 }, MONITOR_DEFAULTTOPRIMARY);
                if (hMon != IntPtr.Zero)
                {
                    MONITORINFO mi = new MONITORINFO();
                    mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
                    if (GetMonitorInfo(hMon, ref mi))
                    {
                        bounds = Rectangle.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom);
                        workArea = Rectangle.FromLTRB(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
                        if (bounds.Width > 0 && bounds.Height > 0)
                            return;
                    }
                }
            }
            catch { }

            int sw = GetSystemMetrics(0);
            int sh = GetSystemMetrics(1);
            if (sw > 0 && sh > 0)
            {
                bounds = new Rectangle(0, 0, sw, sh);
                workArea = bounds;
                return;
            }

            bounds = Screen.PrimaryScreen.Bounds;
            workArea = Screen.PrimaryScreen.WorkingArea;
        }

        internal static Size FitHud(int w, int h, Size area)
        {
            if (w <= area.Width && h <= area.Height) return new Size(w, h);
            double ratio = Math.Min((double)area.Width / w, (double)area.Height / h);
            return new Size(Math.Max(1, (int)Math.Round(w * ratio)),
                            Math.Max(1, (int)Math.Round(h * ratio)));
        }

        private Rectangle HudArea()
        {
            if (_draggingHud) return Screen.FromPoint(Cursor.Position).Bounds;
            if (_settings.HudCorner == OverlayCorner.Custom &&
                _settings.HudCustomX != int.MinValue && _settings.HudCustomY != int.MinValue)
                return Screen.FromPoint(new Point(_settings.HudCustomX, _settings.HudCustomY)).Bounds;

            Rectangle bounds, wa;
            GetPrimaryMonitorBounds(out bounds, out wa);
            bool bottom = _settings.HudCorner == OverlayCorner.BottomRight ||
                          _settings.HudCorner == OverlayCorner.BottomLeft;
            return bottom && wa.Width > 0 && wa.Height > 0 ? wa : bounds;
        }

        private Point ComputeCornerPosition(Rectangle bounds, int w, int h)
        {
            int x;
            int y;

            switch (_settings.HudCorner)
            {
                case OverlayCorner.Custom:
                    x = _settings.HudCustomX;
                    y = _settings.HudCustomY;
                    if (x == int.MinValue || y == int.MinValue) goto default;
                    break;
                case OverlayCorner.TopLeft:
                    x = bounds.Left;
                    y = bounds.Top;
                    break;
                case OverlayCorner.TopCenter:
                    x = bounds.Left + (bounds.Width - w) / 2;
                    y = bounds.Top;
                    break;
                case OverlayCorner.BottomRight:
                    x = bounds.Right - w;
                    y = bounds.Bottom - h;
                    break;
                case OverlayCorner.BottomLeft:
                    x = bounds.Left;
                    y = bounds.Bottom - h;
                    break;
                default: // TopRight — flush to corner
                    x = bounds.Right - w;
                    y = bounds.Top;
                    break;
            }
            if (x > bounds.Right - w) x = bounds.Right - w;
            if (y > bounds.Bottom - h) y = bounds.Bottom - h;
            if (x < bounds.Left) x = bounds.Left;
            if (y < bounds.Top) y = bounds.Top;
            return new Point(x, y);
        }

        private int MeasureStripWidth()
        {
            // Zero-allocation exact width measurement so there is ZERO empty gap on either side
            using (Graphics g = Graphics.FromImage(_measureBmp))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                return LayoutStrip(g, false);
            }
        }

        private void PaintStripMode(Graphics g, int w, int h)
        {
            LayoutStrip(g, true);
        }

        private int LayoutStrip(Graphics g, bool draw)
        {
            _tokenIndex = 0;
            var snap = _engine.Snapshot;
            int warn = _settings.WarnThresholdC;
            int x = S(9);
            int ty = S(6);
            bool hasSection = false;

            _settings.NormalizeHudOrder();
            for (int sIdx = 0; sIdx < _settings.HudOrder.Count; sIdx++)
            {
                switch (_settings.HudOrder[sIdx])
                {
                    case HudSection.Perf:
                        {
                            bool hasPerf = _settings.ShowFps || _settings.ShowFps1Percent ||
                                           _settings.ShowFrametimeGraph || _settings.ShowFrametimeMs;
                            if (!hasPerf) break;

                            if (hasSection) x = StripDivider(g, x + S(2), draw);
                            string fpsText;
                            Color fpsColor;
                            GetFpsDisplay(snap, out fpsText, out fpsColor);
                            bool hasPerfItem = false;

                            if (_settings.ShowFps)
                            {
                                x = InlineToken(g, "FPS", _fLabel, LabelColor, x, ty + S0(1), S(5), draw);
                                x = InlineFixedLeftToken(g, fpsText, _fVal, fpsColor, x, ty, S(38), S(4), draw);
                                hasPerfItem = true;
                            }

                            if (_settings.ShowFps1Percent)
                            {
                                if (hasPerfItem) x = StripSubDivider(g, x, draw);
                                bool hasLow = snap.Fps >= 0 && snap.FpsOnePercentLow > 0;
                                string lowText = hasLow ? snap.FpsOnePercentLow.ToString() : "--";
                                Color lowCol = hasLow ? GetFpsColor(snap.FpsOnePercentLow) : LabelColor;
                                x = InlineToken(g, UiText.Get("%1 FPS"), _fLabel, LabelColor, x, ty + S0(1), S(5), draw);
                                x = InlineFixedLeftToken(g, lowText, _fVal, lowCol, x, ty, S(36), S(4), draw);
                                hasPerfItem = true;
                            }

                            if (_settings.ShowFrametimeGraph)
                            {
                                if (hasPerfItem) x = StripSubDivider(g, x, draw);
                                Rectangle graphRect = new Rectangle(x, S(6), S(116), S(18));
                                if (draw)
                                    DrawFrametimeGraph(g, graphRect, snap, fpsColor);
                                x = graphRect.Right + S(6);
                                hasPerfItem = true;
                            }

                            if (_settings.ShowFrametimeMs)
                            {
                                if (hasPerfItem && !_settings.ShowFrametimeGraph) x = StripSubDivider(g, x, draw);
                                bool hasMs = snap.Fps >= 0 && snap.FrameTimeMs > 0f;
                                string stripMs = hasMs ? string.Format("{0:0.0}ms", snap.FrameTimeMs) : "--ms";
                                Color stripMsColor = hasMs ? ValueColor : LabelColor;
                                x = InlineFixedLeftToken(g, stripMs, _fSubBold, stripMsColor, x, ty + S0(1), S(50), S(4), draw);
                            }

                            hasSection = true;
                            break;
                        }

                    case HudSection.Gpu:
                        {
                            // Show immediately as "--" while GPU is sleeping (Optimus D3) or in MoveMode; hide only when GPU is awake and sensor is unsupported
                            bool showHs = _settings.ShowGpuHotSpot && (snap.GpuHotSpotAvailable || !snap.Gpu.Available || _moveMode);
                            bool hasGpuMetrics = _settings.ShowGpuTemp || showHs || _settings.ShowGpuLoad ||
                                                 _settings.ShowGpuClock || _settings.ShowGpuWatt;
                            if (!hasGpuMetrics && !_settings.ShowGpuName) break;

                            if (hasSection) x = StripDivider(g, x + S(2), draw);
                            string gLbl = (_settings.ShowGpuName && !string.IsNullOrEmpty(snap.GpuShortName)) ? snap.GpuShortName : "GPU";
                            x = InlineToken(g, gLbl, _fLabel, LabelColor, x, ty + S0(1), hasGpuMetrics ? S(5) : S(4), draw);

                            if (_settings.ShowGpuTemp)
                            {
                                string gt = snap.Gpu.Available ? string.Format("{0:0}°", snap.Gpu.CurrentC) : "--";
                                Color gc = snap.Gpu.Available ? GetVividTempColor(snap.Gpu.CurrentC, warn) : LabelColor;
                                x = InlineFixedLeftToken(g, gt, _fVal, gc, x, ty, S(34), S(5), draw);
                            }
                            if (showHs)
                            {
                                bool hsLive = snap.Gpu.Available && snap.GpuHotSpotAvailable;
                                string hst = hsLive ? string.Format("{0:0}°", snap.GpuHotSpotC) : "--";
                                Color hsc = hsLive ? GetVividTempColor(snap.GpuHotSpotC, warn + 10) : LabelColor;
                                x = InlineToken(g, "HS", _fLabel, LabelColor, x, ty + S0(1), S(3), draw);
                                x = InlineFixedLeftToken(g, hst, _fVal, hsc, x, ty, S(34), S(5), draw);
                            }
                            if (_settings.ShowGpuLoad)
                            {
                                string gl = snap.GpuLoadAvailable ? string.Format(UiText.Get("%{0:0}"), snap.GpuLoadPercent) : "--";
                                Color glc = snap.GpuLoadAvailable ? ValueColor : LabelColor;
                                x = InlineFixedLeftToken(g, gl, _fSubBold, glc, x, ty + S0(1), S(38), S(5), draw);
                            }
                            if (_settings.ShowGpuClock)
                            {
                                string gclk = snap.GpuClockAvailable ? (snap.GpuClockMhz + "MHz") : "--";
                                Color gclkc = snap.GpuClockAvailable ? ValueColor : LabelColor;
                                x = InlineFixedLeftToken(g, gclk, _fSubBold, gclkc, x, ty + S0(1), S(64), S(5), draw);
                            }
                            if (_settings.ShowGpuWatt)
                            {
                                string gw = snap.GpuPowerAvailable ? string.Format("{0:0}W", snap.GpuPowerWatts) : "--";
                                Color gwc = snap.GpuPowerAvailable ? WattColor : LabelColor;
                                x = InlineFixedLeftToken(g, gw, _fVal, gwc, x, ty, S(42), S(4), draw);
                            }

                            hasSection = true;
                            break;
                        }

                    case HudSection.GpuFan:
                        {
                            if (!_settings.ShowGpuFan) break;

                            if (hasSection) x = StripDivider(g, x + S(2), draw);
                            x = InlineToken(g, "GPU FAN", _fLabel, LabelColor, x, ty + S0(1), S(5), draw);
                            string gFan = FormatFanText(snap.GpuFanAvailable, snap.GpuFanRpm, snap.GpuFanPercent);
                            Color gFanCol = snap.GpuFanAvailable ? FanColor : LabelColor;
                            x = InlineFixedLeftToken(g, gFan, _fSubBold, gFanCol, x, ty + S0(1), S(62), S(4), draw);

                            hasSection = true;
                            break;
                        }

                    case HudSection.Cpu:
                        {
                            bool hasCpuMetrics = _settings.ShowCpuTemp || _settings.ShowCpuLoad ||
                                                 _settings.ShowCpuClock || _settings.ShowCpuWatt;
                            if (!hasCpuMetrics && !_settings.ShowCpuName) break;

                            if (hasSection) x = StripDivider(g, x + S(2), draw);
                            string cLbl = (_settings.ShowCpuName && !string.IsNullOrEmpty(snap.CpuShortName)) ? snap.CpuShortName : "CPU";
                            x = InlineToken(g, cLbl, _fLabel, LabelColor, x, ty + S0(1), hasCpuMetrics ? S(5) : S(4), draw);

                            if (_settings.ShowCpuTemp)
                            {
                                string ct = snap.Cpu.Available ? CpuTempSources.Format(snap, "{0:0}°") : "--";
                                Color cc = snap.Cpu.Available ? GetVividTempColor(snap.Cpu.CurrentC, warn) : LabelColor;
                                x = InlineFixedLeftToken(g, ct, _fVal, cc, x, ty, S(34), S(5), draw);
                            }
                            if (_settings.ShowCpuLoad)
                            {
                                x = InlineFixedLeftToken(g, string.Format(UiText.Get("%{0:0}"), snap.CpuLoadPercent), _fSubBold, ValueColor, x, ty + S0(1), S(38), S(5), draw);
                            }
                            if (_settings.ShowCpuClock)
                            {
                                string cclk = snap.CpuClockAvailable ? (snap.CpuClockMhz + "MHz") : "--";
                                Color cclkc = snap.CpuClockAvailable ? ValueColor : LabelColor;
                                x = InlineFixedLeftToken(g, cclk, _fSubBold, cclkc, x, ty + S0(1), S(64), S(5), draw);
                            }
                            if (_settings.ShowCpuWatt)
                            {
                                string cw = snap.CpuPowerAvailable ? snap.FormatCpuPower("{0:0}W") : "--";
                                Color cwc = snap.CpuPowerAvailable ? WattColor : LabelColor;
                                x = InlineFixedLeftToken(g, cw, _fVal, cwc, x, ty, S(42), S(4), draw);
                            }

                            hasSection = true;
                            break;
                        }

                    case HudSection.CpuFan:
                        {
                            if (!_settings.ShowCpuFan) break;

                            if (hasSection) x = StripDivider(g, x + S(2), draw);
                            x = InlineToken(g, "CPU FAN", _fLabel, LabelColor, x, ty + S0(1), S(5), draw);
                            string cFan = FormatFanText(snap.CpuFanAvailable, snap.CpuFanRpm, -1);
                            Color cFanCol = snap.CpuFanAvailable ? FanColor : LabelColor;
                            x = InlineFixedLeftToken(g, cFan, _fSubBold, cFanCol, x, ty + S0(1), S(62), S(4), draw);

                            hasSection = true;
                            break;
                        }

                    case HudSection.Vram:
                        {
                            bool showVt = _settings.ShowGpuVramTemp && (snap.GpuVramTempAvailable || !snap.Gpu.Available || _moveMode);
                            if (!_settings.ShowVram && !_settings.ShowVramClock && !showVt) break;

                            if (hasSection) x = StripDivider(g, x + S(2), draw);
                            x = InlineToken(g, "VRAM", _fLabel, LabelColor, x, ty + S0(1), S(5), draw);
                            if (showVt)
                            {
                                bool vtLive = snap.Gpu.Available && snap.GpuVramTempAvailable;
                                string vt = vtLive ? string.Format("{0:0}°", snap.GpuVramTempC) : "--";
                                Color vtc = vtLive ? GetVividTempColor(snap.GpuVramTempC, warn + 10) : LabelColor;
                                x = InlineFixedLeftToken(g, vt, _fVal, vtc, x, ty, S(34), (_settings.ShowVram || _settings.ShowVramClock) ? S(5) : S(4), draw);
                            }
                            if (_settings.ShowVram)
                            {
                                string vr = snap.VramAvailable
                                    ? SystemSnapshot.MemoryText(snap.VramUsedGb, snap.VramTotalGb, true)
                                    : "--";
                                Color vrColor = snap.VramRatioAvailable ? GetMemoryUsageColor(snap.VramPercent) : LabelColor;
                                x = InlineFixedLeftToken(g, vr, _fVal, vrColor, x, ty, S(72), _settings.ShowVramClock ? S(5) : S(4), draw);
                            }
                            if (_settings.ShowVramClock)
                            {
                                string vclk = snap.VramClockAvailable ? (snap.VramClockMhz + "MHz") : "--";
                                Color vclkc = snap.VramClockAvailable ? ValueColor : LabelColor;
                                x = InlineFixedLeftToken(g, vclk, _fSubBold, vclkc, x, ty + S0(1), S(68), S(4), draw);
                            }

                            hasSection = true;
                            break;
                        }

                    case HudSection.Ram:
                        {
                            if (!_settings.ShowRam && !_settings.ShowRamTemp) break;

                            if (hasSection) x = StripDivider(g, x + S(2), draw);
                            x = InlineToken(g, "RAM", _fLabel, LabelColor, x, ty + S0(1), S(5), draw);
                            if (_settings.ShowRamTemp)
                            {
                                string rt = snap.RamDegrees ?? "--";
                                Color rtc = snap.RamTempAvailable ? GetVividRamTempColor(snap.RamTempC) : LabelColor;
                                x = InlineFixedLeftToken(g, rt, _fVal, rtc, x, ty, S(snap.MultipleRamTemps ? 70 : 34), S(5), draw);
                            }
                            if (_settings.ShowRam)
                            {
                                string rm = snap.RamTotalGb > 0.1f
                                    ? string.Format("{0:0.0}/{1:0.0}G", snap.RamUsedGb, snap.RamTotalGb)
                                    : "--";
                                Color rmColor = snap.RamTotalGb > 0.1f ? GetMemoryUsageColor(snap.RamPercent) : LabelColor;
                                x = InlineFixedLeftToken(g, rm, _fVal, rmColor, x, ty, S(74), S(4), draw);
                            }

                            hasSection = true;
                            break;
                        }

                    case HudSection.Pch:
                        {
                            if (!_settings.ShowPchTemp) break;

                            if (hasSection) x = StripDivider(g, x + S(2), draw);
                            x = InlineToken(g, snap.ChipLabel, _fLabel, LabelColor, x, ty + S0(1), S(5), draw);
                            string pt = snap.PchTempAvailable ? string.Format("{0:0}°", snap.PchTempC) : "--";
                            Color ptc = snap.PchTempAvailable ? GetVividPchTempColor(snap.PchTempC) : LabelColor;
                            x = InlineFixedLeftToken(g, pt, _fVal, ptc, x, ty, S(34), S(4), draw);

                            hasSection = true;
                            break;
                        }

                    case HudSection.Device:
                        {
                            if (!_settings.ShowDeviceName) break;

                            if (hasSection) x = StripDivider(g, x + S(2), draw);
                            string devText = !string.IsNullOrEmpty(snap.DeviceShortName) ? snap.DeviceShortName : "PC";
                            x = InlineToken(g, devText, _fLabel, Color.FromArgb(255, 255, 175, 95), x, ty + S0(1), S(4), draw);

                            hasSection = true;
                            break;
                        }
                }
            }

            return Math.Max(S(70), x + S(6));
        }

        private int MeasureTokenWidth(string text, Font font)
        {
            using (Graphics g = Graphics.FromImage(_measureBmp))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                SizeF sz = g.MeasureString(text, font, 2048, _leftFormat);
                return (int)Math.Ceiling(sz.Width);
            }
        }

        private void ComputeBoxSize(out int w, out int h)
        {
            var snap = _engine.Snapshot;
            _settings.NormalizeHudOrder();

            int needW = S(120);
            if (_settings.ShowFps && _settings.ShowFps1Percent)
                needW = Math.Max(needW, S(224));
            else if (_settings.ShowFps1Percent)
                needW = Math.Max(needW, S(146));

            if (_settings.ShowFrametimeGraph && _settings.ShowFrametimeMs)
                needW = Math.Max(needW, S(214));
            else if (_settings.ShowFrametimeGraph)
                needW = Math.Max(needW, S(174));
            else if (_settings.ShowFrametimeMs)
                needW = Math.Max(needW, S(156));

            bool boxShowVt = _settings.ShowGpuVramTemp && (snap.GpuVramTempAvailable || !snap.Gpu.Available || _moveMode);
            if (_settings.ShowVram && _settings.ShowVramClock && boxShowVt)
                needW = Math.Max(needW, S(286));
            else if (_settings.ShowVram && (_settings.ShowVramClock || boxShowVt))
                needW = Math.Max(needW, S(240));
            else if (_settings.ShowVram)
                needW = Math.Max(needW, S(206));
            else if (_settings.ShowVramClock && boxShowVt)
                needW = Math.Max(needW, S(188));
            else if (_settings.ShowVramClock)
                needW = Math.Max(needW, S(146));
            else if (boxShowVt)
                needW = Math.Max(needW, S(132));

            if (_settings.ShowRamTemp && snap.MultipleRamTemps)
                needW = Math.Max(needW, S(_settings.ShowRam ? 258 : 148));
            else if (_settings.ShowRam && _settings.ShowRamTemp)
                needW = Math.Max(needW, S(224));
            else if (_settings.ShowRam)
                needW = Math.Max(needW, S(206));

            if (_settings.ShowDeviceName)
            {
                string devText = !string.IsNullOrEmpty(snap.DeviceShortName) ? snap.DeviceShortName : "PC";
                needW = Math.Max(needW, S(22) + MeasureTokenWidth(devText, _fLabel));
            }
            if (_settings.ShowGpuFan || _settings.ShowCpuFan)
            {
                needW = Math.Max(needW, S(162));
            }

            bool hasGpuRow = _settings.ShowGpuTemp || _settings.ShowGpuLoad || _settings.ShowGpuClock || _settings.ShowGpuWatt || _settings.ShowGpuName;
            bool hasCpuRow = _settings.ShowCpuTemp || _settings.ShowCpuLoad || _settings.ShowCpuClock || _settings.ShowCpuWatt || _settings.ShowCpuName;

            int gpuLabelPad = (_settings.ShowGpuName && !string.IsNullOrEmpty(snap.GpuShortName))
                ? (S(18) + MeasureTokenWidth(snap.GpuShortName, _fLabel))
                : S(54);
            int cpuLabelPad = (_settings.ShowCpuName && !string.IsNullOrEmpty(snap.CpuShortName))
                ? (S(18) + MeasureTokenWidth(snap.CpuShortName, _fLabel))
                : S(54);

            int gpuW = gpuLabelPad +
                       (_settings.ShowGpuTemp ? S(46) : 0) +
                       (_settings.ShowGpuLoad ? S(44) : 0) +
                       (_settings.ShowGpuClock ? S(70) : 0) +
                       (_settings.ShowGpuWatt ? S(48) : 0) + S(9);
            int cpuW = cpuLabelPad +
                       (_settings.ShowCpuTemp ? S(46) : 0) +
                       (_settings.ShowCpuLoad ? S(44) : 0) +
                       (_settings.ShowCpuClock ? S(70) : 0) +
                       (_settings.ShowCpuWatt ? S(48) : 0) + S(9);

            bool boxShowHs = _settings.ShowGpuHotSpot && (snap.GpuHotSpotAvailable || !snap.Gpu.Available || _moveMode);
            if (hasGpuRow) needW = Math.Max(needW, gpuW);
            if (boxShowHs) needW = Math.Max(needW, S(162));
            if (hasCpuRow) needW = Math.Max(needW, cpuW);
            w = needW;

            int y = S(7);
            bool hasPrev = false;
            bool prevWasPerf = false;

            for (int i = 0; i < _settings.HudOrder.Count; i++)
            {
                HudSection sec = _settings.HudOrder[i];
                if (!_settings.IsSectionActive(sec)) continue;

                if (hasPrev && (prevWasPerf || sec == HudSection.Perf))
                    y += S(7);

                switch (sec)
                {
                    case HudSection.Perf:
                        if (_settings.ShowFps || _settings.ShowFps1Percent) y += S(23);
                        if (_settings.ShowFrametimeGraph || _settings.ShowFrametimeMs) y += S(22);
                        prevWasPerf = true;
                        break;
                    case HudSection.Gpu:
                        {
                            bool showHs = _settings.ShowGpuHotSpot && (snap.GpuHotSpotAvailable || !snap.Gpu.Available || _moveMode);
                            bool hasBaseGpu = _settings.ShowGpuTemp || _settings.ShowGpuLoad || _settings.ShowGpuClock || _settings.ShowGpuWatt || _settings.ShowGpuName;
                            if (!hasBaseGpu && !showHs) break;
                            if (hasBaseGpu) y += S(21);
                            if (showHs) y += S(21);
                            prevWasPerf = false;
                            break;
                        }
                    case HudSection.Vram:
                        {
                            bool showVt = _settings.ShowGpuVramTemp && (snap.GpuVramTempAvailable || !snap.Gpu.Available || _moveMode);
                            if (!_settings.ShowVram && !_settings.ShowVramClock && !showVt) break;
                            y += S(21);
                            prevWasPerf = false;
                            break;
                        }
                    case HudSection.GpuFan:
                    case HudSection.Cpu:
                    case HudSection.CpuFan:
                    case HudSection.Ram:
                    case HudSection.Pch:
                        y += S(21);
                        prevWasPerf = false;
                        break;
                    case HudSection.Device:
                        y += S(20);
                        prevWasPerf = false;
                        break;
                }
                hasPrev = true;
            }

            h = Math.Max(S(32), y + S(6));
        }

        private void PaintBoxMode(Graphics g, int w, int h)
        {
            var snap = _engine.Snapshot;
            int warn = _settings.WarnThresholdC;
            _settings.NormalizeHudOrder();

            string fpsText;
            Color fpsColor;
            GetFpsDisplay(snap, out fpsText, out fpsColor);

            int y = S(7);
            bool hasPrev = false;
            bool prevWasPerf = false;

            for (int i = 0; i < _settings.HudOrder.Count; i++)
            {
                HudSection sec = _settings.HudOrder[i];
                if (!_settings.IsSectionActive(sec)) continue;

                if (hasPrev && (prevWasPerf || sec == HudSection.Perf))
                {
                    using (Pen div = new Pen(DividerGlass, 1f))
                        g.DrawLine(div, S(9), y + S(2), w - S(9), y + S(2));
                    y += S(7);
                }

                switch (sec)
                {
                    case HudSection.Perf:
                        {
                            bool hasFpsRow = _settings.ShowFps || _settings.ShowFps1Percent;
                            bool hasGraphRow = _settings.ShowFrametimeGraph || _settings.ShowFrametimeMs;

                            if (hasFpsRow)
                            {
                                if (_settings.ShowFps)
                                {
                                    DrawShadowText(g, "FPS", _fLabel, LabelColor, S(9), y + S(3));
                                    // Keep each value next to its own label, with space for four digits.
                                    int rightEdge = _settings.ShowFps1Percent ? w / 2 - S(12) : w - S(9);
                                    DrawRightShadowText(g, fpsText, snap.Fps >= 0 ? _fFpsVal : _fSubBold, fpsColor,
                                        S(40), y, rightEdge - S(40), S(26));

                                    if (_settings.ShowFps1Percent)
                                    {
                                        bool hasLow = snap.Fps >= 0 && snap.FpsOnePercentLow > 0;
                                        string lowText = hasLow ? snap.FpsOnePercentLow.ToString() : "--";
                                        Color lowCol = hasLow ? GetFpsColor(snap.FpsOnePercentLow) : LabelColor;
                                        DrawShadowText(g, UiText.Get("%1 FPS"), _fLabel, LabelColor, w / 2, y + S(3));
                                        DrawRightShadowText(g, lowText, _fVal, lowCol, w - S(53), y + S(2), S(44), S(24));
                                    }
                                }
                                else
                                {
                                    bool hasLow = snap.Fps >= 0 && snap.FpsOnePercentLow > 0;
                                    string lowText = hasLow ? snap.FpsOnePercentLow.ToString() : "--";
                                    Color lowCol = hasLow ? GetFpsColor(snap.FpsOnePercentLow) : LabelColor;
                                    DrawShadowText(g, UiText.Get("%1 FPS"), _fLabel, LabelColor, S(9), y + S(3));
                                    DrawRightShadowText(g, lowText, hasLow ? _fFpsVal : _fSubBold, lowCol, w - S(88), y, S(79), S(26));
                                }
                                y += S(23);
                            }

                            if (hasGraphRow)
                            {
                                if (_settings.ShowFrametimeGraph && _settings.ShowFrametimeMs)
                                {
                                    Rectangle graphRect = new Rectangle(S(9), y, w - S(70), S(18));
                                    DrawFrametimeGraph(g, graphRect, snap, fpsColor);
                                    bool hasMs = snap.Fps >= 0 && snap.FrameTimeMs > 0f;
                                    string boxMs = hasMs ? string.Format("{0:0.0}ms", snap.FrameTimeMs) : "--ms";
                                    Color boxMsColor = hasMs ? ValueColor : LabelColor;
                                    DrawRightShadowText(g, boxMs, _fTinyBold, boxMsColor, w - S(58), y + S(2), S(49), S(22));
                                }
                                else if (_settings.ShowFrametimeGraph)
                                {
                                    Rectangle graphRect = new Rectangle(S(9), y, w - S(18), S(18));
                                    DrawFrametimeGraph(g, graphRect, snap, fpsColor);
                                }
                                else
                                {
                                    DrawShadowText(g, "FRAMETIME", _fLabel, LabelColor, S(9), y + S(2));
                                    bool hasMs = snap.Fps >= 0 && snap.FrameTimeMs > 0f;
                                    string boxMs = hasMs ? string.Format("{0:0.0}ms", snap.FrameTimeMs) : "--ms";
                                    Color boxMsColor = hasMs ? ValueColor : LabelColor;
                                    DrawRightShadowText(g, boxMs, _fSubBold, boxMsColor, w - S(70), y + S0(1), S(61), S(22));
                                }
                                y += S(22);
                            }

                            prevWasPerf = true;
                            break;
                        }

                    case HudSection.Gpu:
                        {
                            bool showHs = _settings.ShowGpuHotSpot && (snap.GpuHotSpotAvailable || !snap.Gpu.Available || _moveMode);
                            bool hasBaseGpu = _settings.ShowGpuTemp || _settings.ShowGpuLoad || _settings.ShowGpuClock || _settings.ShowGpuWatt || _settings.ShowGpuName;
                            if (!hasBaseGpu && !showHs) break;

                            if (hasBaseGpu)
                            {
                                string gLbl = (_settings.ShowGpuName && !string.IsNullOrEmpty(snap.GpuShortName)) ? snap.GpuShortName : "GPU";
                                DrawShadowText(g, gLbl, _fLabel, LabelColor, S(9), y + S0(1));
                                int rx = w - S(9);

                                if (_settings.ShowGpuWatt)
                                {
                                    string gWatt = snap.GpuPowerAvailable ? string.Format("{0:0}W", snap.GpuPowerWatts) : "--";
                                    Color gwc = snap.GpuPowerAvailable ? WattColor : LabelColor;
                                    DrawRightShadowText(g, gWatt, _fVal, gwc, rx - S(44), y, S(44), S(24));
                                    rx -= S(48);
                                }
                                if (_settings.ShowGpuClock)
                                {
                                    string gClk = snap.GpuClockAvailable ? (snap.GpuClockMhz + "MHz") : "--";
                                    Color gclkc = snap.GpuClockAvailable ? ValueColor : LabelColor;
                                    DrawRightShadowText(g, gClk, _fSubBold, gclkc, rx - S(66), y + S0(1), S(66), S(24));
                                    rx -= S(70);
                                }
                                if (_settings.ShowGpuLoad)
                                {
                                    string gLoad = snap.GpuLoadAvailable ? string.Format(UiText.Get("%{0:0}"), snap.GpuLoadPercent) : "--";
                                    Color glc = snap.GpuLoadAvailable ? ValueColor : LabelColor;
                                    DrawRightShadowText(g, gLoad, _fSubBold, glc, rx - S(40), y + S0(1), S(40), S(24));
                                    rx -= S(44);
                                }
                                if (_settings.ShowGpuTemp)
                                {
                                    string gt = snap.Gpu.Available ? string.Format("{0:0}°C", snap.Gpu.CurrentC) : "--";
                                    Color gc = snap.Gpu.Available ? GetVividTempColor(snap.Gpu.CurrentC, warn) : LabelColor;
                                    DrawRightShadowText(g, gt, _fVal, gc, rx - S(42), y, S(42), S(24));
                                }
                                y += S(21);
                            }

                            if (showHs)
                            {
                                bool hsLive = snap.Gpu.Available && snap.GpuHotSpotAvailable;
                                DrawShadowText(g, "HOT SPOT", _fLabel, LabelColor, S(9), y + S0(1));
                                string subVal = hsLive ? string.Format("{0:0}°C", snap.GpuHotSpotC) : "--";
                                Color hsCol = hsLive ? GetVividTempColor(snap.GpuHotSpotC, warn + 10) : LabelColor;
                                DrawRightShadowText(g, subVal, _fVal, hsCol, w - S(9) - S(42), y, S(42), S(24));
                                y += S(21);
                            }
                            prevWasPerf = false;
                            break;
                        }

                    case HudSection.GpuFan:
                        {
                            DrawShadowText(g, "GPU FAN", _fLabel, LabelColor, S(9), y + S0(1));
                            string gFan = FormatFanText(snap.GpuFanAvailable, snap.GpuFanRpm, snap.GpuFanPercent);
                            Color gFanCol = snap.GpuFanAvailable ? FanColor : LabelColor;
                            DrawRightShadowText(g, gFan, _fSubBold, gFanCol, w - S(9) - S(72), y + S0(1), S(72), S(24));
                            y += S(21);
                            prevWasPerf = false;
                            break;
                        }

                    case HudSection.Cpu:
                        {
                            string cLbl = (_settings.ShowCpuName && !string.IsNullOrEmpty(snap.CpuShortName)) ? snap.CpuShortName : "CPU";
                            DrawShadowText(g, cLbl, _fLabel, LabelColor, S(9), y + S0(1));
                            int rx = w - S(9);

                            if (_settings.ShowCpuWatt)
                            {
                                string cWatt = snap.CpuPowerAvailable ? snap.FormatCpuPower("{0:0}W") : "--";
                                Color cwc = snap.CpuPowerAvailable ? WattColor : LabelColor;
                                DrawRightShadowText(g, cWatt, _fVal, cwc, rx - S(44), y, S(44), S(24));
                                rx -= S(48);
                            }
                            if (_settings.ShowCpuClock)
                            {
                                string cClk = snap.CpuClockAvailable ? (snap.CpuClockMhz + "MHz") : "--";
                                Color cclkc = snap.CpuClockAvailable ? ValueColor : LabelColor;
                                DrawRightShadowText(g, cClk, _fSubBold, cclkc, rx - S(66), y + S0(1), S(66), S(24));
                                rx -= S(70);
                            }
                            if (_settings.ShowCpuLoad)
                            {
                                DrawRightShadowText(g, string.Format(UiText.Get("%{0:0}"), snap.CpuLoadPercent), _fSubBold, ValueColor, rx - S(40), y + S0(1), S(40), S(24));
                                rx -= S(44);
                            }
                            if (_settings.ShowCpuTemp)
                            {
                                string ct = snap.Cpu.Available ? CpuTempSources.Format(snap, "{0:0}°C") : "--";
                                Color cc = snap.Cpu.Available ? GetVividTempColor(snap.Cpu.CurrentC, warn) : LabelColor;
                                DrawRightShadowText(g, ct, _fVal, cc, rx - S(42), y, S(42), S(24));
                            }
                            y += S(21);
                            prevWasPerf = false;
                            break;
                        }

                    case HudSection.CpuFan:
                        {
                            DrawShadowText(g, "CPU FAN", _fLabel, LabelColor, S(9), y + S0(1));
                            string cFan = FormatFanText(snap.CpuFanAvailable, snap.CpuFanRpm, -1);
                            Color cFanCol = snap.CpuFanAvailable ? FanColor : LabelColor;
                            DrawRightShadowText(g, cFan, _fSubBold, cFanCol, w - S(9) - S(72), y + S0(1), S(72), S(24));
                            y += S(21);
                            prevWasPerf = false;
                            break;
                        }

                    case HudSection.Vram:
                        {
                            bool showVt = _settings.ShowGpuVramTemp && (snap.GpuVramTempAvailable || !snap.Gpu.Available || _moveMode);
                            if (!_settings.ShowVram && !_settings.ShowVramClock && !showVt) break;

                            DrawShadowText(g, "VRAM", _fLabel, LabelColor, S(9), y + S0(1));
                            int rx = w - S(9);

                            if (_settings.ShowVramClock)
                            {
                                string vClk = snap.VramClockAvailable ? (snap.VramClockMhz + "MHz") : "--";
                                Color vclkc = snap.VramClockAvailable ? ValueColor : LabelColor;
                                DrawRightShadowText(g, vClk, _fSubBold, vclkc, rx - S(68), y + S0(1), S(68), S(24));
                                rx -= S(72);
                            }
                            if (_settings.ShowVram)
                            {
                                string vramText = snap.VramAvailable
                                    ? SystemSnapshot.MemoryText(snap.VramUsedGb, snap.VramTotalGb)
                                    : "--";
                                Color vramCol = snap.VramRatioAvailable ? GetMemoryUsageColor(snap.VramPercent) : LabelColor;
                                if (_settings.ShowVramClock || showVt)
                                {
                                    DrawRightShadowText(g, vramText, _fSubBold, vramCol, rx - S(102), y + S0(1), S(102), S(24));
                                    rx -= S(106);
                                }
                                else
                                {
                                    DrawRightShadowText(g, vramText, _fSubBold, vramCol, S(56), y + S0(1), w - S(65), S(24));
                                }
                            }
                            if (showVt)
                            {
                                bool vtLive = snap.Gpu.Available && snap.GpuVramTempAvailable;
                                string vtText = vtLive ? string.Format("{0:0}°C", snap.GpuVramTempC) : "--";
                                Color vtCol = vtLive ? GetVividTempColor(snap.GpuVramTempC, warn + 10) : LabelColor;
                                DrawRightShadowText(g, vtText, _fVal, vtCol, rx - S(42), y, S(42), S(24));
                            }
                            y += S(21);
                            prevWasPerf = false;
                            break;
                        }

                    case HudSection.Ram:
                        {
                            DrawShadowText(g, "RAM", _fLabel, LabelColor, S(9), y + S0(1));
                            int rx = w - S(9);
                            if (_settings.ShowRam)
                            {
                                string ramText = snap.RamTotalGb > 0.1f
                                    ? string.Format("{0:0.0} / {1:0.0} GB", snap.RamUsedGb, snap.RamTotalGb)
                                    : "--";
                                Color ramCol = snap.RamTotalGb > 0.1f ? GetMemoryUsageColor(snap.RamPercent) : LabelColor;
                                if (_settings.ShowRamTemp)
                                {
                                    DrawRightShadowText(g, ramText, _fSubBold, ramCol, rx - S(108), y + S0(1), S(108), S(24));
                                    rx -= S(114);
                                }
                                else
                                {
                                    DrawRightShadowText(g, ramText, _fSubBold, ramCol, S(56), y + S0(1), w - S(65), S(24));
                                }
                            }
                            if (_settings.ShowRamTemp)
                            {
                                string rTemp = snap.RamUnitText ?? "--";
                                int tempWidth = S(snap.MultipleRamTemps ? 80 : 42);
                                Color rTempCol = snap.RamTempAvailable ? GetVividRamTempColor(snap.RamTempC) : LabelColor;
                                DrawRightShadowText(g, rTemp, _fVal, rTempCol, rx - tempWidth, y, tempWidth, S(24));
                            }
                            y += S(21);
                            prevWasPerf = false;
                            break;
                        }

                    case HudSection.Pch:
                        {
                            DrawShadowText(g, snap.ChipLabel, _fLabel, LabelColor, S(9), y + S0(1));
                            string pTemp = snap.PchTempAvailable ? string.Format("{0:0}°C", snap.PchTempC) : "--";
                            Color pTempCol = snap.PchTempAvailable ? GetVividPchTempColor(snap.PchTempC) : LabelColor;
                            DrawRightShadowText(g, pTemp, _fVal, pTempCol, w - S(9) - S(42), y, S(42), S(24));
                            y += S(21);
                            prevWasPerf = false;
                            break;
                        }

                    case HudSection.Device:
                        {
                            string devText = !string.IsNullOrEmpty(snap.DeviceShortName) ? snap.DeviceShortName : "PC";
                            DrawShadowText(g, devText, _fLabel, Color.FromArgb(255, 255, 175, 95), S(9), y + S0(1));
                            y += S(20);
                            prevWasPerf = false;
                            break;
                        }
                }

                hasPrev = true;
            }
        }

        private int StripTextWidth(Graphics g, string text, Font font)
        {
            int i = _tokenIndex++;
            // Keep the same logical advances in the measure and scaled draw passes.
            if (i >= _stripWidths.Length)
                return (int)Math.Ceiling(g.MeasureString(text, font, 2048, _leftFormat).Width);
            if (_stripWidths[i].Font != font || _stripWidths[i].Text != text)
            {
                int width = (int)Math.Ceiling(g.MeasureString(text, font, 2048, _leftFormat).Width);
                _stripWidths[i] = new TokenWidth { Font = font, Text = text, Width = width };
            }
            return _stripWidths[i].Width;
        }

        private int InlineToken(Graphics g, string text, Font font, Color color, int x, int y, int padAfter, bool draw)
        {
            if (draw)
            {
                DrawShadowText(g, text, font, color, x, y);
            }
            return x + StripTextWidth(g, text, font) + padAfter;
        }

        private int InlineFixedLeftToken(Graphics g, string text, Font font, Color color, int x, int y, int fixedWidth, int padAfter, bool draw)
        {
            int textW = StripTextWidth(g, text, font);
            int w = Math.Max(fixedWidth, textW);
            if (draw)
            {
                DrawShadowText(g, text, font, color, x, y);
            }
            return x + w + padAfter;
        }

        private int InlineFixedToken(Graphics g, string text, Font font, Color color, int x, int y, int fixedWidth, int padAfter, bool draw)
        {
            int textW = StripTextWidth(g, text, font);
            int w = Math.Max(fixedWidth, textW);
            if (draw)
            {
                DrawShadowText(g, text, font, color, x + (w - textW), y);
            }
            return x + w + padAfter;
        }

        private int StripDivider(Graphics g, int x, bool draw)
        {
            if (draw)
            {
                using (Pen p = new Pen(DividerGlass, 1f))
                    g.DrawLine(p, x, S(6), x, S(23));
            }
            return x + S(8);
        }

        private int StripSubDivider(Graphics g, int x, bool draw)
        {
            if (draw)
            {
                using (Pen p = new Pen(Color.FromArgb(100, 86, 104, 136), 1f))
                    g.DrawLine(p, x, S(8), x, S(21));
            }
            return x + S(7);
        }

        private void DrawShadowText(Graphics g, string text, Font font, Color color, int x, int y)
        {
            _shadowBrush.Color = ShadowColor;
            _textBrush.Color = color;
            g.DrawString(text, font, _shadowBrush, x + 1, y + 1, _leftFormat);
            g.DrawString(text, font, _shadowBrush, x, y + 1, _leftFormat);
            g.DrawString(text, font, _textBrush, x, y, _leftFormat);
        }

        private void DrawRightShadowText(Graphics g, string text, Font font, Color color, int x, int y, int width, int height)
        {
            _shadowBrush.Color = ShadowColor;
            _textBrush.Color = color;
            g.DrawString(text, font, _shadowBrush, new RectangleF(x + 1, y + 1, width, height), _rightFormat);
            g.DrawString(text, font, _shadowBrush, new RectangleF(x, y + 1, width, height), _rightFormat);
            g.DrawString(text, font, _textBrush, new RectangleF(x, y, width, height), _rightFormat);
        }

        private static string FormatFanText(bool available, int rpm, int pct)
        {
            if (!available) return "--";
            if (rpm >= 0) return rpm + "RPM";
            if (pct >= 0) return "F" + UiText.Percent(pct);
            return "--";
        }

        private Color GetMemoryUsageColor(float percent)
        {
            if (percent >= 90f) return VividRed;
            if (percent >= 75f) return VividYellow;
            return ValueColor;
        }

        private Color GetVividTempColor(float tempC, int warnThresholdC)
        {
            if (tempC < 0f) return LabelColor;
            if (tempC >= warnThresholdC) return VividRed;
            if (tempC >= warnThresholdC - 13) return VividOrange;
            if (tempC >= 55f) return VividYellow;
            return VividGreen;
        }

        private Color GetVividRamTempColor(float tempC)
        {
            if (tempC < 0f) return LabelColor;
            if (tempC >= 65f) return VividRed;
            if (tempC >= 55f) return VividOrange;
            if (tempC >= 45f) return VividYellow;
            return VividGreen;
        }

        private Color GetVividPchTempColor(float tempC)
        {
            if (tempC < 0f) return LabelColor;
            if (tempC >= 85f) return VividRed;
            if (tempC >= 75f) return VividOrange;
            if (tempC >= 65f) return VividYellow;
            return VividGreen;
        }

        private static Color GetFpsColor(int fps)
        {
            if (fps >= 60) return VividGreen;
            if (fps >= 30) return VividYellow;
            return VividRed;
        }

        private void GetFpsDisplay(SystemSnapshot snap, out string fpsText, out Color fpsColor)
        {
            if (snap.Fps >= 0)
            {
                fpsText = snap.Fps.ToString();
                fpsColor = GetFpsColor(snap.Fps);
            }
            else if (snap.FpsRequiresAdmin)
            {
                fpsText = UiText.Get("Yönetici");
                fpsColor = VividYellow;
            }
            else
            {
                fpsText = "--";
                fpsColor = LabelColor;
            }
        }

        private void DrawFrametimeGraph(Graphics g, Rectangle rect, SystemSnapshot snap, Color lineColor)
        {
            using (SolidBrush bg = new SolidBrush(BgGraph))
                g.FillRectangle(bg, rect);

            int midY = rect.Y + rect.Height / 2;
            using (Pen guide = new Pen(Color.FromArgb(80, 74, 96, 128), 1f))
                g.DrawLine(guide, rect.X, midY, rect.Right, midY);

            float[] data = snap.FrameTimeHistory;
            int n = 0;
            float[] copy = _graphSamples;
            if (data != null)
            {
                lock (data)
                {
                    n = Math.Min(snap.FrameTimeHistoryCount, Math.Min(data.Length, copy.Length));
                    if (n >= 2)
                    {
                        Array.Copy(data, copy, n);
                    }
                }
            }
            if (n < 2 || snap.Fps < 0)
            {
                using (Pen idlePen = new Pen(Color.FromArgb(170, 120, 145, 178), 1.5f))
                    g.DrawLine(idlePen, rect.X + 2, midY, rect.Right - 2, midY);
                return;
            }

            float maxMs = 33.3f;
            for (int i = 0; i < n; i++)
            {
                float v = copy[i];
                if (!float.IsNaN(v) && !float.IsInfinity(v) && v > maxMs) maxMs = v;
            }
            if (maxMs > 66.7f) maxMs = 66.7f;

            if (_graphPoints == null || _graphPoints.Length != n) _graphPoints = new PointF[n];
            PointF[] pts = _graphPoints;
            for (int i = 0; i < n; i++)
            {
                float val = copy[i];
                if (float.IsNaN(val) || float.IsInfinity(val) || val < 0f) val = 0f;
                if (val > maxMs) val = maxMs;
                float norm = val / maxMs;
                float px = rect.X + 1 + (float)i / (n - 1) * (rect.Width - 2);
                float py = rect.Bottom - 2 - norm * (rect.Height - 4);
                pts[i] = new PointF(px, py);
            }

            using (Pen pen = new Pen(lineColor, Math.Max(1.2f, 1.8f * _scale)))
            {
                g.DrawLines(pen, pts);
            }
        }

        private void PresentLayeredBitmap(Bitmap bitmap, int x, int y, int width, int height)
        {
            SIZE size = new SIZE { cx = width, cy = height };
            POINT pointSource = new POINT { x = 0, y = 0 };
            POINT topPos = new POINT { x = x, y = y };
            BLENDFUNCTION blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };

            // Fast path: persistent top-down DIBSection (zero per-frame GetHbitmap / DC churn)
            if (_memDc != IntPtr.Zero && _dibSection != IntPtr.Zero && ReferenceEquals(bitmap, _surface))
            {
                bool updated = UpdateLayeredWindow(Handle, IntPtr.Zero, ref topPos, ref size, _memDc, ref pointSource, 0, ref blend, ULW_ALPHA);
                if (!updated && IsHandleCreated)
                {
                    int ex = GetWindowLong(Handle, GWL_EXSTYLE);
                    if ((ex & WS_EX_LAYERED) == 0)
                    {
                        SetWindowLong(Handle, GWL_EXSTYLE, ex | WS_EX_LAYERED);
                        UpdateLayeredWindow(Handle, IntPtr.Zero, ref topPos, ref size, _memDc, ref pointSource, 0, ref blend, ULW_ALPHA);
                    }
                }
                return;
            }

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
                if (oldBitmap == IntPtr.Zero) return;

                bool updated = UpdateLayeredWindow(Handle, screenDc, ref topPos, ref size, memDc, ref pointSource, 0, ref blend, ULW_ALPHA);
                if (!updated && IsHandleCreated)
                {
                    int ex = GetWindowLong(Handle, GWL_EXSTYLE);
                    if ((ex & WS_EX_LAYERED) == 0)
                    {
                        SetWindowLong(Handle, GWL_EXSTYLE, ex | WS_EX_LAYERED);
                        UpdateLayeredWindow(Handle, screenDc, ref topPos, ref size, memDc, ref pointSource, 0, ref blend, ULW_ALPHA);
                    }
                }
            }
            finally
            {
                if (oldBitmap != IntPtr.Zero && memDc != IntPtr.Zero)
                    SelectObject(memDc, oldBitmap);
                if (hBitmap != IntPtr.Zero)
                    DeleteObject(hBitmap);
                if (memDc != IntPtr.Zero)
                    DeleteDC(memDc);
                if (screenDc != IntPtr.Zero)
                    ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        protected override void Dispose(bool disposing)
        {
            ReleaseSurface();
            if (disposing)
            {
                _measureBmp.Dispose();
                _leftFormat.Dispose();
                _rightFormat.Dispose();
                _shadowBrush.Dispose();
                _textBrush.Dispose();
                DisposeFonts();
            }
            base.Dispose(disposing);
        }

        #region Win32 Layered Window P/Invoke

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE
        {
            public int cx;
            public int cy;
        }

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

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x;
            public int y;
            public int cx;
            public int cy;
            public uint flags;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        #endregion
    }
}
