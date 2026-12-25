using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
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
        public PawnService Service;
        public int CpuFanTargetRpm; // 0 = none
        public string CpuFanSource, GpuFanSource, LenovoStatus, MsiStatus, RaplStatus, GpuDiag, SmbusDetail, SuperIoChip;
        public ReportGpu Sources;
    }

    // SCM access is read-only and only requested for a report after ERROR_FILE_NOT_FOUND.
    internal struct PawnService
    {
        public string State, Start;

        [StructLayout(LayoutKind.Sequential)]
        private struct Status
        {
            public uint Type, Current, Accepted, ExitCode, SpecificExitCode, CheckPoint, WaitHint;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManager(string machine, string database, uint access);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenService(IntPtr manager, string name, uint access);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatus(IntPtr service, out Status status);
        [DllImport("advapi32.dll")]
        private static extern bool CloseServiceHandle(IntPtr handle);

        private static string Failure(int code)
        {
            return code == 1060 ? "NOT_FOUND" : code == 5 ? "ACCESS_DENIED" : "UNKNOWN";
        }

        internal static PawnService Read()
        {
            var result = new PawnService { State = "UNKNOWN" };
            IntPtr manager = IntPtr.Zero, service = IntPtr.Zero;
            try
            {
                manager = OpenSCManager(null, null, 1); // SC_MANAGER_CONNECT
                if (manager != IntPtr.Zero)
                    service = OpenService(manager, "PawnIO", 4); // SERVICE_QUERY_STATUS
                Status status;
                if (service == IntPtr.Zero || !QueryServiceStatus(service, out status))
                    result.State = Failure(Marshal.GetLastWin32Error());
                else
                    switch (status.Current)
                    {
                        case 1: result.State = "STOPPED"; break;
                        case 4: result.State = "RUNNING"; break;
                        case 7: result.State = "PAUSED"; break;
                        default: result.State = "PENDING"; break;
                    }
                if (service != IntPtr.Zero)
                {
                    object mode = Microsoft.Win32.Registry.GetValue(
                        @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\PawnIO", "Start", null);
                    if (mode is int)
                        switch ((int)mode)
                        {
                            case 2: result.Start = "AUTO_START"; break;
                            case 3: result.Start = "DEMAND_START"; break;
                            case 4: result.Start = "DISABLED"; break;
                        }
                }
            }
            catch (Exception) { /* Keep any status obtained before a denied registry read. */ }
            finally
            {
                if (service != IntPtr.Zero) CloseServiceHandle(service);
                if (manager != IntPtr.Zero) CloseServiceHandle(manager);
            }
            return result;
        }

        internal string Hint(bool en)
        {
            if (State == "RUNNING")
                return en ? "Service running. Vitals could not open the device. Restart Vitals. If this persists, repair PawnIO at pawnio.eu."
                    : "Servis çalışıyor. Vitals aygıtı açamadı. Vitals’ı yeniden başlat. Sorun sürerse pawnio.eu üzerinden PawnIO’yu onar.";
            if (State == "STOPPED")
                return Start == "DISABLED" ? (en ? "The service is disabled." : "Servis devre dışı.")
                    : (en ? "The service is stopped. Check the PawnIO installation at pawnio.eu."
                          : "Servis durmuş. PawnIO kurulumunu pawnio.eu üzerinden kontrol et.");
            if (State == "NOT_FOUND")
                return en ? "Service not found. To install or repair PawnIO, visit pawnio.eu."
                          : "Servis bulunamadı. PawnIO kurulumu veya onarımı için pawnio.eu adresine bak.";
            if (State == "PENDING")
                return en ? "Service state is changing. Reopen the report shortly."
                          : "Servis durumu değişiyor. Biraz sonra raporu yeniden aç.";
            return en ? "The device could not be opened. Check the PawnIO service."
                      : "Aygıt açılamadı. PawnIO servisini kontrol et.";
        }
    }

    internal static partial class HardwareReport
    {
        // build.ps1 supplies the implementation. Direct compiler/test builds use the module ID.
        static partial void ReadBuildId(ref string id);
        internal static readonly string BuildId = GetBuildId();

        private static string GetBuildId()
        {
            string id = null;
            ReadBuildId(ref id);
            return id ?? "exe-" + typeof(HardwareReport).Module.ModuleVersionId.ToString("N").Substring(0, 12);
        }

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
            if (string.IsNullOrWhiteSpace(value) || value.Length > 128) return "--";
            // AMD Ryzen 7040/8040/AI brand strings contain "w/ Radeon ..."; normalize before path-separator rejection.
            string clean = value.Trim().Replace(" w/ ", " with ").Replace(" W/ ", " with ");
            if (clean.IndexOfAny(new char[] { '\\', '/', '@', '\r', '\n', '\t', '\0' }) >= 0 ||
                clean.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return "--";
            if (clean.IndexOf("serial", StringComparison.OrdinalIgnoreCase) >= 0 ||
                clean.IndexOf("S/N", StringComparison.OrdinalIgnoreCase) >= 0 ||
                clean.Contains(":") || clean.Split('.').Length >= 4) return "--";
            return clean;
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
                case "GPU uyanıyor": return State(false, "waking");
                case "GPU algılanmadı": return State(false, "not-detected");
                case "Dahili GPU": return State(false, "integrated");
                case "GPU sensör desteği yok":
                case "Sensör desteklenmiyor": return State(false, "unsupported");
                case "SSD sıcaklığı için Yönetici izni gerekir": return State(false, "admin-required");
                default: return State(false);
            }
        }

        // Only the explicit fields below are exported. Never serialize the full snapshot or logs.
        internal static bool NeedsPawnStatus(SystemSnapshot s, string bus, string pch)
        {
            return (!s.RamTempAvailable && bus == "open-error-2") ||
                ((!s.PchTempAvailable || s.IsBoardTemperature) && pch == "open-error-2");
        }

        internal static string Format(SystemSnapshot s, ReportState info, string windows)
        {
            bool en = UiText.English;
            var b = new StringBuilder(1024);
            Action<string, string> row = (label, value) => b.Append(label.PadRight(23)).Append(value).Append("\r\n");
            b.Append("VITALS PC  v").Append(UpdateChecker.CurrentVersion).Append(" Beta  /  ").Append(en ? "Hardware report" : "Donanım raporu").Append("\r\n");
            row(en ? "Vitals build" : "Vitals derlemesi", BuildId);
            b.Append("\r\n");
            row("Windows", windows);
            row(en ? "Device model" : "Cihaz modeli", Model(info.Model));
            row("CPU", Model(s.Cpu == null ? null : s.Cpu.Name));
            row("GPU", Model(s.Gpu == null ? null : s.Gpu.Name));
            row("RAM", (s.RamTotalGb > 0 ? s.RamTotalGb.ToString("0.#", CultureInfo.InvariantCulture) + " GB" : "--") +
                "  " + (s.RamType ?? "") + (s.RamSpeedMhz > 0 ? " " + s.RamSpeedMhz + " MT/s" : "") +
                "  modules=" + (info.Modules > 0 ? info.Modules.ToString() : "--"));

            b.Append(en ? "\r\n[Sensors]\r\n" : "\r\n[Sensörler]\r\n");
            // Count only measurement rows, excluding device metadata and duplicate RAM details.
            int ok = 0, missing = 0, estimated = 0, sleeping = 0;
            Action<string, string> sensor = (label, value) =>
            {
                row(label, value);
                if (value == "SLEEPING") sleeping++;
                else if (value == "ESTIMATED") estimated++;
                else if (value.StartsWith("OK", StringComparison.Ordinal)) ok++;
                else missing++;
            };
            CpuTempSource cpuSrc = s.CpuTempSource;
            bool cpuOk = s.Cpu != null && s.Cpu.Available;
            sensor(en ? "CPU temperature" : "CPU sıcaklığı", cpuOk && CpuTempSources.IsApproximate(cpuSrc)
                ? State(true, s.Cpu.CurrentC.ToString("0.#", CultureInfo.InvariantCulture) + " °C, approximate") : Temp(s.Cpu));
            if (cpuOk && cpuSrc != CpuTempSource.None)
                row(en ? "CPU temp source" : "CPU sıcaklık kaynağı", CpuTempSources.ReportLabel(cpuSrc));
            sensor(en ? "CPU power" : "CPU gücü", !s.CpuPowerAvailable ? State(false) :
                s.CpuPowerEstimated ? "ESTIMATED" : State(true, s.CpuPowerFromPawnIo ? "PawnIO" : info.CpuSource));
            bool blocked = s.GpuProblemCode != 0;
            bool asleep = !blocked && s.Gpu != null && !s.Gpu.Available && s.Gpu.UnavailableReason == "Uyku modunda";
            string gpu = blocked || info.Sources == ReportGpu.None ? State(false) : info.Sources.ToString();
            if (asleep) gpu += info.PowerState >= 2 && info.PowerState <= 4
                ? " (D" + (info.PowerState - 1) + "/Sleeping)" : " (Sleeping)";
            row(en ? "GPU source" : "GPU kaynağı", gpu);
            bool waking = s.Gpu != null && !s.Gpu.Available && s.Gpu.UnavailableReason == "GPU uyanıyor";
            if (!string.IsNullOrEmpty(info.GpuDiag) && (s.Gpu == null || !s.Gpu.Available) && !asleep && !waking && !blocked)
                row(en ? "GPU init" : "GPU başlatma", info.GpuDiag);
            if (blocked) row(en ? "GPU status" : "GPU durumu", "ERROR (Windows " + s.GpuProblemLabel + ")");
            sensor(en ? "GPU temperature" : "GPU sıcaklığı", blocked ? State(false) : asleep ? "SLEEPING" : Temp(s.Gpu));
            if (asleep)
            {
                int hsBit = 0, vtBit = -1;
                if (s.Gpu != null && !string.IsNullOrEmpty(s.Gpu.Name))
                    NvApiFanReader.ResolveNvidiaThermalChannels(s.Gpu.Name, out hsBit, out vtBit);
                // RTX 50 series (Blackwell: hsBit=-1, vtBit=2) does not expose Hot Spot via NVAPI
                if (hsBit < 0 && vtBit == 2) row("GPU Hot Spot", "N/A");
                else sensor("GPU Hot Spot", "SLEEPING");
            }
            else if (!blocked && s.GpuHotSpotAvailable)
            {
                string hsDetail = string.IsNullOrEmpty(s.GpuHotSpotSource)
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} °C", s.GpuHotSpotC)
                    : string.Format(CultureInfo.InvariantCulture, "{0:0.0} °C, {1}", s.GpuHotSpotC, s.GpuHotSpotSource);
                sensor("GPU Hot Spot", "OK (" + hsDetail + ")");
            }
            else
            {
                row("GPU Hot Spot", "N/A");
            }
            if (!blocked && !asleep && s.GpuVramTempAvailable)
            {
                string vtDetail = string.IsNullOrEmpty(s.GpuVramTempSource)
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} °C", s.GpuVramTempC)
                    : string.Format(CultureInfo.InvariantCulture, "{0:0.0} °C, {1}", s.GpuVramTempC, s.GpuVramTempSource);
                sensor(en ? "GPU VRAM temperature" : "GPU VRAM sıcaklığı", "OK (" + vtDetail + ")");
            }
            sensor(en ? "GPU power" : "GPU gücü", asleep ? "SLEEPING" : State(!blocked && s.GpuPowerAvailable));
            sensor("VRAM", asleep ? "SLEEPING" : State(!blocked && s.VramAvailable, !blocked && s.VramAvailable ?
                SystemSnapshot.MemoryText(s.VramUsedGb, s.VramTotalGb) : null));
            int ramDetected = Math.Max(info.Slots, s.RamDetectedCount);
            int ramValid = s.RamTempAvailable ? (s.RamValidCount > 0 ? s.RamValidCount : ramDetected) : 0;
            int ramExpected = Math.Max(info.Modules, ramDetected);
            bool ramPartial = s.RamTempAvailable && ramExpected > 0 && ramValid < ramExpected;
            bool ramFallbackSource = s.RamTempAvailable && !string.IsNullOrEmpty(info.RamSource) &&
                !string.Equals(info.RamSource, "PawnIO", StringComparison.OrdinalIgnoreCase);
            string ramMeta;
            bool isStickyMr11Err = !string.IsNullOrEmpty(info.SmbusDetail) &&
                info.SmbusDetail.IndexOf("mr11-", StringComparison.OrdinalIgnoreCase) >= 0;
            if (ramFallbackSource)
            {
                string validRatio = ramExpected > 0 ? (ramValid + "/" + ramExpected) : ramValid.ToString();
                ramMeta = info.RamSource + ", valid=" + validRatio + ", smbus=" + (info.Smbus ?? "--") + ", detected=" + info.Slots;
                if (isStickyMr11Err) ramMeta += ", " + info.SmbusDetail;
            }
            else
            {
                string smbusLabel = ramPartial && string.Equals(info.Smbus, "ok", StringComparison.OrdinalIgnoreCase)
                    ? "partial" : (info.Smbus ?? "--");
                string slotsLabel = ramPartial
                    ? (ramValid + "/" + ramExpected + (ramDetected != ramExpected ? " (detected=" + ramDetected + ")" : ""))
                    : info.Slots.ToString();
                ramMeta = (s.RamTempAvailable ? info.RamSource + ", " : "") + "smbus=" + smbusLabel + ", slots=" + slotsLabel;
                if (!string.IsNullOrEmpty(info.SmbusDetail) && (!s.RamTempAvailable || isStickyMr11Err))
                    ramMeta += ", " + info.SmbusDetail;
            }
            sensor(en ? "RAM temperature" : "RAM sıcaklığı", State(s.RamTempAvailable, ramMeta));
            if (s.RamTempAvailable) row(en ? "RAM readings" : "RAM ölçümleri", s.RamDetails ?? s.RamDegrees ?? "--");
            string cpu = s.Cpu == null ? "" : s.Cpu.Name ?? "";
            bool amd = cpu.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cpu.IndexOf("Ryzen", StringComparison.OrdinalIgnoreCase) >= 0;
            bool skipPch = amd && info.Pch == "non-intel" && (!s.PchTempAvailable || s.IsBoardTemperature);
            if (skipPch) row(en ? "PCH temperature" : "PCH sıcaklığı", en ? "N/A (AMD platform)" : "N/A (AMD platformu)");
            else
            {
                bool pchOk = s.PchTempAvailable && !s.IsBoardTemperature;
                string pchTempPrefix = (pchOk && s.PchTempC > 0f)
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0} °C, ", s.PchTempC)
                    : "";
                sensor(en ? "PCH temperature" : "PCH sıcaklığı", State(pchOk,
                    pchTempPrefix + (pchOk ? info.ChipSource + ", " : "") + "pch=" + (info.Pch ?? "--")));
            }
            if (s.IsBoardTemperature && s.PchTempAvailable)
            {
                string mbTempPrefix = s.PchTempC > 0f
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0} °C, ", s.PchTempC)
                    : "";
                sensor(en ? "Motherboard" : "Anakart", State(true, mbTempPrefix + (info.ChipSource ?? "--")));
            }
            bool cpuFanOk = s.CpuFanAvailable && NativeSensorEngine.ValidFanRpm(s.CpuFanRpm);
            sensor("CPU fan", State(cpuFanOk, cpuFanOk ? s.CpuFanRpm + " RPM" : null));
            bool gpuRpmOk = NativeSensorEngine.ValidFanRpm(s.GpuFanRpm);
            bool gpuPctOk = s.GpuFanPercent >= 0 && s.GpuFanPercent <= 100;
            bool gpuFanOk = s.GpuFanAvailable && (gpuRpmOk || gpuPctOk);
            sensor("GPU fan", State(gpuFanOk, !gpuFanOk ? null :
                gpuRpmOk && gpuPctOk
                    ? s.GpuFanRpm + " RPM (" + s.GpuFanPercent + "%)"
                    : gpuRpmOk ? s.GpuFanRpm + " RPM" : s.GpuFanPercent + "%"));
            // Only reader-controlled labels. No exception messages or WMI payloads.
            row(en ? "Fan source" : "Fan kaynağı", "CPU=" + (cpuFanOk ? info.CpuFanSource ?? "--" : "--") +
                "  GPU=" + (gpuFanOk ? info.GpuFanSource ?? "--" : "--"));
            if (info.CpuFanTargetRpm > 0)
                row(en ? "Fan target (Win32_Fan)" : "Fan hedefi (Win32_Fan)", info.CpuFanTargetRpm + (en ? " RPM, not a measurement" : " RPM, ölçüm değil"));
            if (info.LenovoStatus != null) row("Lenovo WMI", info.LenovoStatus);
            if (info.MsiStatus != null) row("MSI EC", info.MsiStatus);
            if (!string.IsNullOrEmpty(info.SuperIoChip)) row("Super I/O", info.SuperIoChip);
            if (s.Drives != null)
                for (int i = 0; i < s.Drives.Count; i++)
                {
                    sensor((en ? "Disk temperature " : "Disk sıcaklığı ") + (i + 1), Temp(s.Drives[i]));
                    if (s.Drives[i] == null) continue;
                    DiskHealth health = s.Drives[i].Health;
                    if (health.Available)
                    {
                        string srcSuffix;
                        switch (health.Source)
                        {
                            case DiskHealthSource.NvmeSmart:
                                srcSuffix = "  ·  NVMe SMART  " + health.WarningText(en) + " (0x" + health.Warning.ToString("X2") + ")";
                                break;
                            case DiskHealthSource.WindowsWmi:
                                srcSuffix = "  ·  Windows WMI";
                                break;
                            case DiskHealthSource.SataSmart177:
                                srcSuffix = "  ·  SATA SMART 177";
                                break;
                            case DiskHealthSource.SataSmart231:
                                srcSuffix = "  ·  SATA SMART 231";
                                break;
                            case DiskHealthSource.SataSmart233:
                                srcSuffix = "  ·  SATA SMART 233";
                                break;
                            default:
                                srcSuffix = "  ·  SATA SMART 202";
                                break;
                        }
                        row((en ? "Disk endurance " : "Disk ömrü ") + (i + 1), health.LifeText(en) + srcSuffix);
                    }
                }

            b.Append(en ? "\r\n[Access and drivers]\r\n" : "\r\n[Erişim ve sürücüler]\r\n");
            row(en ? "Administrator" : "Yönetici", s.IsAdmin ? "YES" : "NO");
            string pawnLabel = s.PawnIoActive ? "ACTIVE" : s.PawnIoInstalled ? "INSTALLED / INACTIVE" : "NOT DETECTED";
            if (!s.PawnIoActive && !string.IsNullOrEmpty(info.RaplStatus) && info.RaplStatus != "ok")
                pawnLabel += " (" + info.RaplStatus + ")";
            row("PawnIO / RAPL", pawnLabel);
            if (!NeedsPawnStatus(s, info.Smbus, info.Pch)) info.Service = new PawnService();
            if (info.Service.State != null)
                row(en ? "PawnIO service" : "PawnIO servisi", info.Service.State +
                    (info.Service.Start == null ? "" : " / " + info.Service.Start));
            row("ASUS ACPI", info.Asus ? "AVAILABLE" : "UNAVAILABLE");
            row("ETW FPS", s.FpsTrackingActive ? "ACTIVE" : s.FpsRequiresAdmin ? "ADMIN REQUIRED" : "INACTIVE");
            if (s.FpsTrackingActive && !string.IsNullOrEmpty(s.EtwFilterStatus))
                row(en ? "ETW Filters" : "ETW Filtreleri", s.EtwFilterStatus);
            if (s.FpsTrackingActive && !string.IsNullOrEmpty(s.EtwLossStatus))
            {
                row(en ? "ETW loss" : "ETW kaybı", s.EtwLossStatus);
                row("", en ? "late: old or equal timestamps in the active stream, not lost game frames"
                    : "late: etkin akıştaki eski veya eşit zaman damgaları, oyun karesi kaybı değildir");
            }
            if (!string.IsNullOrEmpty(s.LastFpsGap))
                row(en ? "Last FPS gap" : "Son FPS kesintisi", s.LastFpsGap);
            b.Append(en ? "\r\n[System diagnostics]\r\n" : "\r\n[Sistem tanılaması]\r\n");
            b.AppendFormat(CultureInfo.InvariantCulture, en
                ? "Measured {0}  |  Unavailable {1}  |  Estimated {2}  |  Sleeping {3}\r\n"
                : "Okunan {0}  |  Okunamayan {1}  |  Tahmini {2}  |  Uykuda {3}\r\n",
                ok, missing, estimated, sleeping);
            AppendDiagnostics(b, s, info, asleep, en, skipPch);
            return b.ToString();
        }

        private static string ThermalHint(string code, bool en)
        {
            switch (code)
            {
                case "no-readable-dimm":
                    return en ? "No RAM temperature sensor could be read. The modules may lack a sensor or access may be restricted. Check the module specifications."
                        : "Okunabilir RAM sıcaklık sensörü bulunamadı. Modüllerde sensör olmayabilir veya erişim kısıtlı olabilir. RAM modelinin teknik özelliklerini kontrol et.";
                case "bus-busy":
                    return en ? "The SMBus was busy. Wait briefly and reopen the report."
                        : "SMBus meşguldü. Biraz bekleyip raporu yeniden aç.";
                case "invalid-sample":
                    return en ? "The PCH reading was invalid. Reopen the report after a few seconds."
                        : "PCH sensöründen geçerli ölçüm alınamadı. Birkaç saniye sonra raporu yeniden aç.";
                case "read-failed":
                    return en ? "Repeated sensor reads failed. Wait for the next scan and reopen the report."
                        : "Sensör art arda okunamadı. Sonraki taramadan sonra raporu yeniden aç.";
                case "unknown-vendor":
                case "non-intel":
                    return en ? "The direct reader does not support this platform."
                        : "Doğrudan okuma yöntemi bu platformu desteklemiyor.";
                case "missing-module":
                    return en ? "A PawnIO reader module is missing. Check the Vitals package."
                        : "PawnIO okuma modülü bulunamadı. Vitals paketini kontrol et.";
                case "resume":
                case "attached":
                case "detected":
                    return en ? "Waiting for a reading. Reopen the report shortly."
                        : "Ölçüm bekleniyor. Biraz sonra raporu yeniden aç.";
            }
            if (code != null && code.StartsWith("module-error-", StringComparison.Ordinal))
                return en ? "PawnIO could not load the reader module. Check the driver and module versions."
                    : "PawnIO okuma modülünü yükleyemedi. Sürücü ve modül sürümlerini kontrol et.";
            if (code != null && code.StartsWith("open-error-", StringComparison.Ordinal))
                return en ? "Could not open PawnIO. Check the driver status and error code above."
                    : "PawnIO açılamadı. Yukarıdaki sürücü durumunu ve hata kodunu kontrol et.";
            return en ? "No reading yet. The cause is unknown." : "Ölçüm alınamadı. Nedeni henüz bilinmiyor.";
        }

        private static bool Denied(string code)
        {
            return code == "open-error-5" || code == "module-error-5";
        }

        // Reuse this report's snapshot. Never parse logs or issue probes from the preview.
        private static string GpuProblemHint(uint code, bool en)
        {
            switch (code)
            {
                case 10: return en ? "Windows could not start the GPU." : "Windows ekran kartını başlatamadı.";
                case 22: return en ? "The GPU is disabled in Windows." : "Ekran kartı Windows’ta devre dışı.";
                case 28: return en ? "The GPU driver is not installed." : "Ekran kartı sürücüsü yüklü değil.";
                case 31: return en ? "Windows could not load the GPU driver." : "Windows ekran kartı sürücüsünü yükleyemedi.";
                case 43: return en ? "Windows stopped the GPU after a reported problem."
                    : "Windows, bildirilen bir sorun nedeniyle ekran kartını durdurdu.";
                default: return en ? "Windows reported a GPU problem." : "Windows ekran kartında bir sorun bildirdi.";
            }
        }

        internal static bool IsEligibleMr11WakeupDetail(string detail)
        {
            if (string.IsNullOrEmpty(detail) || detail.IndexOf("mr11-", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            byte mr0, mr1, mr11;
            return TryParseHexTag(detail, "mr0=0x", out mr0) &&
                TryParseHexTag(detail, "mr1=0x", out mr1) &&
                TryParseHexTag(detail, "mr11=0x", out mr11) &&
                PawnIoRamTemp.ShouldTrySpd5118Page0Reset(true, mr0, mr1, mr11);
        }

        private static bool TryParseHexTag(string s, string tag, out byte value)
        {
            value = 0;
            int idx = s.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;
            int start = idx + tag.Length;
            if (start + 2 > s.Length) return false;
            if (start + 2 < s.Length && char.IsLetterOrDigit(s[start + 2])) return false;
            return byte.TryParse(s.Substring(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        private static void AppendDiagnostics(StringBuilder b, SystemSnapshot s, ReportState info, bool asleep, bool en, bool skipPch)
        {
            Action<string, string> note = (label, message) =>
                b.Append("\r\n").Append(label).Append(" — ").Append(message).Append("\r\n");
            bool ramMissing = !s.RamTempAvailable;
            bool chipMissing = !skipPch && (!s.PchTempAvailable || s.IsBoardTemperature);
            bool serviceNote = info.Service.State != null;
            if (serviceNote) note("PawnIO", info.Service.Hint(en));
            bool ramDenied = ramMissing && Denied(info.Smbus);
            bool chipDenied = chipMissing && Denied(info.Pch);
            if (ramDenied || chipDenied)
                note(ramDenied && chipDenied ? "RAM / PCH" : ramDenied ? "RAM" : "PCH",
                    s.IsAdmin ? (en ? "Access denied even as administrator. Check PawnIO status."
                        : "Yönetici yetkisine rağmen erişim reddedildi. PawnIO durumunu kontrol et.")
                    : (en ? "Access denied. Try running Vitals as administrator."
                        : "Erişim reddedildi. Vitals’ı yönetici olarak çalıştırmayı dene."));
            bool mr11PageNonZero = ramMissing &&
                string.Equals(s.RamType, "DDR5", StringComparison.OrdinalIgnoreCase) &&
                IsEligibleMr11WakeupDetail(info.SmbusDetail);
            if (ramMissing && !ramDenied && !(serviceNote && info.Smbus == "open-error-2"))
                note("RAM", mr11PageNonZero ?
                    (en ? "DDR5 module appears to be on a non-zero page. You can use \"Try enabling RAM temperature sensor\" in App Settings."
                        : "DDR5 modülü sayfa 0 dışında görünüyor. Uygulama Ayarları içindeki \"RAM sıcaklık sensörünü etkinleştirmeyi dene\" seçeneğini kullanabilirsin.")
                    : ThermalHint(info.Smbus, en));
            int diagRamDetected = Math.Max(info.Slots, s.RamDetectedCount);
            int diagRamValid = s.RamTempAvailable ? (s.RamValidCount > 0 ? s.RamValidCount : diagRamDetected) : 0;
            int diagRamExpected = Math.Max(info.Modules, diagRamDetected);
            bool ramPartial = s.RamTempAvailable && diagRamExpected > 0 && diagRamValid < diagRamExpected;
            if (!ramMissing && (ramPartial || (s.MultipleRamTemps && s.RamDetails != null && s.RamDetails.Contains("--"))))
                note("RAM", en ? "Only some module temperatures are available. Reopen the report after the next scan."
                    : "Bazı RAM modüllerinin sıcaklığı okunamadı. Sonraki taramadan sonra raporu yeniden aç.");
            if (chipMissing && !chipDenied && !(serviceNote && info.Pch == "open-error-2"))
                note("PCH", info.Pch == "module-error-433" ?
                    (en ? "Windows could not find the device requested by the PCH module. Sensor support or firmware access may be limited."
                        : "Windows, PCH modülünün istediği aygıtı bulamadı. Sensör desteği veya donanım yazılımı erişimi sınırlı olabilir.")
                    : info.Pch == "module-error-50" ?
                    (en ? "This chipset or BIOS does not expose a supported Intel PCH thermal sensor."
                        : "Bu yonga seti veya BIOS desteklenen bir Intel PCH sıcaklık sensörü sunmuyor.")
                    : ThermalHint(info.Pch, en));
            if (!skipPch && s.PchTempAvailable && s.IsBoardTemperature)
                note(en ? "Motherboard" : "Anakart", en ? "The displayed value is the motherboard temperature. PCH temperature is unavailable."
                    : "Gösterilen değer anakart sıcaklığıdır. PCH sıcaklığı okunamadı.");

            if (s.CpuPowerAvailable && s.CpuPowerEstimated)
                note(en ? "CPU power" : "CPU gücü", en ? "Vitals estimated power because a direct reading was unavailable."
                    : "Doğrudan ölçüm alınamadığı için Vitals güç tüketimini tahmin etti.");
            else if (!s.CpuPowerAvailable)
                note(en ? "CPU power" : "CPU gücü", en ? "No power reading yet. Check the RAPL status above."
                    : "Henüz güç verisi yok. Yukarıdaki RAPL durumunu kontrol et.");
            if (!serviceNote && !s.PawnIoInstalled && !s.PawnIoActive &&
                (s.CpuPowerEstimated || ramMissing || chipMissing) && !ramDenied && !chipDenied)
                note("PawnIO", en ? "The driver was not detected. Some direct readings may be unavailable."
                    : "Sürücü algılanmadı. Bazı sensörlere doğrudan erişilemeyebilir.");
            if (s.GpuProblemCode != 0)
                note("GPU", GpuProblemHint(s.GpuProblemCode, en) + (en ?
                    " Check Device Manager. Restart Vitals after changes." :
                    " Aygıt Yöneticisi’ni kontrol et. Değişiklikten sonra Vitals’ı yeniden başlat."));
            else if (asleep)
                note("GPU", en ? "The GPU is asleep. Readings resume when it wakes. No action needed."
                    : "Ekran kartı uykuda. Uyandığında ölçümler devam eder. İşlem yapmana gerek yok.");
            else if (s.Gpu != null && !s.Gpu.Available && s.Gpu.UnavailableReason == "GPU uyanıyor")
                note("GPU", en ? "The GPU is waking. Readings resume in a few seconds. No action needed."
                    : "Ekran kartı uyanıyor. Ölçümler birkaç saniye içinde başlar. İşlem yapmana gerek yok.");
            else if (s.Gpu == null || !s.Gpu.Available)
                note("GPU", s.Gpu != null && s.Gpu.UnavailableReason == "GPU yeniden bağlanıyor"
                    ? (en ? "Reconnecting. Reopen the report shortly." : "Bağlantı yenileniyor. Biraz sonra raporu yeniden aç.")
                    : (en ? "No GPU temperature reading. Check sensor support for this GPU."
                        : "GPU sıcaklığı okunamadı. Kartın sensör desteğini kontrol et."));
            else if (!s.GpuPowerAvailable || !s.VramAvailable)
                note(!s.GpuPowerAvailable && !s.VramAvailable ? "GPU / VRAM" :
                    !s.GpuPowerAvailable ? (en ? "GPU power" : "GPU gücü") : "VRAM",
                    en ? "The GPU is reporting temperature but some other readings are missing. Check driver support."
                        : "GPU sıcaklığı okunuyor ancak bazı veriler eksik. Sürücü desteğini kontrol et.");
            if (s.Cpu == null || !s.Cpu.Available)
                note("CPU", en ? "No CPU temperature reading. Check driver access."
                    : "CPU sıcaklığı okunamadı. Sürücü erişimini kontrol et.");
            if (!s.CpuFanAvailable || !s.GpuFanAvailable)
                note(en ? "Fans" : "Fanlar", en ? "Missing speed data does not mean a fan has stopped."
                    : "Devir bilgisi alınamaması fanın durduğu anlamına gelmez.");
            if (!s.FpsTrackingActive && s.FpsRequiresAdmin && !s.IsAdmin)
                note("ETW FPS", en ? "FPS tracking requires administrator access." : "FPS takibi için yönetici izni gerekiyor.");
            if (s.Drives != null)
                for (int i = 0; i < s.Drives.Count; i++)
                {
                    var d = s.Drives[i];
                    if (d == null || d.Available) continue;
                    bool needsAdmin = !s.IsAdmin && d.UnavailableReason == "SSD sıcaklığı için Yönetici izni gerekir";
                    note("Disk " + (i + 1), needsAdmin ?
                        (en ? "Try running Vitals as administrator for disk temperature." : "Disk sıcaklığı için Vitals’ı yönetici olarak çalıştırmayı dene.") :
                        (en ? "Disk temperature unavailable. Check sensor support." : "Disk sıcaklığı okunamadı. Sensör desteğini kontrol et."));
                }
        }


        internal static void Save(string path, string report)
        {
            if (!string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("TXT");
            File.WriteAllText(path, report, new UTF8Encoding(true));
        }

        internal static string BuildIssueUrl(string report, bool en)
        {
            string model = null;
            if (!string.IsNullOrEmpty(report))
            {
                foreach (string line in report.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                {
                    if (line.StartsWith("Device model", StringComparison.Ordinal) ||
                        line.StartsWith("Cihaz modeli", StringComparison.Ordinal))
                    {
                        string val = line.Length > 23 ? line.Substring(23).Trim() : "";
                        if (!string.IsNullOrEmpty(val) && val != "--") model = val;
                        break;
                    }
                }
            }

            string title = (en ? "Sensor / hardware report" : "Donanım / sensör bildirimi") +
                (string.IsNullOrEmpty(model) ? "" : ": " + model);
            string safeReport = report ?? "";
            if (safeReport.Length > 3200) safeReport = safeReport.Substring(0, 3200) + "\r\n...";
            string body = (en
                ? "### What happened?\n(Describe the issue briefly here)\n\n### Hardware report\n```text\n"
                : "### Ne oldu?\n(Sorunu kısaca buraya yaz)\n\n### Donanım raporu\n```text\n") +
                safeReport.TrimEnd() + "\n```\n";

            return "https://github.com/ibrahim4505/Vitals/issues/new?title=" +
                Uri.EscapeDataString(title) + "&body=" + Uri.EscapeDataString(body);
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
            var issue = ActionButton(en ? "Report on GitHub" : "GitHub’da sorun bildir", theme, false);
            var save = ActionButton(en ? "Save as TXT" : "TXT olarak kaydet", theme, false);
            var copy = ActionButton(en ? "Copy report" : "Raporu kopyala", theme, true);
            issue.Click += OpenIssue;
            save.Click += SaveReport;
            copy.Click += CopyReport;
            buttons.Controls.AddRange(new Control[] {close, issue, save, copy});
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

        private void OpenIssue(object sender, EventArgs args)
        {
            string msg = en
                ? "Your anonymized hardware report will open in your browser as a public GitHub issue draft.\n\nNo username, PC name, IP/MAC address, or serial number is included, and you can review or edit everything before submitting.\n\nOpen GitHub in your browser?"
                : "Anonim donanım raporun tarayıcında herkese açık bir GitHub sorun taslağı olarak açılacak.\n\nKullanıcı adı, bilgisayar adı, IP/MAC veya seri numarası içermez; göndermeden önce her satırı inceleyip düzenleyebilirsin.\n\nTarayıcıda GitHub açılsın mı?";
            string title = en ? "Report on GitHub" : "GitHub’da sorun bildir";
            if (MessageBox.Show(this, msg, title, MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes)
            {
                status.Text = en ? "Cancelled." : "İptal edildi.";
                return;
            }
            try
            {
                string url = HardwareReport.BuildIssueUrl(report, en);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
                status.Text = en ? "Opened GitHub issue page." : "GitHub sorun bildirimi açıldı.";
            }
            catch
            {
                status.Text = en ? "Could not open browser. Copy the report instead." : "Tarayıcı açılamadı. Raporu kopyalayabilirsin.";
            }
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
