using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace TempPulse
{
    public static class TempPalette
    {
        public static readonly Color Cool = Color.FromArgb(52, 211, 153);     // #34D399 Refined Emerald
        public static readonly Color Warm = Color.FromArgb(251, 191, 36);     // #FBBF24 Warm Amber
        public static readonly Color Hot = Color.FromArgb(251, 146, 60);      // #FB923C Signal Orange
        public static readonly Color Critical = Color.FromArgb(244, 63, 94);  // #F43F5E Crisp Rose-Red
        public static readonly Color Unknown = Color.FromArgb(148, 163, 184); // #94A3B8 Clean Slate

        public static Color GetColor(float tempC, int warnThresholdC = 85)
        {
            if (tempC < 0f) return Unknown;
            if (tempC >= warnThresholdC) return Critical;
            if (tempC >= warnThresholdC - 13) return Hot;
            if (tempC >= 55f) return Warm;
            return Cool;
        }

        public static string GetStatusText(float tempC, int warnThresholdC = 85)
        {
            if (tempC < 0f) return UiText.Get("YOK");
            if (tempC >= warnThresholdC) return UiText.Get("KRİTİK");
            if (tempC >= warnThresholdC - 13) return UiText.Get("SICAK");
            if (tempC >= 55f) return UiText.Get("ILIK");
            return UiText.Get("SERİN");
        }
    }

    /// <summary>
    /// High-craft DPI-native multi-style Tray Icon Renderer supporting 10 distinct pixel-aligned designs
    /// (Precision, GlassPill, TelemetryBar, CornerBracket, ArcGauge, SplitTag, CrispOutline,
    /// MinimalText, VerticalMeter, SolidBadge) rendered at the exact Windows SM_CXSMICON resolution
    /// (16/20/24/32 px) to eliminate taskbar downscale blur on Windows 10 and Windows 11.
    /// </summary>
    public sealed class TrayIconRenderer : IDisposable
    {
        private const int SM_CXSMICON = 49;

        private readonly int _iconSize;
        private readonly Bitmap _hiResCanvas;
        private readonly Bitmap _canvas;
        private IntPtr _currentHIcon = IntPtr.Zero;
        private Icon _currentIcon;
        private IntPtr _prevHIcon = IntPtr.Zero;
        private Icon _prevIcon;

        private string _lastText;
        private string _lastTag;
        private int _lastValArgb;
        private int _lastAccArgb;
        private int _lastStyle;
        private int _lastTheme;
        private int _lastFillBucket = -1;
        private bool _lastCritical;
        private bool _lastTaskbarLight;
        private bool _disposed;

        private static long _lastLightCheckTicks;
        private static bool _cachedTaskbarLight;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        internal static int QueryNativeTrayIconSize()
        {
            try
            {
                int sz = GetSystemMetrics(SM_CXSMICON);
                if (sz >= 16 && sz <= 64) return sz;
            }
            catch { }
            return 32;
        }

        internal static bool IsWindowsTaskbarLight()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_lastLightCheckTicks != 0 && (now - _lastLightCheckTicks) < System.Diagnostics.Stopwatch.Frequency * 5)
                return _cachedTaskbarLight;
            _lastLightCheckTicks = now;
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("SystemUsesLightTheme");
                        if (val is int)
                        {
                            _cachedTaskbarLight = ((int)val) == 1;
                            return _cachedTaskbarLight;
                        }
                    }
                }
            }
            catch { }
            return _cachedTaskbarLight;
        }

        public TrayIconRenderer()
        {
            _iconSize = QueryNativeTrayIconSize();
            _hiResCanvas = new Bitmap(_iconSize * 2, _iconSize * 2, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            _canvas = new Bitmap(_iconSize, _iconSize, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        }

        public Icon RenderMetricIfChanged(
            string text,
            string sensorTag,
            Color valueColor,
            Color accentColor,
            float fillRatio,
            bool isCritical,
            TrayIconStyle style,
            UiThemePalette theme,
            out bool changed)
        {
            if (_disposed)
            {
                changed = false;
                return null;
            }
            if (string.IsNullOrEmpty(text)) text = "--";
            if (text.Length > 3) text = text.Substring(0, 3);
            if (string.IsNullOrEmpty(sensorTag)) sensorTag = "V";
            if (theme == null) theme = VitalsThemes.Get(UiThemeId.Obsidian);

            if (fillRatio < 0f) fillRatio = 0f;
            if (fillRatio > 1f) fillRatio = 1f;
            int fillBucket = (int)Math.Round(fillRatio * 12f);

            int valArgb = valueColor.ToArgb();
            int accArgb = accentColor.ToArgb();
            int styleInt = (int)style;
            int themeInt = (int)theme.Id;
            bool tbLight = IsWindowsTaskbarLight();

            if (_currentIcon != null &&
                _lastText == text &&
                _lastTag == sensorTag &&
                _lastValArgb == valArgb &&
                _lastAccArgb == accArgb &&
                _lastStyle == styleInt &&
                _lastTheme == themeInt &&
                _lastFillBucket == fillBucket &&
                _lastCritical == isCritical &&
                _lastTaskbarLight == tbLight)
            {
                changed = false;
                return _currentIcon;
            }

            changed = true;
            _lastText = text;
            _lastTag = sensorTag;
            _lastValArgb = valArgb;
            _lastAccArgb = accArgb;
            _lastStyle = styleInt;
            _lastTheme = themeInt;
            _lastFillBucket = fillBucket;
            _lastCritical = isCritical;
            _lastTaskbarLight = tbLight;

            // Render at 2x supersampled resolution with full AntiAlias, then bicubic downsample to exact native SM_CXSMICON size
            using (Graphics hg = Graphics.FromImage(_hiResCanvas))
            {
                hg.Clear(Color.Transparent);
                RenderToCanvas(hg, _hiResCanvas.Width, style, theme, text, sensorTag, valueColor, accentColor, fillRatio, isCritical, tbLight);
            }
            using (Graphics g = Graphics.FromImage(_canvas))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(_hiResCanvas, 0, 0, _iconSize, _iconSize);
            }

            IntPtr newHIcon = _canvas.GetHicon();
            Icon newIcon = Icon.FromHandle(newHIcon);

            // Release any stale pending icon before rotating _currentIcon -> _prevIcon.
            // Keeping _prevIcon alive until the caller assigns NotifyIcon.Icon prevents
            // destroying an HICON while Windows Shell is still referencing it.
            ReleasePendingPreviousIcon();
            _prevIcon = _currentIcon;
            _prevHIcon = _currentHIcon;

            _currentHIcon = newHIcon;
            _currentIcon = newIcon;
            return _currentIcon;
        }

        public void ReleasePendingPreviousIcon()
        {
            if (_prevIcon != null)
            {
                _prevIcon.Dispose();
                _prevIcon = null;
            }
            if (_prevHIcon != IntPtr.Zero)
            {
                DestroyIcon(_prevHIcon);
                _prevHIcon = IntPtr.Zero;
            }
        }

        /// <summary>
        /// Draws a crisp 2x-supersampled preview of any tray style directly onto a UI Graphics surface.
        /// </summary>
        public static void DrawPreview(
            Graphics g,
            Rectangle destRect,
            TrayIconStyle style,
            UiThemePalette theme,
            string text,
            string sensorTag,
            Color accentColor,
            float fillRatio)
        {
            if (theme == null) theme = VitalsThemes.Get(UiThemeId.Obsidian);
            int sz = Math.Max(48, Math.Min(96, Math.Max(destRect.Width, destRect.Height) * 2));
            using (Bitmap bmp = new Bitmap(sz, sz, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics bg = Graphics.FromImage(bmp))
                {
                    bg.Clear(Color.Transparent);
                    RenderToCanvas(bg, sz, style, theme, text, sensorTag, theme.TrayText, accentColor, fillRatio, false, theme.IsLight);
                }
                InterpolationMode prevInterp = g.InterpolationMode;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(bmp, destRect);
                g.InterpolationMode = prevInterp;
            }
        }

        private static Color GetContrastText(Color bg)
        {
            double lum = (0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B) / 255.0;
            return lum > 0.56 ? Color.FromArgb(255, 15, 23, 42) : Color.White;
        }

        private static Color ShiftLightness(Color c, int delta)
        {
            int r = Math.Max(0, Math.Min(255, c.R + delta));
            int g = Math.Max(0, Math.Min(255, c.G + delta));
            int b = Math.Max(0, Math.Min(255, c.B + delta));
            return Color.FromArgb(c.A, r, g, b);
        }

        private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
        {
            GraphicsPath gp = new GraphicsPath();
            float d = Math.Min(r * 2f, Math.Min(w, h));
            if (d <= 0.5f)
            {
                gp.AddRectangle(new RectangleF(x, y, w, h));
                return gp;
            }
            gp.AddArc(x, y, d, d, 180, 90);
            gp.AddArc(x + w - d, y, d, d, 270, 90);
            gp.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            gp.AddArc(x, y + h - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        private static void DrawCenteredText(Graphics g, string text, float fontSizePx, Color color, RectangleF rect)
        {
            if (fontSizePx < 8f) fontSizePx = 8f;
            using (Font f = new Font("Segoe UI", fontSizePx, FontStyle.Bold, GraphicsUnit.Pixel))
            using (SolidBrush b = new SolidBrush(color))
            using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
            {
                sf.Alignment = StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;
                sf.FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
                g.DrawString(text, f, b, rect, sf);
            }
        }

        private static void RenderToCanvas(
            Graphics g,
            int sz,
            TrayIconStyle style,
            UiThemePalette theme,
            string text,
            string sensorTag,
            Color valueColor,
            Color accentColor,
            float fillRatio,
            bool isCritical,
            bool taskbarIsLight)
        {
            float s = sz / 64f;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            Color bgTop = isCritical ? Color.FromArgb(255, 210, 38, 62) : ShiftLightness(theme.TrayBg, theme.IsLight ? 6 : 12);
            Color bgBot = isCritical ? Color.FromArgb(255, 148, 20, 38) : ShiftLightness(theme.TrayBg, theme.IsLight ? -8 : -4);
            Color effAccent = isCritical ? Color.White : accentColor;
            Color effText = isCritical ? Color.White : valueColor;

            float fBig = (text.Length >= 3 ? 32f : 43f) * s;
            float fMed = (text.Length >= 3 ? 28f : 38f) * s;
            float fRing = (text.Length >= 3 ? 24f : 32f) * s;
            float pad = 2f * s;
            float span = sz - pad * 2f;

            switch (style)
            {
                case TrayIconStyle.LogoOnly:
                    {
                        // Pure Vitals geometric V mark — zero digits, ultra-clean taskbar footprint
                        float logoPad = 5f * s;
                        RectangleF logoR = new RectangleF(logoPad, logoPad, sz - logoPad * 2f, sz - logoPad * 2f);
                        if (isCritical)
                        {
                            using (GraphicsPath gp = CreateRoundedRect(pad, pad, span, span, 14f * s))
                            using (SolidBrush cb = new SolidBrush(Color.FromArgb(215, 225, 29, 72)))
                                g.FillPath(cb, gp);
                        }
                        VitalsBranding.DrawVLogo(g, logoR);
                        break;
                    }

                case TrayIconStyle.GlassCapsule:
                    {
                        float rad = 16f * s;
                        RectangleF r = new RectangleF(pad, pad, span, span);
                        using (GraphicsPath gp = CreateRoundedRect(r.X, r.Y, r.Width, r.Height, rad))
                        {
                            using (LinearGradientBrush bg = new LinearGradientBrush(r, bgTop, bgBot, LinearGradientMode.Vertical))
                                g.FillPath(bg, gp);
                            using (Pen bp = new Pen(Color.FromArgb(theme.IsLight ? 110 : 75, 255, 255, 255), 2f * s))
                                g.DrawPath(bp, gp);
                        }
                        // Soft glowing status pill dot at bottom center
                        float dotW = 18f * s;
                        float dotH = 5.5f * s;
                        float dotY = sz - pad - dotH - 4.5f * s;
                        using (GraphicsPath dp = CreateRoundedRect((sz - dotW) * 0.5f, dotY, dotW, dotH, dotH * 0.5f))
                        using (SolidBrush db = new SolidBrush(effAccent))
                            g.FillPath(db, dp);

                        DrawCenteredText(g, text, fMed, effText, new RectangleF(0f, 1f * s, sz, dotY - 1f * s));
                        break;
                    }

                case TrayIconStyle.RingGauge:
                    {
                        // Modern circular activity ring with round caps
                        RectangleF outer = new RectangleF(pad, pad, span, span);
                        using (LinearGradientBrush bg = new LinearGradientBrush(outer, bgTop, bgBot, LinearGradientMode.Vertical))
                            g.FillEllipse(bg, outer);

                        float ringW = 6.2f * s;
                        float ringIn = pad + ringW * 0.65f;
                        RectangleF arcR = new RectangleF(ringIn, ringIn, sz - ringIn * 2f, sz - ringIn * 2f);
                        using (Pen track = new Pen(Color.FromArgb(theme.IsLight ? 60 : 85, theme.TextMuted), ringW))
                        {
                            track.StartCap = LineCap.Round;
                            track.EndCap = LineCap.Round;
                            g.DrawArc(track, arcR, 135f, 270f);
                        }
                        float sweep = Math.Max(24f, 270f * fillRatio);
                        using (Pen valPen = new Pen(effAccent, ringW))
                        {
                            valPen.StartCap = LineCap.Round;
                            valPen.EndCap = LineCap.Round;
                            g.DrawArc(valPen, arcR, 135f, sweep);
                        }
                        DrawCenteredText(g, text, fRing, effText, new RectangleF(0f, 1f * s, sz, sz));
                        break;
                    }

                case TrayIconStyle.SolidPill:
                    {
                        // Smooth gradient rounded tile with crisp high-contrast number
                        Color baseCol = isCritical ? TempPalette.Critical : accentColor;
                        Color topCol = ShiftLightness(baseCol, 22);
                        Color botCol = ShiftLightness(baseCol, -22);
                        RectangleF r = new RectangleF(pad, pad, span, span);
                        using (GraphicsPath gp = CreateRoundedRect(r.X, r.Y, r.Width, r.Height, 15f * s))
                        {
                            using (LinearGradientBrush bg = new LinearGradientBrush(r, topCol, botCol, LinearGradientMode.Vertical))
                                g.FillPath(bg, gp);
                            using (Pen gloss = new Pen(Color.FromArgb(65, 255, 255, 255), 2f * s))
                                g.DrawPath(gloss, gp);
                        }
                        Color invTxt = GetContrastText(baseCol);
                        DrawCenteredText(g, text, fMed * 1.04f, invTxt, new RectangleF(0f, 0f, sz, sz));
                        break;
                    }

                case TrayIconStyle.LevelBar:
                    {
                        // Sleek dark card with a rounded vertical telemetry bar on the left
                        float rad = 13f * s;
                        RectangleF r = new RectangleF(pad, pad, span, span);
                        using (GraphicsPath gp = CreateRoundedRect(r.X, r.Y, r.Width, r.Height, rad))
                        {
                            using (LinearGradientBrush bg = new LinearGradientBrush(r, bgTop, bgBot, LinearGradientMode.Vertical))
                                g.FillPath(bg, gp);
                            using (Pen bp = new Pen(Color.FromArgb(90, theme.TrayBorder), 2f * s))
                                g.DrawPath(bp, gp);
                        }
                        float bx = pad + 6.5f * s;
                        float by = pad + 7.5f * s;
                        float bw = 6.5f * s;
                        float bh = span - 15f * s;
                        using (GraphicsPath tp = CreateRoundedRect(bx, by, bw, bh, bw * 0.5f))
                        using (SolidBrush tb = new SolidBrush(theme.SegEmpty))
                            g.FillPath(tb, tp);
                        float fh = Math.Max(bw, bh * fillRatio);
                        using (GraphicsPath fp = CreateRoundedRect(bx, by + bh - fh, bw, fh, bw * 0.5f))
                        using (SolidBrush fb = new SolidBrush(effAccent))
                            g.FillPath(fb, fp);

                        float tx = bx + bw + 2f * s;
                        DrawCenteredText(g, text, fRing * 1.05f, effText, new RectangleF(tx, 0f, sz - tx - pad, sz));
                        break;
                    }

                case TrayIconStyle.CleanDigit:
                default:
                    {
                        // Borderless native-feeling digit that adapts to Windows light/dark taskbar + slim bottom accent bar
                        float barH = 6.5f * s;
                        float barY = sz - barH - 2f * s;
                        float barW = sz - 10f * s;
                        Color digitCol = isCritical
                            ? TempPalette.Critical
                            : (taskbarIsLight ? Color.FromArgb(255, 15, 23, 42) : Color.FromArgb(255, 248, 250, 252));

                        DrawCenteredText(g, text, fBig, digitCol, new RectangleF(0f, -1f * s, sz, barY + 2f * s));
                        using (GraphicsPath bp = CreateRoundedRect(5f * s, barY, barW, barH, barH * 0.5f))
                        using (SolidBrush ul = new SolidBrush(isCritical ? TempPalette.Critical : accentColor))
                            g.FillPath(ul, bp);
                        break;
                    }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            ReleasePendingPreviousIcon();
            if (_currentIcon != null)
            {
                _currentIcon.Dispose();
                _currentIcon = null;
            }
            if (_currentHIcon != IntPtr.Zero)
            {
                DestroyIcon(_currentHIcon);
                _currentHIcon = IntPtr.Zero;
            }
            _hiResCanvas.Dispose();
            _canvas.Dispose();
        }
    }
}
