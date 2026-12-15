using System;
using System.Diagnostics;
using TempPulse;
using Ec = TempPulse.PawnIoLaptopEcFan;
using Fan = TempPulse.UniversalFanReader;
using State = TempPulse.NativeSensorEngine.GpuState;

internal static partial class HardwareReplay
{
    // Selected reported channel values, not full captures. Negative means no reading.
    private static Profile[] Reports()
    {
        return new[] {
            new Profile { Model = "ASUS TUF Gaming A15 FA507NU", CpuName = "AMD Ryzen 7 7735HS with Radeon Graphics",
                Cpu = 48, Gpu = 38, CpuFan = 0, GpuFan = 0, FanSource = "ASUS ACPI", AsusAvailable = true,
                RamType = "DDR5", Modules = 1, RamGb = 7.2f, Speed = 4800, Dimms = new[] { 38 },
                UsedTenths = 11, Bus = "ok", Pch = "non-intel", Disks = new[] { 39 }, Measured = 9 },
            new Profile { Model = "ASUS TUF Gaming A15 FA506NC", CpuName = "AMD Ryzen 5 7535HS with Radeon Graphics",
                Cpu = 63, Gpu = -1, CpuFan = 0, GpuFan = 0, FanSource = "ASUS ACPI", AsusAvailable = true,
                RamType = "DDR5", Modules = 2, RamGb = 15.3f, Speed = 4800, Dimms = new[] { 49, 44 },
                VramGb = 4, UsedTenths = 0, Bus = "ok", Pch = "non-intel", Disks = new[] { 38, 36 },
                Measured = 7, Missing = 0, Sleeping = 4 },
            new Profile { Model = "ASUS TUF Gaming A16 FA617NSR", CpuName = "AMD Ryzen 7 7435HS",
                GpuSource = ReportGpu.ADL2 | ReportGpu.Counters,
                Cpu = 65, Gpu = 52, CpuFan = 2900, GpuFan = 2400, FanSource = "ASUS ACPI", AsusAvailable = true,
                RamType = "DDR5", Modules = 1, RamGb = 15.7f, Speed = 4800, Dimms = new[] { 49 },
                VramGb = 8, UsedTenths = 26, Bus = "ok", Pch = "non-intel", Disks = new[] { 55 }, Measured = 9 },
            // Combined ASUS admin report and PR17 fan measurements.
            new Profile { Model = "ASUS TUF Gaming F15 FX506HM", Cpu = 34, Gpu = -1,
                CpuFan = 3200, GpuFan = 3100, FanSource = "ASUS ACPI", RamType = "DDR4", Dimms = new int[0],
                Bus = "no-readable-dimm", Pch = "ok", Disks = new[] { 25, 39 },
                Measured = 7, Missing = 1, Sleeping = 4 },
            // ACPI was available, but the report did not identify the active fan source.
            new Profile { Model = "ASUS TUF Gaming F16 FX608JH", Cpu = 49, Gpu = 39,
                CpuFan = 2700, GpuFan = 2900, AsusAvailable = true,
                RamType = "DDR5", Modules = 1, RamGb = 15.6f, Speed = 4800, Dimms = new[] { 33 },
                VramGb = 8, UsedTenths = 17, Bus = "ok", Pch = "ok", Disks = new[] { 32, 37 },
                Measured = 11 },
            new Profile { Model = "MSI Cyborg 15 A13VE", Cpu = 40, Gpu = 38,
                CpuFan = -1, GpuFan = -1, RamType = "DDR5", Dimms = new[] { 35, 34 },
                Bus = "ok", Pch = "ok", Disks = new[] { 33 },
                Measured = 8, Missing = 2 },
            // Report summary. Reject the historic 1 RPM instead of counting it as measured.
            new Profile { Model = "Lenovo 83GS", Cpu = 62, Gpu = 51,
                CpuFan = 1, GpuFan = -1, RamType = "DDR5", Dimms = new[] { 59, 63 },
                Bus = "ok", Pch = "module-error-433", Disks = new[] { 50, 42 },
                Measured = 8, Missing = 3 }
        };
    }

