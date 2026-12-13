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
            // Combined ASUS admin report and PR17 fan measurements.
            new Profile { Model = "ASUS TUF Gaming F15 FX506HM", Cpu = 34, Gpu = -1,
                CpuFan = 3200, GpuFan = 3100, FanSource = "ASUS ACPI", RamType = "DDR4", Dimms = new int[0],
                Bus = "no-readable-dimm", Pch = "ok", Disks = new[] { 25, 39 },
                Measured = 7, Missing = 1, Sleeping = 3 },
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

    private static void Synthetic(Action<bool, string> check)
    {
        bool en = UiText.English;
        string lang = en ? "EN" : "TR";
        Action<bool, string> expect = (ok, msg) => check(ok, "synthetic / " + lang + " / " + msg);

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
    }
}
