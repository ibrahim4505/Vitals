using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using TempPulse;

// Test-only. Replay anonymized measurements through the application validators and report.
internal static partial class HardwareReplay
{
    private sealed class Profile
    {
        public string Model, RamType, Pch, Bus, FanSource;
        public int Cpu, Gpu, CpuFan, GpuFan;
        public int[] Dimms, Disks;
        public int Measured, Missing, Sleeping;
    }

    internal static void Run(Action<bool, string> check)
    {
        bool english = UiText.English;
        CultureInfo culture = Thread.CurrentThread.CurrentCulture;
        try
        {
            foreach (string locale in new[] { "tr-TR", "en-US" })
            {
                Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo(locale);
                UiText.English = locale == "en-US";
                foreach (Profile p in Reports())
                {
                    string id = "report / " + p.Model + " / " + locale;
                    Replay(p, (ok, msg) => check(ok, id + " / " + msg));
                    Console.WriteLine("PASS " + id);
                }
                Synthetic(check);
                Console.WriteLine("PASS synthetic / " + locale);
            }
        }
        finally
        {
            UiText.English = english;
            Thread.CurrentThread.CurrentCulture = culture;
        }
    }

    // Require an exact value on one unique row, not just a substring anywhere in the report.
    private static string Row(string report, string label)
    {
        string value = null;
        foreach (string line in report.Split(new[] { "\r\n" }, StringSplitOptions.None))
        {
            if (!line.StartsWith(label.PadRight(23), StringComparison.Ordinal)) continue;
            if (value != null) throw new Exception("Duplicate report row " + label);
            value = line.Substring(23);
        }
        return value;
    }

    private static void Replay(Profile p, Action<bool, string> check)
    {
        bool en = UiText.English;
        var s = new SystemSnapshot {
            Cpu = new SensorMetric("cpu", "CPU", "CPU"),
            Gpu = new SensorMetric("gpu", "GPU", "GPU"),
            IsAdmin = true, CpuPowerAvailable = true, CpuPowerFromPawnIo = true,
            PawnIoInstalled = true, PawnIoActive = true, RamType = p.RamType,
            Drives = new List<SensorMetric>()
        };
        s.Cpu.UpdateTemp(p.Cpu, "private");
        if (p.Gpu < 0) s.Gpu.SetUnavailable("Uyku modunda");
        else
        {
            s.Gpu.UpdateTemp(p.Gpu, "private");
            s.GpuPowerAvailable = true;
            // Synthetic capacity sample for the measured VRAM channel.
            s.SetNvmlVram(6UL << 30, 1UL << 29, 11UL << 29);
        }
        var ram = new RamSamples();
        int hottest = -1;
        for (int i = 0; i < p.Dimms.Length; i++)
        {
            ram.Add(i, p.Dimms[i]);
            hottest = Math.Max(hottest, p.Dimms[i]);
        }
        s.UpdateRamTemps(hottest, ram);
        s.PchTempAvailable = p.Pch == "ok";
        s.CpuFanRpm = p.CpuFan;
        s.GpuFanRpm = p.GpuFan;
        s.CpuFanAvailable = NativeSensorEngine.ValidFanRpm(p.CpuFan);
        s.GpuFanAvailable = NativeSensorEngine.ValidFanRpm(p.GpuFan);
        foreach (int temp in p.Disks)
        {
            var disk = new SensorMetric("disk", "SSD", "private");
            disk.UpdateTemp(temp, "private");
            s.Drives.Add(disk);
        }
        var info = new ReportState {
            Model = p.Model, Modules = 2, Slots = p.Dimms.Length, RamSource = "PawnIO",
            ChipSource = "PawnIO", Pch = p.Pch, Smbus = p.Bus,
            Sources = ReportGpu.NVML, PowerState = p.Gpu < 0 ? 4 : 1
        };
        if (p.FanSource != null)
        {
            info.Asus = p.FanSource == "ASUS ACPI";
            info.CpuFanSource = info.GpuFanSource = p.FanSource;
        }
        string report = HardwareReport.Format(s, info, "--");
        check(Row(report, en ? "Device model" : "Cihaz modeli") == p.Model, "model");
        check(Row(report, en ? "CPU temperature" : "CPU sıcaklığı") == "OK (" + p.Cpu + " °C)", "CPU");
        check(Row(report, en ? "GPU temperature" : "GPU sıcaklığı") ==
            (p.Gpu < 0 ? "SLEEPING" : "OK (" + p.Gpu + " °C)"), "GPU");
        check(!report.Contains("private"), "no private fields");
        string totals = string.Format(en ?
            "Measured {0}  |  Unavailable {1}  |  Estimated 0  |  Sleeping {2}" :
            "Okunan {0}  |  Okunamayan {1}  |  Tahmini 0  |  Uykuda {2}", p.Measured, p.Missing, p.Sleeping);
        for (int i = 0; i < p.Disks.Length; i++)
            check(Row(report, (en ? "Disk temperature " : "Disk sıcaklığı ") + (i + 1)) ==
                "OK (" + p.Disks[i] + " °C)", "disk " + (i + 1));
        string details = Row(report, en ? "RAM readings" : "RAM ölçümleri");
        if (p.Dimms.Length == 0)
            check(details == null && report.Contains("smbus=" + p.Bus + ", slots=0"), "no readable DIMM");
        else if (p.Dimms.Length == 2)
            check(details == "RAM 1  " + p.Dimms[0] + "°C   ·   RAM 2  " + p.Dimms[1] + "°C", "slot order");
        if (p.Gpu < 0)
            check(Row(report, "VRAM") == "SLEEPING" && report.Contains("NVML (D3/Sleeping)"), "D3");
        if (p.FanSource == "ASUS ACPI")
        {
            check(Row(report, "CPU fan") == "OK (3200 RPM)" && Row(report, "GPU fan") == "OK (3100 RPM)", "dual fans");
            check(Row(report, en ? "Fan source" : "Fan kaynağı") == "CPU=ASUS ACPI  GPU=ASUS ACPI", "ACPI");
            check(!report.Contains("MSI EC") && !report.Contains("Lenovo WMI"), "no unrelated readers");
        }
        if (p.CpuFan < 0 || p.CpuFan == 1)
            check(Row(report, "CPU fan") == "UNAVAILABLE", "no invented CPU RPM");
        if (p.GpuFan < 0)
            check(Row(report, "GPU fan") == "UNAVAILABLE" && report.Contains(en ?
                "does not mean a fan has stopped" : "fanın durduğu anlamına gelmez"), "missing GPU fan");
        if (p.Pch == "module-error-433")
            check(report.Contains("pch=module-error-433") && report.Contains(en ?
                "device requested by the PCH module" : "istediği aygıtı bulamadı"), "433 reason");
        else check(report.Contains("pch=" + p.Pch), "chipset status");
        if (p.CpuFan == 1)
            check(UniversalFanReader.LenovoRpm(p.CpuFan) == -1 && !report.Contains("(1 RPM)"), "false RPM");
        check(report.Contains(totals + "\r\n"), "sensor counts expected " + totals);
    }
}
