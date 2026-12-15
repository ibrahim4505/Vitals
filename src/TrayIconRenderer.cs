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

        public TrayIconRenderer()
        {
            _iconSize = QueryNativeTrayIconSize();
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
                RenderToCanvas(g, _iconSize, style, theme, text, sensorTag, valueColor, accentColor, fillRatio, isCritical);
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
        /// Draws a crisp preview of any of the 10 tray styles directly onto a UI Graphics surface.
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
            int sz = Math.Max(24, Math.Min(48, Math.Max(destRect.Width, destRect.Height)));
            using (Bitmap bmp = new Bitmap(sz, sz, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics bg = Graphics.FromImage(bmp))
                {
                    bg.Clear(Color.Transparent);
                    RenderToCanvas(bg, sz, style, theme, text, sensorTag, theme.TrayText, accentColor, fillRatio, false);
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
            return lum > 0.56 ? Color.FromArgb(255, 14, 16, 22) : Color.White;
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
            if (fontSizePx < 7.5f) fontSizePx = 7.5f;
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
            bool isCritical)
        {
            float s = sz / 32f;
            bool compact = sz <= 18;
            g.TextRenderingHint = compact ? TextRenderingHint.SingleBitPerPixelGridFit : TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            Color bgColor = isCritical ? Color.FromArgb(255, 178, 28, 34) : theme.TrayBg;
            Color borderColor = isCritical ? TempPalette.Critical : theme.TrayBorder;
            Color effAccent = isCritical ? Color.White : accentColor;
            Color effText = isCritical ? Color.White : valueColor;

            // Crisp native font sizing: larger & cleaner than Consolas on 16/20/24/32 px trays
            float fMain = (text.Length >= 3 ? 14.5f : 20.5f) * s;
            float fMed = (text.Length >= 3 ? 13.5f : 19.0f) * s;
            float fSmall = (text.Length >= 3 ? 12.0f : 16.5f) * s;
            float borderW = Math.Max(1f, (float)Math.Round(1.25f * s));
            float inset = Math.Max(0.5f, (float)Math.Floor(1f * s));
            float boxSpan = sz - inset * 2f;

            switch (style)
            {
                case TrayIconStyle.GlassPill:
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        float rad = Math.Max(3.5f, 8f * s);
                        using (GraphicsPath gp = CreateRoundedRect(inset, inset, boxSpan, boxSpan, rad))
                        {
                            using (SolidBrush bg = new SolidBrush(bgColor))
                                g.FillPath(bg, gp);
                            using (Pen bp = new Pen(borderColor, borderW))
                                g.DrawPath(bp, gp);
                        }
                        float pillW = Math.Max(6f, (float)Math.Round(14f * s));
                        float pillH = Math.Max(2f, (float)Math.Round(2.6f * s));
                        float pillX = (sz - pillW) * 0.5f;
                        float pillY = sz - inset - pillH - Math.Max(1.5f, 2f * s);
                        using (GraphicsPath pp = CreateRoundedRect(pillX, pillY, pillW, pillH, pillH * 0.5f))
                        using (SolidBrush pill = new SolidBrush(effAccent))
                            g.FillPath(pill, pp);
                        DrawCenteredText(g, text, fMed, effText, new RectangleF(0f, 0f, sz, pillY));
                        break;
                    }

                case TrayIconStyle.TelemetryBar:
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        float rad = Math.Max(2.5f, 4.5f * s);
                        using (GraphicsPath gp = CreateRoundedRect(inset, inset, boxSpan, boxSpan, rad))
                        {
                            using (SolidBrush bg = new SolidBrush(bgColor))
                                g.FillPath(bg, gp);
                            using (Pen bp = new Pen(borderColor, borderW))
                                g.DrawPath(bp, gp);
                        }
                        g.SmoothingMode = SmoothingMode.None;
                        int pad = Math.Max(2, (int)Math.Round(3f * s));
                        int barH = Math.Max(2, (int)Math.Round(4f * s));
                        int barY = sz - pad - barH;
                        int barTrackW = sz - pad * 2;
                        using (SolidBrush tr = new SolidBrush(theme.SegEmpty))
                            g.FillRectangle(tr, pad, barY, barTrackW, barH);
                        int barW = Math.Max(2, (int)Math.Round(barTrackW * fillRatio));
                        using (SolidBrush fl = new SolidBrush(effAccent))
                            g.FillRectangle(fl, pad, barY, barW, barH);

                        DrawCenteredText(g, text, fMed, effText, new RectangleF(0f, 0f, sz, barY));
                        break;
                    }

                case TrayIconStyle.CornerBracket:
                    {
                        g.SmoothingMode = SmoothingMode.None;
                        int bPad = Math.Max(1, (int)Math.Round(2f * s));
                        Color darkBack = isCritical ? Color.FromArgb(245, 165, 24, 30) : Color.FromArgb(240, bgColor.R, bgColor.G, bgColor.B);
                        using (SolidBrush bg = new SolidBrush(darkBack))
                            g.FillRectangle(bg, bPad, bPad, sz - bPad * 2, sz - bPad * 2);

                        int arm = Math.Max(4, (int)Math.Round(7f * s));
                        int thick = Math.Max(1, (int)Math.Round(2f * s));
                        using (SolidBrush cb = new SolidBrush(effAccent))
                        {
                            // Top-left
                            g.FillRectangle(cb, 0, 0, arm, thick); g.FillRectangle(cb, 0, 0, thick, arm);
                            // Top-right
                            g.FillRectangle(cb, sz - arm, 0, arm, thick); g.FillRectangle(cb, sz - thick, 0, thick, arm);
                            // Bottom-left
                            g.FillRectangle(cb, 0, sz - thick, arm, thick); g.FillRectangle(cb, 0, sz - arm, thick, arm);
                            // Bottom-right
                            g.FillRectangle(cb, sz - arm, sz - thick, arm, thick); g.FillRectangle(cb, sz - thick, sz - arm, thick, arm);
                        }
                        DrawCenteredText(g, text, fMain, effText, new RectangleF(0f, 0f, sz, sz));
                        break;
                    }

                case TrayIconStyle.ArcGauge:
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        using (SolidBrush bg = new SolidBrush(bgColor))
                            g.FillEllipse(bg, inset, inset, boxSpan, boxSpan);

                        float penW = Math.Max(1.8f, 2.8f * s);
                        float arcIn = inset + penW * 0.7f;
                        RectangleF arcR = new RectangleF(arcIn, arcIn, sz - arcIn * 2f, sz - arcIn * 2f);
                        using (Pen trackPen = new Pen(theme.SegEmpty, penW))
                        {
                            trackPen.StartCap = LineCap.Round;
                            trackPen.EndCap = LineCap.Round;
                            g.DrawArc(trackPen, arcR, 135f, 270f);
                        }
                        float sweep = Math.Max(20f, 270f * fillRatio);
                        using (Pen valPen = new Pen(effAccent, penW))
                        {
                            valPen.StartCap = LineCap.Round;
                            valPen.EndCap = LineCap.Round;
                            g.DrawArc(valPen, arcR, 135f, sweep);
                        }
                        DrawCenteredText(g, text, fSmall, effText, new RectangleF(0f, 0.5f * s, sz, sz));
                        break;
                    }

                case TrayIconStyle.SplitTag:
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        float rad = Math.Max(2f, 4f * s);
                        using (GraphicsPath gp = CreateRoundedRect(inset, inset, boxSpan, boxSpan, rad))
                        {
                            using (SolidBrush bg = new SolidBrush(bgColor))
                                g.FillPath(bg, gp);
                        }
                        g.SmoothingMode = SmoothingMode.None;
                        if (compact)
                        {
                            // At 16px, 3-char micro labels blur; render a sharp top accent header strip + full-size number
                            int bandH = Math.Max(3, (int)Math.Round(5f * s));
                            using (SolidBrush topB = new SolidBrush(effAccent))
                                g.FillRectangle(topB, (int)inset + 1, (int)inset + 1, sz - ((int)inset + 1) * 2, bandH);
                            DrawCenteredText(g, text, fMed, effText, new RectangleF(0f, bandH, sz, sz - bandH));
                        }
                        else
                        {
                            int bandH = (int)Math.Round(10f * s);
                            using (SolidBrush topB = new SolidBrush(effAccent))
                                g.FillRectangle(topB, (int)inset + 1, (int)inset + 1, sz - ((int)inset + 1) * 2, bandH);
                            Color tagTxtCol = GetContrastText(effAccent);
                            DrawCenteredText(g, sensorTag, 8.8f * s, tagTxtCol, new RectangleF(0f, inset, sz, bandH + 1f));
                            DrawCenteredText(g, text, fSmall * 1.06f, effText, new RectangleF(0f, inset + bandH, sz, sz - inset - bandH));
                        }
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        using (GraphicsPath gp = CreateRoundedRect(inset, inset, boxSpan, boxSpan, rad))
                        using (Pen bp = new Pen(borderColor, borderW))
                            g.DrawPath(bp, gp);
                        break;
                    }

                case TrayIconStyle.CrispOutline:
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        float rad = Math.Max(2.5f, 5f * s);
                        Color coreBg = isCritical ? Color.FromArgb(255, 178, 28, 34) : Color.FromArgb(255, 10, 12, 17);
                        float ringW = Math.Max(1.4f, 2.2f * s);
                        float rIn = Math.Max(1f, ringW * 0.5f);
                        using (GraphicsPath gp = CreateRoundedRect(rIn, rIn, sz - rIn * 2f, sz - rIn * 2f, rad))
                        {
                            using (SolidBrush bg = new SolidBrush(coreBg))
                                g.FillPath(bg, gp);
                            using (Pen bp = new Pen(effAccent, ringW))
                                g.DrawPath(bp, gp);
                        }
                        Color txtCol = isCritical ? Color.White : Color.FromArgb(255, 246, 248, 252);
                        DrawCenteredText(g, text, fMed, txtCol, new RectangleF(0f, 0f, sz, sz));
                        break;
                    }

                case TrayIconStyle.MinimalText:
                    {
                        g.SmoothingMode = SmoothingMode.None;
                        float fs = (text.Length >= 3 ? 15.0f : 22.0f) * s;
                        int ulH = Math.Max(2, (int)Math.Round(3f * s));
                        int ulY = sz - ulH;
                        RectangleF r = new RectangleF(0f, 0f, sz, ulY);
                        // Clean 1px contrast shadow for legibility on both dark and light taskbars
                        Color halo = theme.IsLight ? Color.FromArgb(235, 248, 250, 252) : Color.FromArgb(235, 6, 8, 12);
                        DrawCenteredText(g, text, fs, halo, new RectangleF(r.X - 1f, r.Y, r.Width, r.Height));
                        DrawCenteredText(g, text, fs, halo, new RectangleF(r.X + 1f, r.Y, r.Width, r.Height));
                        DrawCenteredText(g, text, fs, halo, new RectangleF(r.X, r.Y - 1f, r.Width, r.Height));
                        DrawCenteredText(g, text, fs, halo, new RectangleF(r.X, r.Y + 1f, r.Width, r.Height));
                        Color pureVal = isCritical ? TempPalette.Critical : (theme.IsLight ? theme.TextPrimary : Color.White);
                        DrawCenteredText(g, text, fs, pureVal, r);

                        int ulPad = Math.Max(1, (int)Math.Round(3f * s));
                        using (SolidBrush ul = new SolidBrush(isCritical ? TempPalette.Critical : accentColor))
                            g.FillRectangle(ul, ulPad, ulY, sz - ulPad * 2, ulH);
                        break;
                    }

                case TrayIconStyle.VerticalMeter:
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        float rad = Math.Max(2.5f, 4.5f * s);
                        using (GraphicsPath gp = CreateRoundedRect(inset, inset, boxSpan, boxSpan, rad))
                        {
                            using (SolidBrush bg = new SolidBrush(bgColor))
                                g.FillPath(bg, gp);
                            using (Pen bp = new Pen(borderColor, borderW))
                                g.DrawPath(bp, gp);
                        }
                        g.SmoothingMode = SmoothingMode.None;
                        int pad = Math.Max(2, (int)Math.Round(3f * s));
                        int barW = Math.Max(2, (int)Math.Round(4f * s));
                        int trackH = sz - pad * 2;
                        using (SolidBrush tr = new SolidBrush(theme.SegEmpty))
                            g.FillRectangle(tr, pad, pad, barW, trackH);
                        int fillH = Math.Max(2, (int)Math.Round(trackH * fillRatio));
                        using (SolidBrush fl = new SolidBrush(effAccent))
                            g.FillRectangle(fl, pad, pad + trackH - fillH, barW, fillH);

                        float textX = pad + barW + 1f;
                        DrawCenteredText(g, text, fSmall, effText, new RectangleF(textX, 0f, sz - textX - 1f, sz));
                        break;
                    }

                case TrayIconStyle.SolidBadge:
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        float rad = Math.Max(3f, 6f * s);
                        Color tileFill = isCritical ? TempPalette.Critical : accentColor;
                        using (GraphicsPath gp = CreateRoundedRect(inset, inset, boxSpan, boxSpan, rad))
                        {
                            using (SolidBrush bg = new SolidBrush(tileFill))
                                g.FillPath(bg, gp);
                            using (Pen bp = new Pen(Color.FromArgb(72, 0, 0, 0), borderW))
                                g.DrawPath(bp, gp);
                        }
                        Color invTxt = GetContrastText(tileFill);
                        DrawCenteredText(g, text, fMain, invTxt, new RectangleF(0f, 0f, sz, sz));
                        break;
                    }

                case TrayIconStyle.Precision:
                default:
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        float rad = Math.Max(2.5f, 5f * s);
                        using (GraphicsPath gp = CreateRoundedRect(inset, inset, boxSpan, boxSpan, rad))
                        {
                            using (SolidBrush bg = new SolidBrush(bgColor))
                                g.FillPath(bg, gp);
                        }
                        int stripH = Math.Max(2, (int)Math.Round(3.5f * s));
                        int stripPad = Math.Max(2, (int)Math.Round(3f * s));
                        g.SmoothingMode = SmoothingMode.None;
                        using (SolidBrush stripBrush = new SolidBrush(effAccent))
                            g.FillRectangle(stripBrush, stripPad, (int)Math.Ceiling(inset) + 1, sz - stripPad * 2, stripH);

                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        using (GraphicsPath gp = CreateRoundedRect(inset, inset, boxSpan, boxSpan, rad))
                        using (Pen borderPen = new Pen(borderColor, borderW))
                            g.DrawPath(borderPen, gp);

                        float topUsed = inset + stripH + 1f;
                        DrawCenteredText(g, text, fMed, effText, new RectangleF(0f, topUsed, sz, sz - topUsed));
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
