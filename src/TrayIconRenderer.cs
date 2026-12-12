using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace TempPulse
{
    public static class TempPalette
    {
        public static readonly Color Cool = Color.FromArgb(0, 255, 136);      // #00FF88 Vivid Emerald
        public static readonly Color Warm = Color.FromArgb(255, 224, 0);      // #FFE000 Vivid Yellow
        public static readonly Color Hot = Color.FromArgb(255, 140, 0);       // #FF8C00 Vivid Orange
        public static readonly Color Critical = Color.FromArgb(255, 59, 59);  // #FF3B3B Vivid Red
        public static readonly Color Unknown = Color.FromArgb(162, 162, 174); // Neutral Slate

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
    /// High-craft multi-style Tray Icon Renderer supporting 10 distinct pixel-aligned designs
    /// (Precision, GlassPill, TelemetryBar, CornerBracket, ArcGauge, SplitTag, CrispOutline,
    /// MinimalText, VerticalMeter, SolidBadge) that harmonize with all 10 Vitals UI themes and
    /// render identically on both Windows 10 and Windows 11 taskbars.
    /// </summary>
    public sealed class TrayIconRenderer : IDisposable
    {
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
        private bool _disposed;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public TrayIconRenderer()
        {
            _canvas = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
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

            if (_currentIcon != null &&
                _lastText == text &&
                _lastTag == sensorTag &&
                _lastValArgb == valArgb &&
                _lastAccArgb == accArgb &&
                _lastStyle == styleInt &&
                _lastTheme == themeInt &&
                _lastFillBucket == fillBucket &&
                _lastCritical == isCritical)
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

            using (Graphics g = Graphics.FromImage(_canvas))
            {
                g.Clear(Color.Transparent);
                RenderToCanvas(g, style, theme, text, sensorTag, valueColor, accentColor, fillRatio, isCritical);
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
        /// Draws a scaled miniature preview of any of the 10 tray styles directly onto a UI Graphics surface.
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
            using (Bitmap bmp = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics bg = Graphics.FromImage(bmp))
                {
                    bg.Clear(Color.Transparent);
                    RenderToCanvas(bg, style, theme, text, sensorTag, theme.TrayText, accentColor, fillRatio, false);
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
            return lum > 0.58 ? Color.FromArgb(255, 14, 14, 18) : Color.White;
        }

        private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
        {
            GraphicsPath gp = new GraphicsPath();
            float d = r * 2f;
            gp.AddArc(x, y, d, d, 180, 90);
            gp.AddArc(x + w - d, y, d, d, 270, 90);
            gp.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            gp.AddArc(x, y + h - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        private static void DrawCenteredText(Graphics g, string text, float fontSize, Color color, RectangleF rect)
        {
            using (Font f = new Font("Consolas", fontSize, FontStyle.Bold, GraphicsUnit.Pixel))
            using (SolidBrush b = new SolidBrush(color))
            using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip
            })
            {
                g.DrawString(text, f, b, rect, sf);
            }
        }

        private static void RenderToCanvas(
            Graphics g,
            TrayIconStyle style,
            UiThemePalette theme,
            string text,
            string sensorTag,
            Color valueColor,
            Color accentColor,
            float fillRatio,
            bool isCritical)
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            Color bgColor = isCritical ? Color.FromArgb(255, 165, 22, 26) : theme.TrayBg;
            Color borderColor = isCritical ? TempPalette.Critical : theme.TrayBorder;
            Color effAccent = isCritical ? Color.White : accentColor;
            Color effText = isCritical ? Color.White : valueColor;
            float f2 = text.Length >= 3 ? 13.5f : 18.5f;

            switch (style)
            {
                case TrayIconStyle.GlassPill:
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        using (GraphicsPath gp = CreateRoundedRect(1f, 1f, 30f, 30f, 8f))
                        {
                            using (SolidBrush bg = new SolidBrush(bgColor))
                                g.FillPath(bg, gp);
                            using (Pen bp = new Pen(borderColor, 1.5f))
                                g.DrawPath(bp, gp);
                        }
                        using (SolidBrush pill = new SolidBrush(effAccent))
                            g.FillRectangle(pill, 9f, 26f, 14f, 3f);
                        DrawCenteredText(g, text, text.Length >= 3 ? 13.0f : 18.0f, effText, new RectangleF(0f, 1f, 33f, 25f));
                        break;
                    }

                case TrayIconStyle.TelemetryBar:
                    {
                        g.SmoothingMode = SmoothingMode.None;
                        using (SolidBrush bg = new SolidBrush(bgColor))
                            g.FillRectangle(bg, 1, 1, 30, 30);
                        using (Pen bp = new Pen(borderColor, 1.5f))
                            g.DrawRectangle(bp, 1, 1, 29, 29);

                        // Live horizontal level bar at bottom
                        using (SolidBrush tr = new SolidBrush(theme.SegEmpty))
                            g.FillRectangle(tr, 3, 24, 26, 5);
                        int barW = Math.Max(3, (int)Math.Round(26f * fillRatio));
                        using (SolidBrush fl = new SolidBrush(effAccent))
                            g.FillRectangle(fl, 3, 24, barW, 5);

                        DrawCenteredText(g, text, text.Length >= 3 ? 13.0f : 18.0f, effText, new RectangleF(0f, 0f, 33f, 24f));
                        break;
                    }

                case TrayIconStyle.CornerBracket:
                    {
                        g.SmoothingMode = SmoothingMode.None;
                        Color darkBack = isCritical ? Color.FromArgb(240, 150, 18, 22) : Color.FromArgb(232, bgColor.R, bgColor.G, bgColor.B);
                        using (SolidBrush bg = new SolidBrush(darkBack))
                            g.FillRectangle(bg, 2, 2, 28, 28);

                        // Razor-sharp 4-corner tactical HUD brackets
                        using (Pen cp = new Pen(effAccent, 2f))
                        {
                            // Top-left
                            g.DrawLine(cp, 1, 2, 8, 2); g.DrawLine(cp, 2, 1, 2, 8);
                            // Top-right
                            g.DrawLine(cp, 24, 2, 31, 2); g.DrawLine(cp, 30, 1, 30, 8);
                            // Bottom-left
                            g.DrawLine(cp, 1, 30, 8, 30); g.DrawLine(cp, 2, 24, 2, 31);
                            // Bottom-right
                            g.DrawLine(cp, 24, 30, 31, 30); g.DrawLine(cp, 30, 24, 30, 31);
                        }
                        DrawCenteredText(g, text, text.Length >= 3 ? 13.5f : 18.5f, effText, new RectangleF(0f, 1f, 33f, 31f));
                        break;
                    }

                case TrayIconStyle.ArcGauge:
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        using (SolidBrush bg = new SolidBrush(bgColor))
                            g.FillEllipse(bg, 1f, 1f, 30f, 30f);

                        RectangleF arcR = new RectangleF(3f, 3f, 26f, 26f);
                        using (Pen trackPen = new Pen(theme.SegEmpty, 3f))
                        {
                            trackPen.StartCap = LineCap.Flat;
                            trackPen.EndCap = LineCap.Flat;
                            g.DrawArc(trackPen, arcR, 135f, 270f);
                        }
                        float sweep = Math.Max(18f, 270f * fillRatio);
                        using (Pen valPen = new Pen(effAccent, 3f))
                        {
                            valPen.StartCap = LineCap.Flat;
                            valPen.EndCap = LineCap.Flat;
                            g.DrawArc(valPen, arcR, 135f, sweep);
                        }
                        DrawCenteredText(g, text, text.Length >= 3 ? 11.5f : 15.0f, effText, new RectangleF(0f, 1f, 33f, 31f));
                        break;
                    }

                case TrayIconStyle.SplitTag:
                    {
                        g.SmoothingMode = SmoothingMode.None;
                        using (SolidBrush bg = new SolidBrush(bgColor))
                            g.FillRectangle(bg, 1, 1, 30, 30);

                        // Top header strip with sensor label (CPU/GPU/RAM/FPS/MAX -> 3 chars or 1 char)
                        using (SolidBrush topB = new SolidBrush(effAccent))
                            g.FillRectangle(topB, 2, 2, 28, 10);
                        Color tagTxtCol = GetContrastText(effAccent);
                        DrawCenteredText(g, sensorTag, 9.5f, tagTxtCol, new RectangleF(0f, 1.5f, 33f, 11f));

                        using (Pen bp = new Pen(borderColor, 1.5f))
                            g.DrawRectangle(bp, 1, 1, 29, 29);

                        DrawCenteredText(g, text, text.Length >= 3 ? 12.5f : 16.5f, effText, new RectangleF(0f, 12f, 33f, 19f));
                        break;
                    }

                case TrayIconStyle.CrispOutline:
                    {
                        g.SmoothingMode = SmoothingMode.None;
                        Color coreBg = isCritical ? Color.FromArgb(255, 165, 22, 26) : Color.FromArgb(255, 8, 8, 11);
                        using (SolidBrush bg = new SolidBrush(coreBg))
                            g.FillRectangle(bg, 1, 1, 30, 30);
                        using (Pen bp = new Pen(effAccent, 2.5f))
                            g.DrawRectangle(bp, 2, 2, 28, 28);
                        Color txtCol = isCritical ? Color.White : Color.FromArgb(255, 248, 248, 252);
                        DrawCenteredText(g, text, text.Length >= 3 ? 13.0f : 18.0f, txtCol, new RectangleF(0f, 1f, 33f, 31f));
                        break;
                    }

                case TrayIconStyle.MinimalText:
                    {
                        g.SmoothingMode = SmoothingMode.None;
                        float fs = text.Length >= 3 ? 14.5f : 20.5f;
                        RectangleF r = new RectangleF(0f, 0f, 33f, 27f);
                        // Clean 1px contrast halo so transparent digits stay legible on dark OR light taskbars
                        Color halo = theme.IsLight ? Color.FromArgb(230, 248, 250, 252) : Color.FromArgb(230, 6, 6, 9);
                        DrawCenteredText(g, text, fs, halo, new RectangleF(r.X - 1f, r.Y, r.Width, r.Height));
                        DrawCenteredText(g, text, fs, halo, new RectangleF(r.X + 1f, r.Y, r.Width, r.Height));
                        DrawCenteredText(g, text, fs, halo, new RectangleF(r.X, r.Y - 1f, r.Width, r.Height));
                        DrawCenteredText(g, text, fs, halo, new RectangleF(r.X, r.Y + 1f, r.Width, r.Height));
                        Color pureVal = isCritical ? TempPalette.Critical : (theme.IsLight ? theme.TextPrimary : Color.White);
                        DrawCenteredText(g, text, fs, pureVal, r);

                        using (SolidBrush ul = new SolidBrush(isCritical ? TempPalette.Critical : accentColor))
                            g.FillRectangle(ul, 3, 27, 26, 3);
                        break;
                    }

                case TrayIconStyle.VerticalMeter:
                    {
                        g.SmoothingMode = SmoothingMode.None;
                        using (SolidBrush bg = new SolidBrush(bgColor))
                            g.FillRectangle(bg, 1, 1, 30, 30);
                        using (Pen bp = new Pen(borderColor, 1.5f))
                            g.DrawRectangle(bp, 1, 1, 29, 29);

                        // Left-side 4px vertical live telemetry meter
                        using (SolidBrush tr = new SolidBrush(theme.SegEmpty))
                            g.FillRectangle(tr, 3, 3, 4, 26);
                        int fillH = Math.Max(3, (int)Math.Round(26f * fillRatio));
                        using (SolidBrush fl = new SolidBrush(effAccent))
                            g.FillRectangle(fl, 3, 29 - fillH, 4, fillH);

                        DrawCenteredText(g, text, text.Length >= 3 ? 11.0f : 15.5f, effText, new RectangleF(8f, 1f, 23f, 30f));
                        break;
                    }

                case TrayIconStyle.SolidBadge:
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        Color tileFill = isCritical ? TempPalette.Critical : accentColor;
                        using (GraphicsPath gp = CreateRoundedRect(1f, 1f, 30f, 30f, 5f))
                        {
                            using (SolidBrush bg = new SolidBrush(tileFill))
                                g.FillPath(bg, gp);
                            using (Pen bp = new Pen(Color.FromArgb(90, 0, 0, 0), 1.5f))
                                g.DrawPath(bp, gp);
                        }
                        Color invTxt = GetContrastText(tileFill);
                        DrawCenteredText(g, text, text.Length >= 3 ? 13.5f : 19.0f, invTxt, new RectangleF(0f, 1f, 33f, 31f));
                        break;
                    }

                case TrayIconStyle.Precision:
                default:
                    {
                        g.SmoothingMode = SmoothingMode.None;
                        using (SolidBrush bg = new SolidBrush(bgColor))
                            g.FillRectangle(bg, 1, 1, 30, 30);
                        using (SolidBrush stripBrush = new SolidBrush(effAccent))
                            g.FillRectangle(stripBrush, 2, 2, 28, 4);
                        using (Pen borderPen = new Pen(borderColor, 1.5f))
                            g.DrawRectangle(borderPen, 1, 1, 29, 29);
                        DrawCenteredText(g, text, f2, effText, new RectangleF(0f, 5f, 33f, 26f));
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
            _canvas.Dispose();
        }
    }
}