    // Katana GF76 report + Device Manager observation. The load/VRAM below are deliberately
    // conflicting synthetic data and must not be displayed under the disabled RTX.
    private static void Katana(Action<bool, string> expect, bool en)
    {
        const string rtx = "NVIDIA GeForce RTX 3050 Laptop GPU";
        const string intel = "Intel UHD Graphics";
        var best = new NativeSensorEngine.GpuCandidate();
        best.Consider(intel, 0, 0);
        best.Consider(rtx, 4UL << 30, 43);
        best.Consider(intel, 0, 0);
        expect(best.Name == rtx && best.Problem == 43, "selected RTX owns Code 43");
        var healthy = new NativeSensorEngine.GpuCandidate();
        healthy.Consider(intel, 0, 22);
        healthy.Consider(rtx, 4UL << 30, 0);
        expect(healthy.Name == rtx && healthy.Problem == 0, "no inherited iGPU error");

        var s = new SystemSnapshot {
            Gpu = new SensorMetric("gpu", "GPU", rtx), GpuProblemCode = best.Problem,
            GpuLoadAvailable = true, GpuLoadPercent = 5, GpuPowerAvailable = true,
            CpuFanAvailable = true, CpuFanRpm = 6760, GpuFanAvailable = true, GpuFanRpm = 6000
        };
        s.SetCounterVram(0, 4, false);
        s.Gpu.SetUnavailable("Uyku modunda");
        var info = new ReportState {
            Model = "MSI Katana GF76 12UC", PowerState = 4, Sources = ReportGpu.Counters,
            CpuFanSource = "MSI EC", GpuFanSource = "MSI EC", MsiStatus = "17L4EMS1.112  CPU=ok GPU=ok"
        };
        string report = HardwareReport.Format(s, info, "--");
        expect(!report.Contains("Counters") && !report.Contains("SLEEPING") &&
            Row(report, "VRAM") == "UNAVAILABLE", "Code 43 overrides counters and sleep");
        expect(Row(report, en ? "GPU temperature" : "GPU sıcaklığı") == "UNAVAILABLE" &&
            Row(report, en ? "GPU power" : "GPU gücü") == "UNAVAILABLE", "no other GPU telemetry");
        expect(Row(report, "GPU fan") == "OK (6000 RPM)" && report.Contains(info.MsiStatus), "EC independent of Windows GPU status");
        expect(!report.Contains(en ? "Check sensor support" : "sensör desteğini kontrol et"), "no generic sensor hint");
        uint[] codes = { 10, 22, 28, 31, 43, 99 };
        string[] hints = en ? new[] { "could not start", "disabled", "not installed", "could not load", "stopped the GPU", "reported a GPU problem" }
                            : new[] { "başlatamadı", "devre dışı", "yüklü değil", "yükleyemedi", "kartını durdurdu", "kartında bir sorun" };
        for (int i = 0; i < codes.Length; i++)
        {
            s.GpuProblemCode = codes[i];
            report = HardwareReport.Format(s, info, "--");
            expect(Row(report, en ? "GPU status" : "GPU durumu") ==
                (en ? "ERROR (Windows Code " : "ERROR (Windows Kod ") + codes[i] + ")" &&
                report.Contains(hints[i]), "Windows GPU code " + codes[i]);
        }
        s.GpuProblemCode = 0;
        s.Gpu.UpdateTemp(42, "");
        report = HardwareReport.Format(s, info, "--");
        expect(report.Contains("Counters") && !report.Contains("ERROR (Windows") &&
            Row(report, "VRAM").StartsWith("OK"), "healthy adapter retains counters");
    }

