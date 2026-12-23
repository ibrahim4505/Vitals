using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace TempPulse
{
    /// <summary>
    /// Renders all 10 distinct, non-AI-slop, high-legibility Vitals tray panel UI architectures
    /// (PrecisionGrid, NativeFluent, MinimalGhost, RadialCockpit, SparklineScope, BentoCards,
    /// ProTable, StudioMeters, SplitStudio, ThermalMatrix).
    /// Every layout adapts cleanly to any panel width (380..720 px) and all 10 color themes.
    /// </summary>
    internal sealed class PanelDashboardRenderer : IDisposable
    {
        private readonly StringFormat _typographic = StringFormat.GenericTypographic;
        private readonly Font _fMicro = new Font("Consolas", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fTiny = new Font("Consolas", 11.0f, FontStyle.Regular, GraphicsUnit.Pixel);
        private readonly Font _fSub = new Font("Consolas", 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        private readonly Font _fVal = new Font("Consolas", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fMed = new Font("Consolas", 17.0f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fMedLarge = new Font("Consolas", 20.0f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fHeroMed = new Font("Consolas", 21.0f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fHeroBig = new Font("Consolas", 26.0f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fTempBig = new Font("Consolas", 30.0f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fTempGiant = new Font("Consolas", 36.0f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fTempXLarge = new Font("Consolas", 42.0f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fUi = new Font("Segoe UI", 13.0f, FontStyle.Regular, GraphicsUnit.Pixel);
        private readonly Font _fUiBold = new Font("Segoe UI", 14.0f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _fUiSub = new Font("Segoe UI", 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);

        private readonly Font _studioTemp = new Font("Segoe UI", 37f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _studioCompact = new Font("Segoe UI", 29f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font _studioState = new Font("Segoe UI", 24f, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly GraphicsPath _studioRotor = CreateStudioRotor();

        private float _cpuFanAngleRad;
        private float _gpuFanAngleRad;
        private Action _onCleanRam;
        private Action _onResetStats;
        private string _ramCleanStatus;
        private bool _ramCleaning;
        private int _selectedDriveIdx;

        public void SetFanAngles(float cpuAngleRad, float gpuAngleRad)
        {
            _cpuFanAngleRad = cpuAngleRad;
            _gpuFanAngleRad = gpuAngleRad;
        }

        public void SetActionContext(Action onCleanRam, Action onResetStats, string ramCleanStatus, bool ramCleaning)
        {
            _onCleanRam = onCleanRam;
            _onResetStats = onResetStats;
            _ramCleanStatus = ramCleanStatus;
            _ramCleaning = ramCleaning;
        }

        private static bool IsCpuFanSpinning(SystemSnapshot snap)
        {
            return snap.CpuFanAvailable && snap.CpuFanRpm > 0;
        }

        private static bool IsGpuFanSpinning(SystemSnapshot snap)
        {
            return snap.GpuFanAvailable && (snap.GpuFanRpm > 0 || (snap.GpuFanRpm < 0 && snap.GpuFanPercent > 0));
        }

        public int EstimateDashboardHeight(PanelUiStyle style, SystemSnapshot snap, bool hasDrive)
        {
            int extra = (snap.PchTempAvailable ? 34 : 0) + (hasDrive ? 52 : 0);
            switch (style)
            {
                case PanelUiStyle.VitalsStudio:
                    return 516;
                case PanelUiStyle.NativeFluent:
                    return 22 + 64 + 66 + 66 + 78 + extra;
                case PanelUiStyle.MinimalGhost:
                    return 22 + 44 + 34 + 34 + 44 + 44 + extra + 8;
                case PanelUiStyle.RadialCockpit:
                    return 22 + 44 + 132 + 102 + extra + 8;
                case PanelUiStyle.SparklineScope:
                    return 22 + 44 + 92 + 92 + 78 + extra + 6;
                case PanelUiStyle.BentoCards:
                    return 22 + 78 + 106 + 74 + extra + 14;
                case PanelUiStyle.ProTable:
                    return 22 + 26 + 32 * 5 + (snap.PchTempAvailable ? 32 : 0) + (hasDrive ? 32 : 0) + 12;
                case PanelUiStyle.StudioMeters:
                    return 22 + 48 * 5 + extra + 12;
                case PanelUiStyle.SplitStudio:
                    return 22 + 244 + extra + 12;
                case PanelUiStyle.PrecisionGrid:
                default:
                    return 22 + 62 + 102 + 94 + extra;
            }
        }

        public int Render(
            Graphics g,
            PanelUiStyle style,
            UiThemePalette t,
            SystemSnapshot snap,
            AppSettings settings,
            int width,
            int startY,
            bool hasDrive,
            string hoveredId,
            Action<string, Rectangle, Action> addContentButton,
            Action onRestartAsAdmin,
            int viewportHeight = 0)
        {
            StudioFanBounds = Rectangle.Empty;
            switch (style)
            {
                case PanelUiStyle.VitalsStudio:
                    return DrawVitalsStudio(g, t, snap, settings, width, startY, hasDrive, hoveredId, addContentButton, onRestartAsAdmin, viewportHeight);
                case PanelUiStyle.NativeFluent:
                    return DrawNativeFluent(g, t, snap, settings, width, startY, hasDrive, hoveredId, addContentButton, onRestartAsAdmin, viewportHeight);
                case PanelUiStyle.MinimalGhost:
                    return DrawMinimalGhost(g, t, snap, settings, width, startY, hasDrive, hoveredId, addContentButton, onRestartAsAdmin, viewportHeight);
                case PanelUiStyle.RadialCockpit:
                    return DrawRadialCockpit(g, t, snap, settings, width, startY, hasDrive, hoveredId, addContentButton, onRestartAsAdmin, viewportHeight);
                case PanelUiStyle.SparklineScope:
                    return DrawSparklineScope(g, t, snap, settings, width, startY, hasDrive, hoveredId, addContentButton, onRestartAsAdmin, viewportHeight);
                case PanelUiStyle.BentoCards:
                    return DrawBentoCards(g, t, snap, settings, width, startY, hasDrive, hoveredId, addContentButton, onRestartAsAdmin, viewportHeight);
                case PanelUiStyle.ProTable:
                    return DrawProTable(g, t, snap, settings, width, startY, hasDrive, hoveredId, addContentButton, onRestartAsAdmin, viewportHeight);
                case PanelUiStyle.StudioMeters:
                    return DrawStudioMeters(g, t, snap, settings, width, startY, hasDrive, hoveredId, addContentButton, onRestartAsAdmin, viewportHeight);
                case PanelUiStyle.SplitStudio:
                    return DrawSplitStudio(g, t, snap, settings, width, startY, hasDrive, hoveredId, addContentButton, onRestartAsAdmin, viewportHeight);
                case PanelUiStyle.PrecisionGrid:
                default:
                    return DrawPrecisionGrid(g, t, snap, settings, width, startY, hasDrive, hoveredId, addContentButton, onRestartAsAdmin, viewportHeight);
            }
        }

        #region Shared Helpers

        private int DrawDeviceBar(Graphics g, UiThemePalette t, SystemSnapshot snap, int width, int y, string hoveredId, Action<string, Rectangle, Action> addBtn)
        {
            int h = 34;
            using (SolidBrush db = new SolidBrush(t.BgSubBar))
                g.FillRectangle(db, 1, y, width - 2, h);
            using (Pen hp = new Pen(t.Hairline, 1f))
                g.DrawLine(hp, 1, y + h, width - 2, y + h);

            // Right utility actions: RAM Temizle + Min/Ort/Maks Sıfırla (compute rects first so leftTxt never overlaps)
            Rectangle resetR = new Rectangle(width - 118, y + 5, 104, 24);
            bool resetHov = hoveredId == "dash_reset_stats";
            FillRoundRect(g, resetR, 6f, resetHov ? t.BgHover : t.BgHeader, resetHov ? t.TextMuted : t.BorderOuter, 1f);
            using (SolidBrush rb = new SolidBrush(resetHov ? t.TextPrimary : t.TextMuted))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(UiText.Get("Min/Maks sıfırla"), _fTiny, rb, resetR, sf);
            if (addBtn != null && _onResetStats != null)
                addBtn("dash_reset_stats", resetR, _onResetStats);

            string cleanLbl = _ramCleaning ? UiText.Get("TEMİZLENİYOR...") : (!string.IsNullOrEmpty(_ramCleanStatus) ? _ramCleanStatus : UiText.Get("RAM TEMİZLE"));
            int cleanW = Math.Max(104, (int)Math.Ceiling(g.MeasureString(cleanLbl, _fTiny, 200, _typographic).Width) + 20);
            if (cleanW > 170) cleanW = 170;
            Rectangle cleanR = new Rectangle(resetR.X - cleanW - 8, y + 5, cleanW, 24);
            bool cleanHov = hoveredId == "dash_clean_ram";
            bool hasMsg = !string.IsNullOrEmpty(_ramCleanStatus);
            Color cleanBorder = hasMsg ? t.StatusCool : (cleanHov ? t.Accent : t.BorderOuter);
            Color cleanBg = hasMsg ? Color.FromArgb(28, t.StatusCool) : (cleanHov ? Color.FromArgb(30, t.Accent) : t.BgHeader);
            Color cleanFg = hasMsg ? t.StatusCool : (cleanHov ? t.Accent : t.TextPrimary);
            FillRoundRect(g, cleanR, 6f, cleanBg, cleanBorder, 1f);
            using (SolidBrush cb = new SolidBrush(cleanFg))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(cleanLbl, _fTiny, cb, cleanR, sf);
            if (addBtn != null && _onCleanRam != null && !_ramCleaning)
                addBtn("dash_clean_ram", cleanR, _onCleanRam);

            string spec = !string.IsNullOrEmpty(snap.RamSpecLabel) ? snap.RamSpecLabel : "RAM";
            string typeTag = snap.IsDesktop ? UiText.Get("MASAÜSTÜ") : "LAPTOP";
            string leftTxt = spec + "  ·  " + typeTag;
            using (SolidBrush nb = new SolidBrush(t.TextMuted))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center })
                g.DrawString(leftTxt, _fMicro, nb, new Rectangle(16, y, Math.Max(50, cleanR.X - 24), h), sf);

            return y + h;
        }

        private void DrawAdminFpsButton(
            Graphics g, UiThemePalette t, Rectangle rect, string hoveredId,
            Action<string, Rectangle, Action> addBtn, Action onRestartAsAdmin)
        {
            bool hover = hoveredId == "admin_fps";
            using (SolidBrush b = new SolidBrush(hover ? Color.FromArgb(40, t.Accent) : t.BgHeader))
                g.FillRectangle(b, rect);
            using (Pen p = new Pen(t.Accent, 1f))
                g.DrawRectangle(p, rect);
            using (SolidBrush tb = new SolidBrush(t.Accent))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(UiText.Get("YÖNETİCİ İZNİ İLE AÇ (FPS + FAN) →"), _fMicro, tb, rect, sf);

            if (addBtn != null)
                addBtn("admin_fps", rect, () => { if (onRestartAsAdmin != null) onRestartAsAdmin(); });
        }

        private int DrawOptionalPchAndSsd(
            Graphics g, UiThemePalette t, SystemSnapshot snap, AppSettings settings, int width, int y, bool hasDrive,
            string hoveredId = null, Action<string, Rectangle, Action> addBtn = null)
        {
            if (snap.PchTempAvailable)
            {
                using (Pen h = new Pen(t.Hairline, 1f))
                    g.DrawLine(h, 1, y, width - 2, y);

                using (SolidBrush mb = new SolidBrush(t.TextMicro))
                    g.DrawString(snap.ChipLabel, _fMicro, mb, 16, y + 10);
                using (SolidBrush nb = new SolidBrush(t.TextMuted))
                    g.DrawString(UiText.Get("Anakart / Chipset"), _fSub, nb, 60, y + 9);

                Color pc = snap.PchTempC >= 85f ? t.StatusCritical : (snap.PchTempC >= 75f ? t.StatusWarm : t.StatusCool);
                using (SolidBrush tb = new SolidBrush(pc))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                    g.DrawString(string.Format("{0:0}°C", snap.PchTempC), _fVal, tb, new Rectangle(width - 84, y + 8, 68, 18), sf);

                y += 34;
            }

            if (hasDrive)
            {
                int driveCount;
                SensorMetric drv = GetSelectedDrive(snap, out driveCount);
                if (drv != null)
                {
                    using (Pen h = new Pen(t.Hairline, 1f))
                        g.DrawLine(h, 1, y, width - 2, y);

                    // Row 1 (y+7): SSD tag + letter/model on left; 1/2 switcher + live temp on right
                    int rightUsedW = 16;
                    string tempTxt = drv.Available ? string.Format("{0:0}°C", drv.CurrentC) : "--°C";
                    Color tempCol = drv.Available ? t.GetTempColor(drv.CurrentC, settings.WarnThresholdC) : t.TextMicro;
                    int tempW = 48;
                    using (SolidBrush tb = new SolidBrush(tempCol))
                    using (StringFormat sfR = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                        g.DrawString(tempTxt, _fVal, tb, new Rectangle(width - rightUsedW - tempW, y + 6, tempW, 18), sfR);
                    rightUsedW += tempW + 6;

                    if (driveCount > 1)
                    {
                        string swLbl = (_selectedDriveIdx + 1) + "/" + driveCount + " ›";
                        int swW = Math.Max(38, (int)Math.Ceiling(g.MeasureString(swLbl, _fTiny, 80, _typographic).Width) + 10);
                        Rectangle swR = new Rectangle(width - rightUsedW - swW, y + 6, swW, 18);
                        bool swHov = hoveredId == "dash_next_drive";
                        FillRoundRect(g, swR, 5f, swHov ? t.BgHover : t.BgHeader, swHov ? t.Accent : t.BorderOuter, 1f);
                        using (SolidBrush swb = new SolidBrush(swHov ? t.Accent : t.TextMuted))
                        using (StringFormat sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                            g.DrawString(swLbl, _fTiny, swb, swR, sfC);
                        if (addBtn != null)
                        {
                            int cnt = driveCount;
                            addBtn("dash_next_drive", swR, () => { _selectedDriveIdx = (_selectedDriveIdx + 1) % cnt; });
                        }
                        rightUsedW += swW + 8;
                    }

                    string tagTxt = !string.IsNullOrEmpty(drv.DriveLetters) ? drv.DriveLetters : "SSD";
                    int tagW = Math.Min(84, (int)Math.Ceiling(g.MeasureString(tagTxt, _fMicro, 96, _typographic).Width) + 4);
                    int modelX = Math.Max(60, 16 + tagW + 6);
                    using (SolidBrush mb = new SolidBrush(t.TextMicro))
                    using (StringFormat sfTag = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString(tagTxt, _fMicro, mb, new Rectangle(16, y + 6, Math.Max(36, modelX - 20), 18), sfTag);

                    string modelTxt = ShortDriveName(drv.Name);
                    using (SolidBrush nb = new SolidBrush(t.TextPrimary))
                    using (StringFormat sfL = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString(modelTxt, _fSub, nb, new Rectangle(modelX, y + 6, Math.Max(60, width - rightUsedW - modelX - 4), 18), sfL);

                    // Row 2 (y+28): Used/Total GB on left + inline progress bar in middle + % on right
                    string capTxt = drv.HasDiskCapacity
                        ? string.Format("{0:0} / {1:0} GB", drv.DiskUsedGb, drv.DiskTotalGb)
                        : UiText.Get("Doluluk yok");
                    string pctTxt = drv.HasDiskCapacity ? string.Format(UiText.Get("%{0:0}"), drv.DiskUsedPercent) : "--";
                    Color capCol = !drv.HasDiskCapacity ? t.TextMicro
                        : (drv.DiskUsedPercent >= 90f ? t.StatusCritical : (drv.DiskUsedPercent >= 78f ? t.StatusWarm : t.StatusCool));

                    using (SolidBrush cb = new SolidBrush(t.TextMuted))
                    using (StringFormat sfL = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString(capTxt, _fTiny, cb, new Rectangle(60, y + 27, 118, 16), sfL);

                    using (SolidBrush pb = new SolidBrush(capCol))
                    using (StringFormat sfR = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                        g.DrawString(pctTxt, _fTiny, pb, new Rectangle(width - 56, y + 27, 40, 16), sfR);

                    int barX = 182;
                    int barW = width - 62 - barX;
                    if (barW >= 40)
                    {
                        Rectangle track = new Rectangle(barX, y + 32, barW, 6);
                        FillRoundRect(g, track, 3f, t.SegEmpty, Color.Transparent, 0f);
                        if (drv.HasDiskCapacity)
                        {
                            float dClamped = Math.Max(0f, Math.Min(100f, drv.DiskUsedPercent));
                            int dFill = (int)Math.Round(track.Width * dClamped / 100f);
                            if (dClamped > 0f && dFill < 6) dFill = 6;
                            if (dFill > 0)
                                FillRoundRect(g, new Rectangle(track.X, track.Y, dFill, track.Height), 3f, capCol, Color.Transparent, 0f);
                        }
                    }

                    y += 52;
                }
            }

            return y;
        }

        private SensorMetric GetSelectedDrive(SystemSnapshot snap, out int driveCount)
        {
            driveCount = 0;
            if (snap == null || snap.Drives == null || snap.Drives.Count == 0)
                return null;
            var active = new System.Collections.Generic.List<SensorMetric>();
            for (int i = 0; i < snap.Drives.Count; i++)
            {
                if (snap.Drives[i].Available || snap.Drives[i].HasDiskCapacity)
                    active.Add(snap.Drives[i]);
            }
            driveCount = active.Count;
            if (driveCount == 0) return null;
            if (_selectedDriveIdx < 0 || _selectedDriveIdx >= driveCount)
                _selectedDriveIdx = 0;
            return active[_selectedDriveIdx];
        }

        internal static string FormatGpuFan(SystemSnapshot snap)
        {
            if (snap == null || !snap.GpuFanAvailable) return null;
            if (snap.GpuFanRpm >= 0 && snap.GpuFanPercent >= 0 && snap.GpuFanPercent <= 100)
                return string.Format("{0} RPM · {1}", snap.GpuFanRpm, UiText.Percent(snap.GpuFanPercent));
            if (snap.GpuFanRpm >= 0) return string.Format("{0} RPM", snap.GpuFanRpm);
            if (snap.GpuFanPercent >= 0 && snap.GpuFanPercent <= 100) return string.Format(UiText.Get("FAN %{0}"), snap.GpuFanPercent);
            return null;
        }

        private static string FormatCpuFan(SystemSnapshot snap)
        {
            if (snap.CpuFanAvailable && snap.CpuFanRpm >= 0)
                return string.Format("{0} RPM", snap.CpuFanRpm);
            return null;
        }

        private static string ShortDriveName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "Disk";
            string s = name.Trim();
            if (s.StartsWith("NVMe ", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(5).Trim();
            return s.Length > 0 ? s : "Disk";
        }

        private static Color GetFpsCol(UiThemePalette t, int fps)
        {
            if (fps < 0) return t.TextMicro;
            if (fps >= 60) return t.StatusCool;
            if (fps >= 30) return t.StatusWarm;
            return t.StatusCritical;
        }

        private static Color GetMemCol(UiThemePalette t, float pct)
        {
            if (pct >= 90f) return t.StatusCritical;
            if (pct >= 75f) return t.StatusWarm;
            return t.MemNormal;
        }

        private static void DrawSolidProgressBar(Graphics g, Rectangle rect, float pct, Color fill, Color empty)
        {
            using (SolidBrush eb = new SolidBrush(empty))
                g.FillRectangle(eb, rect);
            float clamped = Math.Max(0f, Math.Min(100f, pct));
            int fw = (int)Math.Round(rect.Width * clamped / 100f);
            if (clamped > 0f && fw < 3) fw = 3;
            if (fw > 0)
            {
                using (SolidBrush fb = new SolidBrush(fill))
                    g.FillRectangle(fb, rect.X, rect.Y, fw, rect.Height);
            }
        }

        private void DrawSegmentedBar(Graphics g, int x, int y, int width, int height, int segments, float pct, Color fill, Color empty, bool available)
        {
            const int gap = 3;
            int segW = Math.Max(2, (width - gap * (segments - 1)) / segments);
            int filled = available ? (int)Math.Round(Math.Max(0f, Math.Min(100f, pct)) / (100f / segments)) : 0;
            if (available && pct > 0f && filled == 0) filled = 1;

            using (SolidBrush bFill = new SolidBrush(fill))
            using (SolidBrush bEmpty = new SolidBrush(empty))
            {
                for (int i = 0; i < segments; i++)
                {
                    int sx = x + i * (segW + gap);
                    int sw = (i == segments - 1) ? Math.Max(segW, (x + width) - sx) : segW;
                    g.FillRectangle(i < filled ? bFill : bEmpty, sx, y, sw, height);
                }
            }
        }

        private int DrawCompactFpsStrip(
            Graphics g, UiThemePalette t, SystemSnapshot snap, int width, int y,
            string hoveredId, Action<string, Rectangle, Action> addBtn, Action onRestartAsAdmin)
        {
            int h = 50;
            using (Pen hp = new Pen(t.Hairline, 1f))
                g.DrawLine(hp, 1, y + h, width - 2, y + h);

            using (SolidBrush mb = new SolidBrush(t.TextMicro))
                g.DrawString("FPS", _fMicro, mb, 16, y + 18);

            if (snap.Fps >= 0)
            {
                using (SolidBrush fb = new SolidBrush(GetFpsCol(t, snap.Fps)))
                    g.DrawString(snap.Fps.ToString(), _fHeroMed, fb, 54, y + 12);
            }
            else
            {
                using (SolidBrush fb = new SolidBrush(t.TextMicro))
                    g.DrawString("--", _fHeroMed, fb, 54, y + 12);
            }

            if (snap.FpsRequiresAdmin && !snap.IsAdmin)
            {
                DrawAdminFpsButton(g, t, new Rectangle(116, y + 11, width - 132, 28), hoveredId, addBtn, onRestartAsAdmin);
            }
            else
            {
                string lowStr = (snap.Fps >= 0 && snap.FpsOnePercentLow > 0) ? (UiText.Get("%1: ") + snap.FpsOnePercentLow) : UiText.Get("%1: --");
                string msStr = (snap.Fps >= 0 && snap.FrameTimeMs > 0f) ? string.Format("{0:0.0} ms", snap.FrameTimeMs) : "-- ms";
                using (SolidBrush sb = new SolidBrush(t.TextMuted))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                    g.DrawString(lowStr + "   ·   " + msStr, _fVal, sb, new Rectangle(110, y, width - 126, h), sf);
            }

            return y + h;
        }

        private static void DrawSparklineGraph(Graphics g, Rectangle rect, TempHistory hist, Color lineColor, UiThemePalette t, float minFloor, float maxCeil)
        {
            using (SolidBrush bg = new SolidBrush(t.BgHeader))
                g.FillRectangle(bg, rect);
            using (Pen grid = new Pen(t.Hairline, 1f))
            {
                g.DrawRectangle(grid, rect);
                int midY = rect.Y + rect.Height / 2;
                g.DrawLine(grid, rect.X + 1, midY, rect.Right - 1, midY);
            }

            int count = hist != null ? hist.Count : 0;
            if (count < 2) return;

            float lo = float.MaxValue;
            float hi = float.MinValue;
            for (int i = 0; i < count; i++)
            {
                float v = hist.GetAt(i);
                if (v < lo) lo = v;
                if (v > hi) hi = v;
            }
            lo = Math.Min(minFloor, lo - 4f);
            hi = Math.Max(maxCeil, hi + 4f);
            float span = Math.Max(15f, hi - lo);

            SmoothingMode prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            PointF[] pts = new PointF[count];
            float padX = 2f;
            float usableW = Math.Max(4f, rect.Width - padX * 2f);
            float usableH = Math.Max(4f, rect.Height - 6f);
            int maxCap = Math.Max(2, hist.Capacity);
            int startSlot = maxCap - count;

            for (int i = 0; i < count; i++)
            {
                float v = hist.GetAt(i);
                float nx = (float)(startSlot + i) / (maxCap - 1);
                float ny = (v - lo) / span;
                if (ny < 0f) ny = 0f;
                if (ny > 1f) ny = 1f;
                pts[i] = new PointF(rect.X + padX + nx * usableW, rect.Bottom - 3f - ny * usableH);
            }

            // Subtle translucent fill under curve
            using (GraphicsPath gp = new GraphicsPath())
            {
                gp.AddLines(pts);
                gp.AddLine(pts[count - 1].X, rect.Bottom - 1, pts[0].X, rect.Bottom - 1);
                gp.CloseFigure();
                using (SolidBrush fill = new SolidBrush(Color.FromArgb(38, lineColor)))
                    g.FillPath(fill, gp);
            }

            using (Pen lp = new Pen(lineColor, 1.7f))
                g.DrawLines(lp, pts);

            g.SmoothingMode = prev;
        }

        private void DrawRadialDial(
            Graphics g, UiThemePalette t, Rectangle bounds,
            string title, string bigValue, string sub1, string sub2,
            float ratio, Color arcColor, Color valColor,
            string fanText = null, float fanAngleRad = 0f, bool fanSpinning = false,
            string statsLine = null)
        {
            int extraH = (!string.IsNullOrEmpty(sub1) ? 18 : 0) +
                         ((fanText != null || !string.IsNullOrEmpty(sub2)) ? 19 : 0) +
                         (!string.IsNullOrEmpty(statsLine) ? 17 : 0);
            int dialSz = Math.Max(74, Math.Min(122, Math.Min(bounds.Width - 20, bounds.Height - extraH - 10)));
            int stackH = dialSz + extraH;
            int dx = bounds.X + (bounds.Width - dialSz) / 2;
            int dy = bounds.Y + Math.Max(2, (bounds.Height - stackH) / 2);
            RectangleF arcR = new RectangleF(dx + 5, dy + 5, dialSz - 10, dialSz - 10);

            SmoothingMode prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            float strokeW = dialSz >= 104 ? 8.0f : 6.5f;
            using (Pen trk = new Pen(t.SegEmpty, strokeW))
            {
                trk.StartCap = LineCap.Flat;
                trk.EndCap = LineCap.Flat;
                g.DrawArc(trk, arcR, 135f, 270f);
            }

            float clamped = Math.Max(0.03f, Math.Min(1f, ratio));
            using (Pen valP = new Pen(arcColor, strokeW))
            {
                valP.StartCap = LineCap.Flat;
                valP.EndCap = LineCap.Flat;
                g.DrawArc(valP, arcR, 135f, 270f * clamped);
            }
            g.SmoothingMode = prev;

            Font dialFont = dialSz >= 104 ? _fHeroBig : (dialSz >= 84 ? _fHeroMed : _fMed);
            using (SolidBrush vb = new SolidBrush(valColor))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(bigValue, dialFont, vb, new RectangleF(dx, dy + 2, dialSz, dialSz - 10), sf);

            using (SolidBrush lb = new SolidBrush(t.TextMicro))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center })
                g.DrawString(title, _fMicro, lb, new RectangleF(bounds.X + 4, dy + dialSz - 14, bounds.Width - 8, 16), sf);

            int curY = dy + dialSz + 5;
            if (!string.IsNullOrEmpty(sub1))
            {
                using (SolidBrush sb = new SolidBrush(t.TextPrimary))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(sub1, _fMicro, sb, new RectangleF(bounds.X + 4, curY, bounds.Width - 8, 16), sf);
                curY += 18;
            }
            if (fanText != null)
            {
                string leftPart = !string.IsNullOrEmpty(sub2) ? (sub2 + "  ·  ") : "";
                float leftW = leftPart.Length > 0 ? g.MeasureString(leftPart, _fTiny, 220, _typographic).Width : 0f;
                float iconSz = 14f;
                float fanW = g.MeasureString(fanText, _fTiny, 140, _typographic).Width;
                float totalW = leftW + iconSz + 5f + fanW;
                float startX = bounds.X + Math.Max(4f, (bounds.Width - totalW) / 2f);

                if (leftW > 0f)
                {
                    using (SolidBrush sb = new SolidBrush(t.TextMuted))
                    using (StringFormat sf = new StringFormat(_typographic) { FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString(leftPart, _fTiny, sb, startX, curY + 1f, sf);
                }
                Color fCol = fanSpinning ? t.FanText : t.TextMicro;
                DrawVectorFanGlyph(g, new RectangleF(startX + leftW, curY, iconSz, iconSz), t.BorderOuter, fCol, t.BgCanvas, fanAngleRad, fanSpinning);
                using (SolidBrush fb = new SolidBrush(fCol))
                using (StringFormat sf = new StringFormat(_typographic) { FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(fanText, _fTiny, fb, startX + leftW + iconSz + 5f, curY + 1f, sf);
                curY += 19;
            }
            else if (!string.IsNullOrEmpty(sub2))
            {
                using (SolidBrush sb = new SolidBrush(t.TextMuted))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(sub2, _fTiny, sb, new RectangleF(bounds.X + 4, curY, bounds.Width - 8, 16), sf);
                curY += 18;
            }

            if (!string.IsNullOrEmpty(statsLine))
            {
                using (SolidBrush st = new SolidBrush(t.TextMuted))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(statsLine, _fTiny, st, new RectangleF(bounds.X + 4, curY, bounds.Width - 8, 16), sf);
            }
        }

        #endregion

        #region 0A. VITALS STUDIO (Flagship 2x2 Modern Rounded Card Dashboard)

        internal static GraphicsPath MakeRoundPath(RectangleF r, float radius)
        {
            GraphicsPath gp = new GraphicsPath();
            float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
            if (d < 1f) { gp.AddRectangle(r); return gp; }
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        internal static void FillRoundRect(Graphics g, Rectangle r, float radius, Color fill, Color border, float borderW = 1f)
        {
            SmoothingMode prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath gp = MakeRoundPath(new RectangleF(r.X, r.Y, r.Width - 1f, r.Height - 1f), radius))
            {
                using (SolidBrush sb = new SolidBrush(fill))
                    g.FillPath(sb, gp);
                if (border.A > 0 && borderW > 0f)
                {
                    using (Pen p = new Pen(border, borderW))
                        g.DrawPath(p, gp);
                }
            }
            g.SmoothingMode = prev;
        }

        private void DrawStudioChip(Graphics g, UiThemePalette t, Rectangle r, string text)
        {
            FillRoundRect(g, r, 6f, t.BgSubBar, t.BorderOuter, 1f);
            using (SolidBrush tb = new SolidBrush(t.TextPrimary))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(text, _fMicro, tb, r, sf);
        }

        private void DrawStudioSubPill(Graphics g, UiThemePalette t, Rectangle r, string label, string value, Color valueCol)
        {
            int innerW = Math.Max(40, r.Width);

            float lblW = g.MeasureString(label, _fUiSub, 400, _typographic).Width;
            float valW = g.MeasureString(value, _fVal, 400, _typographic).Width;
            float valWMicro = g.MeasureString(value, _fMicro, 400, _typographic).Width;

            if (lblW + 6f + valW <= innerW)
            {
                using (SolidBrush lb = new SolidBrush(t.TextMuted))
                using (StringFormat sfL = new StringFormat(_typographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(label, _fUiSub, lb, new RectangleF(r.X, r.Y, innerW, r.Height), sfL);
                using (SolidBrush vb = new SolidBrush(valueCol))
                using (StringFormat sfV = new StringFormat(_typographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(value, _fVal, vb, new RectangleF(r.X, r.Y, innerW, r.Height), sfV);
            }
            else if (lblW + 6f + valWMicro <= innerW)
            {
                using (SolidBrush lb = new SolidBrush(t.TextMuted))
                using (StringFormat sfL = new StringFormat(_typographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(label, _fUiSub, lb, new RectangleF(r.X, r.Y, innerW, r.Height), sfL);
                using (SolidBrush vb = new SolidBrush(valueCol))
                using (StringFormat sfV = new StringFormat(_typographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(value, _fMicro, vb, new RectangleF(r.X, r.Y, innerW, r.Height), sfV);
            }
            else
            {
                // Compact stacked mode for narrow panel widths (720px) -> zero ellipsis!
                Font stackedValFont = valW <= innerW ? _fVal : _fMicro;
                using (SolidBrush lb = new SolidBrush(t.TextMuted))
                using (StringFormat sfL = new StringFormat(_typographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(label, _fTiny, lb, new RectangleF(r.X, r.Y + 5, innerW, 13), sfL);
                using (SolidBrush vb = new SolidBrush(valueCol))
                using (StringFormat sfV = new StringFormat(_typographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(value, stackedValFont, vb, new RectangleF(r.X, r.Y + 19, innerW, 16), sfV);
            }
        }

        private static void DrawVectorFanGlyph(Graphics g, RectangleF circleRect, Color rimCol, Color bladeCol, Color bgCol, float angleRad, bool spinning)
        {
            SmoothingMode prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            bool isLarge = circleRect.Width >= 24f;
            if (isLarge)
            {
                using (SolidBrush bg = new SolidBrush(bgCol))
                    g.FillEllipse(bg, circleRect);
                Color effRim = spinning ? Color.FromArgb(130, bladeCol) : rimCol;
                using (Pen rim = new Pen(effRim, 1.3f))
                    g.DrawEllipse(rim, circleRect);
            }
            else
            {
                Color effRim = spinning ? Color.FromArgb(95, bladeCol) : Color.FromArgb(120, rimCol);
                using (Pen rim = new Pen(effRim, 1.0f))
                    g.DrawEllipse(rim, circleRect);
            }

            float cx = circleRect.X + circleRect.Width / 2f;
            float cy = circleRect.Y + circleRect.Height / 2f;
            float rad = circleRect.Width * (isLarge ? 0.36f : 0.40f);

            using (SolidBrush bb = new SolidBrush(bladeCol))
            {
                for (int i = 0; i < 5; i++)
                {
                    double a0 = i * (2.0 * Math.PI / 5.0) - Math.PI / 2.0 + angleRad;
                    double a1 = a0 + 0.52;
                    double a2 = a0 + 1.04;
                    PointF[] blade =
                    {
                        new PointF(cx + (float)(Math.Cos(a0) * rad * 0.28), cy + (float)(Math.Sin(a0) * rad * 0.28)),
                        new PointF(cx + (float)(Math.Cos(a1) * rad * 1.02), cy + (float)(Math.Sin(a1) * rad * 1.02)),
                        new PointF(cx + (float)(Math.Cos(a2) * rad * 0.86), cy + (float)(Math.Sin(a2) * rad * 0.86)),
                        new PointF(cx + (float)(Math.Cos(a2) * rad * 0.28), cy + (float)(Math.Sin(a2) * rad * 0.28))
                    };
                    g.FillPolygon(bb, blade);
                }
            }
            float hub = Math.Max(3.0f, circleRect.Width * 0.17f);
            using (SolidBrush hb = new SolidBrush(bgCol))
                g.FillEllipse(hb, cx - hub / 2f, cy - hub / 2f, hub, hub);
            using (Pen hp = new Pen(bladeCol, isLarge ? 1.2f : 0.9f))
                g.DrawEllipse(hp, cx - hub / 2f, cy - hub / 2f, hub, hub);

            g.SmoothingMode = prev;
        }

        private void DrawAnimatedFanInline(Graphics g, UiThemePalette t, Rectangle bounds, string fanText, float angleRad, bool spinning, bool alignRight, float iconSize = 14f, Color? bgHint = null)
        {
            string display = !string.IsNullOrEmpty(fanText) ? fanText : "--";
            bool hasValue = !string.IsNullOrEmpty(fanText);
            Color iconCol = spinning ? t.FanText : (hasValue ? t.TextMuted : t.TextMicro);
            Color textCol = spinning ? t.FanText : (hasValue ? t.TextMuted : t.TextMicro);
            Color bg = bgHint.HasValue ? bgHint.Value : t.BgCanvas;

            float gap = 5f;
            float textW = g.MeasureString(display, _fMicro, bounds.Width, _typographic).Width;
            float maxTextW = Math.Max(14f, bounds.Width - iconSize - gap);
            float drawTextW = Math.Min(textW, maxTextW);
            float totalW = iconSize + gap + drawTextW;

            float x = alignRight ? (bounds.Right - totalW) : bounds.X;
            if (x < bounds.X) x = bounds.X;
            float iy = bounds.Y + (bounds.Height - iconSize) / 2f;

            DrawVectorFanGlyph(g, new RectangleF(x, iy, iconSize, iconSize), t.BorderOuter, iconCol, bg, angleRad, spinning);

            using (SolidBrush fb = new SolidBrush(textCol))
            using (StringFormat sf = new StringFormat(_typographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(display, _fMicro, fb, new RectangleF(x + iconSize + gap, bounds.Y, Math.Max(12f, bounds.Right - (x + iconSize + gap)), bounds.Height), sf);
        }

        private static readonly float[] _sparkCopyBuf = new float[64];

        private static void DrawStudioSparkline(Graphics g, Rectangle rect, TempHistory hist, Color lineColor, UiThemePalette t, float minFloor, float maxCeil)
        {
            if (rect.Width < 24 || rect.Height < 18) return;
            FillRoundRect(g, rect, 7f, t.BgSubBar, t.Hairline, 1f);

            // Subtle horizontal mid reference hairline
            using (Pen grid = new Pen(Color.FromArgb(70, t.Hairline), 1f))
            {
                int midY = rect.Y + rect.Height / 2;
                g.DrawLine(grid, rect.X + 4, midY, rect.Right - 4, midY);
            }

            int count = hist != null ? hist.CopyTo(_sparkCopyBuf) : 0;
            if (count < 2)
            {
                // Draw subtle flat baseline when only 1 sample exists so box never looks dead
                using (Pen baseP = new Pen(Color.FromArgb(110, lineColor), 1.5f))
                    g.DrawLine(baseP, rect.X + 6, rect.Y + rect.Height / 2, rect.Right - 6, rect.Y + rect.Height / 2);
                return;
            }

            float lo = float.MaxValue;
            float hi = float.MinValue;
            for (int i = 0; i < count; i++)
            {
                float v = _sparkCopyBuf[i];
                if (v < lo) lo = v;
                if (v > hi) hi = v;
            }
            lo = Math.Min(minFloor, lo - 5f);
            hi = Math.Max(maxCeil, hi + 5f);
            float span = Math.Max(18f, hi - lo);

            SmoothingMode prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            GraphicsState clipState = g.Save();
            using (GraphicsPath clipPath = MakeRoundPath(new RectangleF(rect.X + 1f, rect.Y + 1f, rect.Width - 2f, rect.Height - 2f), 6f))
                g.SetClip(clipPath, CombineMode.Intersect);

            PointF[] pts = new PointF[count];
            float padX = 4f;
            float usableW = Math.Max(6f, rect.Width - padX * 2f);
            float usableH = Math.Max(6f, rect.Height - 10f);
            int maxCap = Math.Max(2, hist.Capacity);
            int startSlot = maxCap - count;

            for (int i = 0; i < count; i++)
            {
                float v = _sparkCopyBuf[i];
                float nx = (float)(startSlot + i) / (maxCap - 1);
                float ny = (v - lo) / span;
                if (ny < 0f) ny = 0f;
                if (ny > 1f) ny = 1f;
                pts[i] = new PointF(rect.X + padX + nx * usableW, rect.Bottom - 5f - ny * usableH);
            }

            using (GraphicsPath gp = new GraphicsPath())
            {
                gp.AddLines(pts);
                gp.AddLine(pts[count - 1].X, rect.Bottom - 1f, pts[0].X, rect.Bottom - 1f);
                gp.CloseFigure();
                using (LinearGradientBrush lg = new LinearGradientBrush(
                    new PointF(rect.X, rect.Y),
                    new PointF(rect.X, rect.Bottom),
                    Color.FromArgb(62, lineColor),
                    Color.FromArgb(6, lineColor)))
                {
                    g.FillPath(lg, gp);
                }
            }

            using (Pen lp = new Pen(lineColor, 2.0f))
                g.DrawLines(lp, pts);

            // Live glowing tip dot at latest sample
            PointF last = pts[count - 1];
            using (SolidBrush dotB = new SolidBrush(lineColor))
                g.FillEllipse(dotB, last.X - 2.5f, last.Y - 2.5f, 5f, 5f);

            g.Restore(clipState);
            g.SmoothingMode = prev;
        }

        private int DrawVitalsStudio(
            Graphics g, UiThemePalette t, SystemSnapshot snap, AppSettings settings, int width, int startY,
            bool hasDrive, string hoveredId, Action<string, Rectangle, Action> addBtn, Action onRestartAsAdmin, int viewportHeight)
        {
            int pad = 16;
            int gap = 14;
            int fullW = width - pad * 2;
            int y = startY + 14;
            bool isWide = width >= 820;

            // 0. Sleek Slim FPS Performance Pill Strip (44px) + 1-click Reset Stats pill
            int fpsBarH = 44;
            Rectangle fpsBar = new Rectangle(pad, y, fullW, fpsBarH);
            FillRoundRect(g, fpsBar, 10f, t.BgHeader, t.BorderOuter, 1f);

            SmoothingMode prevSm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color dotCol = snap.Fps >= 0 ? GetFpsCol(t, snap.Fps) : t.TextMicro;
            using (SolidBrush db = new SolidBrush(dotCol))
                g.FillEllipse(db, fpsBar.X + 14, fpsBar.Y + 18, 8, 8);
            g.SmoothingMode = prevSm;

            // Clear right-side reset stats pill (no crooked unicode arrow)
            string resetLbl = UiText.Get("Min/Maks sıfırla");
            int resetW = Math.Max(108, (int)Math.Ceiling(g.MeasureString(resetLbl, _fUiSub, 180, _typographic).Width) + 20);
            Rectangle resetR = new Rectangle(fpsBar.Right - resetW - 12, fpsBar.Y + 9, resetW, 26);
            int fpsRightEdge = resetR.X - 14;
            int rightContentStart = fpsRightEdge - (snap.FpsRequiresAdmin && !snap.IsAdmin ? 242 : snap.Fps < 0 ? 190 : 278);
            int fpsTitleMaxW = Math.Max(76, rightContentStart - (fpsBar.X + 28));
            string fpsTitleTxt = fpsTitleMaxW < 148 ? UiText.Get("Performans") : UiText.Get("Oyun performansı");
            using (SolidBrush lb = new SolidBrush(t.TextPrimary))
            using (StringFormat sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(fpsTitleTxt, _fUiBold, lb, new Rectangle(fpsBar.X + 28, fpsBar.Y, fpsTitleMaxW, fpsBar.Height), sf);

            bool resetHov = hoveredId == "studio_reset_stats";
            FillRoundRect(g, resetR, 7f, resetHov ? t.BgHover : t.BgSubBar, resetHov ? t.TextMuted : t.Hairline, 1f);
            using (SolidBrush rb = new SolidBrush(resetHov ? t.TextPrimary : t.TextMuted))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(resetLbl, _fUiSub, rb, resetR, sf);
            if (addBtn != null && _onResetStats != null)
                addBtn("studio_reset_stats", resetR, _onResetStats);
            if (snap.FpsRequiresAdmin && !snap.IsAdmin)
            {
                Rectangle admR = new Rectangle(fpsRightEdge - 234, fpsBar.Y + 8, 234, 28);
                bool hover = hoveredId == "admin_fps";
                FillRoundRect(g, admR, 7f, hover ? Color.FromArgb(42, t.Accent) : t.BgSubBar, t.Accent, 1f);
                using (SolidBrush tb = new SolidBrush(t.Accent))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(UiText.Get("YÖNETİCİ İZNİ İLE AÇ (FPS) →"), _fMicro, tb, admR, sf);
                if (addBtn != null)
                    addBtn("admin_fps", admR, () => { if (onRestartAsAdmin != null) onRestartAsAdmin(); });
            }
            else if (snap.Fps < 0)
            {
                string status = UiText.Get(snap.FpsTrackingActive ? "Oyun bekleniyor" : "FPS takibi kapalı");
                using (SolidBrush mb = new SolidBrush(t.TextMuted))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                    g.DrawString(status, _fUi, mb, new Rectangle(fpsRightEdge - 190, fpsBar.Y, 190, fpsBar.Height), sf);
            }
            else
            {
                string fpsTxt = snap.Fps >= 0 ? (snap.Fps + " FPS") : "-- FPS";
                string lowTxt = (snap.Fps >= 0 && snap.FpsOnePercentLow > 0) ? (UiText.Get("%1: ") + snap.FpsOnePercentLow) : UiText.Get("%1: --");
                string msTxt = (snap.Fps >= 0 && snap.FrameTimeMs > 0f) ? string.Format("{0:0.0} ms", snap.FrameTimeMs) : "-- ms";

                using (SolidBrush fb = new SolidBrush(GetFpsCol(t, snap.Fps)))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                    g.DrawString(fpsTxt, _fMed, fb, new Rectangle(fpsRightEdge - 310, fpsBar.Y, 118, fpsBar.Height), sf);

                using (SolidBrush mb = new SolidBrush(t.TextMuted))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                    g.DrawString(lowTxt + "   ·   " + msTxt, _fVal, mb, new Rectangle(fpsRightEdge - 186, fpsBar.Y, 186, fpsBar.Height), sf);
            }
            y += fpsBarH + gap;

            int cardW = (fullW - gap) / 2;
            int card2X = pad + cardW + gap;
            int card2W = fullW - cardW - gap;
            int availH = viewportHeight > 0 ? viewportHeight : 530;
            int rowH = Math.Max(206, Math.Min(340, (availH - 14 - fpsBarH - gap - gap - 14) / 2));
            int row1H = rowH;
            int row2H = rowH;

            Font tempHeroFont = isWide ? _studioTemp : _studioCompact;
            Font wattHeroFont = isWide ? _fMedLarge : _fMed;
            int pillH = 40;
            int pillGap = cardW < 300 ? 12 : 24;

            // 1. TOP-LEFT CARD: İŞLEMCİ (CPU)
            Rectangle cpuCard = new Rectangle(pad, y, cardW, row1H);
            FillRoundRect(g, cpuCard, 12f, t.BgHeader, t.BorderOuter, 1f);

            string cpuChip = !string.IsNullOrEmpty(snap.CpuShortName) ? snap.CpuShortName : "CPU";
            int cpuChipMaxW = Math.Max(64, Math.Min(154, cpuCard.Width - 134));
            int cpuChipW = Math.Max(64, Math.Min(cpuChipMaxW, (int)Math.Ceiling(g.MeasureString(cpuChip, _fMicro, 200, _typographic).Width) + 22));
            Rectangle cpuChipR = new Rectangle(cpuCard.Right - cpuChipW - 16, cpuCard.Y + 11, cpuChipW, 25);
            DrawStudioChip(g, t, cpuChipR, cpuChip);

            using (SolidBrush tb = new SolidBrush(t.TextPrimary))
            using (StringFormat sfH = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(UiText.Get("İşlemci"), _fUiBold, tb, new Rectangle(cpuCard.X + 18, cpuCard.Y + 14, Math.Max(40, cpuChipR.X - cpuCard.X - 24), 21), sfH);

            int heroY = cpuCard.Y + 38;
            Color cpuTempCol = snap.Cpu.Available ? t.GetTempColor(snap.Cpu.CurrentC, settings.WarnThresholdC) : t.TextMicro;
            using (SolidBrush cb = new SolidBrush(cpuTempCol))
                g.DrawString(snap.Cpu.Available ? CpuTempSources.Format(snap, "{0:0}°C") : "--°C", tempHeroFont, cb, cpuCard.X + 16, heroY);

            string cpuWStr = snap.CpuPowerAvailable ? snap.FormatCpuPower("{0:0} W") : "—";
            using (SolidBrush wb = new SolidBrush(t.StatusWarm))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(cpuWStr, wattHeroFont, wb, new Rectangle(cpuCard.Right - 108, heroY + (isWide ? 14 : 11), 90, 26), sf);

            // Min / Ort / Maks strip (Temp + Watt)
            int statsY = heroY + (isWide ? 47 : 39);
            bool tightStats = cardW < 350;
            Font statsFont = tightStats ? _fTiny : _fUiSub;
            string tempFormat = tightStats ? "{0:0}°/{1:0}°/{2:0}°" : UiText.Get("Min {0:0}°   Ort {1:0}°   Maks {2:0}°");
            string cpuTempStats = (snap.Cpu.Available && snap.Cpu.HasStats)
                ? string.Format(tempFormat, snap.Cpu.MinC, snap.Cpu.AvgC, snap.Cpu.MaxC)
                : tightStats ? "--°/--°/--°" : UiText.Get("MİN -- · ORT -- · MAKS --");
            string cpuWattStats = (snap.CpuPowerStats != null && snap.CpuPowerStats.HasStats)
                ? (snap.CpuPowerEstimated ? "~" : "") + string.Format("{0:0}/{1:0}/{2:0} W", snap.CpuPowerStats.Min, snap.CpuPowerStats.Avg, snap.CpuPowerStats.Max)
                : "";
            using (SolidBrush sb = new SolidBrush(t.TextMuted))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(cpuTempStats, statsFont, sb, new Rectangle(cpuCard.X + 18, statsY, Math.Max(90, cpuCard.Width - 36 - (cpuWattStats.Length > 0 ? 100 : 0)), 18), sf);
            if (cpuWattStats.Length > 0)
            {
                using (SolidBrush wb = new SolidBrush(t.TextMuted))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(cpuWattStats, statsFont, wb, new Rectangle(cpuCard.Right - 116, statsY, 98, 18), sf);
            }

            // Live 60-Point Thermal Sparkline Graph + Thin Load Bar
            int cpuLoadBarY = cpuCard.Bottom - pillH - 22;
            int graphTopY = statsY + 19;
            int graphH = cpuLoadBarY - graphTopY - 8;
            if (graphH >= 18)
            {
                DrawStudioSparkline(g, new Rectangle(cpuCard.X + 18, graphTopY, cpuCard.Width - 36, graphH),
                    snap.Cpu.History, cpuTempCol, t, 35f, Math.Max(80f, settings.WarnThresholdC));
            }
            Rectangle cpuBarTrack = new Rectangle(cpuCard.X + 18, cpuLoadBarY, cpuCard.Width - 36, 6);
            FillRoundRect(g, cpuBarTrack, 3f, t.SegEmpty, Color.Transparent, 0f);
            float cpuLoadClamped = Math.Max(0f, Math.Min(100f, snap.CpuLoadPercent));
            int cpuBarFill = (int)Math.Round(cpuBarTrack.Width * cpuLoadClamped / 100f);
            if (cpuLoadClamped > 0f && cpuBarFill < 6) cpuBarFill = 6;
            if (cpuBarFill > 0)
                FillRoundRect(g, new Rectangle(cpuBarTrack.X, cpuBarTrack.Y, cpuBarFill, cpuBarTrack.Height), 3f, cpuTempCol, Color.Transparent, 0f);

            int pillW = (cpuCard.Width - 36 - pillGap) / 2;
            using (Pen divider = new Pen(t.BorderOuter))
                g.DrawLine(divider, cpuCard.X + 18 + pillW + pillGap / 2, cpuCard.Bottom - 42,
                    cpuCard.X + 18 + pillW + pillGap / 2, cpuCard.Bottom - 22);
            DrawStudioSubPill(g, t, new Rectangle(cpuCard.X + 18, cpuCard.Bottom - pillH - 12, pillW, pillH),
                UiText.Get("Kullanım"), string.Format(UiText.Get("%{0:0}"), snap.CpuLoadPercent), t.TextPrimary);
            DrawStudioSubPill(g, t, new Rectangle(cpuCard.X + 18 + pillW + pillGap, cpuCard.Bottom - pillH - 12, cpuCard.Width - 36 - pillW - pillGap, pillH),
                UiText.Get("Frekans"), snap.CpuClockAvailable ? (snap.CpuClockMhz + " MHz") : "-- MHz", t.TextPrimary);

            // 2. TOP-RIGHT CARD: EKRAN KARTI (GPU)
            Rectangle gpuCard = new Rectangle(card2X, y, card2W, row1H);
            FillRoundRect(g, gpuCard, 12f, t.BgHeader, t.BorderOuter, 1f);

            string gpuChip = !string.IsNullOrEmpty(snap.GpuShortName) ? snap.GpuShortName : "GPU";
            int gpuChipMaxW = Math.Max(64, Math.Min(154, gpuCard.Width - 142));
            int gpuChipW = Math.Max(64, Math.Min(gpuChipMaxW, (int)Math.Ceiling(g.MeasureString(gpuChip, _fMicro, 200, _typographic).Width) + 22));
            Rectangle gpuChipR = new Rectangle(gpuCard.Right - gpuChipW - 16, gpuCard.Y + 11, gpuChipW, 25);
            DrawStudioChip(g, t, gpuChipR, gpuChip);

            using (SolidBrush tb = new SolidBrush(t.TextPrimary))
            using (StringFormat sfH = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(gpuChipR.X - gpuCard.X < 132 ? (snap.IsIntegratedGpu ? "iGPU" : "GPU") : UiText.Get(snap.IsIntegratedGpu ? "Dahili grafik" : "Ekran kartı"), _fUiBold, tb, new Rectangle(gpuCard.X + 18, gpuCard.Y + 14, Math.Max(40, gpuChipR.X - gpuCard.X - 24), 21), sfH);

            Color gpuTempCol = snap.Gpu.Available ? t.GetTempColor(snap.Gpu.CurrentC, settings.WarnThresholdC) : t.TextMuted;
            string gpuHeroTxt = StudioGpuText(snap);
            Font gpuFont = snap.Gpu.Available ? tempHeroFont : isWide ? _studioState : _fUiBold;
            using (SolidBrush gb = new SolidBrush(gpuTempCol))
                g.DrawString(gpuHeroTxt, gpuFont, gb, gpuCard.X + 16, heroY + (snap.Gpu.Available ? 0 : 10));

            string gpuWStr = snap.GpuPowerAvailable ? string.Format("{0:0} W", snap.GpuPowerWatts) : "—";
            using (SolidBrush wb = new SolidBrush(snap.GpuPowerAvailable ? t.StatusWarm : t.TextMicro))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(gpuWStr, wattHeroFont, wb, new Rectangle(gpuCard.Right - 108, heroY + (isWide ? 14 : 11), 90, 26), sf);

            string gpuTempStats = snap.Gpu.HasStats
                ? string.Format(tempFormat, snap.Gpu.MinC, snap.Gpu.AvgC, snap.Gpu.MaxC)
                : tightStats ? "--°/--°/--°" : UiText.Get("MİN -- · ORT -- · MAKS --");
            string gpuWattStats = (snap.GpuPowerStats != null && snap.GpuPowerStats.HasStats)
                ? string.Format("{0:0}/{1:0}/{2:0} W", snap.GpuPowerStats.Min, snap.GpuPowerStats.Avg, snap.GpuPowerStats.Max)
                : "";
            int gpuStatsMaxW = Math.Max(90, gpuCard.Width - 36 - (gpuWattStats.Length > 0 ? 100 : 0));
            string gpuExtraTemp = FormatGpuExtraTemps(snap, tightStats);
            if (gpuExtraTemp.Length > 0)
            {
                string wideCandidate = gpuExtraTemp + " · " + gpuTempStats;
                if (!tightStats && g.MeasureString(wideCandidate, statsFont, 2000, _typographic).Width > gpuStatsMaxW)
                {
                    string compactExtra = FormatGpuExtraTemps(snap, true);
                    string compactBase = snap.Gpu.HasStats
                        ? string.Format("{0:0}°/{1:0}°/{2:0}°", snap.Gpu.MinC, snap.Gpu.AvgC, snap.Gpu.MaxC)
                        : "--°/--°/--°";
                    gpuTempStats = compactExtra + " · " + compactBase;
                }
                else
                {
                    gpuTempStats = wideCandidate;
                }
            }
            using (SolidBrush sb = new SolidBrush(t.TextMuted))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(gpuTempStats, statsFont, sb, new Rectangle(gpuCard.X + 18, statsY, gpuStatsMaxW, 18), sf);
            if (gpuWattStats.Length > 0)
            {
                using (SolidBrush wb = new SolidBrush(t.TextMuted))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(gpuWattStats, statsFont, wb, new Rectangle(gpuCard.Right - 116, statsY, 98, 18), sf);
            }

            if (graphH >= 18)
            {
                DrawStudioSparkline(g, new Rectangle(gpuCard.X + 18, graphTopY, gpuCard.Width - 36, graphH),
                    snap.Gpu.History, gpuTempCol, t, 30f, Math.Max(80f, settings.WarnThresholdC));
            }
            Rectangle gpuBarTrack = new Rectangle(gpuCard.X + 18, cpuLoadBarY, gpuCard.Width - 36, 6);
            FillRoundRect(g, gpuBarTrack, 3f, t.SegEmpty, Color.Transparent, 0f);
            float gpuLoadClamped = snap.GpuLoadAvailable ? Math.Max(0f, Math.Min(100f, snap.GpuLoadPercent)) : 0f;
            int gpuBarFill = (int)Math.Round(gpuBarTrack.Width * gpuLoadClamped / 100f);
            if (gpuLoadClamped > 0f && gpuBarFill < 6) gpuBarFill = 6;
            if (gpuBarFill > 0)
                FillRoundRect(g, new Rectangle(gpuBarTrack.X, gpuBarTrack.Y, gpuBarFill, gpuBarTrack.Height), 3f, gpuTempCol, Color.Transparent, 0f);

            int gPillW = (int)((gpuCard.Width - 36 - pillGap) * 0.48f);
            string gpuUseClk = (snap.GpuLoadAvailable ? string.Format(UiText.Get("%{0:0}"), snap.GpuLoadPercent) : "--") +
                               (snap.GpuClockAvailable ? (" · " + snap.GpuClockMhz + " MHz") : "");
            string vramTxt = snap.VramAvailable ? SystemSnapshot.MemoryText(snap.VramUsedGb, snap.VramTotalGb) : "--";
            using (Pen divider = new Pen(t.BorderOuter))
                g.DrawLine(divider, gpuCard.X + 18 + gPillW + pillGap / 2, gpuCard.Bottom - 42,
                    gpuCard.X + 18 + gPillW + pillGap / 2, gpuCard.Bottom - 22);
            DrawStudioSubPill(g, t, new Rectangle(gpuCard.X + 18, gpuCard.Bottom - pillH - 12, gPillW, pillH),
                UiText.Get("Yük"), gpuUseClk, t.TextPrimary);
            DrawStudioSubPill(g, t, new Rectangle(gpuCard.X + 18 + gPillW + pillGap, gpuCard.Bottom - pillH - 12, gpuCard.Width - 36 - gPillW - pillGap, pillH),
                "VRAM", vramTxt, t.TextPrimary);

            y += row1H + gap;

            // 3. BOTTOM-LEFT CARD: BELLEK, CHİPSET & DEPOLAMA (SSD)
            Rectangle memCard = new Rectangle(pad, y, cardW, row2H);
            FillRoundRect(g, memCard, 12f, t.BgHeader, t.BorderOuter, 1f);

            string ramSpec = !string.IsNullOrEmpty(snap.RamSpecLabel) ? snap.RamSpecLabel : "RAM · PCH";
            int ramChipMaxW = Math.Max(72, Math.Min(172, memCard.Width - (memCard.Width < 300 ? 86 : 146)));
            int ramChipW = Math.Max(72, Math.Min(ramChipMaxW, (int)Math.Ceiling(g.MeasureString(ramSpec, _fMicro, 220, _typographic).Width) + 22));
            Rectangle ramChipR = new Rectangle(memCard.Right - ramChipW - 16, memCard.Y + 11, ramChipW, 25);
            DrawStudioChip(g, t, ramChipR, ramSpec);

            using (SolidBrush tb = new SolidBrush(t.TextPrimary))
            using (StringFormat sfH = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(ramChipR.X - memCard.X < 192 ? "RAM" : UiText.Get("Bellek ve depolama"), _fUiBold, tb, new Rectangle(memCard.X + 18, memCard.Y + 14, Math.Max(40, ramChipR.X - memCard.X - 24), 21), sfH);

            var drives = new System.Collections.Generic.List<SensorMetric>();
            if (snap.Drives != null)
            {
                for (int di = 0; di < snap.Drives.Count; di++)
                {
                    if (snap.Drives[di].Available || snap.Drives[di].HasDiskCapacity)
                        drives.Add(snap.Drives[di]);
                }
            }
            bool hasAnyDriveInfo = drives.Count > 0;

            int extraSpace = Math.Max(0, memCard.Height - 206);
            int ssdBoxH = hasAnyDriveInfo ? 88 + Math.Min(24, extraSpace / 2) : pillH;
            int memTop = hasAnyDriveInfo
                ? (memCard.Y + 42 + Math.Min(24, extraSpace / 5))
                : (memCard.Y + 46 + Math.Max(6, (memCard.Height - 46 - pillH - 22 - 70) / 2));

            string ramSub = snap.RamTotalGb > 0.1f ? string.Format(UiText.Get("RAM Kullanımı (%{0:0})"), snap.RamPercent) : UiText.Get("RAM Kullanımı");
            // Right-aligned RAM temp & PCH temp badges on the RAM sub-label row
            string subBadges = "";
            Color subBadgeCol = t.StatusCool;
            if (snap.RamTempAvailable && snap.PchTempAvailable)
            {
                subBadges = string.Format("RAM {0} · {2} {1:0}°", snap.RamDegrees, snap.PchTempC, snap.ChipLabel);
                subBadgeCol = (snap.PchTempC >= 85f || snap.RamTempC >= 55f) ? t.StatusCritical : ((snap.PchTempC >= 75f || snap.RamTempC >= 45f) ? t.StatusWarm : t.StatusCool);
            }
            else if (snap.PchTempAvailable)
            {
                subBadges = string.Format("{0} {1:0}°C", snap.ChipLabel, snap.PchTempC);
                subBadgeCol = snap.PchTempC >= 85f ? t.StatusCritical : (snap.PchTempC >= 75f ? t.StatusWarm : t.StatusCool);
            }
            else if (snap.RamTempAvailable)
            {
                subBadges = "RAM " + snap.RamUnitText;
                subBadgeCol = snap.RamTempC >= 55f ? t.StatusCritical : (snap.RamTempC >= 45f ? t.StatusWarm : t.StatusCool);
            }

            int subBadgeW = subBadges.Length > 0 ? (int)Math.Ceiling(g.MeasureString(subBadges, _fTiny, 250, _typographic).Width) + 8 : 0;
            if (subBadgeW > 0 && memCard.Width - 36 - subBadgeW < 130)
                ramSub = snap.RamTotalGb > 0 ? UiText.Percent((int)Math.Round(snap.RamPercent)) : "";
            using (SolidBrush rb = new SolidBrush(t.TextMuted))
            using (StringFormat sfL = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(ramSub, _fUiSub, rb, new Rectangle(memCard.X + 18, memTop, Math.Max(60, memCard.Width - 36 - subBadgeW), 18), sfL);

            if (subBadgeW > 0)
            {
                using (SolidBrush rtb = new SolidBrush(subBadgeCol))
                using (StringFormat sfR = new StringFormat { Alignment = StringAlignment.Far, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(subBadges, _fTiny, rtb, new Rectangle(memCard.Right - subBadgeW - 18, memTop + 1, subBadgeW, 18), sfR);
            }

            // RAM GB big readout + 1-click RAM Temizle pill on the right (capped dynamically so they never overlap at narrow widths)
            string cleanTxt = _ramCleaning ? UiText.Get("Temizleniyor...") : (!string.IsNullOrEmpty(_ramCleanStatus) ? _ramCleanStatus : UiText.Get("RAM Temizle"));
            int cleanBtnMaxW = Math.Max(82, Math.Min(130, memCard.Width - 120));
            int cleanBtnW = Math.Max(82, Math.Min(cleanBtnMaxW, (int)Math.Ceiling(g.MeasureString(cleanTxt, _fTiny, 180, _typographic).Width) + 20));
            Rectangle cleanBtn = new Rectangle(memCard.Right - cleanBtnW - 18, memTop + 21, cleanBtnW, 25);
            bool cleanHov = hoveredId == "studio_clean_ram";
            bool hasCleanMsg = !string.IsNullOrEmpty(_ramCleanStatus);
            Color cBorder = hasCleanMsg ? t.StatusCool : (cleanHov ? t.Accent : t.BorderOuter);
            Color cBg = hasCleanMsg ? Color.FromArgb(30, t.StatusCool) : (cleanHov ? Color.FromArgb(34, t.Accent) : t.BgSubBar);
            Color cFg = hasCleanMsg ? t.StatusCool : (cleanHov ? t.Accent : t.TextPrimary);
            FillRoundRect(g, cleanBtn, 7f, cBg, cBorder, 1f);
            using (SolidBrush clb = new SolidBrush(cFg))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(cleanTxt, _fTiny, clb, cleanBtn, sf);
            if (addBtn != null && _onCleanRam != null && !_ramCleaning)
                addBtn("studio_clean_ram", cleanBtn, _onCleanRam);

            string ramBig = snap.RamTotalGb > 0.1f ? string.Format("{0:0.0} / {1:0.0} GB", snap.RamUsedGb, snap.RamTotalGb) : "--";
            int availRamW = Math.Max(40, cleanBtn.X - memCard.X - 24);
            Font ramBigFont = _fHeroMed;
            if (availRamW < 192)
            {
                if (availRamW < 144) ramBig = ramBig.Replace(" / ", "/");
                ramBigFont = availRamW < 114 ? _fVal : _fMed;
                if (ramBig.Length > 13 && availRamW < 144) ramBigFont = _fMicro;
            }
            using (SolidBrush rvb = new SolidBrush(t.TextPrimary))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center })
                g.DrawString(ramBig, ramBigFont, rvb, new Rectangle(memCard.X + 18, memTop + 20, availRamW, 27), sf);

            // Smooth rounded accent progress bar (7px)
            Rectangle barTrack = new Rectangle(memCard.X + 18, memTop + 52, memCard.Width - 36, 7);
            FillRoundRect(g, barTrack, 3.5f, t.SegEmpty, Color.Transparent, 0f);
            float ramPct = (float.IsNaN(snap.RamPercent) || float.IsInfinity(snap.RamPercent)) ? 0f : snap.RamPercent;
            float ramClamped = Math.Max(0f, Math.Min(100f, ramPct));
            int ramFillW = (int)Math.Round(barTrack.Width * ramClamped / 100f);
            if (ramClamped > 0f && ramFillW < 6) ramFillW = 6;
            if (ramFillW >= 6)
            {
                Color barCol = ramClamped >= 90f ? t.StatusCritical : t.Accent;
                FillRoundRect(g, new Rectangle(barTrack.X, barTrack.Y, ramFillW, barTrack.Height), 3.5f, barCol, Color.Transparent, 0f);
            }

            // Bottom SSD (Model + Usage GB/% + Temp) or PCH fallback Sub-Card
            Rectangle ssdBox = new Rectangle(memCard.X + 18, memCard.Bottom - ssdBoxH - 12, memCard.Width - 36, ssdBoxH);
            if (hasAnyDriveInfo)
            {
                if (_selectedDriveIdx < 0 || _selectedDriveIdx >= drives.Count) _selectedDriveIdx = 0;
                SensorMetric drv = drives[_selectedDriveIdx];

                using (Pen divider = new Pen(t.BorderOuter))
                    g.DrawLine(divider, ssdBox.Left, ssdBox.Top, ssdBox.Right, ssdBox.Top);
                int spacing = (ssdBoxH - 88) / 4;
                Font diskFont = ssdBox.Width < 260 ? _fTiny : _fUiSub;

                // Row 1 inside SSD box: Model name (+ drive letter) on left, switcher (1/2) + Temp on right
                int rightUsedW = 2;
                string ssdTempTxt = drv.Available ? string.Format("{0:0}°C", drv.CurrentC) : "--°C";
                Color ssdTempCol = drv.Available ? t.GetTempColor(drv.CurrentC, settings.WarnThresholdC) : t.TextMicro;
                int tempW = 44;
                using (SolidBrush stb = new SolidBrush(ssdTempCol))
                using (StringFormat sfR = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                    g.DrawString(ssdTempTxt, _fVal, stb, new Rectangle(ssdBox.Right - tempW, ssdBox.Y + 6 + spacing, tempW, 18), sfR);
                rightUsedW += tempW + 4;

                if (drives.Count > 1)
                {
                    string swLbl = (_selectedDriveIdx + 1) + "/" + drives.Count + " ›";
                    int swW = Math.Max(36, (int)Math.Ceiling(g.MeasureString(swLbl, _fTiny, 80, _typographic).Width) + 10);
                    Rectangle swR = new Rectangle(ssdBox.Right - rightUsedW - swW, ssdBox.Y + 6 + spacing, swW, 18);
                    bool swHov = hoveredId == "studio_next_drive";
                    FillRoundRect(g, swR, 5f, swHov ? t.BgHover : t.BgHeader, swHov ? t.Accent : t.BorderOuter, 1f);
                    using (SolidBrush swb = new SolidBrush(swHov ? t.Accent : t.TextMuted))
                    using (StringFormat sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString(swLbl, _fTiny, swb, swR, sfC);
                    if (addBtn != null)
                    {
                        int drvCount = drives.Count;
                        addBtn("studio_next_drive", swR, () => { _selectedDriveIdx = (_selectedDriveIdx + 1) % drvCount; });
                    }
                    rightUsedW += swW + 6;
                }

                string drvPrefix = !string.IsNullOrEmpty(drv.DriveLetters) ? (drv.DriveLetters + " · ") : "SSD · ";
                string drvTitle = drvPrefix + ShortDriveName(drv.Name);
                using (SolidBrush dnb = new SolidBrush(t.TextPrimary))
                using (StringFormat sfL = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(drvTitle, ssdBox.Width < 300 ? _fMicro : _fUiBold, dnb, new Rectangle(ssdBox.X, ssdBox.Y + 6 + spacing, Math.Max(40, ssdBox.Width - rightUsedW - 4), 18), sfL);

                // Row 2: Disk capacity (used / total GB) on left, % on right
                string capLeft = drv.HasDiskCapacity
                    ? string.Format("{0:0} / {1:0} GB", drv.DiskUsedGb, drv.DiskTotalGb)
                    : UiText.Get("Doluluk bilgisi yok");
                string capPctTxt = drv.HasDiskCapacity ? string.Format(UiText.Get("%{0:0}"), drv.DiskUsedPercent) : "--";
                Color capCol = !drv.HasDiskCapacity ? t.TextMicro
                    : (drv.DiskUsedPercent >= 90f ? t.StatusCritical : (drv.DiskUsedPercent >= 78f ? t.StatusWarm : t.StatusCool));

                using (SolidBrush cbL = new SolidBrush(t.TextMuted))
                using (StringFormat sfL = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(capLeft, diskFont, cbL, new Rectangle(ssdBox.X, ssdBox.Y + 29 + 2 * spacing, Math.Max(40, ssdBox.Width - 62), 16), sfL);
                using (SolidBrush cbR = new SolidBrush(capCol))
                using (StringFormat sfR = new StringFormat { Alignment = StringAlignment.Far })
                    g.DrawString(capPctTxt, diskFont, cbR, new Rectangle(ssdBox.Right - 42, ssdBox.Y + 29 + 2 * spacing, 42, 16), sfR);

                // Row 3: Thin SSD usage bar
                Rectangle ssdTrack = new Rectangle(ssdBox.X, ssdBox.Y + 50 + 3 * spacing, ssdBox.Width, 6);
                FillRoundRect(g, ssdTrack, 3f, t.SegEmpty, Color.Transparent, 0f);
                if (drv.HasDiskCapacity)
                {
                    float dClamped = Math.Max(0f, Math.Min(100f, drv.DiskUsedPercent));
                    int dFill = (int)Math.Round(ssdTrack.Width * dClamped / 100f);
                    if (dClamped > 0f && dFill < 6) dFill = 6;
                    if (dFill > 0)
                        FillRoundRect(g, new Rectangle(ssdTrack.X, ssdTrack.Y, dFill, ssdTrack.Height), 3f, capCol, Color.Transparent, 0f);
                }

                // Endurance is separate from the capacity bar and the SMART warning flag.
                DiskHealth health = drv.Health;
                Color lifeColor = !health.Available ? t.TextMicro : health.Remaining == 0 ? t.StatusWarm : t.TextPrimary;
                bool compactLife = ssdTrack.Width < 300;
                int rightWidth = health.Nvme ? (compactLife ? 86 : 132) : 0;
                string lifeText = compactLife && health.Available ?
                    (UiText.English ? "Life ~" : "Ömür ~") + UiText.Percent(health.Remaining) : health.LifeText(UiText.English);
                if (!compactLife && health.Available && !UiText.English)
                    lifeText = "Tahmini kalan ömür  " + UiText.Percent(health.Remaining);
                using (SolidBrush life = new SolidBrush(lifeColor))
                using (StringFormat sf = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
                    g.DrawString(lifeText, diskFont, life,
                        new Rectangle(ssdTrack.X, ssdBox.Y + 62 + 4 * spacing, Math.Max(1, ssdTrack.Width - rightWidth), 18), sf);
                if (health.Nvme)
                {
                    using (SolidBrush status = new SolidBrush(health.Warning == 0 ? t.TextMuted : t.StatusCritical))
                    using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString(compactLife ? (health.Warning != 0 ? "SMART !" : health.WarningText(UiText.English)) : "SMART · " + health.WarningText(UiText.English), diskFont, status,
                            new Rectangle(ssdTrack.Right - rightWidth, ssdBox.Y + 62 + 4 * spacing, rightWidth, 18), sf);
                }
            }
            else if (snap.PchTempAvailable)
            {
                Color pc = snap.PchTempC >= 85f ? t.StatusCritical : (snap.PchTempC >= 75f ? t.StatusWarm : t.StatusCool);
                DrawStudioSubPill(g, t, ssdBox, snap.IsBoardTemperature ? "MB" : UiText.Get("PCH (Anakart / Chipset)"), string.Format("{0:0}°C", snap.PchTempC), pc);
            }
            else
            {
                DrawStudioSubPill(g, t, ssdBox, UiText.Get("PCH (Anakart / Chipset)"), UiText.Get("Sensör yok"), t.TextMicro);
            }

            // 4. BOTTOM-RIGHT CARD: SOĞUTMA & FAN HIZLARI
            Rectangle fanCard = new Rectangle(card2X, y, card2W, row2H);
            FillRoundRect(g, fanCard, 12f, t.BgHeader, t.BorderOuter, 1f);

            int maxRpm = Math.Max(snap.CpuFanRpm, snap.GpuFanRpm);
            string speedMode;
            if (maxRpm >= 0)
            {
                speedMode = maxRpm == 0 ? UiText.Get("Hız: Ultra Sessiz")
                    : (maxRpm < 2200 ? UiText.Get("Hız: Sessiz")
                    : (maxRpm < 3600 ? UiText.Get("Hız: Orta")
                    : (maxRpm < 4800 ? UiText.Get("Hız: Yüksek") : UiText.Get("Hız: Turbo"))));
            }
            else if (snap.GpuFanAvailable && snap.GpuFanPercent >= 0)
            {
                int pct = snap.GpuFanPercent;
                speedMode = pct == 0 ? UiText.Get("Hız: Ultra Sessiz")
                    : (pct < 40 ? UiText.Get("Hız: Sessiz")
                    : (pct < 65 ? UiText.Get("Hız: Orta")
                    : (pct < 85 ? UiText.Get("Hız: Yüksek") : UiText.Get("Hız: Turbo"))));
            }
            else
            {
                speedMode = UiText.Get("Sensör Yok");
            }
            int modeChipMaxW = Math.Max(96, Math.Min(164, fanCard.Width - 118));
            int modeChipW = Math.Max(96, Math.Min(modeChipMaxW, (int)Math.Ceiling(g.MeasureString(speedMode, _fMicro, 180, _typographic).Width) + 20));
            Rectangle modeChipR = new Rectangle(fanCard.Right - modeChipW - 16, fanCard.Y + 11, modeChipW, 25);
            DrawStudioChip(g, t, modeChipR, speedMode);

            string fanHeader = UiText.Get("Soğutma");
            using (SolidBrush tb = new SolidBrush(t.TextPrimary))
            using (StringFormat sfH = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(fanHeader, _fUiBold, tb, new Rectangle(fanCard.X + 18, fanCard.Y + 14, Math.Max(40, modeChipR.X - fanCard.X - 24), 21), sfH);

            StudioFanBounds = new Rectangle(fanCard.X + 18, fanCard.Y + 56, fanCard.Width - 36, fanCard.Height - 70);
            DrawStudioFans(g, t, snap);

            y += row2H + 14;
            return y - startY;
        }

        internal Rectangle StudioFanBounds { get; private set; }

        internal void DrawStudioFans(Graphics g, UiThemePalette t, SystemSnapshot snap)
        {
            Rectangle area = StudioFanBounds;
            const int gap = 12;
            int w = (area.Width - gap) / 2;
            using (Pen divider = new Pen(t.BorderOuter))
                g.DrawLine(divider, area.X + area.Width / 2, area.Y + 10, area.X + area.Width / 2, area.Bottom - 10);
            DrawStudioFanTile(g, t, new Rectangle(area.X, area.Y, w, area.Height),
                UiText.Get("CPU fanı"), FormatCpuFan(snap) ?? "--", snap.CpuFanAvailable, _cpuFanAngleRad, IsCpuFanSpinning(snap));
            DrawStudioFanTile(g, t, new Rectangle(area.X + w + gap, area.Y, area.Width - w - gap, area.Height),
                UiText.Get("GPU fanı"), FormatGpuFan(snap) ?? "--", snap.GpuFanAvailable, _gpuFanAngleRad, IsGpuFanSpinning(snap));
        }

        private void DrawStudioFanTile(Graphics g, UiThemePalette t, Rectangle r, string label, string value, bool active, float angleRad, bool spinning)
        {
            float iconSz = Math.Max(42f, Math.Min(68f, r.Height * 0.38f));
            float stackH = iconSz + 12f + 18f + 5f + 24f;
            float topY = r.Y + Math.Max(10f, (r.Height - stackH) / 2f);

            RectangleF iconR = new RectangleF(r.X + (r.Width - iconSz) / 2f, topY, iconSz, iconSz);
            Color bladeCol = spinning ? t.FanText : (active ? t.TextMuted : t.TextMicro);
            DrawStudioRotor(g, iconR, t, bladeCol, angleRad);

            int lblY = (int)Math.Round(topY + iconSz + 12f);
            using (SolidBrush lb = new SolidBrush(t.TextMuted))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center })
                g.DrawString(label, _fUi, lb, new Rectangle(r.X + 4, lblY, r.Width - 8, 18), sf);

            Font fanValFont = r.Width < 112 ? _fVal : _fMedLarge;
            using (SolidBrush vb = new SolidBrush(spinning ? t.FanText : (active ? t.TextMuted : t.TextMicro)))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(value, fanValFont, vb, new Rectangle(r.X + 4, lblY + 22, r.Width - 8, 24), sf);
        }


        internal static string FormatGpuExtraTemps(SystemSnapshot snap, bool compact)
        {
            if (snap == null || snap.Gpu == null || !snap.Gpu.Available) return "";
            if (!snap.GpuHotSpotAvailable && !snap.GpuVramTempAvailable) return "";
            if (snap.GpuHotSpotAvailable && snap.GpuVramTempAvailable)
                return compact
                    ? string.Format("HS {0:0}° · VT {1:0}°", snap.GpuHotSpotC, snap.GpuVramTempC)
                    : string.Format("Hot Spot {0:0}° · VRAM {1:0}°", snap.GpuHotSpotC, snap.GpuVramTempC);
            if (snap.GpuHotSpotAvailable)
                return compact
                    ? string.Format("HS {0:0}°", snap.GpuHotSpotC)
                    : string.Format("Hot Spot {0:0}°", snap.GpuHotSpotC);
            return compact
                ? string.Format("VT {0:0}°", snap.GpuVramTempC)
                : string.Format("VRAM {0:0}°", snap.GpuVramTempC);
        }

        internal static string StudioGpuText(SystemSnapshot snap)
        {
            if (snap.GpuProblemCode != 0) return snap.GpuProblemLabel;
            if (snap.Gpu.Available) return string.Format("{0:0}°C", snap.Gpu.CurrentC);
            return UiText.Get(snap.Gpu.UnavailableReason == "Uyku modunda" ? "Uykuda" : "Veri yok");
        }

        // One immutable path per renderer. Every blade is a rotation of the same
        // outline around (0,0). Never accumulate rotations between animation ticks.
        internal static GraphicsPath CreateStudioRotor()
        {
            var rotor = new GraphicsPath();
            using (var blade = new GraphicsPath())
            using (var rotation = new Matrix())
            {
                for (int i = 0; i < 7; i++)
                {
                    blade.Reset();
                    blade.AddBezier(-4, -6, -14, -14, -10, -29, 6, -26);
                    blade.AddBezier(6, -26, 0, -20, 1, -13, 1, -7);
                    blade.CloseFigure();
                    rotation.Reset();
                    rotation.Rotate(i * (360f / 7f));
                    blade.Transform(rotation);
                    rotor.AddPath(blade, false);
                }
            }
            return rotor;
        }

        private void DrawStudioRotor(Graphics g, RectangleF box, UiThemePalette t, Color color, float angle)
        {
            GraphicsState saved = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TranslateTransform(box.X + box.Width * .5f, box.Y + box.Height * .5f);
                g.ScaleTransform(box.Width / 70f, box.Height / 70f);
                using (var rim = new Pen(t.BorderOuter, 1.2f))
                    g.DrawEllipse(rim, -35, -35, 70, 70);
                using (var hub = new Pen(color, 1.2f))
                    g.DrawEllipse(hub, -5, -5, 10, 10);
                g.RotateTransform(angle * (180f / (float)Math.PI));
                using (var brush = new SolidBrush(color))
                    g.FillPath(brush, _studioRotor);
            }
            finally { g.Restore(saved); }
        }

        #endregion

        #region 0. PRECISION GRID (Konsept B)

        private int DrawPrecisionGrid(
            Graphics g, UiThemePalette t, SystemSnapshot snap, AppSettings settings, int width, int startY,
            bool hasDrive, string hoveredId, Action<string, Rectangle, Action> addBtn, Action onRestartAsAdmin, int viewportHeight)
        {
            int y = DrawDeviceBar(g, t, snap, width, startY, hoveredId, addBtn);
            int optH = (snap.PchTempAvailable ? 34 : 0) + (hasDrive ? 52 : 0);
            int avail = Math.Max(360, viewportHeight > 0 ? viewportHeight : 530) - 34 - optH;

            // 1. 3-Column FPS Hero Row (scales cleanly)
            int heroH = Math.Max(78, Math.Min(116, (int)(avail * 0.23f)));
            int colW = width / 3;
            using (Pen h = new Pen(t.Hairline, 1f))
            {
                g.DrawLine(h, colW, y, colW, y + heroH);
                if (!snap.FpsRequiresAdmin || snap.IsAdmin)
                    g.DrawLine(h, colW * 2, y, colW * 2, y + heroH);
                g.DrawLine(h, 1, y + heroH, width - 2, y + heroH);
            }

            int hMidY = y + Math.Max(14, (heroH - 50) / 2);
            using (SolidBrush mb = new SolidBrush(t.TextMicro))
                g.DrawString("FPS", _fMicro, mb, 18, hMidY);
            using (SolidBrush fb = new SolidBrush(GetFpsCol(t, snap.Fps)))
                g.DrawString(snap.Fps >= 0 ? snap.Fps.ToString() : "--", _fHeroBig, fb, 16, hMidY + 18);

            if (snap.FpsRequiresAdmin && !snap.IsAdmin)
            {
                DrawAdminFpsButton(g, t, new Rectangle(colW + 16, y + (heroH - 32) / 2, width - colW - 32, 32), hoveredId, addBtn, onRestartAsAdmin);
            }
            else
            {
                using (SolidBrush mb = new SolidBrush(t.TextMicro))
                    g.DrawString(UiText.Get("%1 FPS"), _fMicro, mb, colW + 18, hMidY);
                bool hasLow = snap.Fps >= 0 && snap.FpsOnePercentLow > 0;
                using (SolidBrush lb = new SolidBrush(hasLow ? GetFpsCol(t, snap.FpsOnePercentLow) : t.TextMicro))
                    g.DrawString(hasLow ? snap.FpsOnePercentLow.ToString() : "--", _fHeroMed, lb, colW + 17, hMidY + 21);

                using (SolidBrush mb = new SolidBrush(t.TextMicro))
                    g.DrawString("FRAME", _fMicro, mb, colW * 2 + 18, hMidY);
                bool hasMs = snap.Fps >= 0 && snap.FrameTimeMs > 0f;
                using (SolidBrush msb = new SolidBrush(hasMs ? t.TextPrimary : t.TextMicro))
                    g.DrawString(hasMs ? string.Format("{0:0.0} ms", snap.FrameTimeMs) : "--", _fHeroMed, msb, colW * 2 + 16, hMidY + 21);
            }
            y += heroH;

            // 2. 2-Column GPU / CPU Instrument Matrix
            int hwH = Math.Max(134, Math.Min(230, (int)(avail * 0.44f)));
            int midX = width / 2;
            using (Pen h = new Pen(t.Hairline, 1f))
            {
                g.DrawLine(h, midX, y, midX, y + hwH);
                g.DrawLine(h, 1, y + hwH, width - 2, y + hwH);
            }

            string gpuTitle = !string.IsNullOrEmpty(snap.GpuShortName)
                ? ((snap.IsIntegratedGpu ? "iGPU · " : "GPU · ") + snap.GpuShortName)
                : (snap.IsIntegratedGpu ? "iGPU" : "GPU");
            string gpuStats = snap.Gpu.Available && snap.Gpu.HasStats
                ? string.Format(UiText.Get("MİN {0:0}° · ORT {1:0}° · MAKS {2:0}°"), snap.Gpu.MinC, snap.Gpu.AvgC, snap.Gpu.MaxC)
                : "";
            DrawPrecisionCell(
                g, t, settings, new Rectangle(0, y, midX, hwH),
                gpuTitle, snap.Gpu.Available, snap.Gpu.CurrentC,
                snap.GpuPowerAvailable ? string.Format("{0:0}W", snap.GpuPowerWatts) : "--",
                (snap.GpuLoadAvailable ? string.Format(UiText.Get("%{0:0}"), snap.GpuLoadPercent) : "--") +
                (snap.GpuClockAvailable ? string.Format(" · {0} MHz", snap.GpuClockMhz) : ""),
                gpuStats, FormatGpuFan(snap), _gpuFanAngleRad, IsGpuFanSpinning(snap));

            string cpuTitle = (!string.IsNullOrEmpty(snap.CpuShortName) ? ("CPU · " + snap.CpuShortName) : "CPU");
            string cpuStats = snap.Cpu.Available && snap.Cpu.HasStats
                ? string.Format(UiText.Get("MİN {0:0}° · ORT {1:0}° · MAKS {2:0}°"), snap.Cpu.MinC, snap.Cpu.AvgC, snap.Cpu.MaxC)
                : "";
            DrawPrecisionCell(
                g, t, settings, new Rectangle(midX, y, width - midX, hwH),
                cpuTitle, snap.Cpu.Available, snap.Cpu.CurrentC,
                snap.CpuPowerAvailable ? snap.FormatCpuPower("{0:0}W") : "--",
                string.Format(UiText.Get("%{0:0}"), snap.CpuLoadPercent) +
                (snap.CpuClockAvailable ? string.Format(" · {0} MHz", snap.CpuClockMhz) : ""),
                cpuStats, FormatCpuFan(snap), _cpuFanAngleRad, IsCpuFanSpinning(snap), CpuTempSources.IsMarked(snap));
            y += hwH;

            // 3. Segmented Memory Rows (fill remaining space cleanly)
            int memH = Math.Max(118, avail - heroH - hwH);
            int row1Y = y + Math.Max(14, (memH - 96) / 2);
            DrawSegmentedMemoryRow(g, t, 18, row1Y, width - 36, "VRAM", snap.VramAvailable, snap.VramUsedGb, snap.VramTotalGb, snap.VramPercent,
                snap.VramClockAvailable ? (snap.VramClockMhz + " MHz") : null, t.TextMuted);
            Color ramBadgeCol = snap.RamTempC >= 55f ? t.StatusCritical : (snap.RamTempC >= 45f ? t.StatusWarm : t.StatusCool);
            DrawSegmentedMemoryRow(g, t, 18, row1Y + 52, width - 36, "RAM", snap.RamTotalGb > 0.1f, snap.RamUsedGb, snap.RamTotalGb, snap.RamPercent,
                snap.RamTempAvailable ? snap.RamUnitText : null, ramBadgeCol);
            y += memH;

            y = DrawOptionalPchAndSsd(g, t, snap, settings, width, y, hasDrive, hoveredId, addBtn);
            return y - startY;
        }

        private void DrawPrecisionCell(Graphics g, UiThemePalette t, AppSettings settings, Rectangle cell, string label, bool tempOk, float tempC, string wattText, string subLine, string statsLine, string fanText, float fanAngleRad, bool fanSpinning, bool approx = false)
        {
            using (SolidBrush lb = new SolidBrush(t.TextMicro))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(label, _fMicro, lb, new Rectangle(cell.X + 18, cell.Y + 14, cell.Width - 82, 18), sf);

            using (SolidBrush wb = new SolidBrush(t.Accent))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(wattText, _fMed, wb, new Rectangle(cell.X + cell.Width - 78, cell.Y + 11, 60, 22), sf);

            int tempY = cell.Y + Math.Max(38, (cell.Height - 92) / 2 + 12);
            Color tc = tempOk ? t.GetTempColor(tempC, settings.WarnThresholdC) : t.TextMicro;
            using (SolidBrush tb = new SolidBrush(tc))
                g.DrawString(tempOk ? (approx ? "~" : "") + string.Format("{0:0}°", tempC) : "--", _fTempBig, tb, cell.X + 16, tempY);

            DrawAnimatedFanInline(g, t, new Rectangle(cell.X + 94, tempY + 10, cell.Width - 112, 20), fanText, fanAngleRad, fanSpinning, true, 16f, t.BgCanvas);

            using (SolidBrush sb = new SolidBrush(t.TextPrimary))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(subLine, _fSub, sb, new Rectangle(cell.X + 18, cell.Bottom - 46, cell.Width - 36, 18), sf);

            if (!string.IsNullOrEmpty(statsLine))
            {
                using (SolidBrush stb = new SolidBrush(t.TextMuted))
                using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(statsLine, _fTiny, stb, new Rectangle(cell.X + 18, cell.Bottom - 25, cell.Width - 36, 16), sf);
            }
        }

        private void DrawSegmentedMemoryRow(Graphics g, UiThemePalette t, int x, int y, int width, string label, bool available, float usedGb, float totalGb, float percent, string badgeText, Color badgeColor)
        {
            using (SolidBrush lb = new SolidBrush(t.TextMicro))
                g.DrawString(label, _fMicro, lb, x, y);

            bool hasBadge = !string.IsNullOrEmpty(badgeText);
            if (hasBadge)
            {
                using (SolidBrush tb = new SolidBrush(badgeColor))
                    g.DrawString(badgeText, _fMicro, tb, x + 48, y);
            }

            Color fillColor = GetMemCol(t, percent);
            if (available)
            {
                string valText = SystemSnapshot.MemoryText(usedGb, totalGb);
                string pctText = totalGb > 0 ? string.Format(UiText.Get("%{0:0}"), percent) : "--";
                using (SolidBrush pb = new SolidBrush(fillColor))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                    g.DrawString(pctText, _fMicro, pb, new Rectangle(x + width - 42, y, 42, 15), sf);

                int gbStart = hasBadge ? (x + Math.Max(116, 56 + badgeText.Length * 8)) : (x + 52);
                using (SolidBrush vb = new SolidBrush(t.TextPrimary))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                    g.DrawString(valText, _fSub, vb, new Rectangle(gbStart, y - 1, width - (gbStart - x) - 48, 16), sf);
            }
            else
            {
                using (SolidBrush vb = new SolidBrush(t.TextMicro))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                    g.DrawString("--", _fSub, vb, new Rectangle(x + 52, y - 1, width - 52, 16), sf);
            }

            DrawSegmentedBar(g, x, y + 19, width, 6, 10, percent, fillColor, t.SegEmpty, available);
        }

        #endregion

        #region 1. NATIVE FLUENT (Konsept A — Win11 Clean Rows)

        private int DrawNativeFluent(
            Graphics g, UiThemePalette t, SystemSnapshot snap, AppSettings settings, int width, int startY,
            bool hasDrive, string hoveredId, Action<string, Rectangle, Action> addBtn, Action onRestartAsAdmin, int viewportHeight)
        {
            int y = DrawDeviceBar(g, t, snap, width, startY, hoveredId, addBtn);
            int pad = 20;
            int optH = (snap.PchTempAvailable ? 34 : 0) + (hasDrive ? 52 : 0);
            int avail = Math.Max(360, viewportHeight > 0 ? viewportHeight : 530) - 34 - optH;

            // 1. Oyun Performansı Row
            int r1H = Math.Max(78, Math.Min(126, (int)(avail * 0.24f)));
            int r1Top = y + Math.Max(14, (r1H - 52) / 2);
            using (SolidBrush lb = new SolidBrush(t.TextMuted))
                g.DrawString(UiText.Get("Oyun Performansı"), _fUi, lb, pad, r1Top);

            if (snap.FpsRequiresAdmin && !snap.IsAdmin)
            {
                DrawAdminFpsButton(g, t, new Rectangle(pad, r1Top + 24, width - pad * 2, 28), hoveredId, addBtn, onRestartAsAdmin);
            }
            else
            {
                string subFps = snap.Fps >= 0
                    ? string.Format(UiText.Get("%1 FPS {0}  ·  {1} ms"), snap.FpsOnePercentLow > 0 ? snap.FpsOnePercentLow.ToString() : "--", UiText.FrameMs(snap.FrameTimeMs))
                    : UiText.Get("Oyun bekleniyor  ·  -- ms");
                using (SolidBrush sb = new SolidBrush(t.TextPrimary))
                    g.DrawString(subFps, _fSub, sb, pad, r1Top + 25);

                using (SolidBrush fb = new SolidBrush(GetFpsCol(t, snap.Fps)))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                    g.DrawString(snap.Fps >= 0 ? (snap.Fps + " FPS") : "-- FPS", _fHeroBig, fb, new Rectangle(width - 180, y + 6, 160, r1H - 12), sf);
            }
            y += r1H;
            using (Pen hp = new Pen(t.Hairline, 1f))
                g.DrawLine(hp, pad, y, width - pad, y);

            // 2. Full-Width GPU Row
            int hwRowH = Math.Max(88, Math.Min(144, (int)(avail * 0.27f)));
            string gpuName = (snap.Gpu != null && !string.IsNullOrEmpty(snap.Gpu.Name)) ? snap.Gpu.Name : "GPU";
            string gpuSub = (snap.GpuLoadAvailable ? string.Format(UiText.Get("%{0:0}"), snap.GpuLoadPercent) : "--") +
                            (snap.GpuClockAvailable ? string.Format("  ·  {0} MHz", snap.GpuClockMhz) : "") +
                            (snap.Gpu.Available && snap.Gpu.HasStats ? string.Format(UiText.Get("  ·  Ort {0:0}° / Maks {1:0}°"), snap.Gpu.AvgC, snap.Gpu.MaxC) : "");
            y = DrawFluentHardwareRow(g, t, settings, width, pad, y, hwRowH, gpuName, gpuSub, snap.Gpu.Available, snap.Gpu.CurrentC,
                snap.GpuPowerAvailable ? string.Format("{0:0.0} W", snap.GpuPowerWatts) : "-- W",
                FormatGpuFan(snap), _gpuFanAngleRad, IsGpuFanSpinning(snap));

            // 3. Full-Width CPU Row
            string cpuName = ((snap.Cpu != null && !string.IsNullOrEmpty(snap.Cpu.Name)) ? snap.Cpu.Name : "CPU");
            string cpuSub = string.Format(UiText.Get("%{0:0}"), snap.CpuLoadPercent) +
                            (snap.CpuClockAvailable ? string.Format("  ·  {0} MHz", snap.CpuClockMhz) : "") +
                            (snap.Cpu.Available && snap.Cpu.HasStats ? string.Format(UiText.Get("  ·  Ort {0:0}° / Maks {1:0}°"), snap.Cpu.AvgC, snap.Cpu.MaxC) : "");
            y = DrawFluentHardwareRow(g, t, settings, width, pad, y, hwRowH, cpuName, cpuSub, snap.Cpu.Available, snap.Cpu.CurrentC,
                snap.CpuPowerAvailable ? snap.FormatCpuPower("{0:0.0} W") : "-- W",
                FormatCpuFan(snap), _cpuFanAngleRad, IsCpuFanSpinning(snap), CpuTempSources.IsMarked(snap));

            // 4. Side-by-Side 2-Column VRAM | RAM
            int memH = Math.Max(92, avail - r1H - hwRowH * 2);
            int memY = y + Math.Max(14, (memH - 58) / 2);
            int colGap = 22;
            int colW = (width - pad * 2 - colGap) / 2;
            DrawFluentMemCol(g, t, pad, memY, colW, "VRAM", snap.VramAvailable, snap.VramUsedGb, snap.VramTotalGb, snap.VramPercent, t.Accent);
            DrawFluentMemCol(g, t, pad + colW + colGap, memY, width - pad - (pad + colW + colGap), "RAM", snap.RamTotalGb > 0.1f, snap.RamUsedGb, snap.RamTotalGb, snap.RamPercent, t.FanText);
            y += memH;

            y = DrawOptionalPchAndSsd(g, t, snap, settings, width, y, hasDrive, hoveredId, addBtn);
            return y - startY;
        }

        private int DrawFluentHardwareRow(Graphics g, UiThemePalette t, AppSettings settings, int width, int pad, int y, int h, string title, string sub, bool tempOk, float tempC, string wattStr, string fanText, float fanAngleRad, bool fanSpinning, bool approx = false)
        {
            int top = y + Math.Max(14, (h - 52) / 2);
            using (SolidBrush tb = new SolidBrush(t.TextPrimary))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(title, _fUiBold, tb, new Rectangle(pad, top, width - pad * 2 - 110, 22), sf);

            using (SolidBrush sb = new SolidBrush(t.TextMuted))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(sub, _fSub, sb, new Rectangle(pad, top + 27, Math.Max(80, width - pad * 2 - 226), 20), sf);

            DrawAnimatedFanInline(g, t, new Rectangle(width - pad - 222, top + 26, 118, 20), fanText, fanAngleRad, fanSpinning, true, 15f, t.BgCanvas);

            Color tc = tempOk ? t.GetTempColor(tempC, settings.WarnThresholdC) : t.TextMicro;
            using (SolidBrush vb = new SolidBrush(tc))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(tempOk ? (approx ? "~" : "") + string.Format("{0:0}°C", tempC) : "--°C", _fHeroMed, vb, new Rectangle(width - pad - 98, top - 2, 98, 28), sf);

            using (SolidBrush wb = new SolidBrush(t.TextPrimary))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(wattStr, _fVal, wb, new Rectangle(width - pad - 98, top + 28, 98, 20), sf);

            y += h;
            using (Pen hp = new Pen(t.Hairline, 1f))
                g.DrawLine(hp, pad, y, width - pad, y);
            return y;
        }

        private void DrawFluentMemCol(Graphics g, UiThemePalette t, int x, int y, int colW, string title, bool ok, float used, float total, float pct, Color accent)
        {
            using (SolidBrush lb = new SolidBrush(t.TextMuted))
                g.DrawString(title, _fUiSub, lb, x, y);

            Color barCol = pct >= 90f ? t.StatusCritical : (pct >= 75f ? t.StatusWarm : accent);
            using (SolidBrush pb = new SolidBrush(ok ? barCol : t.TextMicro))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(ok && total > 0 ? string.Format(UiText.Get("%{0:0}"), pct) : "--", _fVal, pb, new Rectangle(x, y, colW, 16), sf);

            using (SolidBrush vb = new SolidBrush(ok ? t.TextPrimary : t.TextMicro))
                g.DrawString(ok ? SystemSnapshot.MemoryText(used, total) : "--", _fVal, vb, x, y + 22);

            DrawSolidProgressBar(g, new Rectangle(x, y + 44, colW, 5), ok ? pct : 0f, barCol, t.SegEmpty);
        }

        #endregion

        #region 2. MINIMAL GHOST (Konsept C — Ultra Clean Zero-Card Ledger)

        private int DrawMinimalGhost(
            Graphics g, UiThemePalette t, SystemSnapshot snap, AppSettings settings, int width, int startY,
            bool hasDrive, string hoveredId, Action<string, Rectangle, Action> addBtn, Action onRestartAsAdmin, int viewportHeight)
        {
            int y = DrawDeviceBar(g, t, snap, width, startY, hoveredId, addBtn);
            int pad = 18;
            int optH = (snap.PchTempAvailable ? 34 : 0) + (hasDrive ? 52 : 0);
            int avail = Math.Max(340, viewportHeight > 0 ? viewportHeight : 530) - 34 - optH;

            y = DrawCompactFpsStrip(g, t, snap, width, y, hoveredId, addBtn, onRestartAsAdmin);
            int rem = Math.Max(240, avail - 50);
            int hwRowH = Math.Max(52, Math.Min(98, (int)(rem * 0.25f)));
            int barRowH = Math.Max(56, (rem - hwRowH * 2) / 2);

            y = DrawGhostMetricRow(g, t, settings, width, pad, y, hwRowH, "GPU", snap.Gpu.Available, snap.Gpu.CurrentC,
                snap.GpuLoadAvailable ? string.Format(UiText.Get("%{0:0}"), snap.GpuLoadPercent) : "--",
                snap.GpuClockAvailable ? (snap.GpuClockMhz + " MHz") : "--",
                snap.GpuPowerAvailable ? string.Format("{0:0}W", snap.GpuPowerWatts) : "--",
                FormatGpuFan(snap), _gpuFanAngleRad, IsGpuFanSpinning(snap),
                snap.Gpu.HasStats ? string.Format(UiText.Get("MİN {0:0}° · ORT {1:0}° · MAKS {2:0}°"), snap.Gpu.MinC, snap.Gpu.AvgC, snap.Gpu.MaxC) : null);

            y = DrawGhostMetricRow(g, t, settings, width, pad, y, hwRowH, "CPU", snap.Cpu.Available, snap.Cpu.CurrentC,
                string.Format(UiText.Get("%{0:0}"), snap.CpuLoadPercent),
                snap.CpuClockAvailable ? (snap.CpuClockMhz + " MHz") : "--",
                snap.CpuPowerAvailable ? snap.FormatCpuPower("{0:0}W") : "--",
                FormatCpuFan(snap), _cpuFanAngleRad, IsCpuFanSpinning(snap),
                snap.Cpu.HasStats ? string.Format(UiText.Get("MİN {0:0}° · ORT {1:0}° · MAKS {2:0}°"), snap.Cpu.MinC, snap.Cpu.AvgC, snap.Cpu.MaxC) : null, CpuTempSources.IsMarked(snap));

            y = DrawGhostBarRow(g, t, width, pad, y, barRowH, "VRAM", snap.VramAvailable, snap.VramUsedGb, snap.VramTotalGb, snap.VramPercent, t.Accent);
            y = DrawGhostBarRow(g, t, width, pad, y, barRowH, "RAM", snap.RamTotalGb > 0.1f, snap.RamUsedGb, snap.RamTotalGb, snap.RamPercent, t.StatusCool);

            y = DrawOptionalPchAndSsd(g, t, snap, settings, width, y, hasDrive, hoveredId, addBtn);
            return y - startY;
        }

        private int DrawGhostMetricRow(Graphics g, UiThemePalette t, AppSettings settings, int width, int pad, int y, int h, string label, bool tempOk, float tempC, string loadStr, string clkStr, string wattStr, string fanStr, float fanAngleRad, bool fanSpinning, string statsLine = null, bool approx = false)
        {
            int innerW = width - pad * 2;
            bool showStats = !string.IsNullOrEmpty(statsLine) && h >= 50;
            int cy = y + (showStats ? (h - 36) / 2 : (h - 20) / 2);

            using (SolidBrush lb = new SolidBrush(t.TextMicro))
                g.DrawString(label, _fVal, lb, pad, cy + 2);

            Color tc = tempOk ? t.GetTempColor(tempC, settings.WarnThresholdC) : t.TextMicro;
            using (SolidBrush tb = new SolidBrush(tc))
                g.DrawString(tempOk ? (approx ? "~" : "") + string.Format("{0:0}°", tempC) : "--", _fMed, tb, pad + 56, cy - 1);

            int xLoad = pad + (int)(innerW * 0.25f);
            int xClk = pad + (int)(innerW * 0.40f);
            int xFan = pad + (int)(innerW * 0.62f);

            using (SolidBrush sb = new SolidBrush(t.TextPrimary))
                g.DrawString(loadStr, _fVal, sb, xLoad, cy + 2);
            using (SolidBrush cb = new SolidBrush(t.TextMuted))
                g.DrawString(clkStr, _fSub, cb, xClk, cy + 3);

            int fanW = Math.Max(60, (width - pad - 68) - xFan);
            DrawAnimatedFanInline(g, t, new Rectangle(xFan, cy, fanW, 20), fanStr, fanAngleRad, fanSpinning, false, 15f, t.BgCanvas);

            using (SolidBrush wb = new SolidBrush(t.Accent))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(wattStr, _fVal, wb, new Rectangle(width - pad - 64, cy + 2, 64, 18), sf);

            if (showStats)
            {
                using (SolidBrush stb = new SolidBrush(t.TextMicro))
                    g.DrawString(statsLine, _fTiny, stb, pad + 56, cy + 22);
            }

            using (Pen hp = new Pen(t.Hairline, 1f))
                g.DrawLine(hp, pad, y + h, width - pad, y + h);
            return y + h;
        }

        private int DrawGhostBarRow(Graphics g, UiThemePalette t, int width, int pad, int y, int h, string label, bool ok, float used, float total, float pct, Color barColor)
        {
            int top = y + Math.Max(10, (h - 34) / 2);
            using (SolidBrush lb = new SolidBrush(t.TextMicro))
                g.DrawString(label, _fMicro, lb, pad, top + 2);

            Color col = pct >= 90f ? t.StatusCritical : (pct >= 75f ? t.StatusWarm : barColor);
            string txt = !ok ? "--" : total > 0 ? string.Format(UiText.Get("{0:0.0} / {1:0.0} GB  (%{2:0})"), used, total, pct) : SystemSnapshot.MemoryText(used, total);
            using (SolidBrush vb = new SolidBrush(ok ? t.TextPrimary : t.TextMicro))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(txt, _fVal, vb, new Rectangle(pad + 64, top, width - pad * 2 - 64, 20), sf);

            DrawSolidProgressBar(g, new Rectangle(pad, top + 26, width - pad * 2, 5), ok ? pct : 0f, col, t.SegEmpty);
            return y + h;
        }

        #endregion

        #region 3. RADIAL COCKPIT (4 Precision Vector Circular Gauges)

        private int DrawRadialCockpit(
            Graphics g, UiThemePalette t, SystemSnapshot snap, AppSettings settings, int width, int startY,
            bool hasDrive, string hoveredId, Action<string, Rectangle, Action> addBtn, Action onRestartAsAdmin, int viewportHeight)
        {
            int y = DrawDeviceBar(g, t, snap, width, startY, hoveredId, addBtn);
            y = DrawCompactFpsStrip(g, t, snap, width, y, hoveredId, addBtn, onRestartAsAdmin);

            int optH = (snap.PchTempAvailable ? 34 : 0) + (hasDrive ? 52 : 0);
            int rem = Math.Max(310, (viewportHeight > 0 ? viewportHeight : 530) - 34 - 50 - optH);
            int midX = width / 2;
            int row1H = Math.Max(164, (int)(rem * 0.54f));
            int row2H = Math.Max(140, rem - row1H);

            using (Pen hp = new Pen(t.Hairline, 1f))
            {
                g.DrawLine(hp, midX, y, midX, y + row1H);
                g.DrawLine(hp, 1, y + row1H, width - 2, y + row1H);
            }

            float gpuRatio = snap.Gpu.Available ? (snap.Gpu.CurrentC / Math.Max(85f, settings.WarnThresholdC)) : 0f;
            Color gpuCol = snap.Gpu.Available ? t.GetTempColor(snap.Gpu.CurrentC, settings.WarnThresholdC) : t.TextMuted;
            string gpuDialVal = snap.Gpu.Available ? string.Format("{0:0}°", snap.Gpu.CurrentC) : (snap.Gpu.UnavailableReason == "Uyku modunda" ? UiText.Get("UYKU") : "--");
            string gpuSub1 = (snap.GpuPowerAvailable ? string.Format("{0:0}W", snap.GpuPowerWatts) : "--") + " · " +
                             (snap.GpuLoadAvailable ? string.Format(UiText.Get("%{0:0}"), snap.GpuLoadPercent) : "--");
            string gpuSub2 = snap.GpuClockAvailable ? (snap.GpuClockMhz + " MHz") : "--";
            string gpuStats = snap.Gpu.HasStats
                ? string.Format(UiText.Get("MİN {0:0}° · ORT {1:0}° · MAKS {2:0}°"), snap.Gpu.MinC, snap.Gpu.AvgC, snap.Gpu.MaxC)
                : UiText.Get("MİN -- · ORT -- · MAKS --");
            DrawRadialDial(g, t, new Rectangle(12, y + 8, midX - 24, row1H - 14),
                "GPU", gpuDialVal, gpuSub1, gpuSub2, gpuRatio, gpuCol, gpuCol,
                FormatGpuFan(snap) ?? "--", _gpuFanAngleRad, IsGpuFanSpinning(snap), gpuStats);

            float cpuRatio = snap.Cpu.Available ? (snap.Cpu.CurrentC / Math.Max(85f, settings.WarnThresholdC)) : 0f;
            Color cpuCol = snap.Cpu.Available ? t.GetTempColor(snap.Cpu.CurrentC, settings.WarnThresholdC) : t.TextMicro;
            string cpuSub1 = (snap.CpuPowerAvailable ? snap.FormatCpuPower("{0:0}W") : "--") + string.Format(UiText.Get(" · %{0:0}"), snap.CpuLoadPercent);
            string cpuSub2 = snap.CpuClockAvailable ? (snap.CpuClockMhz + " MHz") : "--";
            string cpuStats = snap.Cpu.HasStats
                ? string.Format(UiText.Get("MİN {0:0}° · ORT {1:0}° · MAKS {2:0}°"), snap.Cpu.MinC, snap.Cpu.AvgC, snap.Cpu.MaxC)
                : UiText.Get("MİN -- · ORT -- · MAKS --");
            DrawRadialDial(g, t, new Rectangle(midX + 12, y + 8, width - midX - 24, row1H - 14),
                "CPU", snap.Cpu.Available ? CpuTempSources.Format(snap, "{0:0}°") : "--", cpuSub1, cpuSub2, cpuRatio, cpuCol, cpuCol,
                FormatCpuFan(snap) ?? "--", _cpuFanAngleRad, IsCpuFanSpinning(snap), cpuStats);
            y += row1H;

            using (Pen hp = new Pen(t.Hairline, 1f))
                g.DrawLine(hp, midX, y, midX, y + row2H);

            Color vrCol = snap.VramPercent >= 90f ? t.StatusCritical : (snap.VramPercent >= 75f ? t.StatusWarm : t.Accent);
            DrawRadialDial(g, t, new Rectangle(12, y + 10, midX - 24, row2H - 18),
                "VRAM", snap.VramRatioAvailable ? string.Format(UiText.Get("%{0:0}"), snap.VramPercent) : "--",
                snap.VramAvailable ? SystemSnapshot.MemoryText(snap.VramUsedGb, snap.VramTotalGb) : "--",
                null, snap.VramAvailable ? snap.VramPercent / 100f : 0f, vrCol, t.TextPrimary);

            Color rmCol = snap.RamPercent >= 90f ? t.StatusCritical : (snap.RamPercent >= 75f ? t.StatusWarm : t.FanText);
            DrawRadialDial(g, t, new Rectangle(midX + 12, y + 10, width - midX - 24, row2H - 18),
                "RAM", snap.RamTotalGb > 0.1f ? string.Format(UiText.Get("%{0:0}"), snap.RamPercent) : "--",
                snap.RamTotalGb > 0.1f ? string.Format("{0:0.0} / {1:0.0} GB", snap.RamUsedGb, snap.RamTotalGb) : "--",
                null, snap.RamTotalGb > 0.1f ? snap.RamPercent / 100f : 0f, rmCol, t.TextPrimary);
            y += row2H;

            y = DrawOptionalPchAndSsd(g, t, snap, settings, width, y, hasDrive, hoveredId, addBtn);
            return y - startY;
        }

        #endregion

        #region 4. SPARKLINE SCOPE (Live 60-Point Temperature Oscilloscope)

        private int DrawSparklineScope(
            Graphics g, UiThemePalette t, SystemSnapshot snap, AppSettings settings, int width, int startY,
            bool hasDrive, string hoveredId, Action<string, Rectangle, Action> addBtn, Action onRestartAsAdmin, int viewportHeight)
        {
            int y = DrawDeviceBar(g, t, snap, width, startY, hoveredId, addBtn);
            y = DrawCompactFpsStrip(g, t, snap, width, y, hoveredId, addBtn, onRestartAsAdmin);

            int pad = 16;
            int optH = (snap.PchTempAvailable ? 34 : 0) + (hasDrive ? 52 : 0);
            int rem = Math.Max(310, (viewportHeight > 0 ? viewportHeight : 530) - 34 - 50 - optH);
            int memH = 90;
            int scopeH = Math.Max(110, (rem - memH) / 2);

            y = DrawScopeBlock(g, t, settings, width, pad, y, scopeH,
                "GPU · " + (snap.GpuShortName ?? "GPU"), snap.Gpu,
                snap.GpuPowerAvailable ? string.Format("{0:0}W", snap.GpuPowerWatts) : "--",
                (snap.GpuLoadAvailable ? string.Format(UiText.Get("%{0:0}"), snap.GpuLoadPercent) : "--") +
                (snap.GpuClockAvailable ? (" · " + snap.GpuClockMhz + " MHz") : ""),
                FormatGpuFan(snap), _gpuFanAngleRad, IsGpuFanSpinning(snap));

            y = DrawScopeBlock(g, t, settings, width, pad, y, scopeH,
                "CPU · " + (snap.CpuShortName ?? "CPU"), snap.Cpu,
                snap.CpuPowerAvailable ? snap.FormatCpuPower("{0:0}W") : "--",
                string.Format(UiText.Get("%{0:0}"), snap.CpuLoadPercent) +
                (snap.CpuClockAvailable ? (" · " + snap.CpuClockMhz + " MHz") : ""),
                FormatCpuFan(snap), _cpuFanAngleRad, IsCpuFanSpinning(snap), CpuTempSources.IsMarked(snap));

            // Compact 2-column VRAM / RAM footer block
            int colGap = 18;
            int colW = (width - pad * 2 - colGap) / 2;
            int memY = y + Math.Max(12, (memH - 58) / 2);
            DrawFluentMemCol(g, t, pad, memY, colW, "VRAM", snap.VramAvailable, snap.VramUsedGb, snap.VramTotalGb, snap.VramPercent, t.Accent);
            DrawFluentMemCol(g, t, pad + colW + colGap, memY, width - pad - (pad + colW + colGap), "RAM", snap.RamTotalGb > 0.1f, snap.RamUsedGb, snap.RamTotalGb, snap.RamPercent, t.StatusCool);
            y += memH;

            y = DrawOptionalPchAndSsd(g, t, snap, settings, width, y, hasDrive, hoveredId, addBtn);
            return y - startY;
        }

        private int DrawScopeBlock(Graphics g, UiThemePalette t, AppSettings settings, int width, int pad, int y, int h, string title, SensorMetric m, string wattStr, string sub, string fanText, float fanAngleRad, bool fanSpinning, bool approx = false)
        {
            Color col = m.Available ? t.GetTempColor(m.CurrentC, settings.WarnThresholdC) : t.TextMicro;

            using (SolidBrush lb = new SolidBrush(t.TextMicro))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(title, _fMicro, lb, new Rectangle(pad, y + 10, width - pad * 2 - 220, 16), sf);

            string minMax = (m.Available && m.HasStats)
                ? string.Format(UiText.Get("MİN {0:0}°  ORT {1:0}°  MAKS {2:0}°"), m.MinC, m.AvgC, m.MaxC)
                : "";
            using (SolidBrush mb = new SolidBrush(t.TextMuted))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(minMax, _fTiny, mb, new Rectangle(width - pad - 215, y + 10, 215, 16), sf);

            int leftW = 132;
            int graphY = y + 32;
            int graphH = Math.Max(42, h - 66);
            int valMidY = graphY + Math.Max(0, (graphH - 30) / 2);

            using (SolidBrush tb = new SolidBrush(col))
                g.DrawString(m.Available ? (approx ? "~" : "") + string.Format("{0:0}°", m.CurrentC) : "--", _fHeroBig, tb, pad, valMidY);
            using (SolidBrush wb = new SolidBrush(t.Accent))
                g.DrawString(wattStr, _fVal, wb, pad + 68, valMidY + 8);

            Rectangle graphR = new Rectangle(pad + leftW, graphY, width - pad * 2 - leftW, graphH);
            DrawStudioSparkline(g, graphR, m.History, col, t, 30f, Math.Max(75f, settings.WarnThresholdC));

            int footY = y + h - 26;
            using (SolidBrush sb = new SolidBrush(t.TextMuted))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(sub, _fMicro, sb, new Rectangle(pad, footY + 2, Math.Max(80, width - pad * 2 - 134), 18), sf);

            DrawAnimatedFanInline(g, t, new Rectangle(width - pad - 130, footY, 130, 20), fanText, fanAngleRad, fanSpinning, true, 15f, t.BgCanvas);

            y += h;
            using (Pen hp = new Pen(t.Hairline, 1f))
                g.DrawLine(hp, 1, y, width - 2, y);
            return y;
        }

        #endregion

        #region 5. BENTO CARDS (Modular Elevated Swiss Tiles)

        private int DrawBentoCards(
            Graphics g, UiThemePalette t, SystemSnapshot snap, AppSettings settings, int width, int startY,
            bool hasDrive, string hoveredId, Action<string, Rectangle, Action> addBtn, Action onRestartAsAdmin, int viewportHeight)
        {
            int y = DrawDeviceBar(g, t, snap, width, startY, hoveredId, addBtn) + 12;
            int pad = 14;
            int gap = 10;
            int fullW = width - pad * 2;
            int optH = (snap.PchTempAvailable ? 34 : 0) + (hasDrive ? 52 : 0);
            int rem = Math.Max(310, (viewportHeight > 0 ? viewportHeight : 530) - 34 - 24 - gap * 2 - optH);

            // Row 1: Wide FPS card (58%) + Fans quick card (42%)
            int r1H = Math.Max(84, (int)(rem * 0.28f));
            int r2H = Math.Max(122, (int)(rem * 0.42f));
            int r3H = Math.Max(84, rem - r1H - r2H);

            int wLeft = (int)(fullW * 0.58f);
            int wRight = fullW - wLeft - gap;
            Rectangle fpsCard = new Rectangle(pad, y, wLeft, r1H);
            Rectangle sysCard = new Rectangle(pad + wLeft + gap, y, wRight, r1H);

            DrawBentoBox(g, t, fpsCard);
            using (SolidBrush lb = new SolidBrush(t.TextMicro))
                g.DrawString(UiText.Get("PERFORMANS"), _fTiny, lb, fpsCard.X + 14, fpsCard.Y + 10);
            if (snap.FpsRequiresAdmin && !snap.IsAdmin)
            {
                DrawAdminFpsButton(g, t, new Rectangle(fpsCard.X + 14, fpsCard.Y + 34, fpsCard.Width - 28, 30), hoveredId, addBtn, onRestartAsAdmin);
            }
            else
            {
                int fy = fpsCard.Y + Math.Max(28, (r1H - 44) / 2 + 4);
                using (SolidBrush fb = new SolidBrush(GetFpsCol(t, snap.Fps)))
                    g.DrawString(snap.Fps >= 0 ? (snap.Fps + " FPS") : "-- FPS", _fHeroMed, fb, fpsCard.X + 14, fy);
                string det = snap.Fps >= 0
                    ? string.Format(UiText.Get("%1: {0}  ·  {1} ms"), snap.FpsOnePercentLow > 0 ? snap.FpsOnePercentLow.ToString() : "--", UiText.FrameMs(snap.FrameTimeMs))
                    : UiText.Get("Oyun bekleniyor");
                using (SolidBrush sb = new SolidBrush(t.TextMuted))
                    g.DrawString(det, _fMicro, sb, fpsCard.X + 14, fy + 28);
            }

            DrawBentoBox(g, t, sysCard);
            using (SolidBrush lb = new SolidBrush(t.TextMicro))
                g.DrawString(UiText.Get("SOĞUTMA"), _fTiny, lb, sysCard.X + 14, sysCard.Y + 10);
            string cf = FormatCpuFan(snap);
            string gf = FormatGpuFan(snap);
            int fanBaseY = sysCard.Y + Math.Max(30, (r1H - 44) / 2 + 6);
            DrawAnimatedFanInline(g, t, new Rectangle(sysCard.X + 14, fanBaseY, sysCard.Width - 28, 20),
                "CPU " + (cf ?? "--"), _cpuFanAngleRad, IsCpuFanSpinning(snap), false, 16f, t.BgHeader);
            DrawAnimatedFanInline(g, t, new Rectangle(sysCard.X + 14, fanBaseY + 24, sysCard.Width - 28, 20),
                "GPU " + (gf ?? "--"), _gpuFanAngleRad, IsGpuFanSpinning(snap), false, 16f, t.BgHeader);
            y += r1H + gap;

            // Row 2: GPU Card (50%) + CPU Card (50%)
            int halfW = (fullW - gap) / 2;
            DrawBentoHwCard(g, t, settings, new Rectangle(pad, y, halfW, r2H),
                "GPU · " + (snap.GpuShortName ?? "GPU"), snap.Gpu.Available, snap.Gpu.CurrentC,
                snap.GpuLoadAvailable ? snap.GpuLoadPercent : 0f, snap.GpuLoadAvailable,
                snap.GpuPowerAvailable ? string.Format("{0:0}W", snap.GpuPowerWatts) : "--",
                snap.GpuClockAvailable ? (snap.GpuClockMhz + " MHz") : "--",
                snap.Gpu.HasStats ? string.Format(UiText.Get("MİN {0:0}° · ORT {1:0}° · MAKS {2:0}°"), snap.Gpu.MinC, snap.Gpu.AvgC, snap.Gpu.MaxC) : null);

            DrawBentoHwCard(g, t, settings, new Rectangle(pad + halfW + gap, y, fullW - halfW - gap, r2H),
                "CPU · " + (snap.CpuShortName ?? "CPU"), snap.Cpu.Available, snap.Cpu.CurrentC,
                snap.CpuLoadPercent, true,
                snap.CpuPowerAvailable ? snap.FormatCpuPower("{0:0}W") : "--",
                snap.CpuClockAvailable ? (snap.CpuClockMhz + " MHz") : "--",
                snap.Cpu.HasStats ? string.Format(UiText.Get("MİN {0:0}° · ORT {1:0}° · MAKS {2:0}°"), snap.Cpu.MinC, snap.Cpu.AvgC, snap.Cpu.MaxC) : null, CpuTempSources.IsMarked(snap));
            y += r2H + gap;

            // Row 3: VRAM Card (50%) + RAM Card (50%)
            DrawBentoMemCard(g, t, new Rectangle(pad, y, halfW, r3H), "VRAM", snap.VramAvailable, snap.VramUsedGb, snap.VramTotalGb, snap.VramPercent, t.Accent);
            DrawBentoMemCard(g, t, new Rectangle(pad + halfW + gap, y, fullW - halfW - gap, r3H), "RAM", snap.RamTotalGb > 0.1f, snap.RamUsedGb, snap.RamTotalGb, snap.RamPercent, t.StatusCool);
            y += r3H + 12;

            y = DrawOptionalPchAndSsd(g, t, snap, settings, width, y, hasDrive, hoveredId, addBtn);
            return y - startY;
        }

        private static void DrawBentoBox(Graphics g, UiThemePalette t, Rectangle r)
        {
            FillRoundRect(g, r, 10f, t.BgHeader, t.BorderOuter, 1f);
        }

        private void DrawBentoHwCard(Graphics g, UiThemePalette t, AppSettings settings, Rectangle r, string title, bool tempOk, float tempC, float loadPct, bool loadOk, string wattStr, string clkStr, string statsLine = null, bool approx = false)
        {
            DrawBentoBox(g, t, r);
            using (SolidBrush lb = new SolidBrush(t.TextMicro))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(title, _fMicro, lb, new Rectangle(r.X + 14, r.Y + 12, r.Width - 80, 18), sf);

            using (SolidBrush wb = new SolidBrush(t.Accent))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(wattStr, _fMed, wb, new Rectangle(r.Right - 74, r.Y + 10, 60, 22), sf);

            int midY = r.Y + Math.Max(36, (r.Height - 76) / 2 + 4);
            Color tc = tempOk ? t.GetTempColor(tempC, settings.WarnThresholdC) : t.TextMicro;
            using (SolidBrush tb = new SolidBrush(tc))
                g.DrawString(tempOk ? (approx ? "~" : "") + string.Format("{0:0}°", tempC) : "--", _fTempBig, tb, r.X + 14, midY);

            using (SolidBrush sb = new SolidBrush(t.TextMuted))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(clkStr, _fVal, sb, new Rectangle(r.X + 86, midY + 11, r.Width - 100, 18), sf);

            using (SolidBrush lb2 = new SolidBrush(t.TextPrimary))
                g.DrawString(loadOk ? string.Format(UiText.Get("YÜK %{0:0}"), loadPct) : UiText.Get("YÜK --"), _fTiny, lb2, r.X + 14, r.Bottom - 36);

            if (!string.IsNullOrEmpty(statsLine))
            {
                using (SolidBrush stb = new SolidBrush(t.TextMuted))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(statsLine, _fTiny, stb, new Rectangle(r.X + 76, r.Bottom - 36, r.Width - 90, 16), sf);
            }

            DrawSolidProgressBar(g, new Rectangle(r.X + 14, r.Bottom - 18, r.Width - 28, 7), loadOk ? loadPct : 0f, tc, t.SegEmpty);
        }

        private void DrawBentoMemCard(Graphics g, UiThemePalette t, Rectangle r, string title, bool ok, float used, float total, float pct, Color col)
        {
            DrawBentoBox(g, t, r);
            Color eff = pct >= 90f ? t.StatusCritical : (pct >= 75f ? t.StatusWarm : col);
            using (SolidBrush lb = new SolidBrush(t.TextMicro))
                g.DrawString(title, _fMicro, lb, r.X + 14, r.Y + 12);
            using (SolidBrush pb = new SolidBrush(ok ? eff : t.TextMicro))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(ok && total > 0 ? string.Format(UiText.Get("%{0:0}"), pct) : "--", _fVal, pb, new Rectangle(r.Right - 64, r.Y + 10, 50, 18), sf);
            using (SolidBrush vb = new SolidBrush(ok ? t.TextPrimary : t.TextMicro))
                g.DrawString(ok ? SystemSnapshot.MemoryText(used, total) : "--", _fMed, vb, r.X + 14, r.Y + Math.Max(34, (r.Height - 24) / 2 - 4));
            DrawSolidProgressBar(g, new Rectangle(r.X + 14, r.Bottom - 18, r.Width - 28, 7), ok ? pct : 0f, eff, t.SegEmpty);
        }

        #endregion

        #region 6. PRO TABLE (High-Density Engineering Sensor Matrix)

        private int DrawProTable(
            Graphics g, UiThemePalette t, SystemSnapshot snap, AppSettings settings, int width, int startY,
            bool hasDrive, string hoveredId, Action<string, Rectangle, Action> addBtn, Action onRestartAsAdmin, int viewportHeight)
        {
            int y = DrawDeviceBar(g, t, snap, width, startY, hoveredId, addBtn);
            int pad = 16;
            int w = width - pad * 2;
            int c1 = pad;
            int c2 = pad + (int)(w * 0.18f);
            int c3 = pad + (int)(w * 0.40f);
            int c4 = pad + (int)(w * 0.68f);

            int totalRows = 5 + (snap.PchTempAvailable ? 1 : 0) + (hasDrive ? 1 : 0);
            int avail = Math.Max(300, (viewportHeight > 0 ? viewportHeight : 530) - 34 - 32 - 12);
            int rowH = Math.Max(46, Math.Min(76, avail / totalRows));

            // Column Header Strip (32px)
            using (SolidBrush hb = new SolidBrush(t.BgHeader))
                g.FillRectangle(hb, 1, y, width - 2, 32);
            using (SolidBrush mb = new SolidBrush(t.TextMicro))
            {
                g.DrawString(UiText.Get("SENSÖR"), _fMicro, mb, c1, y + 9);
                g.DrawString(UiText.Get("DEĞER"), _fMicro, mb, c2, y + 9);
                g.DrawString(UiText.Get("YÜK / FREKANS / ORT"), _fMicro, mb, c3, y + 9);
                g.DrawString(UiText.Get("GÜÇ / FAN"), _fMicro, mb, c4, y + 9);
            }
            y += 32;
            using (Pen hp = new Pen(t.BorderOuter, 1f))
                g.DrawLine(hp, 1, y, width - 2, y);

            int rowIdx = 0;

            // Row 1: FPS
            if (snap.FpsRequiresAdmin && !snap.IsAdmin)
            {
                DrawProTableRowBg(g, t, width, y, rowH, rowIdx++);
                using (SolidBrush lb = new SolidBrush(t.TextPrimary))
                    g.DrawString("FPS", _fVal, lb, c1, y + (rowH - 16) / 2);
                DrawAdminFpsButton(g, t, new Rectangle(c2, y + (rowH - 28) / 2, width - pad - c2, 28), hoveredId, addBtn, onRestartAsAdmin);
                y += rowH;
            }
            else
            {
                y = DrawProTableRow(g, t, width, y, rowH, rowIdx++, c1, c2, c3, c4,
                    "FPS", snap.Fps >= 0 ? snap.Fps.ToString() : "--", GetFpsCol(t, snap.Fps),
                    snap.Fps >= 0 && snap.FpsOnePercentLow > 0 ? (UiText.Get("%1 FPS: ") + snap.FpsOnePercentLow) : UiText.Get("Oyun bekleniyor"),
                    snap.Fps >= 0 && snap.FrameTimeMs > 0f ? string.Format("{0:0.0} ms", snap.FrameTimeMs) : "--", t.TextMuted);
            }

            // Row 2: GPU
            y = DrawProTableRow(g, t, width, y, rowH, rowIdx++, c1, c2, c3, c4,
                "GPU", snap.Gpu.Available ? string.Format("{0:0}°C", snap.Gpu.CurrentC) : "--",
                snap.Gpu.Available ? t.GetTempColor(snap.Gpu.CurrentC, settings.WarnThresholdC) : t.TextMicro,
                (snap.GpuLoadAvailable ? string.Format(UiText.Get("%{0:0}"), snap.GpuLoadPercent) : "--") +
                (snap.GpuClockAvailable ? (" · " + snap.GpuClockMhz + " MHz") : "") +
                (snap.Gpu.Available && snap.Gpu.HasStats ? string.Format(UiText.Get(" · Ort {0:0}°"), snap.Gpu.AvgC) : ""),
                snap.GpuPowerAvailable ? string.Format("{0:0}W", snap.GpuPowerWatts) : "--",
                t.Accent, FormatGpuFan(snap) ?? "--", _gpuFanAngleRad, IsGpuFanSpinning(snap));

            // Row 3: CPU
            y = DrawProTableRow(g, t, width, y, rowH, rowIdx++, c1, c2, c3, c4,
                "CPU", snap.Cpu.Available ? CpuTempSources.Format(snap, "{0:0}°C") : "--",
                snap.Cpu.Available ? t.GetTempColor(snap.Cpu.CurrentC, settings.WarnThresholdC) : t.TextMicro,
                string.Format(UiText.Get("%{0:0}"), snap.CpuLoadPercent) +
                (snap.CpuClockAvailable ? (" · " + snap.CpuClockMhz + " MHz") : "") +
                (snap.Cpu.Available && snap.Cpu.HasStats ? string.Format(UiText.Get(" · Ort {0:0}°"), snap.Cpu.AvgC) : ""),
                snap.CpuPowerAvailable ? snap.FormatCpuPower("{0:0}W") : "--",
                t.Accent, FormatCpuFan(snap) ?? "--", _cpuFanAngleRad, IsCpuFanSpinning(snap));

            // Row 4: VRAM
            y = DrawProTableRow(g, t, width, y, rowH, rowIdx++, c1, c2, c3, c4,
                "VRAM", snap.VramRatioAvailable ? string.Format(UiText.Get("%{0:0}"), snap.VramPercent) : "--", snap.VramRatioAvailable ? GetMemCol(t, snap.VramPercent) : t.TextMicro,
                snap.VramAvailable ? SystemSnapshot.MemoryText(snap.VramUsedGb, snap.VramTotalGb) : "--",
                snap.VramClockAvailable ? (snap.VramClockMhz + " MHz") : "--", t.TextMuted);

            // Row 5: RAM
            y = DrawProTableRow(g, t, width, y, rowH, rowIdx++, c1, c2, c3, c4,
                "RAM", snap.RamTotalGb > 0.1f ? string.Format(UiText.Get("%{0:0}"), snap.RamPercent) : "--", snap.RamTotalGb > 0.1f ? GetMemCol(t, snap.RamPercent) : t.TextMicro,
                snap.RamTotalGb > 0.1f ? string.Format("{0:0.0} / {1:0.0} GB", snap.RamUsedGb, snap.RamTotalGb) : "--",
                snap.RamTempAvailable ? snap.RamUnitText : (snap.RamSpecLabel ?? "--"), t.TextMuted);

            if (snap.PchTempAvailable)
            {
                Color pc = snap.PchTempC >= 85f ? t.StatusCritical : (snap.PchTempC >= 75f ? t.StatusWarm : t.StatusCool);
                y = DrawProTableRow(g, t, width, y, rowH, rowIdx++, c1, c2, c3, c4,
                    snap.ChipLabel, string.Format("{0:0}°C", snap.PchTempC), pc, UiText.Get("Anakart / Chipset"), "OK", t.TextMicro);
            }
            if (hasDrive)
            {
                int drvCount;
                SensorMetric drv = GetSelectedDrive(snap, out drvCount);
                if (drv != null)
                {
                    string col1 = !string.IsNullOrEmpty(drv.DriveLetters) ? ("SSD " + drv.DriveLetters) : "SSD";
                    string col2 = drv.Available ? string.Format("{0:0}°C", drv.CurrentC) : "--°C";
                    Color col2C = drv.Available ? t.GetTempColor(drv.CurrentC, settings.WarnThresholdC) : t.TextMicro;
                    string col3 = ShortDriveName(drv.Name);
                    string col4 = drv.HasDiskCapacity
                        ? string.Format(UiText.Get("{0:0}/{1:0} GB (%{2:0})"), drv.DiskUsedGb, drv.DiskTotalGb, drv.DiskUsedPercent)
                        : "NVMe/SATA";
                    Color col4C = !drv.HasDiskCapacity ? t.TextMicro
                        : (drv.DiskUsedPercent >= 90f ? t.StatusCritical : (drv.DiskUsedPercent >= 78f ? t.StatusWarm : t.StatusCool));

                    string swLbl = drvCount > 1 ? ((_selectedDriveIdx + 1) + "/" + drvCount + " ›") : null;
                    int swW = swLbl != null ? Math.Max(36, (int)Math.Ceiling(g.MeasureString(swLbl, _fTiny, 80, _typographic).Width) + 10) : 0;

                    int ssdRowY = y;
                    y = DrawProTableRow(g, t, width, y, rowH, rowIdx++, c1, c2, c3, c4,
                        col1, col2, col2C, col3, col4, col4C, null, 0f, false, swW > 0 ? (swW + 16) : 10);

                    if (swW > 0)
                    {
                        Rectangle swR = new Rectangle(c4 - swW - 8, ssdRowY + (rowH - 18) / 2, swW, 18);
                        bool swHov = hoveredId == "dash_next_drive";
                        FillRoundRect(g, swR, 5f, swHov ? t.BgHover : t.BgHeader, swHov ? t.Accent : t.BorderOuter, 1f);
                        using (SolidBrush swb = new SolidBrush(swHov ? t.Accent : t.TextMuted))
                        using (StringFormat sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                            g.DrawString(swLbl, _fTiny, swb, swR, sfC);
                        if (addBtn != null)
                        {
                            int cnt = drvCount;
                            addBtn("dash_next_drive", swR, () => { _selectedDriveIdx = (_selectedDriveIdx + 1) % cnt; });
                        }
                    }
                }
            }

            return (y + 12) - startY;
        }

        private static void DrawProTableRowBg(Graphics g, UiThemePalette t, int width, int y, int h, int rowIdx)
        {
            if (rowIdx % 2 == 1)
            {
                using (SolidBrush bg = new SolidBrush(t.BgSubBar))
                    g.FillRectangle(bg, 1, y, width - 2, h);
            }
            using (Pen hp = new Pen(t.Hairline, 1f))
                g.DrawLine(hp, 1, y + h, width - 2, y + h);
        }

        private int DrawProTableRow(Graphics g, UiThemePalette t, int width, int y, int h, int rowIdx, int c1, int c2, int c3, int c4,
            string col1, string col2, Color col2Color, string col3, string col4, Color col4Color,
            string fanText = null, float fanAngleRad = 0f, bool fanSpinning = false, int col3RightPad = 10)
        {
            DrawProTableRowBg(g, t, width, y, h, rowIdx);
            int midY = y + (h - 18) / 2;

            using (SolidBrush b1 = new SolidBrush(t.TextPrimary))
            using (StringFormat sf1 = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(col1, _fVal, b1, new Rectangle(c1, midY, Math.Max(40, c2 - c1 - 6), 18), sf1);
            using (SolidBrush b2 = new SolidBrush(col2Color))
                g.DrawString(col2, _fMed, b2, c2, midY - 2);
            using (SolidBrush b3 = new SolidBrush(t.TextMuted))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(col3, _fSub, b3, new Rectangle(c3, midY + 1, Math.Max(40, c4 - c3 - col3RightPad), 18), sf);

            if (fanText != null)
            {
                using (SolidBrush b4 = new SolidBrush(col4Color))
                using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(col4, _fVal, b4, new Rectangle(c4, midY, 52, 18), sf);

                Color rowBg = (rowIdx % 2 == 1) ? t.BgSubBar : t.BgCanvas;
                DrawAnimatedFanInline(g, t, new Rectangle(c4 + 52, y + (h - 20) / 2, Math.Max(56, width - 16 - (c4 + 52)), 20),
                    fanText, fanAngleRad, fanSpinning, true, 15f, rowBg);
            }
            else
            {
                using (SolidBrush b4 = new SolidBrush(col4Color))
                using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    g.DrawString(col4, _fMicro, b4, new Rectangle(c4, midY + 1, Math.Max(40, width - 16 - c4), 18), sf);
            }

            return y + h;
        }

        #endregion

        #region 7. STUDIO METERS (Braun / Teenage Engineering Horizontal VU Bars)

        private int DrawStudioMeters(
            Graphics g, UiThemePalette t, SystemSnapshot snap, AppSettings settings, int width, int startY,
            bool hasDrive, string hoveredId, Action<string, Rectangle, Action> addBtn, Action onRestartAsAdmin, int viewportHeight)
        {
            int y = DrawDeviceBar(g, t, snap, width, startY, hoveredId, addBtn) + 10;
            int pad = 18;
            int optH = (snap.PchTempAvailable ? 34 : 0) + (hasDrive ? 52 : 0);
            int avail = Math.Max(300, (viewportHeight > 0 ? viewportHeight : 530) - 34 - 16 - optH);
            int stripH = Math.Max(62, Math.Min(110, avail / 5));

            // 1. FPS VU Strip
            if (snap.FpsRequiresAdmin && !snap.IsAdmin)
            {
                using (SolidBrush lb = new SolidBrush(t.TextMicro))
                    g.DrawString("FPS", _fVal, lb, pad, y + (stripH - 18) / 2);
                DrawAdminFpsButton(g, t, new Rectangle(pad + 60, y + (stripH - 30) / 2, width - pad * 2 - 60, 30), hoveredId, addBtn, onRestartAsAdmin);
                y += stripH;
            }
            else
            {
                float fpsPct = snap.Fps >= 0 ? Math.Min(100f, snap.Fps / 1.44f) : 0f;
                y = DrawVuStrip(g, t, width, pad, y, stripH, "FPS",
                    snap.Fps >= 0 ? snap.Fps.ToString() : "--", GetFpsCol(t, snap.Fps),
                    snap.Fps >= 0 ? string.Format(UiText.Get("%1: {0}  ·  {1} ms"), snap.FpsOnePercentLow > 0 ? snap.FpsOnePercentLow.ToString() : "--", UiText.FrameMs(snap.FrameTimeMs)) : UiText.Get("Oyun bekleniyor"),
                    fpsPct, snap.Fps >= 0);
            }

            // 2. GPU VU Strip
            Color gc = snap.Gpu.Available ? t.GetTempColor(snap.Gpu.CurrentC, settings.WarnThresholdC) : (snap.GpuLoadAvailable ? t.Accent : t.TextMicro);
            y = DrawVuStrip(g, t, width, pad, y, stripH, "GPU",
                snap.Gpu.Available ? string.Format("{0:0}°C", snap.Gpu.CurrentC) : "--", gc,
                (snap.GpuLoadAvailable ? string.Format(UiText.Get("%{0:0}"), snap.GpuLoadPercent) : "--") +
                (snap.GpuPowerAvailable ? string.Format(" · {0:0}W", snap.GpuPowerWatts) : "") +
                (snap.GpuClockAvailable ? (" · " + snap.GpuClockMhz + " MHz") : "") +
                (snap.Gpu.HasStats ? string.Format(" · {0:0}/{1:0}/{2:0}°", snap.Gpu.MinC, snap.Gpu.AvgC, snap.Gpu.MaxC) : ""),
                snap.GpuLoadAvailable ? snap.GpuLoadPercent : (snap.Gpu.Available ? snap.Gpu.CurrentC : 0f),
                snap.GpuLoadAvailable || snap.Gpu.Available, FormatGpuFan(snap) ?? "--", _gpuFanAngleRad, IsGpuFanSpinning(snap));

            // 3. CPU VU Strip
            Color cc = snap.Cpu.Available ? t.GetTempColor(snap.Cpu.CurrentC, settings.WarnThresholdC) : t.Accent;
            y = DrawVuStrip(g, t, width, pad, y, stripH, "CPU",
                snap.Cpu.Available ? CpuTempSources.Format(snap, "{0:0}°C") : "--", cc,
                string.Format(UiText.Get("%{0:0}"), snap.CpuLoadPercent) +
                (snap.CpuPowerAvailable ? " · " + snap.FormatCpuPower("{0:0}W") : "") +
                (snap.CpuClockAvailable ? (" · " + snap.CpuClockMhz + " MHz") : "") +
                (snap.Cpu.HasStats ? string.Format(" · {0:0}/{1:0}/{2:0}°", snap.Cpu.MinC, snap.Cpu.AvgC, snap.Cpu.MaxC) : ""),
                snap.CpuLoadPercent, true, FormatCpuFan(snap) ?? "--", _cpuFanAngleRad, IsCpuFanSpinning(snap));

            // 4. VRAM VU Strip
            Color vc = snap.VramPercent >= 90f ? t.StatusCritical : (snap.VramPercent >= 75f ? t.StatusWarm : t.Accent);
            y = DrawVuStrip(g, t, width, pad, y, stripH, "VRAM",
                snap.VramRatioAvailable ? string.Format(UiText.Get("%{0:0}"), snap.VramPercent) : "--", vc,
                snap.VramAvailable ? SystemSnapshot.MemoryText(snap.VramUsedGb, snap.VramTotalGb) : "--",
                snap.VramPercent, snap.VramRatioAvailable);

            // 5. RAM VU Strip
            Color rc = snap.RamPercent >= 90f ? t.StatusCritical : (snap.RamPercent >= 75f ? t.StatusWarm : t.FanText);
            y = DrawVuStrip(g, t, width, pad, y, stripH, "RAM",
                snap.RamTotalGb > 0.1f ? string.Format(UiText.Get("%{0:0}"), snap.RamPercent) : "--", rc,
                snap.RamTotalGb > 0.1f ? string.Format("{0:0.0} / {1:0.0} GB", snap.RamUsedGb, snap.RamTotalGb) : "--",
                snap.RamPercent, snap.RamTotalGb > 0.1f);

            y += 6;
            y = DrawOptionalPchAndSsd(g, t, snap, settings, width, y, hasDrive, hoveredId, addBtn);
            return y - startY;
        }

        private int DrawVuStrip(Graphics g, UiThemePalette t, int width, int pad, int y, int h, string label, string primaryVal, Color valCol, string meta, float pct, bool available, string fanText = null, float fanAngleRad = 0f, bool fanSpinning = false)
        {
            int top = y + Math.Max(6, (h - 46) / 2);
            using (SolidBrush lb = new SolidBrush(t.TextPrimary))
                g.DrawString(label, _fVal, lb, pad, top + 4);

            int metaMaxW = fanText != null ? Math.Max(60, width - pad * 2 - 270) : Math.Max(60, width - pad * 2 - 134);
            using (SolidBrush mb = new SolidBrush(t.TextMuted))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(meta, _fMicro, mb, new Rectangle(pad + 58, top + 5, metaMaxW, 18), sf);

            if (fanText != null)
            {
                DrawAnimatedFanInline(g, t, new Rectangle(width - pad - 208, top + 3, 122, 20), fanText, fanAngleRad, fanSpinning, true, 15f, t.BgCanvas);
            }

            using (SolidBrush vb = new SolidBrush(valCol))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(primaryVal, _fMed, vb, new Rectangle(width - pad - 80, top, 80, 24), sf);

            int ticks = Math.Max(18, Math.Min(36, (width - pad * 2) / 14));
            DrawSegmentedBar(g, pad, top + 28, width - pad * 2, 12, ticks, pct, valCol, t.SegEmpty, available);
            return y + h;
        }

        #endregion

        #region 8. SPLIT STUDIO (Asymmetric 2-Column Command Deck)

        private int DrawSplitStudio(
            Graphics g, UiThemePalette t, SystemSnapshot snap, AppSettings settings, int width, int startY,
            bool hasDrive, string hoveredId, Action<string, Rectangle, Action> addBtn, Action onRestartAsAdmin, int viewportHeight)
        {
            int y = DrawDeviceBar(g, t, snap, width, startY, hoveredId, addBtn);
            int optH = (snap.PchTempAvailable ? 34 : 0) + (hasDrive ? 52 : 0);
            int bodyH = Math.Max(310, (viewportHeight > 0 ? viewportHeight : 530) - 34 - optH - 6);
            int splitX = (int)(width * 0.43f);

            using (Pen hp = new Pen(t.Hairline, 1f))
                g.DrawLine(hp, splitX, y, splitX, y + bodyH);

            // LEFT COLUMN: FPS Tower + Stacked VRAM/RAM
            int lx = 18;
            int lw = splitX - 32;
            int fpsSectionH = Math.Max(130, (int)(bodyH * 0.44f));
            int fpsTop = y + Math.Max(16, (fpsSectionH - 104) / 2);
            using (SolidBrush lb = new SolidBrush(t.TextMicro))
                g.DrawString(UiText.Get("FPS PERFORMANS"), _fMicro, lb, lx, fpsTop);

            if (snap.FpsRequiresAdmin && !snap.IsAdmin)
            {
                DrawAdminFpsButton(g, t, new Rectangle(lx, fpsTop + 26, lw, 40), hoveredId, addBtn, onRestartAsAdmin);
            }
            else
            {
                using (SolidBrush fb = new SolidBrush(GetFpsCol(t, snap.Fps)))
                    g.DrawString(snap.Fps >= 0 ? snap.Fps.ToString() : "--", _fTempGiant, fb, lx - 1, fpsTop + 20);
                using (SolidBrush sb = new SolidBrush(t.TextMuted))
                    g.DrawString(snap.Fps >= 0 && snap.FpsOnePercentLow > 0 ? (UiText.Get("%1 FPS   ") + snap.FpsOnePercentLow) : UiText.Get("%1 FPS   --"), _fSub, sb, lx, fpsTop + 68);
                using (SolidBrush msb = new SolidBrush(t.TextPrimary))
                    g.DrawString(snap.Fps >= 0 && snap.FrameTimeMs > 0f ? string.Format("FRAME    {0:0.0} ms", snap.FrameTimeMs) : "FRAME    -- ms", _fSub, msb, lx, fpsTop + 88);
            }

            using (Pen hp = new Pen(t.Hairline, 1f))
                g.DrawLine(hp, lx, y + fpsSectionH, splitX - 16, y + fpsSectionH);

            int memRem = bodyH - fpsSectionH;
            int m1Y = y + fpsSectionH + Math.Max(14, (memRem - 134) / 2);
            DrawFluentMemCol(g, t, lx, m1Y, lw, "VRAM", snap.VramAvailable, snap.VramUsedGb, snap.VramTotalGb, snap.VramPercent, t.Accent);
            DrawFluentMemCol(g, t, lx, m1Y + 74, lw, "RAM", snap.RamTotalGb > 0.1f, snap.RamUsedGb, snap.RamTotalGb, snap.RamPercent, t.StatusCool);

            // RIGHT COLUMN: Stacked GPU & CPU Full Telemetry Decks
            int rx = splitX + 18;
            int rw = width - rx - 18;
            int halfH = bodyH / 2;
            using (Pen hp = new Pen(t.Hairline, 1f))
                g.DrawLine(hp, splitX + 1, y + halfH, width - 2, y + halfH);

            DrawSplitHwDeck(g, t, settings, new Rectangle(rx, y + 12, rw, halfH - 22),
                "GPU · " + (snap.GpuShortName ?? "GPU"), snap.Gpu,
                snap.GpuLoadAvailable ? string.Format(UiText.Get("%{0:0}"), snap.GpuLoadPercent) : "--",
                snap.GpuClockAvailable ? (snap.GpuClockMhz + " MHz") : "--",
                snap.GpuPowerAvailable ? string.Format("{0:0.0}W", snap.GpuPowerWatts) : "--",
                FormatGpuFan(snap), _gpuFanAngleRad, IsGpuFanSpinning(snap));

            DrawSplitHwDeck(g, t, settings, new Rectangle(rx, y + halfH + 12, rw, halfH - 22),
                "CPU · " + (snap.CpuShortName ?? "CPU"), snap.Cpu,
                string.Format(UiText.Get("%{0:0}"), snap.CpuLoadPercent),
                snap.CpuClockAvailable ? (snap.CpuClockMhz + " MHz") : "--",
                snap.CpuPowerAvailable ? snap.FormatCpuPower("{0:0.0}W") : "--",
                FormatCpuFan(snap), _cpuFanAngleRad, IsCpuFanSpinning(snap), CpuTempSources.IsMarked(snap));

            y += bodyH + 6;
            y = DrawOptionalPchAndSsd(g, t, snap, settings, width, y, hasDrive, hoveredId, addBtn);
            return y - startY;
        }

        private void DrawSplitHwDeck(Graphics g, UiThemePalette t, AppSettings settings, Rectangle r, string title, SensorMetric m, string loadStr, string clkStr, string wattStr, string fanStr, float fanAngleRad, bool fanSpinning, bool approx = false)
        {
            using (SolidBrush lb = new SolidBrush(t.TextMicro))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(title, _fMicro, lb, new Rectangle(r.X, r.Y + 2, r.Width - 78, 18), sf);

            using (SolidBrush wb = new SolidBrush(t.Accent))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(wattStr, _fMed, wb, new Rectangle(r.Right - 74, r.Y, 74, 22), sf);

            int midY = r.Y + Math.Max(26, (r.Height - 84) / 2);
            Color tc = m.Available ? t.GetTempColor(m.CurrentC, settings.WarnThresholdC) : t.TextMicro;
            using (SolidBrush tb = new SolidBrush(tc))
                g.DrawString(m.Available ? (approx ? "~" : "") + string.Format("{0:0}°", m.CurrentC) : "--", _fTempBig, tb, r.X - 1, midY);

            DrawAnimatedFanInline(g, t, new Rectangle(r.X + 86, midY + 9, r.Width - 86, 22), fanStr, fanAngleRad, fanSpinning, true, 16f, t.BgCanvas);

            using (SolidBrush sb = new SolidBrush(t.TextPrimary))
                g.DrawString(UiText.Get("YÜK ") + loadStr + "  ·  " + clkStr, _fSub, sb, r.X, r.Bottom - 40);

            string mm = (m.Available && m.HasStats)
                ? string.Format(UiText.Get("MİN {0:0}°  ·  ORT {1:0}°  ·  MAKS {2:0}°"), m.MinC, m.AvgC, m.MaxC)
                : "";
            using (SolidBrush mmb = new SolidBrush(t.TextMuted))
                g.DrawString(mm, _fTiny, mmb, r.X, r.Bottom - 18);
        }

        #endregion

        #region Miniature Schematic Preview for Settings Picker

        public static void DrawStyleSchematic(Graphics g, Rectangle r, PanelUiStyle style, UiThemePalette t, bool active)
        {
            Color frame = active ? t.Accent : t.BorderOuter;
            Color fg = active ? t.Accent : t.TextMuted;
            Color dim = t.SegEmpty;

            using (SolidBrush bg = new SolidBrush(t.BgCanvas))
                g.FillRectangle(bg, r);
            using (Pen bp = new Pen(frame, 1f))
                g.DrawRectangle(bp, r);

            int x = r.X + 3, y = r.Y + 3, w = r.Width - 6, h = r.Height - 6;
            using (SolidBrush bFg = new SolidBrush(fg))
            using (SolidBrush bDim = new SolidBrush(dim))
            using (Pen pFg = new Pen(fg, 1.3f))
            {
                switch (style)
                {
                    case PanelUiStyle.NativeFluent:
                        g.FillRectangle(bFg, x, y, w, 3);
                        g.FillRectangle(bDim, x, y + 5, w, 3);
                        g.FillRectangle(bDim, x, y + 10, w, 3);
                        g.FillRectangle(bFg, x, y + 15, w / 2 - 1, 2);
                        g.FillRectangle(bDim, x + w / 2 + 1, y + 15, w / 2 - 1, 2);
                        break;
                    case PanelUiStyle.MinimalGhost:
                        g.FillRectangle(bFg, x, y + 1, w, 2);
                        g.FillRectangle(bDim, x, y + 6, w, 1);
                        g.FillRectangle(bDim, x, y + 10, w, 1);
                        g.FillRectangle(bFg, x, y + 14, (int)(w * 0.65f), 2);
                        break;
                    case PanelUiStyle.RadialCockpit:
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.DrawArc(pFg, x + 1, y + 1, 7, 7, 135, 270);
                        g.DrawArc(pFg, x + w - 8, y + 1, 7, 7, 135, 270);
                        g.DrawArc(pFg, x + 1, y + h - 8, 7, 7, 135, 270);
                        g.DrawArc(pFg, x + w - 8, y + h - 8, 7, 7, 135, 270);
                        g.SmoothingMode = SmoothingMode.None;
                        break;
                    case PanelUiStyle.SparklineScope:
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.DrawLines(pFg, new[] { new Point(x, y + 7), new Point(x + 5, y + 3), new Point(x + 10, y + 6), new Point(x + w, y + 2) });
                        g.DrawLines(pFg, new[] { new Point(x, y + 15), new Point(x + 6, y + 11), new Point(x + 11, y + 14), new Point(x + w, y + 10) });
                        g.SmoothingMode = SmoothingMode.None;
                        break;
                    case PanelUiStyle.BentoCards:
                        g.FillRectangle(bFg, x, y, (int)(w * 0.58f), 5);
                        g.FillRectangle(bDim, x + (int)(w * 0.58f) + 2, y, w - (int)(w * 0.58f) - 2, 5);
                        g.FillRectangle(bDim, x, y + 7, w / 2 - 1, 6);
                        g.FillRectangle(bDim, x + w / 2 + 1, y + 7, w / 2 - 1, 6);
                        g.FillRectangle(bFg, x, y + 15, w, 2);
                        break;
                    case PanelUiStyle.ProTable:
                        g.FillRectangle(bFg, x, y, w, 3);
                        for (int ry = 5; ry <= 14; ry += 3)
                            g.FillRectangle(bDim, x, y + ry, w, 2);
                        break;
                    case PanelUiStyle.StudioMeters:
                        g.FillRectangle(bFg, x, y + 1, (int)(w * 0.8f), 3);
                        g.FillRectangle(bFg, x, y + 6, (int)(w * 0.6f), 3);
                        g.FillRectangle(bDim, x, y + 11, (int)(w * 0.9f), 3);
                        g.FillRectangle(bDim, x, y + 15, (int)(w * 0.5f), 2);
                        break;
                    case PanelUiStyle.SplitStudio:
                        g.FillRectangle(bFg, x, y, (int)(w * 0.4f), h);
                        g.FillRectangle(bDim, x + (int)(w * 0.4f) + 2, y, w - (int)(w * 0.4f) - 2, h / 2 - 1);
                        g.FillRectangle(bDim, x + (int)(w * 0.4f) + 2, y + h / 2 + 1, w - (int)(w * 0.4f) - 2, h / 2 - 1);
                        break;
                    case PanelUiStyle.VitalsStudio:
                        g.FillRectangle(bFg, x, y, w / 2 - 1, 7);
                        g.FillRectangle(bDim, x + w / 2 + 1, y, w / 2 - 1, 7);
                        g.FillRectangle(bDim, x, y + 9, w / 2 - 1, 7);
                        g.FillRectangle(bFg, x + w / 2 + 1, y + 9, w / 2 - 1, 7);
                        break;
                    case PanelUiStyle.PrecisionGrid:
                    default:
                        g.FillRectangle(bFg, x, y, w / 3 - 1, 4);
                        g.FillRectangle(bDim, x + w / 3 + 1, y, w / 3 - 1, 4);
                        g.FillRectangle(bDim, x + (w * 2) / 3 + 1, y, w / 3 - 1, 4);
                        g.FillRectangle(bDim, x, y + 6, w / 2 - 1, 6);
                        g.FillRectangle(bDim, x + w / 2 + 1, y + 6, w / 2 - 1, 6);
                        g.FillRectangle(bFg, x, y + 14, w, 3);
                        break;
                }
            }
        }

        #endregion

        public void Dispose()
        {
            _studioRotor.Dispose();
            _studioTemp.Dispose();
            _studioCompact.Dispose();
            _studioState.Dispose();
            _fMicro.Dispose();
            _typographic.Dispose();
            _fTiny.Dispose();
            _fSub.Dispose();
            _fVal.Dispose();
            _fMed.Dispose();
            _fMedLarge.Dispose();
            _fHeroMed.Dispose();
            _fHeroBig.Dispose();
            _fTempBig.Dispose();
            _fTempGiant.Dispose();
            _fTempXLarge.Dispose();
            _fUi.Dispose();
            _fUiBold.Dispose();
            _fUiSub.Dispose();
        }
    }
}
