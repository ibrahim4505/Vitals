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
        public string Model, CpuName, RamType, Pch, Bus, FanSource;
        public ReportGpu GpuSource = ReportGpu.NVML;
        public bool AsusAvailable;
        public int Modules = 2, Speed;
        public float RamGb;
        public ulong VramGb = 6, UsedTenths = 5;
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
            Cpu = new SensorMetric("cpu", "CPU", p.CpuName ?? "CPU"),
            Gpu = new SensorMetric("gpu", "GPU", "GPU"),
            IsAdmin = true, CpuPowerAvailable = true, CpuPowerFromPawnIo = true,
            PawnIoInstalled = true, PawnIoActive = true, RamType = p.RamType,
            RamTotalGb = p.RamGb, RamSpeedMhz = p.Speed,
            Drives = new List<SensorMetric>()
        };
        s.Cpu.UpdateTemp(p.Cpu, "private");
        if (p.Gpu < 0) s.Gpu.SetUnavailable("Uyku modunda");
        else
        {
            s.Gpu.UpdateTemp(p.Gpu, "private");
            s.GpuPowerAvailable = true;
            // Reconstruct representative bytes from display precision, not raw NVML samples.
            ulong total = p.VramGb << 30, used = (p.UsedTenths << 30) / 10;
            s.SetNvmlVram(total, used, total - used);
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
            Model = p.Model, Asus = p.AsusAvailable, Modules = p.Modules, Slots = p.Dimms.Length, RamSource = "PawnIO",
            ChipSource = "PawnIO", Pch = p.Pch, Smbus = p.Bus,
            Sources = p.GpuSource, PowerState = p.Gpu < 0 ? 4 : 1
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
        if ((p.GpuSource & ReportGpu.ADL2) != 0)
            check(Row(report, en ? "GPU source" : "GPU kaynağı").Contains("ADL2"), "AMD ADL2 source");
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
        else if (p.Dimms.Length == 1)
        {
            check(details == "RAM 1  " + p.Dimms[0] + "°C" && !s.MultipleRamTemps, "one DIMM");
            check(!NativeSensorEngine.NeedsRamFallback(info.Modules, ram), "no missing second DIMM");
            check(Row(report, en ? "RAM temperature" : "RAM sıcaklığı") ==
                "OK (PawnIO, smbus=ok, slots=1)", "single slot status");
        }
        else if (p.Dimms.Length == 2)
            check(details == "RAM 1  " + p.Dimms[0] + "°C   ·   RAM 2  " + p.Dimms[1] + "°C", "slot order");
        if (p.Gpu < 0)
            check(Row(report, "VRAM") == "SLEEPING" && report.Contains("NVML (D3/Sleeping)"), "D3");
        if (p.Model == "ASUS TUF Gaming F16 FX608JH")
        {
            check(Row(report, "RAM") == "15.6 GB  DDR5 4800 MT/s  modules=1", "F16 memory");
            check(Row(report, "VRAM") == (en ? "OK (1.7 / 8.0 GB)" : "OK (1,7 / 8,0 GB)"), "F16 VRAM");
            check(Row(report, en ? "PCH temperature" : "PCH sıcaklığı") == "OK (PawnIO, pch=ok)", "F16 PCH");
            check(Row(report, "CPU fan") == "OK (2700 RPM)" && Row(report, "GPU fan") == "OK (2900 RPM)", "F16 fans");
            check(Row(report, "ASUS ACPI") == "AVAILABLE" &&
                Row(report, en ? "Fan source" : "Fan kaynağı") == "CPU=--  GPU=--", "do not infer fan source");
        }
        if (p.FanSource == "ASUS ACPI")
        {
            check(Row(report, "CPU fan") == "OK (" + p.CpuFan + " RPM)" && Row(report, "GPU fan") == "OK (" + p.GpuFan + " RPM)", "dual fans");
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
        else if (p.Pch == "non-intel")
            check(Row(report, en ? "PCH temperature" : "PCH sıcaklığı") ==
                (en ? "N/A (AMD platform)" : "N/A (AMD platformu)") && !report.Contains("PCH — ") &&
                !report.Contains("UNAVAILABLE"), "AMD PCH excluded");
        else check(report.Contains("pch=" + p.Pch), "chipset status");
        if (p.CpuFan == 1)
            check(UniversalFanReader.LenovoRpm(p.CpuFan) == -1 && !report.Contains("(1 RPM)"), "false RPM");
        check(report.Contains(totals + "\r\n"), "sensor counts expected " + totals);
    }
}