    private static void PawnDiagnostics(Action<bool, string> expect, bool en)
    {
        var s = new SystemSnapshot { Cpu = new SensorMetric("cpu", "CPU", "AMD Ryzen 7 7735HS"),
            PawnIoInstalled = true, IsAdmin = true };
        var info = new ReportState { Smbus = "open-error-2", Pch = "non-intel" };
        string label = en ? "PawnIO service" : "PawnIO servisi";
        expect(HardwareReport.NeedsPawnStatus(s, info.Smbus, info.Pch), "missing device");
        expect(!HardwareReport.NeedsPawnStatus(s, "open-error-5", "non-intel"), "skip SCM on denied");
        expect(!HardwareReport.NeedsPawnStatus(s, "ok", "ok"), "skip SCM on healthy");
        foreach (string state in new[] { "STOPPED", "RUNNING", "NOT_FOUND", "PENDING", "ACCESS_DENIED", "UNKNOWN" })
        {
            info.Service = new PawnService { State = state, Start = state == "STOPPED" ? "DEMAND_START" : null };
            string report = HardwareReport.Format(s, info, "--");
            expect(Row(report, label) == state + (state == "STOPPED" ? " / DEMAND_START" : ""), state);
            expect(report.Contains("smbus=open-error-2") && report.Contains("PawnIO — ") &&
                !report.Contains("RAM — ") && !report.Contains("PCH — "), "single hint " + state);
            if (state == "RUNNING")
                expect(report.Contains("pawnio.eu") && report.Contains(en ? "Service running" : "Servis çalışıyor"), "running with no device");
        }
        info.Service = new PawnService { State = "STOPPED", Start = "DISABLED" };
        info.Pch = "open-error-2";
        expect(HardwareReport.NeedsPawnStatus(s, "ok", info.Pch), "PCH alone");
        string both = HardwareReport.Format(s, info, "--");
        expect(both.Contains(en ? "disabled" : "devre dışı") && !both.Contains("PCH — "), "disabled");
        info.Pch = "non-intel";
        info.Smbus = "no-readable-dimm";
        s.PchTempAvailable = true;
        info.ChipSource = "HWiNFO";
        string recovered = HardwareReport.Format(s, info, "--");
        expect(Row(recovered, label) == null && recovered.Contains("OK (HWiNFO, pch=non-intel)"), "valid PCH wins");
        s.IsBoardTemperature = true;
        string board = HardwareReport.Format(s, info, "--");
        expect(board.Contains("N/A (AMD") && Row(board, en ? "Motherboard" : "Anakart") == "OK (HWiNFO)" &&
            !board.Contains(en ? "PCH temperature is unavailable" : "PCH sıcaklığı okunamadı"), "board independent");
    }

