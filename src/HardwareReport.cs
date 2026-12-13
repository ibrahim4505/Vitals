using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace TempPulse
{
    [Flags]
    internal enum ReportGpu { None = 0, NVML = 1, ADL2 = 2, IGCL = 4, Counters = 8, HWiNFO = 16, Afterburner = 32 }

    internal struct ReportState
    {
        public string Model, RamSource, ChipSource, CpuSource, Smbus, Pch;
        public int Modules, Slots, PowerState;
        public bool Asus;
        public ReportGpu Sources;
    }

    internal static class HardwareReport
    {
        internal static string WindowsVersion()
        {
            // Environment.OSVersion can report 6.2 for unmanifested .NET Framework apps.
            try
            {
                using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    int build;
                    if (key != null && int.TryParse(key.GetValue("CurrentBuildNumber") as string, out build) && build > 0)
                        return (build >= 22000 ? "11 " : build >= 10240 ? "10 " : "") + "(build " + build + ")";
                }
            }
            catch (System.Security.SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
            return "--";
        }

        private static string Model(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 128 ||
                value.IndexOfAny(new char[] { '\\', '/', '@', '\r', '\n', '\t', '\0' }) >= 0 ||
                value.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return "--";
            if (value.IndexOf("serial", StringComparison.OrdinalIgnoreCase) >= 0 ||
                value.IndexOf("S/N", StringComparison.OrdinalIgnoreCase) >= 0 ||
                value.Contains(":") || value.Split('.').Length >= 4) return "--";
            return value.Trim();
        }

        private static string State(bool ok, string detail = null)
        {
            return (ok ? "OK" : "UNAVAILABLE") + (string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")");
        }

        private static string Temp(SensorMetric metric)
        {
            if (metric == null) return State(false);
            if (metric.Available) return State(true, metric.CurrentC.ToString("0.#", CultureInfo.InvariantCulture) + " °C");
            // Never forward arbitrary reason strings, which might contain a path.
            switch (metric.UnavailableReason)
            {
                case "Termal sensör okunamadı":
                case "GPU sensör okuma hatası": return State(false, "read-error");
                case "GPU yeniden bağlanıyor": return State(false, "reconnecting");
                case "GPU algılanmadı": return State(false, "not-detected");
                case "Dahili GPU": return State(false, "integrated");
                case "GPU sensör desteği yok":
                case "Sensör desteklenmiyor": return State(false, "unsupported");
                case "SSD sıcaklığı için Yönetici izni gerekir": return State(false, "admin-required");
                default: return State(false);
            }
        }

        // Only the explicit fields below are exported. Never serialize the full snapshot or logs.
        internal static string Format(SystemSnapshot s, ReportState info, string windows)
        {
            bool en = UiText.English;
            var b = new StringBuilder(1024);
            Action<string, string> row = (label, value) => b.Append(label.PadRight(23)).Append(value).Append("\r\n");
            b.Append("VITALS PC  v1.0 Beta  /  ").Append(en ? "Hardware report" : "Donanım raporu").Append("\r\n\r\n");
            row("Windows", windows);
            row(en ? "Device model" : "Cihaz modeli", Model(info.Model));
            row("CPU", Model(s.Cpu == null ? null : s.Cpu.Name));
            row("GPU", Model(s.Gpu == null ? null : s.Gpu.Name));
            row("RAM", (s.RamTotalGb > 0 ? s.RamTotalGb.ToString("0.#", CultureInfo.InvariantCulture) + " GB" : "--") +
                "  " + (s.RamType ?? "") + (s.RamSpeedMhz > 0 ? " " + s.RamSpeedMhz + " MT/s" : "") +
                "  modules=" + (info.Modules > 0 ? info.Modules.ToString() : "--"));

            b.Append(en ? "\r\n[Sensors]\r\n" : "\r\n[Sensörler]\r\n");
            row(en ? "CPU temperature" : "CPU sıcaklığı", Temp(s.Cpu));
            row(en ? "CPU power" : "CPU gücü", !s.CpuPowerAvailable ? State(false) :
                s.CpuPowerEstimated ? "ESTIMATED" : State(true, s.CpuPowerFromPawnIo ? "PawnIO" : info.CpuSource));
            bool asleep = s.Gpu != null && !s.Gpu.Available && s.Gpu.UnavailableReason == "Uyku modunda";
            string gpu = info.Sources == ReportGpu.None ? State(false) : info.Sources.ToString();
            if (asleep) gpu += info.PowerState >= 2 && info.PowerState <= 4
                ? " (D" + (info.PowerState - 1) + "/Sleeping)" : " (Sleeping)";
            row(en ? "GPU source" : "GPU kaynağı", gpu);
            row(en ? "GPU temperature" : "GPU sıcaklığı", asleep ? "SLEEPING" : Temp(s.Gpu));
            row(en ? "GPU power" : "GPU gücü", asleep ? "SLEEPING" : State(s.GpuPowerAvailable));
            row("VRAM", asleep ? "SLEEPING" : State(s.VramAvailable, s.VramAvailable ?
                SystemSnapshot.MemoryText(s.VramUsedGb, s.VramTotalGb) : null));
            row(en ? "RAM temperature" : "RAM sıcaklığı", State(s.RamTempAvailable,
                (s.RamTempAvailable ? info.RamSource + ", " : "") + "smbus=" + (info.Smbus ?? "--") + ", slots=" + info.Slots));
            if (s.RamTempAvailable) row(en ? "RAM readings" : "RAM ölçümleri", s.RamDetails ?? s.RamDegrees ?? "--");
            row(en ? "PCH temperature" : "PCH sıcaklığı", State(s.PchTempAvailable && !s.IsBoardTemperature,
                (s.PchTempAvailable && !s.IsBoardTemperature ? info.ChipSource + ", " : "") + "pch=" + (info.Pch ?? "--")));
            if (s.IsBoardTemperature && s.PchTempAvailable) row(en ? "Motherboard" : "Anakart", State(true, info.ChipSource));
            row("CPU fan", State(s.CpuFanAvailable, s.CpuFanAvailable ? s.CpuFanRpm + " RPM" : null));
            row("GPU fan", State(s.GpuFanAvailable, !s.GpuFanAvailable ? null :
                s.GpuFanRpm >= 0 ? s.GpuFanRpm + " RPM" : s.GpuFanPercent + "%"));
            if (s.Drives != null)
                for (int i = 0; i < s.Drives.Count; i++)
                    row((en ? "Disk temperature " : "Disk sıcaklığı ") + (i + 1), Temp(s.Drives[i]));

            b.Append(en ? "\r\n[Access and drivers]\r\n" : "\r\n[Erişim ve sürücüler]\r\n");
            row(en ? "Administrator" : "Yönetici", s.IsAdmin ? "YES" : "NO");
            row("PawnIO / RAPL", s.PawnIoActive ? "ACTIVE" : s.PawnIoInstalled ? "INSTALLED / INACTIVE" : "NOT DETECTED");
            row("ASUS ACPI", info.Asus ? "AVAILABLE" : "UNAVAILABLE");
            row("ETW FPS", s.FpsTrackingActive ? "ACTIVE" : s.FpsRequiresAdmin ? "ADMIN REQUIRED" : "INACTIVE");
            return b.ToString();
        }

        internal static void Save(string path, string report)
        {
            if (!string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("TXT");
            File.WriteAllText(path, report, new UTF8Encoding(true));
        }
    }

    internal sealed class HardwareReportDialog : Form
    {
        private readonly bool en = UiText.English;
        private readonly string report;
        private readonly Label status;
        private readonly Font mono = new Font("Consolas", 10f);

        internal HardwareReportDialog(string text, UiThemePalette theme)
        {
            report = text;
            Text = en ? "Vitals PC · Hardware report" : "Vitals PC · Donanım raporu";
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = MinimizeBox = ShowIcon = false;
            BackColor = theme.BgCanvas;
            ForeColor = theme.TextPrimary;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            ClientSize = new Size(630, 600);
            MinimumSize = new Size(510, 320);

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16),
                ColumnCount = 1, RowCount = 4 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(layout);
            var note = new Label { AutoSize = true, Dock = DockStyle.Fill, ForeColor = theme.TextMuted,
                Margin = new Padding(2, 0, 2, 10), Text = en ?
                    "Review your hardware details before sharing. Vitals sends nothing automatically." :
                    "Paylaşmadan önce donanım bilgilerini kontrol et. Vitals otomatik gönderim yapmaz." };
            layout.Controls.Add(note, 0, 0);
            var preview = new TextBox { Multiline = true, ReadOnly = true, Text = report,
                Font = mono, BorderStyle = BorderStyle.FixedSingle, ScrollBars = ScrollBars.Vertical,
                BackColor = theme.BgSubBar, ForeColor = theme.TextPrimary, Dock = DockStyle.Fill,
                AccessibleName = en ? "Report preview" : "Rapor önizleme", TabIndex = 0 };
            layout.Controls.Add(preview, 0, 1);
            status = new Label { AutoSize = true, Dock = DockStyle.Fill, ForeColor = theme.TextMuted,
                Margin = new Padding(2, 7, 2, 7), Text = en ? "Snapshot at opening" : "Pencere açıldığı andaki değerler" };
            layout.Controls.Add(status, 0, 2);
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true,
                Dock = DockStyle.Fill, Margin = Padding.Empty, TabIndex = 1 };
            layout.Controls.Add(buttons, 0, 3);
            var close = ActionButton(en ? "Close" : "Kapat", theme, false);
            close.DialogResult = DialogResult.Cancel;
            CancelButton = close;
            var save = ActionButton(en ? "Save as TXT" : "TXT olarak kaydet", theme, false);
            var copy = ActionButton(en ? "Copy report" : "Raporu kopyala", theme, true);
            save.Click += SaveReport;
            copy.Click += CopyReport;
            buttons.Controls.AddRange(new Control[] {close, save, copy});
            Shown += delegate { preview.Select(0, 0); };
        }

        private static Button ActionButton(string label, UiThemePalette theme, bool primary)
        {
            var button = new Button { Text = label, FlatStyle = FlatStyle.Flat, AutoSize = true,
                Padding = new Padding(12, 5, 12, 5), BackColor = primary ? theme.Accent : theme.BgSubBar,
                ForeColor = primary ? theme.AccentText : theme.TextPrimary, UseVisualStyleBackColor = false };
            button.FlatAppearance.BorderColor = primary ? theme.Accent : theme.BorderOuter;
            return button;
        }

        private void CopyReport(object sender, EventArgs args)
        {
            try
            {
                Clipboard.SetText(report, TextDataFormat.UnicodeText);
                status.Text = en ? "Report copied." : "Rapor panoya kopyalandı.";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                status.Text = en ? "Clipboard busy. Try again." : "Panoya erişilemedi. Tekrar dene.";
            }
        }

        private void SaveReport(object sender, EventArgs args)
        {
            using (var picker = new SaveFileDialog {
                FileName = "Vitals-PC-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".txt",
                Filter = en ? "Text file (*.txt)|*.txt" : "Metin dosyası (*.txt)|*.txt",
                AddExtension = true, DefaultExt = "txt", OverwritePrompt = true, RestoreDirectory = true })
            {
                try
                {
                    if (picker.ShowDialog(this) != DialogResult.OK) return;
                    HardwareReport.Save(picker.FileName, report);
                    status.Text = en ? "TXT saved." : "TXT dosyası kaydedildi.";
                }
                catch (ArgumentException) { status.Text = en ? "Use a .txt filename." : "Dosya adı .txt ile bitmeli."; }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                        ex is NotSupportedException)) throw;
                    status.Text = en ? "Could not save. Choose another folder." : "Kaydedilemedi. Başka bir klasör seç.";
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) mono.Dispose();
        }
    }
}