    private static void Synthetic(Action<bool, string> check)
    {
        bool en = UiText.English;
        string lang = en ? "EN" : "TR";
        Action<bool, string> expect = (ok, msg) => check(ok, "synthetic / " + lang + " / " + msg);

        Katana(expect, en);
        PawnDiagnostics(expect, en);

        // Game Garaj-inspired 11-channel layout. All numerical readings here are synthetic.
        Replay(new Profile { Model = "Synthetic dual DDR5", Cpu = 55, Gpu = 48,
            CpuFan = 2800, GpuFan = 3000, RamType = "DDR5", Dimms = new[] { 42, 44 },
            Bus = "ok", Pch = "ok", Disks = new[] { 36, 37 }, Measured = 11 }, expect);

        // F16-inspired missing channels. The original screenshot does not identify the cause.
        var s = new SystemSnapshot { CpuFanAvailable = true, GpuFanAvailable = true,
            CpuFanRpm = 2700, GpuFanRpm = 2500, RamType = "DDR5" };
        var info = new ReportState { Modules = 2, Smbus = "open-error-5", Pch = "open-error-5" };
        string report = HardwareReport.Format(s, info, "--");
        expect(report.Contains("RAM / PCH") && report.Contains(en ? "Access denied" : "Erişim reddedildi"), "access failure");
        expect(!report.Contains("no-readable-dimm"), "permission failure is not a missing DIMM");

        // Simulate two DDR5 slots, loss of slot 1, then recovery in the same snapshot.
        // Inspired by dual-module reports, no claim about the tester's raw SPD registers.
        s.IsAdmin = true;
        s.PchTempAvailable = true;
        info.Smbus = info.Pch = "ok";
        info.RamSource = info.ChipSource = "PawnIO";
        info.Slots = 2;
        ushort[] first = { 0x0230, 0xffff, 0x0250 };
        string[] degrees = { "35°/34°", "--/34°", "37°/34°" };
        int[] maxima = { 35, 34, 37 };
        for (int i = 0; i < first.Length; i++)
        {
            var pair = new RamSamples();
            float a, b;
            bool valid = PawnIoRamTemp.DecodeSpd5118(first[i], out a);
            expect(PawnIoRamTemp.DecodeSpd5118(0x0220, out b), "second SPD slot");
            pair.Add(1, b);
            pair.Add(0, valid ? a : -1);
            s.UpdateRamTemps(Math.Max(a, b), pair);
            expect(s.RamDegrees == degrees[i] && s.RamTempC == maxima[i], "slot identity frame " + i);
            expect(NativeSensorEngine.NeedsRamFallback(2, pair) == (i == 1), "retry frame " + i);
            report = HardwareReport.Format(s, info, "--");
            expect(report.Contains(en ? "Only some module" : "Bazı RAM") == (i == 1), "partial report frame " + i);
            expect(!report.Contains("open-error-5") && report.Contains("pch=ok"), "clear access errors");
        }

        // Separate protocol examples. No inferred MSI A13VE firmware or LOQ generation.
        expect(Ec.CyborgFirmware(true, "15K1IMS1.101") && !Ec.CyborgFirmware(true, "15K1IMS2.101"), "MSI version gate");
        expect(Ec.DecodeMsiRpm(150) == 3200 && Ec.DecodeMsiRpm(0xffff) < 0 && Ec.DecodeMsiRpm(160) == 3000, "MSI period recovery");
        var ambiguous = Fan.MapLenovoFan(4, 1);
        expect(Fan.LenovoGeneration(ambiguous) == 0 && Fan.LenovoField("Fan_Id") == 0, "Lenovo metadata");
        expect(Fan.LenovoGeneration(ambiguous | Fan.MapLenovoFan(3, 0)) == 2 &&
            Fan.LenovoGeneration(ambiguous | Fan.MapLenovoFan(5, 2)) == 3, "Lenovo disambiguation");
        int rpm;
        expect(AsusAcpiFanReader.DecodeFan(0x10020, out rpm) && rpm == 3200 &&
            NativeSensorEngine.ValidFanRpm(rpm), "ASUS DSTS to RPM");
        expect(AsusAcpiFanReader.DecodeFan(0x10000, out rpm) && rpm == 0 &&
            NativeSensorEngine.ValidFanRpm(rpm), "ASUS stopped fan");

        // Virtual time reproduces a short Optimus wake, without waiting or opening NVML.
        long hz = Stopwatch.Frequency;
        var policy = new NativeSensorEngine.GpuPollPolicy();
        var trace = new NativeSensorEngine.WakeTrace();
        s.Gpu = new SensorMetric("gpu", "GPU", "GeForce RTX 3060 Laptop GPU");
        info.Sources = ReportGpu.NVML;
        info.PowerState = 4;
        s.Gpu.SetUnavailable("Uyku modunda");
        trace.Observe(0, 4, State.Sleeping, s);
        expect(!policy.ShouldRead(0, 4) && policy.ShouldRead(hz, 1), "D3 to D0");
        info.PowerState = 1;
        s.Gpu.UpdateTemp(33, "live");
        s.GpuPowerAvailable = true;
        s.GpuPowerWatts = 20.772f;
        trace.Observe(hz, 1, NativeSensorEngine.ClassifyNvml(false, 0, 33, 0), s);
        expect(s.SetNvmlVram(6UL << 30, 1UL << 30, 5UL << 30), "valid VRAM");
        expect(Row(HardwareReport.Format(s, info, "--"), "VRAM") ==
            (en ? "OK (1.0 / 6.0 GB)" : "OK (1,0 / 6,0 GB)"), "localized VRAM");
        expect(!s.SetNvmlVram(6UL << 30, ulong.MaxValue, 0) && s.Gpu.Available &&
            Row(HardwareReport.Format(s, info, "--"), "VRAM") == "UNAVAILABLE", "bad VRAM isolated");
        info.PowerState = 4;
        s.GpuPowerAvailable = false;
        s.Gpu.SetUnavailable("Uyku modunda");
        long end = hz + (604 * hz + 999) / 1000;
        trace.Observe(end, 4, State.Sleeping, s);
        string wake = trace.Take();
        expect(wake != null && wake.Contains("firstW=20.772 ") && wake.Contains("nextMs=604 nextState=Sleeping") &&
            trace.Take() == null, "short wake captured once");
        expect(!policy.ShouldRead(end, 4) && !policy.ShouldRead(60 * hz, 4), "asleep after short wake");
        expect(Row(HardwareReport.Format(s, info, "--"), "VRAM") == "SLEEPING" &&
            s.Gpu.Subtitle == "" && s.Gpu.MaxC == 33, "sleep clears live fields only");

        // Synthetic desktop AMD Ryzen 9 + Radeon RX 7900 XTX (ADL2 + measured GPU fan % + Super I/O).
        var desktopAmd = new SystemSnapshot {
            Cpu = new SensorMetric("cpu", "CPU", "AMD Ryzen 9 9950X 16-Core Processor"),
            Gpu = new SensorMetric("gpu", "GPU", "AMD Radeon RX 7900 XTX"),
            IsAdmin = true, CpuPowerAvailable = true, CpuPowerFromPawnIo = true,
            PawnIoInstalled = true, PawnIoActive = true, RamType = "DDR5", RamTotalGb = 64f, RamSpeedMhz = 6000,
            CpuFanAvailable = true, CpuFanRpm = 1450, GpuFanAvailable = true, GpuFanRpm = 1820, GpuFanPercent = 42,
            Drives = new System.Collections.Generic.List<SensorMetric>()
        };
        desktopAmd.Cpu.UpdateTemp(62, "");
        desktopAmd.Gpu.UpdateTemp(58, "");
        desktopAmd.GpuPowerAvailable = true;
        desktopAmd.SetNvmlVram(24UL << 30, 8UL << 30, 16UL << 30);
        var amdRam = new RamSamples();
        amdRam.Add(0, 44);
        amdRam.Add(1, 46);
        desktopAmd.UpdateRamTemps(46, amdRam);
        var nvme = new SensorMetric("disk", "SSD", "Samsung 990 PRO");
        nvme.UpdateTemp(41, "");
        nvme.Health = new DiskHealth(2, 0, true);
        desktopAmd.Drives.Add(nvme);
        var amdInfo = new ReportState {
            Model = "Synthetic Desktop X870E", Sources = ReportGpu.ADL2, Modules = 2, Slots = 2,
            RamSource = "PawnIO", Smbus = "ok", Pch = "non-intel",
            CpuFanSource = "Super I/O", GpuFanSource = "ADL2"
        };
        string amdRep = HardwareReport.Format(desktopAmd, amdInfo, "--");
        expect(amdRep.Contains("ADL2") && Row(amdRep, "GPU fan") == "OK (1820 RPM (42%))", "desktop AMD ADL2 fan percent");
        expect(Row(amdRep, en ? "PCH temperature" : "PCH sıcaklığı").StartsWith("N/A"), "desktop AMD PCH N/A");
        expect(amdRep.Contains(en ? "98%" : "%98"), "desktop NVMe endurance");

        // Synthetic Intel Core Ultra + Intel Arc (IGCL) + LPDDR5X (no TSOD).
        var intelArc = new SystemSnapshot {
            Cpu = new SensorMetric("cpu", "CPU", "Intel Core Ultra 7 155H"),
            Gpu = new SensorMetric("gpu", "GPU", "Intel Arc Graphics"),
            IsAdmin = true, CpuPowerAvailable = true, CpuPowerFromPawnIo = true,
            PawnIoInstalled = true, PawnIoActive = true, RamType = "LPDDR5X", RamTotalGb = 32f, RamSpeedMhz = 7467,
            PchTempAvailable = true, Drives = new System.Collections.Generic.List<SensorMetric>()
        };
        intelArc.Cpu.UpdateTemp(51, "");
        intelArc.Gpu.UpdateTemp(47, "");
        intelArc.GpuPowerAvailable = true;
        intelArc.SetCounterVram(2UL << 30, 8UL << 30, true);
        var arcInfo = new ReportState {
            Model = "Synthetic Core Ultra Arc", Sources = ReportGpu.IGCL | ReportGpu.Counters,
            Modules = 0, Slots = 0, Smbus = "no-readable-dimm", Pch = "ok", ChipSource = "PawnIO"
        };
        string arcRep = HardwareReport.Format(intelArc, arcInfo, "--");
        expect(arcRep.Contains("IGCL") && Row(arcRep, en ? "PCH temperature" : "PCH sıcaklığı") == "OK (PawnIO, pch=ok)", "Core Ultra IGCL");

        // Synthetic standard user (non-admin): estimated CPU power, no fake PawnIO readings.
        var nonAdmin = new SystemSnapshot {
            Cpu = new SensorMetric("cpu", "CPU", "Intel Core i7-13700H"),
            Gpu = new SensorMetric("gpu", "GPU", "GeForce RTX 4060 Laptop GPU"),
            IsAdmin = false, CpuPowerAvailable = true, CpuPowerEstimated = true, CpuPowerWatts = 28f,
            Drives = new System.Collections.Generic.List<SensorMetric>()
        };
        nonAdmin.Cpu.UpdateTemp(54, "");
        nonAdmin.Gpu.UpdateTemp(45, "");
        var nonAdminInfo = new ReportState { Model = "Synthetic Standard User", Sources = ReportGpu.NVML };
        string nonAdminRep = HardwareReport.Format(nonAdmin, nonAdminInfo, "--");
        expect(Row(nonAdminRep, en ? "Administrator" : "Yönetici") == "NO" &&
            Row(nonAdminRep, en ? "CPU power" : "CPU gücü") == "ESTIMATED", "standard user graceful fallback");
    }
}
