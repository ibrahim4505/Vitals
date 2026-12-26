using System;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Drawing;
using System.Runtime.InteropServices;
using TempPulse;
using Fan = TempPulse.UniversalFanReader;
using Ec = TempPulse.PawnIoLaptopEcFan;
using State = TempPulse.NativeSensorEngine.GpuState;

namespace TempPulse
{
    // Compiled into tests only. Feed synthetic DXGI Present_Start records without opening ETW.
    public sealed partial class FpsTracker
    {
        internal FpsTracker(uint pid)
        {
            _foregroundPid = pid;
            IsRunning = true;
        }

        internal void Present(long ticks, ulong key = 0, uint flags = 0)
        {
            var data = new byte[128];
            BitConverter.GetBytes(_foregroundPid).CopyTo(data, 12);
            BitConverter.GetBytes(ticks).CopyTo(data, 16);
            DxgiProviderGuid.ToByteArray().CopyTo(data, 24);
            data[40] = 42;
            var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                IntPtr record = pin.AddrOfPinnedObject();
                if (key != 0)
                {
                    // x64 EVENT_RECORD + 16-byte DXGI Present_Start payload.
                    Marshal.WriteInt16(record, 86, 16);
                    Marshal.WriteIntPtr(record, 96, IntPtr.Add(record, 112));
                    Marshal.WriteInt64(record, 112, unchecked((long)key));
                    Marshal.WriteInt32(record, 120, unchecked((int)flags));
                }
                OnEventRecord(record);
            }
            finally { pin.Free(); }
        }

        // DXGI Present_Start from any process (key = pIDXGISwapChain).
        internal void PresentFrom(uint pid, long ticks, ulong key, uint flags = 0)
        {
            var data = new byte[128];
            BitConverter.GetBytes(pid).CopyTo(data, 12);
            BitConverter.GetBytes(ticks).CopyTo(data, 16);
            DxgiProviderGuid.ToByteArray().CopyTo(data, 24);
            data[40] = 42;
            var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                IntPtr record = pin.AddrOfPinnedObject();
                Marshal.WriteInt16(record, 86, 16);
                Marshal.WriteIntPtr(record, 96, IntPtr.Add(record, 112));
                Marshal.WriteInt64(record, 112, unchecked((long)key));
                Marshal.WriteInt32(record, 120, unchecked((int)flags));
                OnEventRecord(record);
            }
            finally { pin.Free(); }
        }

        // DxgKrnl Present (184) v1 as measured with TDH on x64: hContext u32 @0, hWindow pointer @4, 44 bytes.
        internal void Kernel184(uint pid, long ticks, long hwnd, byte version = 1, ushort length = 44)
        {
            var data = new byte[160];
            BitConverter.GetBytes((ushort)0x40).CopyTo(data, 4); // EVENT_HEADER_FLAG_64_BIT_HEADER
            BitConverter.GetBytes(pid).CopyTo(data, 12);
            BitConverter.GetBytes(ticks).CopyTo(data, 16);
            DxgKrnlProviderGuid.ToByteArray().CopyTo(data, 24);
            data[40] = 184;
            data[42] = version;
            var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                IntPtr record = pin.AddrOfPinnedObject();
                Marshal.WriteInt16(record, 86, unchecked((short)length));
                Marshal.WriteIntPtr(record, 96, IntPtr.Add(record, 112));
                Marshal.WriteInt32(record, 112, 0x1234);
                Marshal.WriteInt64(record, 116, hwnd);
                OnEventRecord(record);
            }
            finally { pin.Free(); }
        }
    }
}

class Checks
{
    static int passed;
    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
        passed++;
    }

    static void ThermalChecks()
    {
        var pair = new RamSamples();
        pair.Add(3, 37); pair.Add(1, 48); pair.Add(1, 35);
        var snapshot = new SystemSnapshot();
        snapshot.UpdateRamTemps(48, pair);
        Check(snapshot.RamDegrees == "48°/37°" && snapshot.RamTempC == 48, "sensor order and hottest");
        Check(snapshot.RamDetails.Contains("RAM 1  48°C") && snapshot.RamDetails.Contains("RAM 2  37°C"), "numbered readings");
        var partial = new RamSamples();
        partial.Add(1, -1); partial.Add(3, 37);
        snapshot.UpdateRamTemps(37, partial);
        Check(snapshot.RamDegrees == "--/37°", "missing first reading stays in place");
        var single = new RamSamples();
        single.Add(3, 37);
        snapshot.UpdateRamTemps(37, single);
        Check(!snapshot.MultipleRamTemps && snapshot.RamDegrees == "37°", "single sensor");
        snapshot.UpdateRamTemps(-1, new RamSamples());
        Check(snapshot.RamDegrees == "--" && snapshot.RamDetails == null, "clear sleeping modules");
        Check(PawnIoRamTemp.RetrySeconds(1) == 15 && PawnIoRamTemp.RetrySeconds(2) == 60 &&
            PawnIoRamTemp.RetrySeconds(3) < 0, "bounded DIMM scan retries");
        Check(NativeSensorEngine.ZoneKind(@"ACPI\ThermalZone\PCHZ_0") == "PCH", "chipset zone");
        Check(NativeSensorEngine.ZoneKind(@"_TZ.DIMM1") == "RAM", "memory zone");
        Check(NativeSensorEngine.ZoneKind("TZ00") == null && NativeSensorEngine.ZoneKind("VRAM") == null,
            "never guess generic or graphics zones");
        Check(new SystemSnapshot { IsBoardTemperature = true }.ChipLabel == "MB", "board label");
        using (var file = MemoryMappedFile.CreateNew("VitalsTest-" + Guid.NewGuid().ToString("N"), 8192))
        using (var view = file.CreateViewAccessor())
        {
            // Synthetic HWiNFO SM2 with padded records and non-contiguous group indices.
            string[] groups = { "DIMM #1", "Intel PCH", "NVIDIA GPU", "Board", "DDR5 DIMM #2" };
            string[] labels = { "Temperature", "Temperature", "Memory Temperature", "Motherboard",
                "Module Temperature", "System", "DIMM", "PCH", "SPD Hub Temperature" };
            int[] indices = { 0, 1, 2, 3, 4, 3, 99, 1, 4 };
            double[] values = { 35, 53, 90, 68, 41.5, 101, 76, 200, double.NaN };
            view.Write(0, 0x53695748);
            view.Write(20, 64); view.Write(24, 272); view.Write(28, groups.Length);
            view.Write(32, 2048); view.Write(36, 328); view.Write(40, labels.Length);
            for (int i = 0; i < groups.Length; i++)
                view.WriteArray(64 + i * 272 + 8, Encoding.ASCII.GetBytes(groups[i]), 0, groups[i].Length);
            for (int i = 0; i < labels.Length; i++)
            {
                int pos = 2048 + i * 328;
                view.Write(pos, 1); view.Write(pos + 4, indices[i]);
                view.WriteArray(pos + 12, Encoding.ASCII.GetBytes(labels[i]), 0, labels[i].Length);
                view.Write(pos + 284, values[i]);
            }
            var samples = new RamSamples();
            float ram, chip, board;
            var buf = new byte[128];
            NativeSensorEngine.ReadSharedThermals(view, buf, out ram, out chip, out board, samples);
            Check(samples.ValidCount == 2 && samples.Format(false) == "35°/42°", "distinct SM2 modules");
            Check(ram == 41.5f && chip == 53 && board == 68, "hottest DIMM, distinct PCH and motherboard");
            view.Write(2048 + 328, 2);
            view.Write(2048 + 4 * 328 + 268, (byte)'F');
            NativeSensorEngine.ReadSharedThermals(view, buf, out ram, out chip, out board);
            Check(ram == 35 && chip < 0 && board == 68, "ignore GPU, wrong type, units, ranges and invalid index");
            view.Write(2048 + 4 * 328 + 284, 113.0);
            NativeSensorEngine.ReadSharedThermals(view, buf, out ram, out chip, out board);
            Check(Math.Abs(ram - 45) < 0.01, "HWiNFO Fahrenheit");
            view.Write(2048 + 4 * 328 + 268, (byte)'K');
            view.Write(2048 + 4 * 328 + 284, 320.15);
            NativeSensorEngine.ReadSharedThermals(view, buf, out ram, out chip, out board);
            Check(Math.Abs(ram - 47) < 0.01, "HWiNFO Kelvin");
            view.Write(40, 2);
            for (int i = 0; i < 2; i++)
            {
                int pos = 2048 + i * 328;
                view.Write(pos, 1); view.Write(pos + 4, 3);
                byte[] label = Encoding.ASCII.GetBytes("DIMM #" + (i + 1) + " Temperature\0");
                view.WriteArray(pos + 12, label, 0, label.Length);
                view.Write(pos + 284, 43.0);
            }
            samples = new RamSamples();
            NativeSensorEngine.ReadSharedThermals(view, buf, out ram, out chip, out board, samples);
            Check(samples.Format(false) == "43°/43°", "equal numbered modules in one group");
            view.Write(40, 3);
            int third = 2048 + 2 * 328;
            view.Write(third + 4, 0);
            byte[] module = Encoding.ASCII.GetBytes("Temperature\0");
            view.WriteArray(third + 12, module, 0, module.Length);
            view.Write(third + 284, 39.0);
            samples = new RamSamples();
            NativeSensorEngine.ReadSharedThermals(view, buf, out ram, out chip, out board, samples);
            Check(samples.Format(false) == "43°/43°" && samples.Count == 2, "prefer complete DIMM set without duplicates");
            view.Write(36, int.MaxValue);
            NativeSensorEngine.ReadSharedThermals(view, buf, out ram, out chip, out board);
            Check(ram < 0 && chip < 0 && board < 0, "malformed SM2 table");
        }
    }

    static void CompatibilityChecks()
    {
        float c;
        Check(PawnIoRamTemp.DecodeSpd5118(0x0284, out c) && c == 40.25f, "DDR5 quarter degree");
        Check(!PawnIoRamTemp.DecodeSpd5118(0xffff, out c) && !PawnIoRamTemp.DecodeSpd5118(0, out c), "bad DDR5 samples");
        Check(PawnIoRapl.AmdTemperatureOffset("AMD Ryzen Threadripper 2950X") == -27, "Threadripper 29xx");
        Check(PawnIoRapl.AmdTemperatureOffset("AMD Ryzen 7 2700X") == -10, "Zen+ offset");
        Check(PawnIoRapl.AmdTemperatureOffset("AMD Ryzen 7 1700X") == -20, "Zen offset");
        Check(PawnIoRapl.AmdTemperatureOffset("AMD Ryzen 7 7800X3D") == 0, "no offset on modern Ryzen");

        int rpm;
        Check(AsusAcpiFanReader.DecodeFan(0x10020, out rpm) && rpm == 3200, "ASUS hundred RPM units");
        Check(AsusAcpiFanReader.DecodeFan(0x3001f, out rpm) && rpm == 3100, "ASUS presence and flags");
        Check(AsusAcpiFanReader.DecodeFan(0x10000, out rpm) && rpm == 0, "ASUS idle fan");
        Check(!AsusAcpiFanReader.DecodeFan(0xffffffff, out rpm) && !AsusAcpiFanReader.DecodeFan(0, out rpm), "ASUS no sensor");

        var t = typeof(IntelIgclReader);
        var flags = System.Reflection.BindingFlags.NonPublic;
        var props = t.GetNestedType("ctl_device_adapter_properties_t", flags);
        Check(Marshal.SizeOf(props) == 320 && Marshal.OffsetOf(props, "name").ToInt32() == 88 &&
            Marshal.OffsetOf(props, "graphics_adapter_properties").ToInt32() == 188, "IGCL properties x64");
        Check(Marshal.SizeOf(t.GetNestedType("ctl_power_telemetry_t", flags)) == 1024 &&
            Marshal.SizeOf(t.GetNestedType("ctl_init_args_t", flags)) == 36, "IGCL telemetry x64");
        string key = NativeSensorEngine.AdapterKey(0x12345678000000abUL);
        string engine = "pid_19_luid_0x12345678_0x000000AB_phys_0_eng_2_engtype_3D";
        Check(NativeSensorEngine.MatchesAdapter(engine, key), "match GPU LUID");
        Check(!NativeSensorEngine.MatchesAdapter(engine, NativeSensorEngine.AdapterKey(0x12345678000000acUL)), "exclude second adapter");
        Check(NativeSensorEngine.MatchesAdapter(engine, NativeSensorEngine.InstanceAdapterKey(key+"phys_0")), "memory / engine correlation");
        Check(NativeSensorEngine.AdapterKey(0) == null && NativeSensorEngine.InstanceAdapterKey("unknown") == null, "legacy GPU counters");
        Check(!NativeSensorEngine.AcceptsVendor("GeForce RTX 3060", true) &&
            !NativeSensorEngine.AcceptsVendor("AMD Radeon RX 7600", true) &&
            NativeSensorEngine.AcceptsVendor("Intel Arc A750", true), "hybrid GPU vendor guard");
        Check(!NativeSensorEngine.IsLikelyIntegratedGpu("NVIDIA GeForce GTX 780M", 4), "GTX mobile discrete");
        Check(!NativeSensorEngine.IsLikelyIntegratedGpu("AMD Radeon RX Vega 56", 8), "RX Vega discrete");
        Check(NativeSensorEngine.IsLikelyIntegratedGpu("AMD Radeon(TM) 880M Graphics", 2), "Radeon mobile integrated");
        Check(!NativeSensorEngine.IsLikelyIntegratedGpu("AMD Radeon RX 7600M", 8), "Radeon mobile discrete");
        Check(NativeSensorEngine.IsLikelyIntegratedGpu("Intel(R) Arc(TM) Graphics", 2), "Intel Arc integrated");
        Check(!NativeSensorEngine.IsLikelyIntegratedGpu("Intel Arc A770", 16), "Intel Arc discrete");

        Check(NativeSensorEngine.StorageDeviceProtocol == 50 && NativeSensorEngine.StorageAdapterProtocol == 49,
            "Windows storage protocol properties");
        var log = new byte[560];
        log[8] = 3; log[12] = 2; log[24] = 40; log[29] = 2;
        log[49] = 60; log[50] = 1;
        Check(NativeSensorEngine.DecodeNvmeHealth(log, 560, out c) && c == 43, "NVMe composite Kelvin");
        log[49] = log[50] = 0;
        log[248] = 55; log[249] = 1;
        Check(NativeSensorEngine.DecodeNvmeHealth(log, 560, out c) && c == 38, "NVMe secondary sensor");
        Check(!NativeSensorEngine.DecodeNvmeHealth(log, 249, out c), "truncated NVMe response");
        log[29] = 0; log[28] = 3;
        Check(!NativeSensorEngine.DecodeNvmeHealth(log, 560, out c), "ignore trailing bytes outside NVMe payload");
        log[24] = 0;
        Check(!NativeSensorEngine.DecodeNvmeHealth(log, 560, out c), "invalid NVMe offset");
    }

    static void DiskHealthChecks()
    {
        var page = new byte[560];
        page[8] = 3; page[12] = 2; page[24] = 40; page[29] = 2;
        float c;
        DiskHealth health;
        Check(!NativeSensorEngine.DecodeNvmeHealth(page, 560, out c, out health) && !health.Available,
            "no life from empty SMART");
        page[51] = 100; page[52] = 10;
        foreach (byte used in new byte[] { 0, 4, 99, 100, 101, 255 })
        {
            page[53] = used;
            Check(!NativeSensorEngine.DecodeNvmeHealth(page, 560, out c, out health) && health.Available &&
                health.Nvme && health.Remaining == Math.Max(0, 100 - used), "independent NVMe wear " + used);
        }
        page[48] = 5; page[49] = 54; page[50] = 1; page[53] = 4;
        Check(NativeSensorEngine.DecodeNvmeHealth(page, 560, out c, out health) && c == 37 &&
            health.Warning == 5 && health.Remaining == 96, "warning independent of wear and temp");
        Check(health.LifeText(true).Contains("96%") && health.LifeText(false).Contains("%96"), "localized endurance");
        var disk = new SensorMetric("ssd_0", "SSD", "PRIVATE") { Health = health };
        disk.UpdateDiskCapacity(70, 100, 70);
        disk.UpdateTemp(37, "");
        var snapshot = new SystemSnapshot { Drives = new System.Collections.Generic.List<SensorMetric> { disk } };
        bool lang = UiText.English;
        foreach (bool english in new[] { false, true })
        {
            UiText.English = english;
            string report = HardwareReport.Format(snapshot, new ReportState(), "--");
            Check(report.Contains(health.LifeText(english)) && report.Contains(health.WarningText(english)) &&
                report.Contains("0x05") && !report.Contains("PRIVATE"), "safe SSD warning report");
            Check(report.Contains(english ? "Measured 1 " : "Okunan 1 "), "wear not counted as a temperature");
        }
        UiText.English = lang;
        disk.Health = new DiskHealth();
        Check(!disk.Health.Available && disk.DiskUsedPercent == 70 && disk.CurrentC == 37, "independent resets");
        Check(NativeSensorEngine.DecodeNvmeHealth(page, 559, out c, out health) && !health.Available, "short SMART keeps temperature");
        page[51] = 255;
        Check(NativeSensorEngine.DecodeNvmeHealth(page, 560, out c, out health) && !health.Available, "bad spare");
        page[51] = 100; page[29] = 0; page[28] = 6;
        Check(NativeSensorEngine.DecodeNvmeHealth(page, 560, out c, out health) && !health.Available, "short declared length");
        Check(DiskHealth.IsMx500("CT500MX500SSD1") && DiskHealth.IsMx500("CT1000MX500SSD4 ATA Device"), "MX500 model mapping");
        Check(!DiskHealth.IsMx500("SATA SSD") && !DiskHealth.IsMx500("CT500BX500SSD1") &&
            !DiskHealth.IsMx500("CT500MX500SSD1 USB Device"), "do not guess ATA attributes");
        foreach (int start in new[] { 16, 48 })
        {
            byte[] smart = new byte[start + 512];
            int pos = start + 2 + 12 * 29;
            smart[start] = 1; smart[pos] = 202; smart[pos + 3] = 87; smart[pos + 5] = 13;
            smart[start + 511] = 209;
            uint count = (uint)smart.Length;
            DiskHealth ata = DiskHealth.Ata(smart, start, count);
            Check(ata.Available && !ata.Nvme && ata.Remaining == 87, "ATA endurance");
            Check(!DiskHealth.Ata(smart, start, count - 1).Available, "ATA truncated");
            smart[pos + 3]++;
            Check(!DiskHealth.Ata(smart, start, count).Available, "ATA checksum");
            smart[start + 511]--;
            Check(!DiskHealth.Ata(smart, start, count).Available, "ATA inconsistent usage");
        }
    }

    static void FallbackChecks()
    {
        var samples = new RamSamples();
        samples.Add(0, 33);
        samples.Add(1, -1);
        Check(NativeSensorEngine.NeedsRamFallback(2, samples), "invalid DIMM still needs alternate source");
        samples.Add(1, 40);
        Check(!NativeSensorEngine.NeedsRamFallback(2, samples), "complete DIMMs avoid extra probes");
        Check(NativeSensorEngine.NeedsRamFallback(4, samples), "four-slot host");
        var snap = new SystemSnapshot();
        snap.SetCounterVram(2, 8, false);
        Check(snap.VramRatioAvailable && snap.VramPercent == 25, "dedicated VRAM");
        snap.SetCounterVram(2, 0, false);
        Check(snap.VramAvailable && !snap.VramRatioAvailable && snap.VramTotalGb == 0, "unknown capacity");
        Check(!SystemSnapshot.MemoryText(2, 0).Contains("/") && !SystemSnapshot.MemoryText(2, 0, true).Contains("/"), "show only use");
        snap.SetCounterVram(5, 4, false);
        Check(snap.VramUsedGb == 5 && !snap.VramRatioAvailable, "contradictory capacity");
        snap.SetCounterVram(2, 8, true);
        Check(snap.VramAvailable && !snap.VramRatioAvailable, "shared use is not dedicated capacity");
        snap.SetCounterVram(float.NaN, 8, false);
        Check(!snap.VramAvailable && snap.VramUsedGb == 0 && snap.VramPercent == 0, "invalid clears VRAM");
        Check(NativeSensorEngine.DedicatedBytes(0, uint.MaxValue) == 0, "DWORD saturation");
        Check(NativeSensorEngine.DedicatedBytes(0, 0xFFF00000UL) == 0, "WDDM 4095 MiB WMI saturation");
        Check(NativeSensorEngine.DedicatedBytes(0xFFF00000UL, 0xFFF00000UL) == 0, "WDDM 4095 MiB registry saturation");
        Check(NativeSensorEngine.DedicatedBytes(0, 2UL << 30) == 2UL << 30, "valid sub-4 GiB WMI capacity");
        Check(NativeSensorEngine.DedicatedBytes(8UL << 30, uint.MaxValue) == 8UL << 30, "64-bit capacity");

        using (var f = MemoryMappedFile.CreateNew("VitalsGPU-" + Guid.NewGuid().ToString("N"), 8192))
        using (var v = f.CreateViewAccessor())
        {
            v.Write(0, 0x53695748);
            v.Write(20, 64); v.Write(24, 272); v.Write(28, 2);
            v.Write(32, 1024); v.Write(36, 328); v.Write(40, 6);
            Action<int, string> writeName = (pos, label) => {
                byte[] bytes = Encoding.ASCII.GetBytes(label + "\0");
                v.WriteArray(pos, bytes, 0, bytes.Length);
            };
            writeName(72, "GPU [#0]: Intel(R) UHD Graphics");
            writeName(344, "GPU [#1]: AMD Radeon RX 7600");
            string[] labels = { "GPU Temperature", "GPU Power", "GPU Memory Clock", "GPU Temperature", "GPU Clock", "GPU Power" };
            int[] types = { 1, 5, 6, 1, 6, 5 };
            double[] values = { 36, 4, 700, 68, 2000, 111 };
            for (int i = 0; i < labels.Length; i++)
            {
                int row = 1024 + i * 328;
                v.Write(row, types[i]); v.Write(row + 4, i < 3 ? 0 : 1);
                writeName(row + 12, labels[i]); v.Write(row + 284, values[i]);
            }
            bool t = false, c = false, m = false, p = false;
            int clock = 0, memory = 0;
            float temp = 0, watts = 0;
            var buffer = new byte[128];
            Action<string,int> read = (model,count) => NativeSensorEngine.ReadGpuGroup(v,buffer,model,count,
                out t,out temp,out c,out clock,out m,out memory,out p,out watts);
            read("AMD Radeon RX 7600", 2);
            Check(t && c && p && temp == 68 && clock == 2000 && watts == 111 && !m, "no mixed GPU memory clock");
            read("Intel UHD Graphics", 2);
            Check(t && m && temp == 36 && memory == 700 && !c, "normalized Intel group");
            read("AMD Radeon RX 7600 XT", 2);
            Check(!t && !m && !p && !c, "reject near match");
            writeName(72, "GPU [#0]: AMD Radeon RX 7600");
            read("AMD Radeon RX 7600", 2);
            Check(!t && !p, "identical adapters ambiguous");
            v.Write(28, 1); writeName(72, "GPU [#0]");
            read("Intel UHD Graphics", 2);
            Check(!t, "ambiguous unnamed group");
            read("Intel UHD Graphics", 1);
            Check(t && temp == 36, "single generic GPU");
            v.Write(40, 999);
            read("Intel UHD Graphics", 1);
            Check(!t && !p && !m, "truncated GPU mapping");
        }
    }

    static void ReportChecks()
    {
        bool original = UiText.English;
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Vitals-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            UiText.English = true;
            var drive = new SensorMetric("disk", "disk", "SECRET-SERIAL");
            drive.SetUnavailable("SSD sıcaklığı için Yönetici izni gerekir");
            var s = new SystemSnapshot {
                DeviceName = "SECRET-PC", DeviceShortName = "SECRET-PC", Cpu = new SensorMetric("cpu","CPU","i5"),
                Gpu = new SensorMetric("gpu","GPU","RTX 3060"), CpuPowerAvailable = true, CpuPowerFromPawnIo = true,
                Drives = new System.Collections.Generic.List<SensorMetric> { drive },
                RamTotalGb = 31.7f, RamType = "DDR4", RamSpeedMhz = 3200, FpsRequiresAdmin = true
            };
            s.Cpu.UpdateTemp(41, "SECRET-USER");
            s.Gpu.SetUnavailable("Uyku modunda");
            var info = new ReportState { Modules = 2, Sources = ReportGpu.NVML, PowerState = 4,
                Smbus = "no-readable-dimm", Pch = "open-error-5" };
            string text = HardwareReport.Format(s, info, "10 (build 19045)");
            string build = HardwareReport.BuildId;
            Check(System.Text.RegularExpressions.Regex.IsMatch(build, @"\A(git|src|exe)-[0-9a-f]{12}\z"), "safe build ID");
            Check(text.StartsWith("VITALS PC  v" + UpdateChecker.CurrentVersion + " Beta  /  Hardware report\r\n" +
                "Vitals build".PadRight(23) + build + "\r\n\r\nWindows", StringComparison.Ordinal), "English build header");
            Check(!text.Contains("SECRET"), "exclude computer name, subtitle and drive identifiers");
            Check(text.Contains("NVML (D3/Sleeping)") && text.Contains("SLEEPING"), "sleep is not sensor failure");
            // Wake hold in D0 (Astra 25c2de1 audit): not reported as sleep, not as a read error, no error diagnosis.
            s.Gpu.SetUnavailable("GPU uyanıyor");
            string waking = HardwareReport.Format(s, new ReportState { Modules = 2, Sources = ReportGpu.NVML, PowerState = 1,
                GpuDiag = "nvml-rc=999" }, "10 (build 19045)");
            Check(waking.Contains("UNAVAILABLE (waking)") && !waking.Contains("SLEEPING") && !waking.Contains("nvml-rc=999"),
                "GPU wake hold is reported as waking");
            Check(!waking.Contains("Check sensor support for this GPU") && waking.Contains("GPU is waking"),
                "GPU wake hold note is not a sensor-support diagnosis");
            s.Gpu.SetUnavailable("Uyku modunda");
            Check(text.Contains("OK (PawnIO)") && !text.Contains("ESTIMATED"), "hardware CPU power");
            Check(text.Contains("UNAVAILABLE (smbus=no-readable-dimm, slots=0)"), "RAM status and slots");
            Check(text.Contains("UNAVAILABLE (pch=open-error-5)"), "PCH driver status");
            Check(text.Contains("UNAVAILABLE (admin-required)"), "disk permission code");
            Check(text.Contains("modules=2") && text.Contains("DDR4 3200 MT/s"), "installed RAM separate from sensors");
            info.Model = "SECRET\r\nInjected";
            s.CpuPowerEstimated = true;
            s.Gpu.SetUnavailable("SECRET-ERROR");
            info.PowerState = 0;
            info.Sources = ReportGpu.IGCL | ReportGpu.Counters;
            s.IsBoardTemperature = s.PchTempAvailable = true;
            info.ChipSource = "SuperIO-MB";
            string mixed = HardwareReport.Format(s, info, "--");
            Check(!mixed.Contains("SECRET") && !mixed.Contains("D3"), "no injection or invented sleep");
            Check(mixed.Contains("ESTIMATED") && !mixed.Contains("OK (PawnIO)"), "estimated power");
            Check(mixed.Contains("IGCL") && mixed.Contains("Counters"), "mixed GPU sources");
            Check(mixed.Contains("Motherboard") && mixed.Contains("UNAVAILABLE (pch=open-error-5)"), "board is not PCH");
            var samples = new RamSamples(); samples.Add(1, 41); samples.Add(2, 46);
            s.UpdateRamTemps(46, samples);
            info.RamSource = "HWiNFO"; info.Slots = 1; info.Smbus = "bus-busy";
            info.Model = "ASUS TUF Gaming F15 FX506HM";
            UiText.English = false;
            string tr = HardwareReport.Format(s, info, "11 (build 22631)");
            Check(tr.StartsWith("VITALS PC  v" + UpdateChecker.CurrentVersion + " Beta  /  Donanım raporu\r\n" +
                "Vitals derlemesi".PadRight(23) + build + "\r\n\r\nWindows", StringComparison.Ordinal), "same build in Turkish");
            Check(tr.Contains(info.Model) && tr.Contains("Donanım raporu"), "localized model preview");
            Check(tr.Contains("RAM 2  46°C") && tr.Contains("HWiNFO, valid=2/2, smbus=bus-busy, detected=1"), "dual RAM with fallback");
            Check(!System.IO.File.Exists(path), "preview alone does not save");
            HardwareReport.Save(path, tr);
            Check(System.IO.File.ReadAllText(path, Encoding.UTF8) == tr, "UTF-8 matches preview");
            bool blocked = false;
            try { HardwareReport.Save(path + ".exe", tr); } catch (ArgumentException) { blocked = true; }
            Check(blocked, "only TXT output");
            Check(HardwareReport.Format(new SystemSnapshot(), new ReportState(), "--").Contains("UNAVAILABLE"), "empty snapshot");
        }
        finally
        {
            UiText.English = original;
            if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
        }
    }

    static void DiagnosticChecks()
    {
        bool original = UiText.English;
        try
        {
            UiText.English = false;
            var s = new SystemSnapshot {
                Cpu = new SensorMetric("cpu","CPU","i5"), Gpu = new SensorMetric("gpu","GPU","RTX 3060"),
                Drives = new System.Collections.Generic.List<SensorMetric>(),
                CpuPowerAvailable = true, CpuPowerEstimated = true, PawnIoInstalled = true,
                CpuFanAvailable = true, CpuFanRpm = 3100, GpuFanAvailable = true, GpuFanRpm = 3200
            };
            s.Cpu.UpdateTemp(34, "");
            s.Gpu.SetUnavailable("Uyku modunda");
            for (int i = 0; i < 2; i++)
            {
                var disk = new SensorMetric("disk", "disk", "PRIVATE");
                disk.UpdateTemp(25 + i, "");
                s.Drives.Add(disk);
            }
            var info = new ReportState { Smbus = "open-error-5", Pch = "open-error-5", Modules = 2,
                PowerState = 4, Sources = ReportGpu.NVML };
            Func<string> notes = () => {
                string report = HardwareReport.Format(s, info, "--");
                string heading = UiText.English ? "[System diagnostics]" : "[Sistem tanılaması]";
                return report.Substring(report.IndexOf(heading, StringComparison.Ordinal));
            };
            string text = notes();
            Check(text.Contains("Okunan 5  |  Okunamayan 2  |  Tahmini 1  |  Uykuda 4"), "standard report counts");
            Check(text.Contains("RAM / PCH") && text.Contains("yönetici olarak") && text.Contains("tahmin etti"), "grouped access advice");
            Check(text.Contains("uykuda") && !text.Contains("PRIVATE"), "sleep is informational");
            s.IsAdmin = s.PawnIoActive = s.CpuPowerFromPawnIo = true;
            s.CpuPowerEstimated = false;
            Check(notes().Contains("yetkisine rağmen") && !notes().Contains("yönetici olarak"), "already elevated");
            info.Smbus = "no-readable-dimm"; info.Pch = "ok";
            s.PchTempAvailable = true;
            text = notes();
            Check(text.Contains("Okunan 7  |  Okunamayan 1  |  Tahmini 0  |  Uykuda 4"), "admin report counts");
            Check(text.Contains("sensör olmayabilir") && !text.Contains("reddedildi"), "RAM absence is not certain");
            UiText.English = true;
            Check(notes().Contains("may lack a sensor") && notes().Contains("No action needed"), "English diagnosis");
            info.Smbus = "bus-busy";
            Check(notes().Contains("SMBus was busy"), "temporary contention");
            info.Smbus = "module-error-22";
            Check(notes().Contains("could not load"), "module error");
            info.Smbus = "module-error-5";
            Check(notes().Contains("Access denied"), "module access denial");
            info.Smbus = "read-failed";
            Check(notes().Contains("Repeated sensor reads"), "sensor disconnect");
            info.Smbus = "open-error-5";
            var samples = new RamSamples(); samples.Add(0, 42); samples.Add(1, -1);
            s.UpdateRamTemps(42, samples); info.RamSource = "HWiNFO";
            Check(notes().Contains("Only some module") && !notes().Contains("denied"), "partial fallback");
            samples.Add(1, 43); s.UpdateRamTemps(43, samples);
            s.IsBoardTemperature = true; info.Pch = "invalid-sample";
            Check(notes().Contains("reading was invalid") && notes().Contains("motherboard temperature"), "board and PCH distinct");
            s.IsBoardTemperature = false;
            s.Gpu.UpdateTemp(41, "");
            Check(notes().Contains("driver support") && !notes().Contains("asleep"), "awake GPU partial");
            s.VramAvailable = s.GpuPowerAvailable = true;
            text = notes();
            Check(text.Contains("Measured 11  |  Unavailable 0") && !text.Contains("denied") && !text.Contains(" — "), "healthy report without false alarms");
            info.Pch = "module-error-433";
            Check(!notes().Contains("device requested"), "working PCH overrides module failure");
            s.PchTempAvailable = false;
            Check(notes().Contains("device requested by the PCH module"), "PCH device missing EN");
            UiText.English = false;
            Check(notes().Contains("istediği aygıtı bulamadı"), "PCH device missing TR");
            UiText.English = true;
            info.Pch = "non-intel";
            Check(notes().Contains("does not support this platform"), "platform scope");
            s.PawnIoInstalled = s.PawnIoActive = false;
            info.Pch = "unrecognized";
            Check(notes().Contains("cause is unknown") && notes().Contains("driver was not detected"), "unknown reason and driver detection");
            s.GpuFanAvailable = false;
            s.Drives[0].SetUnavailable("PRIVATE");
            Check(notes().Contains("Disk 1") && !notes().Contains("PRIVATE") && notes().Contains("fan has stopped"), "safe disk and fan notes");
        }
        finally { UiText.English = original; }
    }

    // C-2/H-4: the Clevo EC path must not attach on other brands or on noise.
    static void ClevoDetectionChecks()
    {
        Check(!Ec.ClevoHint("HP ProBook 450 G8 Notebook PC", "HP"), "HP ProBook Notebook PC is not a Clevo hint");
        Check(!Ec.ClevoHint("HP EliteBook 840 G7 Notebook PC", "Hewlett-Packard"), "HP EliteBook Notebook PC is not a Clevo hint");
        Check(!Ec.ClevoHint("Lenovo IdeaPad 3 Notebook", "LENOVO"), "a model name containing Notebook is not a Clevo hint");
        Check(!Ec.ClevoHint("ASUS TUF Gaming F15 FX506HM", "ASUSTeK COMPUTER INC."), "ASUS is not a Clevo hint");
        Check(Ec.ClevoHint("Monster Abra A5 V15", "MONSTER"), "Monster Abra keeps the Clevo hint");
        Check(Ec.ClevoHint("Notebook NH5xHP", "Notebook"), "Clevo barebone NH5xHP keeps the Clevo hint");
        Check(Ec.ClevoHint("NH5xHP", "Notebook"), "Clevo board vendor Notebook keeps the Clevo hint");
        Check(Ec.ClevoHint("CLEVO NP50", ""), "CLEVO name keeps the Clevo hint");
        Check(Ec.ClevoHint("Excalibur G770", "CASPER"), "Excalibur keeps the Clevo hint");

        Check(Ec.DecodeClevoRpm(0, true) == 0 && Ec.DecodeClevoRpm(0xFFFF, true) == 0, "Clevo stopped fan");
        Check(Ec.DecodeClevoRpm(199, true) == -1 && Ec.DecodeClevoRpm(1, true) == -1, "Clevo probe treats raw below 200 as invalid, not a stopped fan");
        Check(Ec.DecodeClevoRpm(199, false) == 0, "Clevo runtime keeps reading raw below 200 as stopped");
        Check(Ec.DecodeClevoRpm(431, true) == 5002 && Ec.DecodeClevoRpm(431, false) == 5002, "Clevo period decode");
        Check(Ec.ClevoHint("Notebook PD5x_7xHP", "Notebook") && Ec.ClevoHint("Notebook NP5x_NP6x_NP7xHNJ", "Notebook"), "Clevo PD/NP barebones keep the hint");
        Check(Ec.ClevoHint("Notebook N85_N87,HJ,HP,HK1", "Notebook"), "a Clevo variant list containing HP keeps the hint");
        Check(!Ec.ClevoHint("OMEN by HP Laptop 16-b0xxx", "HP") && !Ec.ClevoHint("Victus by HP Laptop 16-d0xxx", "HP"), "HP gaming laptops are not a Clevo hint");
        Check(!Ec.ClevoHint("Notebook HP ProBook", "HP") && !Ec.ClevoHint("Notebook HP ProBook", "Hewlett-Packard"), "an HP board vendor outweighs a name that starts with Notebook");

        Check(Ec.ClevoProbeAccept(new[] { 2400, 2450, 2420 }, new[] { 0, 0, 0 }), "steady CPU fan with stopped GPU fan attaches");
        Check(Ec.ClevoProbeAccept(new[] { 2400, 2450, 2420 }, new[] { 3100, 3080, 3120 }), "two steady fans attach");
        Check(!Ec.ClevoProbeAccept(new[] { 2400, 2450, 2420 }, new[] { -1, -1, -1 }), "an unreadable second channel blocks attach");
        Check(!Ec.ClevoProbeAccept(new[] { 2400, -1, 2420 }, new[] { 0, 0, 0 }), "one failed sample blocks attach");
        Check(!Ec.ClevoProbeAccept(new[] { 0, 0, 0 }, new[] { 0, 0, 0 }), "no spinning fan does not attach");
        Check(!Ec.ClevoProbeAccept(new[] { 350, 9000, 350 }, new[] { 0, 0, 0 }), "jumping values do not attach");
        Check(!Ec.ClevoProbeAccept(new[] { 150, 160, 155 }, new[] { 0, 0, 0 }), "implausibly slow spinning values do not attach");
        Check(!Ec.ClevoProbeAccept(new[] { 2400, 2450, 2420 }, new[] { 120, 0, 0 }), "a non-zero value under 300 RPM blocks attach");
        Check(!Ec.ClevoProbeAccept(new[] { 9500, 9520, 9510 }, new[] { 0, 0, 0 }), "values above 9000 RPM do not attach");
        Check(!Ec.ClevoProbeAccept(new[] { 2400 }, new[] { 0 }), "a single sample does not attach");
    }

    // S-1: the estimated CPU power model must start from the right power class.
    static void CpuPowerProfileChecks()
    {
        Func<string, bool, float> tdp = (name, mobile) => { float w, idle; NativeSensorEngine.CpuTdpProfile(name, mobile, out w, out idle); return w; };
        // Kept as they are today.
        Check(tdp("11th Gen Intel(R) Core(TM) i5-11400H @ 2.70GHz", true) == 45f, "i5-11400H is H class");
        Check(tdp("AMD Ryzen 7 7840HS w/ Radeon 780M Graphics", true) == 45f, "7840HS is H class");
        Check(tdp("AMD Ryzen 9 7945HX with Radeon Graphics", true) == 55f, "7945HX is HX class");
        Check(tdp("Intel(R) Core(TM) i5-8250U CPU @ 1.60GHz", true) == 15f, "8250U is U class");
        Check(tdp("Intel(R) Core(TM) Ultra 7 258V", true) == 17f, "Lunar Lake V class");
        Check(tdp("13th Gen Intel(R) Core(TM) i9-13900K", false) == 150f, "desktop i9 K");
        Check(tdp("AMD Ryzen 7 7800X3D 8-Core Processor", false) == 115f, "desktop X3D");
        Check(tdp("Intel(R) Core(TM) i7-10700 CPU @ 2.90GHz", false) == 65f, "desktop non-K default");
        // Fixed.
        Check(tdp("Intel(R) Core(TM) i7-7700HQ CPU @ 2.80GHz", true) == 45f, "HQ is H class");
        Check(tdp("Intel(R) Core(TM) i7-4710MQ CPU @ 2.50GHz", true) == 45f, "MQ is H class");
        Check(tdp("Intel(R) N100", true) <= 15f, "N100 is low power");
        Check(tdp("Intel(R) Core(TM) i3-N305", true) <= 15f, "i3-N305 is low power");
        Check(tdp("Intel(R) Celeron(R) N4020 CPU @ 1.10GHz", true) <= 15f, "Celeron N is low power");
        Check(tdp("Intel(R) Pentium(R) Silver N5030 CPU @ 1.10GHz", true) <= 15f, "Pentium Silver is low power");
        Check(tdp("Intel(R) Celeron(R) J4125 CPU @ 2.00GHz", false) <= 15f, "Celeron J is low power");
        Check(tdp("Intel(R) Atom(TM) x5-Z8350  CPU @ 1.44GHz", true) <= 15f, "Atom is low power");
        Check(tdp("Intel(R) Core(TM) i5-8200Y CPU @ 1.30GHz", true) <= 9f, "Y class");
        Check(tdp("Intel(R) Core(TM) m3-7Y30 CPU @ 1.00GHz", true) <= 9f, "Core m is Y class");
        Check(tdp("Intel(R) Celeron(R) 7305", true) <= 15f, "mobile Celeron is low power");
        Check(tdp("AMD Ryzen AI 9 HX 370 w/ Radeon 890M", true) == 55f, "standalone HX token is HX class");
        Check(tdp("AMD Ryzen AI 7 350 w/ Radeon 860M", true) == 28f, "Ryzen AI 7 without HX/HS is a 28 W part");
        Check(tdp("AMD Ryzen AI 9 365 w/ Radeon 880M", true) == 28f, "Ryzen AI 9 without HX is not a desktop part");
        Check(tdp("AMD Ryzen 9 8945HS w/ Radeon 780M Graphics", true) == 45f, "Ryzen 9 HS stays H class");
        Check(tdp("Intel(R) Core(TM) i7-10700 CPU @ 2.90GHz", true) == 45f, "a laptop never gets a desktop power class");
        Check(tdp("13th Gen Intel(R) Core(TM) i9-13900K", true) == 45f, "a laptop with a desktop name is capped");
        Check(tdp("AMD RYZEN AI MAX+ 395 w/ Radeon 8060S", true) == 55f, "Ryzen AI Max is a 55 W part");
        Check(tdp("Intel(R) Pentium(R) Gold 7505 @ 2.00GHz", false) == 15f, "mobile Pentium Gold is low power even without PCSystemType");
        Check(tdp("Intel(R) Celeron(R) G6900", false) == 65f && tdp("Intel(R) Pentium(R) Gold G7400", false) == 65f, "desktop Celeron/Pentium keep the desktop default");
        Check(tdp("AMD Ryzen 7 8700G w/ Radeon 780M Graphics", false) == 65f, "desktop APU keeps the desktop default");
        Check(tdp("Intel(R) Core(TM) i9-14900HX", true) == 55f, "i9 HX is HX class");
        Check(tdp("Intel(R) N100", true) == 10f && tdp("Intel(R) Core(TM) i5-8200Y CPU @ 1.30GHz", true) == 7f, "low power classes are pinned");
    }

    static void LaptopFanChecks()
    {
        Check(Ec.FirmwareLabel("15K1IMS1.101") == "15K1IMS1.101", "MSI version");
        Check(Ec.FirmwareLabel("16S6EMS1.1") == "16S6EMS1.1", "MSI family");
        foreach (string value in new[] { null, "15K1IMS", "PRIVATE", "15K1IMS1.1\n", "15K1IMS1.1@A", "15K1IMS1.101X" })
            Check(Ec.FirmwareLabel(value) == null, "discard unexpected EC payload");
        Check(Fan.WmiReason(new UnauthorizedAccessException("PRIVATE")) == "access-denied", "WMI denied");
        Check(Fan.WmiReason(new Exception("PRIVATE")) == "wmi-error", "never export exception text");
        bool prior = UiText.English;
        try
        {
            var snapshot = new SystemSnapshot { CpuFanAvailable = true, CpuFanRpm = 0,
                GpuFanAvailable = true, GpuFanRpm = -1, GpuFanPercent = 47 };
            var info = new ReportState { CpuFanSource = "Lenovo WMI", GpuFanSource = "NVAPI",
                LenovoStatus = "V3  feature  CPU=ok GPU=invalid-sample" };
            UiText.English = false;
            string report = HardwareReport.Format(snapshot, info, "--");
            Check(report.Contains("Fan kaynağı") && report.Contains("CPU=Lenovo WMI  GPU=NVAPI"), "mixed sources");
            Check(report.Contains("OK (0 RPM)") && report.Contains("OK (47%)"), "stop and percent");
            Check(report.Contains(info.LenovoStatus) && !report.Contains("MSI EC"), "Lenovo branch only");
            UiText.English = true;
            snapshot.GpuFanAvailable = false;
            info.CpuFanSource = "MSI EC";
            info.LenovoStatus = null;
            info.MsiStatus = "15K1IMS1.101  mutex-busy";
            report = HardwareReport.Format(snapshot, info, "--");
            Check(report.Contains("Fan source") && report.Contains("CPU=MSI EC  GPU=--") && !report.Contains("NVAPI"), "no stale source");
            Check(report.Contains(info.MsiStatus) && !report.Contains("Lenovo WMI"), "MSI branch only");
        }
        finally { UiText.English = prior; }
        foreach (string key in new[] { "Fan_Id", "FanCount", "FanMode", "FanTable", "FanStatus", "CPUFanSpeedPercent", "CPUFanTargetSpeed", "GPUFanSpeedStep", "FanSpeed" })
            Check(Fan.LenovoField(key) == 0, "reject " + key);
        Check(Fan.LenovoField("CPU_FAN_RPM") == 1 && Fan.LenovoField("GpuFanSpeed") == 2, "named channels");
        foreach (object raw in new object[] { null, true, "3000", new int[1], 1, 99, 299, -1, 12001, ulong.MaxValue })
            Check(Fan.LenovoRpm(raw) == -1, "invalid Lenovo fan sample " + raw);
        Check(Fan.LenovoRpm(0u) == 0 && Fan.LenovoRpm((ushort)300) == 300 && Fan.LenovoRpm(12000) == 12000, "Lenovo rpm boundaries");
        var shared = Fan.MapLenovoFan(4, 1);
        Check(Fan.LenovoGeneration(shared) == 0, "ambiguous single Fan_Id");
        Check(Fan.LenovoGeneration(Fan.MapLenovoFan(0, 0) | Fan.MapLenovoFan(0, 1)) == 1, "Lenovo V1");
        Check(Fan.LenovoGeneration(shared | Fan.MapLenovoFan(3, 0)) == 2, "Lenovo V2");
        Check(Fan.LenovoGeneration(shared | Fan.MapLenovoFan(5, 2)) == 3, "Lenovo V3");
        Check(Fan.LenovoRequestId(false, false) == 0 && Fan.LenovoRequestId(false, true) == 1, "Lenovo fan IDs");
        Check(Fan.LenovoRequestId(true, false) == 0x04030001 && Fan.LenovoRequestId(true, true) == 0x04030002, "Lenovo feature IDs");
        Check(Ec.CyborgFirmware(true, "15K1IMS1.101"), "Cyborg firmware family");
        Check(!Ec.CyborgFirmware(false, "15K1IMS1.101") && !Ec.CyborgFirmware(true, "15H2IMS1.101"), "MSI host and firmware guards");
        Check(!Ec.CyborgFirmware(true, null) && !Ec.CyborgFirmware(true, "15K1IMS"), "partial EC read");
        Check(Ec.DecodeMsiRpm(120) == 4000 && Ec.DecodeMsiRpm(0) == 0, "MSI period and stop");
        Check(Ec.DecodeMsiRpm(47) == -1 && Ec.DecodeMsiRpm(1601) == -1 && Ec.DecodeMsiRpm(65535) == -1, "MSI invalid period");
    }

    static void SensorGuardChecks()
    {
        var metric = new SensorMetric("test", "CPU", "test");
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0f, 200f, 255f })
        {
            metric.UpdateTemp(42, "live");
            int count = metric.History.Count;
            metric.UpdateTemp(bad, "bad");
            Check(!metric.Available && metric.Subtitle == "" && metric.History.Count == count, "drop stale temperature " + bad);
            Check(metric.AvgC == 42 && metric.MaxC == 42 && metric.MinC == 42, "invalid temperature excluded");
        }
        metric.UpdateTemp(111, "load");
        Check(metric.Available && metric.MaxC == 111 && metric.CurrentC == 111, "retain real thermal surge");
        var snap = new SystemSnapshot();
        var samples = new RamSamples();
        samples.Add(0, 37); samples.Add(1, 39);
        snap.UpdateRamTemps(39, samples);
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, 255f })
        {
            snap.UpdateRamTemps(bad, samples);
            Check(!snap.RamTempAvailable && !snap.MultipleRamTemps && snap.RamTempC == 0 &&
                snap.RamDetails == null && snap.RamUnitText == "--", "discard invalid DIMM aggregate");
        }
        snap.UpdateRamTemps(39, samples);
        Check(snap.MultipleRamTemps && snap.RamDegrees == "37°/39°", "DIMM recovery");

        const ulong gb = 1UL << 30;
        Check(snap.SetNvmlVram(6*gb, 3*gb, 3*gb) && snap.VramPercent == 50, "NVML half full");
        Check(!snap.SetNvmlVram(6*gb, 7*gb, 0) && !snap.VramAvailable && snap.VramPercent == 0 &&
            snap.VramTotalGb == 0 && snap.VramUsedGb == 0, "NVML impossible usage clears old sample");
        Check(!snap.SetNvmlVram(0, 0, 0) && !snap.SetNvmlVram(6*gb, 0, ulong.MaxValue) &&
            !snap.SetNvmlVram(ulong.MaxValue, 0, 0), "NVML API failure and sentinels");
        Check(!snap.SetNvmlVram(6*gb, 4*gb, 4*gb), "NVML conflicting free and used");
        Check(snap.SetNvmlVram(6*gb, 0, 6*gb) && snap.VramAvailable && snap.VramPercent == 0, "NVML empty");
        Check(snap.SetNvmlVram(6*gb, 6*gb, 0) && snap.VramPercent == 100, "NVML full");

        foreach (object raw in new object[] { null, DBNull.Value, false, "0", 1, 99, -1, float.NaN,
            0.25, double.PositiveInfinity, 12001, 65535, ulong.MaxValue })
            Check(Fan.WmiFanRpm(raw) == -1, "invalid WMI RPM " + raw);
        Check(Fan.WmiFanRpm(0f) == 0 && Fan.WmiFanRpm(100u) == 100 && Fan.WmiFanRpm(220.7) == 221 &&
            Fan.WmiFanRpm(12000) == 12000, "stopped, slow and fast fans");
        Check(NativeSensorEngine.FitsHwInfo(336, 44, 292, 1) && NativeSensorEngine.FitsHwInfo(2704, 2048, 328, 2), "SM2 complete");
        Check(!NativeSensorEngine.FitsHwInfo(335, 44, 292, 1) && !NativeSensorEngine.FitsHwInfo(336, 43, 292, 1) &&
            !NativeSensorEngine.FitsHwInfo(4096, 44, uint.MaxValue, 2), "SM2 truncated, header overlap and overflow");
        Check(NativeSensorEngine.FitsAfterburner(1328, 24, 1304, 1), "MAHM complete");
        Check(!NativeSensorEngine.FitsAfterburner(1327, 24, 1304, 1) && !NativeSensorEngine.FitsAfterburner(4096, 24, 1303, 1) &&
            !NativeSensorEngine.FitsAfterburner(4096, 24, uint.MaxValue, 2), "MAHM invalid bounds");
    }

    static void StudioChecks()
    {
        bool english = UiText.English;
        foreach (bool en in new[] { false, true })
        {
            UiText.English = en;
            var s = new SystemSnapshot { Gpu = new SensorMetric("gpu", "GPU", "RTX") };
            s.Gpu.SetUnavailable("unsupported");
            Check(PanelDashboardRenderer.StudioGpuText(s) == (en ? "No data" : "Veri yok"), "missing temperature");
            s.Gpu.SetUnavailable("Uyku modunda");
            Check(PanelDashboardRenderer.StudioGpuText(s) == (en ? "Sleeping" : "Uykuda"), "D3");
            s.GpuProblemCode = 43;
            Check(PanelDashboardRenderer.StudioGpuText(s) == (en ? "Code 43" : "Kod 43"), "Windows status wins");
            s.GpuProblemCode = 0;
            s.Gpu.UpdateTemp(42, "");
            Check(PanelDashboardRenderer.StudioGpuText(s) == "42°C", "wake temperature");
        }
        UiText.English = english;
        using (var rotor = PanelDashboardRenderer.CreateStudioRotor())
        {
            PointF[] points = rotor.PathPoints;
            Check(points.Length == 7 * 7, "seven curved fan blades");
            for (int i = 0; i < 7; i++)
            {
                double angle = i * 2 * Math.PI / 7;
                bool aligned = true;
                for (int j = 0; j < 7; j++)
                {
                    PointF p = points[j], q = points[i * 7 + j];
                    double x = p.X * Math.Cos(angle) - p.Y * Math.Sin(angle);
                    double y = p.X * Math.Sin(angle) + p.Y * Math.Cos(angle);
                    aligned &= Math.Abs(q.X - x) < .001 && Math.Abs(q.Y - y) < .001;
                }
                Check(aligned, "concentric blade " + i);
            }
        }
    }

    static void UpdateChecks()
    {
        Check(UpdateChecker.IsNewerVersion("1.0.0", "git-aaa111111111", "v1.0.1"), "patch bump newer");
        Check(UpdateChecker.IsNewerVersion("1.0.0", "git-aaa111111111", "v1.1.0"), "minor bump newer");
        Check(!UpdateChecker.IsNewerVersion("1.0.0", "git-aaa111111111", "v1.0.0"), "same version not newer");
        Check(!UpdateChecker.IsNewerVersion("1.0.1", "git-aaa111111111", "v1.0.0"), "older version rejected");
        Check(UpdateChecker.IsNewerVersion("1.0.0", "git-aaa111111111", "v1.0.0-git-bbb222222222"), "different git build tag newer");
        Check(!UpdateChecker.IsNewerVersion("1.0.0", "git-aaa111111111", "v1.0.0-git-aaa111111111"), "same git build tag up to date");
        Check(UpdateChecker.IsTrustedDownloadUrl("https://github.com/ibrahim4505/Vitals/releases/download/v1.0.1/Vitals.zip"), "trusted GitHub download");
        Check(!UpdateChecker.IsTrustedDownloadUrl("https://evil.example.com/Vitals.exe"), "reject untrusted host");

        string sampleJson = "{\"tag_name\":\"v1.0.1\",\"html_url\":\"https://github.com/ibrahim4505/Vitals/releases/tag/v1.0.1\",\"assets\":[{\"browser_download_url\":\"https://github.com/ibrahim4505/Vitals/releases/download/v1.0.1/Vitals-PC-v1.0.1.zip\"}]}";
        UpdateInfo parsed = UpdateChecker.ParseReleaseJson(sampleJson);
        Check(parsed != null && parsed.Tag == "v1.0.1" && parsed.IsZip && parsed.DownloadUrl.EndsWith(".zip"), "parse zip release");

        string badHostJson = "{\"tag_name\":\"v1.0.2\",\"assets\":[{\"browser_download_url\":\"https://other.invalid/Vitals.exe\"}]}";
        UpdateInfo badParsed = UpdateChecker.ParseReleaseJson(badHostJson);
        Check(badParsed != null && badParsed.DownloadUrl == null, "ignore untrusted asset url");

        byte[] fakePe = new byte[220 * 1024];
        fakePe[0] = (byte)'M'; fakePe[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(fakePe, 0x3C);
        fakePe[0x80] = (byte)'P'; fakePe[0x81] = (byte)'E';
        BitConverter.GetBytes((ushort)0x8664).CopyTo(fakePe, 0x84); // IMAGE_FILE_MACHINE_AMD64
        BitConverter.GetBytes((ushort)0x020B).CopyTo(fakePe, 0x98); // PE32+ Optional Header Magic
        UpdateInfo redir = UpdateChecker.ParseRedirectLocation("https://github.com/ibrahim4505/Vitals/releases/tag/v0.5.2");
        Check(redir != null && redir.Tag == "v0.5.2" && redir.DownloadUrl == "https://github.com/ibrahim4505/Vitals/releases/download/v0.5.2/Vitals.exe" && !redir.IsZip, "parse redirect tag");
        Check(UpdateChecker.ParseRedirectLocation("https://github.com/ibrahim4505/Vitals/releases") == null, "ignore non-tag redirect");
        string issueUrl = HardwareReport.BuildIssueUrl(
            "VITALS PC  v0.5.3 Beta  /  Donanım raporu\r\nCihaz modeli           ASUS TUF F15\r\n", false);
        Check(issueUrl.StartsWith("https://github.com/ibrahim4505/Vitals/issues/new?title="), "GitHub issues target");
        Check(issueUrl.Contains("ASUS%20TUF%20F15") && issueUrl.Contains("&body="), "issue title and body encoded");
        string issueEn = HardwareReport.BuildIssueUrl(
            "VITALS PC  v0.5.3 Beta  /  Hardware report\r\nDevice model           --\r\n", true);
        Check(issueEn.Contains("Sensor%20%2F%20hardware%20report") && !issueEn.Contains("--&body="), "omit placeholder model from title");
        bool fanEng = UiText.English;
        try
        {
            var fs = new SystemSnapshot { GpuFanAvailable = true, GpuFanRpm = 1850, GpuFanPercent = 48 };
            UiText.English = false;
            Check(PanelDashboardRenderer.FormatGpuFan(fs) == "1850 RPM · %48", "TR GPU fan RPM + real percent");
            UiText.English = true;
            Check(PanelDashboardRenderer.FormatGpuFan(fs) == "1850 RPM · 48%", "EN GPU fan RPM + real percent");
            fs.GpuFanPercent = -1;
            Check(PanelDashboardRenderer.FormatGpuFan(fs) == "1850 RPM", "RPM-only hides percent");
            fs.GpuFanRpm = -1; fs.GpuFanPercent = 52;
            Check(PanelDashboardRenderer.FormatGpuFan(fs) == "FAN 52%", "percent-only GPU fan");
            var fRep = HardwareReport.Format(new SystemSnapshot { GpuFanAvailable = true, GpuFanRpm = 1850, GpuFanPercent = 48 }, new ReportState(), "--");
            Check(fRep.Contains("OK (1850 RPM (48%))"), "report shows GPU fan RPM and percent");
        }
        finally { UiText.English = fanEng; }
        Check(UpdateChecker.IsValidPe64(fakePe), "valid PE64 AMD64 header");
        BitConverter.GetBytes((ushort)0x014C).CopyTo(fakePe, 0x84); // x86 I386
        Check(!UpdateChecker.IsValidPe64(fakePe), "reject x86 PE32 machine in IsValidPe64");
        BitConverter.GetBytes((ushort)0x8664).CopyTo(fakePe, 0x84);
        BitConverter.GetBytes((ushort)0x010B).CopyTo(fakePe, 0x98); // PE32 Optional Magic
        Check(!UpdateChecker.IsValidPe64(fakePe), "reject PE32 optional header magic in IsValidPe64");
        BitConverter.GetBytes((ushort)0x020B).CopyTo(fakePe, 0x98);
        fakePe[0] = 0;
        Check(!UpdateChecker.IsValidPe64(fakePe), "reject corrupt binary");
    }

    static NativeSensorEngine.DisplayAdapter Adapter(string id, string name, int power, uint problem = 0, int bus = -1)
    {
        return new NativeSensorEngine.DisplayAdapter { InstanceId = id, Name = name, Power = power, Problem = problem, Bus = bus };
    }

    // Startup must not wake an Optimus dGPU that Windows already reports in D1..D3 (measured on FX506HM:
    // WMI Win32_VideoController and nvmlInit_v2 both moved the GPU from D3 to D0).
    static void OptimusStartupChecks()
    {
        const string Nv = @"PCI\VEN_10DE&DEV_2520&SUBSYS_16F21043&REV_A1\4&f03c69c&0&0008";
        const string Nv2 = @"PCI\VEN_10DE&DEV_2786&SUBSYS_00000000&REV_A1\4&1&0&0010";
        const string Intel = @"PCI\VEN_8086&DEV_9A68&SUBSYS_16F21043&REV_01\3&11583659&0&10";
        const string Amd = @"PCI\VEN_1002&DEV_7480&SUBSYS_00000000&REV_C7\4&2&0&0008";
        var optimusD3 = new[] { Adapter(Intel, "Intel(R) UHD Graphics", 1), Adapter(Nv, "NVIDIA GeForce RTX 3060 Laptop GPU", 4, 0, 1) };

        Check(NativeSensorEngine.FindSingleNvidia(optimusD3) == 1, "single NVIDIA adapter found among iGPU + dGPU");
        Check(NativeSensorEngine.FindSingleNvidia(new[] { Adapter(Intel, "Intel", 1) }) == -1, "no NVIDIA adapter");
        Check(NativeSensorEngine.FindSingleNvidia(new[] { Adapter(Nv, "A", 1), Adapter(Nv2, "B", 1) }) == -1, "two NVIDIA adapters are never guessed");
        Check(NativeSensorEngine.FindSingleNvidia(null) == -1, "null adapter list");

        Check(NativeSensorEngine.ShouldDeferNvidiaInit(false, optimusD3), "laptop dGPU in D3 defers NVML/NVAPI");
        foreach (int p in new[] { 2, 3 })
            Check(NativeSensorEngine.ShouldDeferNvidiaInit(false, new[] { Adapter(Intel, "Intel", 1), Adapter(Nv, "NVIDIA", p) }), "laptop dGPU in D" + (p - 1) + " defers");
        Check(!NativeSensorEngine.ShouldDeferNvidiaInit(false, new[] { Adapter(Intel, "Intel", 1), Adapter(Nv, "NVIDIA", 1) }), "awake D0 dGPU starts NVML immediately");
        Check(!NativeSensorEngine.ShouldDeferNvidiaInit(false, new[] { Adapter(Intel, "Intel", 1), Adapter(Nv, "NVIDIA", 0) }), "unknown power keeps the previous immediate start");
        Check(!NativeSensorEngine.ShouldDeferNvidiaInit(true, new[] { Adapter(Nv, "NVIDIA", 4) }), "desktop never defers");
        Check(!NativeSensorEngine.ShouldDeferNvidiaInit(false, new[] { Adapter(Intel, "Intel", 1), Adapter(Nv, "NVIDIA", 4, 43) }), "stopped adapter (code 43) keeps the Windows GPU path");
        Check(!NativeSensorEngine.ShouldDeferNvidiaInit(false, new[] { Adapter(Nv, "A", 4), Adapter(Nv2, "B", 4) }), "dual NVIDIA in D3 keeps the previous start");
        Check(!NativeSensorEngine.ShouldDeferNvidiaInit(false, new[] { Adapter(Amd, "AMD Radeon RX 7600S", 4), Adapter(Intel, "Intel", 1) }), "non-NVIDIA dGPU never takes the NVIDIA path");
        Check(!NativeSensorEngine.ShouldDeferNvidiaInit(false, new NativeSensorEngine.DisplayAdapter[0]), "empty inventory");

        Check(NativeSensorEngine.CleanNvidiaName("NVIDIA GeForce RTX 3060 Laptop GPU") == "GeForce RTX 3060 Laptop GPU", "CM name matches the NVML display name");
        Check(NativeSensorEngine.CleanNvidiaName("  ") == "GPU" && NativeSensorEngine.CleanNvidiaName(null) == "GPU", "empty CM name falls back to GPU");
        Check(NativeSensorEngine.CleanDeviceDescription("@oem63.inf,%nvidia_dev.2520%;NVIDIA GeForce RTX 3060 Laptop GPU") == "NVIDIA GeForce RTX 3060 Laptop GPU", "indirect DeviceDesc string resolved");
        Check(NativeSensorEngine.CleanDeviceDescription("Intel(R) UHD Graphics\0") == "Intel(R) UHD Graphics", "plain DeviceDesc kept");
        Check(NativeSensorEngine.CleanDeviceDescription("@oem63.inf,%key%") == "" && NativeSensorEngine.CleanDeviceDescription(null) == "", "unresolvable DeviceDesc is empty");

        Check(NativeSensorEngine.ProblemFromStatus(0, 0x01806400, 43) == 43, "DN_HAS_PROBLEM reports the problem code");
        Check(NativeSensorEngine.ProblemFromStatus(0, 0x0180600A, 43) == 0, "no DN_HAS_PROBLEM means code 0 like WMI");
        Check(NativeSensorEngine.ProblemFromStatus(13, 0x400, 22) == 0, "failed status query is not a problem code");

        byte[] pd = new byte[64];
        BitConverter.GetBytes(4).CopyTo(pd, 4);
        Check(NativeSensorEngine.PowerStateFromData(pd, 0, 3, 56) == 4, "CM_POWER_DATA D3");
        Check(NativeSensorEngine.PowerStateFromData(pd, 13, 3, 56) == 0 && NativeSensorEngine.PowerStateFromData(pd, 0, 1, 56) == 0 &&
              NativeSensorEngine.PowerStateFromData(pd, 0, 3, 4) == 0, "failed, wrong-type or short power data is unknown");
        BitConverter.GetBytes(5).CopyTo(pd, 4);
        Check(NativeSensorEngine.PowerStateFromData(pd, 0, 3, 56) == 0, "out-of-range power state is unknown");

        DeferredGateChecks();
    }

    static void DeferredGateChecks()
    {
        long hz = Stopwatch.Frequency, t = 1000 * hz;
        bool start;
        var gate = new NativeSensorEngine.DeferredNvidiaGate();
        Check(!gate.Observe(t, 4, out start) && !start, "deferred gate waits in D3");
        Check(gate.Observe(t + hz / 2, 0, out start) && !start, "one failed CM read after D3 does not start NVML (re-locate once)");
        Check(!gate.Observe(t + hz, 0, out start) && !start, "re-locate is requested once per unknown run");
        Check(!gate.Observe(t + 2 * hz, 4, out start) && !start, "power data back in D3 keeps waiting");
        Check(gate.Observe(t + 3 * hz, 0, out start) && !start, "a new unknown run re-locates again");
        Check(!gate.Observe(t + 3 * hz + NativeSensorEngine.DeferredNvidiaGate.UnknownGraceSeconds * hz - 1, 0, out start) && !start, "unknown below the grace period waits");
        gate.Observe(t + 3 * hz + NativeSensorEngine.DeferredNvidiaGate.UnknownGraceSeconds * hz, 0, out start);
        Check(start, "persistently unknown power falls back to the previous immediate start");

        gate = new NativeSensorEngine.DeferredNvidiaGate();
        gate.Observe(t, 1, out start);
        Check(start, "D0 starts NVML at once");
        Check(!gate.InitFailed(t), "first deferred NVML failure is retried");
        gate.Observe(t + hz, 1, out start);
        Check(!start, "retry waits for the retry interval");
        gate.Observe(t + NativeSensorEngine.DeferredNvidiaGate.RetrySeconds * hz, 1, out start);
        Check(start, "retry runs on a later D0 poll");
        Check(!gate.InitFailed(t + 5 * hz), "second failure still retried");
        gate.Observe(t + 6 * hz, 4, out start);
        Check(!start, "no retry while the dGPU sleeps again");
        Check(gate.InitFailed(t + 20 * hz) && gate.Failures == NativeSensorEngine.DeferredNvidiaGate.MaxInitAttempts, "third failure gives up like a startup failure");
    }

    // Removal callback timed out on the poll lock (NVML not released), then the adapter came back before
    // the poll serviced the removal: the return must not keep the pre-removal NVML handle.
    // Astra (ea102fb): 40 C/20 W held, 41 C/85 W published, then the 40 C/20 W pair again is skipped. The skipped
    // reading must not leave 85 W standing; the other readings keep their values.
    static void SnapshotSkipChecks()
    {
        var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var t = typeof(NativeSensorEngine);
        var engine = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t);
        var snap = new SystemSnapshot();
        t.GetProperty("Snapshot").GetSetMethod(true).Invoke(engine, new object[] { snap });
        snap.GpuPowerWatts = 85f;
        snap.GpuPowerAvailable = true;
        snap.GpuLoadPercent = 37f;
        snap.GpuLoadAvailable = true;
        t.GetField("_gpuPowerHistCount", bf).SetValue(engine, 5);
        t.GetMethod("ApplySnapshotPairSkip", bf).Invoke(engine, null);
        Check(!snap.GpuPowerAvailable && snap.GpuPowerWatts == 0f, "skipped snapshot pair does not leave the last power value standing");
        Check((int)t.GetField("_gpuPowerHistCount", bf).GetValue(engine) == 0, "skipped snapshot pair resets the power history");

        // Astra (a8bd7c1, fake-driver run): load 100 %, 1800 MHz, 4 GB VRAM and the NVML fan cache stayed on screen
        // through a skipped pair. Every NVML-derived value is withdrawn; the ASUS ACPI/EC fan RPM, the GPU temperature,
        // its history and the power statistics stay.
        var e2 = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t);
        var s2 = new SystemSnapshot { GpuPowerStats = new RunningStats(), CpuPowerStats = new RunningStats(), Gpu = new SensorMetric("gpu", "GPU", "test") };
        t.GetProperty("Snapshot").GetSetMethod(true).Invoke(e2, new object[] { s2 });
        s2.GpuPowerWatts = 85f; s2.GpuPowerAvailable = true; s2.GpuPowerStats.Record(85f);
        s2.GpuLoadPercent = 100f; s2.GpuLoadAvailable = true;
        s2.GpuClockMhz = 1800; s2.GpuClockAvailable = true;
        s2.VramClockMhz = 7000; s2.VramClockAvailable = true;
        s2.VramUsedGb = 4; s2.VramTotalGb = 6; s2.VramPercent = 66; s2.VramAvailable = true;
        s2.GpuHotSpotC = 88f; s2.GpuHotSpotAvailable = true; s2.GpuHotSpotSource = "NVAPI";
        s2.GpuVramTempC = 80f; s2.GpuVramTempAvailable = true; s2.GpuVramTempSource = "NVAPI";
        s2.Gpu.UpdateTemp(41f, "Yük: %100  •  85.0 W");
        s2.GpuFanRpm = 3200; s2.GpuFanPercent = 80; s2.GpuFanAvailable = true;
        t.GetField("_nvmlFanPercent", bf).SetValue(e2, 80);
        t.GetField("_gpuFanPctFromNvml", bf).SetValue(e2, true);
        t.GetMethod("ApplySnapshotPairSkip", bf).Invoke(e2, null);
        Check(!s2.GpuLoadAvailable && s2.GpuLoadPercent == 0f, "skip: GPU load withdrawn");
        Check(!s2.GpuClockAvailable && s2.GpuClockMhz == 0 && !s2.VramClockAvailable && s2.VramClockMhz == 0, "skip: core and memory clocks withdrawn");
        Check(!s2.VramAvailable && s2.VramUsedGb == 0, "skip: VRAM use withdrawn");
        Check(!s2.GpuHotSpotAvailable && !s2.GpuVramTempAvailable, "skip: Hot Spot and VRAM temperature withdrawn");
        Check((int)t.GetField("_nvmlFanPercent", bf).GetValue(e2) == -1 && s2.GpuFanPercent == -1, "skip: NVML fan percent withdrawn");
        Check(s2.GpuFanAvailable && s2.GpuFanRpm == 3200, "skip: ASUS ACPI/EC fan RPM kept");
        Check(s2.Gpu.Subtitle == "", "skip: GPU subtitle with load/power/VRAM text withdrawn");
        Check(s2.Gpu.Available && s2.Gpu.History.Count == 1, "skip: GPU temperature and its history kept, no sample added");
        Check(s2.GpuPowerStats.HasStats && s2.GpuPowerStats.Max == 85f && s2.GpuPowerStats.Avg == 85f, "skip: power statistics kept, no sample added");
        // A fan percent from another source (NVAPI/ADL/HWiNFO) is not NVML-derived and stays.
        var e3 = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t);
        var s3 = new SystemSnapshot { GpuPowerStats = new RunningStats(), CpuPowerStats = new RunningStats(), Gpu = new SensorMetric("gpu", "GPU", "test") };
        t.GetProperty("Snapshot").GetSetMethod(true).Invoke(e3, new object[] { s3 });
        s3.GpuFanRpm = -1; s3.GpuFanPercent = 45; s3.GpuFanAvailable = true;
        t.GetMethod("ApplySnapshotPairSkip", bf).Invoke(e3, null);
        Check(s3.GpuFanAvailable && s3.GpuFanPercent == 45, "skip: fan percent from a non-NVML source kept");

        // Astra (ecf4994, 100 ms polls): the first valid read after a skip republished 60/65 C from the NVAPI 850 ms
        // thermal cache although the GPU read 49/52 C. A skip empties the NVAPI and HWiNFO/Afterburner temperature
        // caches; channel discovery, retry counters and the query rate limit stay.
        var nvt = typeof(NvApiFanReader);
        var nv = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(nvt);
        nvt.GetField("_cachedHasHotSpot", bf).SetValue(nv, true);
        nvt.GetField("_cachedHotSpotC", bf).SetValue(nv, 60f);
        nvt.GetField("_cachedHasVramTemp", bf).SetValue(nv, true);
        nvt.GetField("_cachedVramTempC", bf).SetValue(nv, 65f);
        nvt.GetField("_lastThermalTicks", bf).SetValue(nv, 12345L);
        nvt.GetField("_thermalProbed", bf).SetValue(nv, true);
        nvt.GetField("_thermalMask", bf).SetValue(nv, 3u);
        t.GetField("_nvApiFan", bf).SetValue(e3, nv);
        t.GetField("_cachedFbHasHs", bf).SetValue(e3, true);
        t.GetField("_cachedFbHsC", bf).SetValue(e3, 60f);
        t.GetField("_cachedFbHasVramT", bf).SetValue(e3, true);
        t.GetField("_cachedFbVramTC", bf).SetValue(e3, 65f);
        t.GetMethod("ApplySnapshotPairSkip", bf).Invoke(e3, null);
        Check(!(bool)nvt.GetField("_cachedHasHotSpot", bf).GetValue(nv) && !(bool)nvt.GetField("_cachedHasVramTemp", bf).GetValue(nv),
            "skip: NVAPI Hot Spot / VRAM temperature cache emptied");
        Check((long)nvt.GetField("_lastThermalTicks", bf).GetValue(nv) == 12345L && (bool)nvt.GetField("_thermalProbed", bf).GetValue(nv)
            && (uint)nvt.GetField("_thermalMask", bf).GetValue(nv) == 3u, "skip: NVAPI rate limit and channel discovery kept");
        Check(!(bool)t.GetField("_cachedFbHasHs", bf).GetValue(e3) && !(bool)t.GetField("_cachedFbHasVramT", bf).GetValue(e3),
            "skip: HWiNFO/Afterburner temperature cache emptied");
    }

    static void NvidiaReturnChecks()
    {
        var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var t = typeof(NativeSensorEngine);
        var engine = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t);
        t.GetField("_gpuPoll", bf).SetValue(engine, new NativeSensorEngine.GpuPollPolicy());
        t.GetField("_nvmlInitialized", bf).SetValue(engine, true);
        t.GetField("_nvmlDevice", bf).SetValue(engine, new IntPtr(777));
        t.GetField("_nvidiaRemoved", bf).SetValue(engine, true);
        t.GetMethod("ResetForNvidiaReturn", bf).Invoke(engine, null);
        Check(!(bool)t.GetField("_nvidiaRemoved", bf).GetValue(engine), "adapter return clears the removal");
        Check(!(bool)t.GetField("_nvmlInitialized", bf).GetValue(engine)
            && (IntPtr)t.GetField("_nvmlDevice", bf).GetValue(engine) == IntPtr.Zero,
            "adapter return after a timed-out removal drops the pre-removal NVML handle");
        // Reviewer round 1: the abandoned init must be shut down once the driver is back, or NVML's init count
        // never reaches zero and nvmlInit_v2 keeps the state of the adapter instance that went away.
        Check((int)t.GetField("_nvmlAbandoned", bf).GetValue(engine) == 0, "abandoned NVML init is shut down on the return");
        t.GetField("_nvmlInitialized", bf).SetValue(engine, true);
        t.GetMethod("AbandonUnreleasedNvidiaSession", bf).Invoke(engine, null);
        Check((int)t.GetField("_nvmlAbandoned", bf).GetValue(engine) == 1, "abandoning a live NVML init is counted");

        // Astra (ea102fb): a failed nvmlShutdown must not count as a balanced init, must be visible, and must not be
        // retried without bound. Three abandoned inits, the driver returns 999 on the first shutdown.
        int calls = 0;
        t.GetField("_nvmlShutdownHook", bf).SetValue(engine, new Func<int>(() => { calls++; return 999; }));
        t.GetField("_nvmlAbandoned", bf).SetValue(engine, 3);
        t.GetMethod("ResetForNvidiaReturn", bf).Invoke(engine, null);
        Check(calls == 1, "failed nvmlShutdown is not retried in a loop: " + calls + " calls");
        Check((string)t.GetField("_nvmlShutdownResult", bf).GetValue(engine) == "rc=999 left=3 ok=0",
            "failed nvmlShutdown is reported with its code and the unbalanced count: " + t.GetField("_nvmlShutdownResult", bf).GetValue(engine));
        Check((int)t.GetField("_nvmlAbandoned", bf).GetValue(engine) == 0, "failed nvmlShutdown is not retried at the next return");
        calls = 0;
        t.GetField("_nvmlShutdownHook", bf).SetValue(engine, new Func<int>(() => { calls++; return 0; }));
        t.GetField("_nvmlAbandoned", bf).SetValue(engine, 2);
        t.GetMethod("ResetForNvidiaReturn", bf).Invoke(engine, null);
        Check(calls == 2 && (string)t.GetField("_nvmlShutdownResult", bf).GetValue(engine) == "ok=2",
            "successful nvmlShutdown balances every abandoned init");
        calls = 0;
        t.GetField("_nvmlShutdownHook", bf).SetValue(engine, new Func<int>(() => { calls++; return 1; }));
        t.GetField("_nvmlAbandoned", bf).SetValue(engine, 2);
        t.GetMethod("ResetForNvidiaReturn", bf).Invoke(engine, null);
        Check(calls == 1 && (string)t.GetField("_nvmlShutdownResult", bf).GetValue(engine) == "uninitialized after 0",
            "NVML_ERROR_UNINITIALIZED ends the balancing: the count is already zero");
    }

    static FpsTracker NewFpsTracker()
    {
        var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var ft = (FpsTracker)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(FpsTracker));
        Action<string, object> set = (n, v) => typeof(FpsTracker).GetField(n, bf).SetValue(ft, v);
        set("_lock", new object()); set("_frameTicks", new long[8192]); set("_frameTimesMs", new float[72]);
        set("_lowBuf", new float[512]); set("_sortScratch", new float[512]); set("_tierLastTicks", new long[7]); set("_pendTicks", new long[7 * 128]); set("_pendCount", new int[7]); set("_pendBase", new long[7]); set("_pendKey", new ulong[7]); set("_pendMixed", new bool[7]);
        set("_surfKeys", new ulong[16]); set("_surfCounts", new int[16]); set("_surfTotalHits", new int[16]);
        set("_surfLastRate", new int[16]); set("_surfLastTicks", new long[16]); set("_surfPrevTicks", new long[16]);
        set("_surfFirstTicks", new long[16]); set("_surfOriginTicks", new long[16]); set("_foregroundPid", 4242u);
        return ft;
    }

    // Astra P1-4 (25c2de1 audit): 60 Hz kernel tier, runtime tier takes over for 1/5/30 s, a real 400 ms
    // stall, then the kernel tier returns. The frame time across the return is the stall, not the whole
    // time the kernel tier was silent.
    static void FpsTierReturnChecks()
    {
        long f = 10000000L, period = f / 60;
        int[] runtimeSeconds = { 1, 5, 30 };
        foreach (int secs in runtimeSeconds)
        {
            var ft = NewFpsTracker();
            long t = f;
            for (int i = 0; i < 120; i++) { t += period; ft.RecordPresentEvent(4242u, t, f, 3, 0xD3UL); }
            t += f / 2; // kernel tier silent long enough for the runtime tier to take over
            long end = t + secs * f;
            for (; t < end; t += period) ft.RecordPresentEvent(4242u, t, f, 1, 0xD1UL);
            long lastRuntime = t - period;
            long back = lastRuntime + f * 4 / 10; // real 400 ms stall
            float ms = ft.RecordPresentEvent(4242u, back, f, 3, 0xD3UL);
            Check(ms <= 401f, "kernel tier back after " + secs + " s of runtime frames: no " + ms.ToString("0") + " ms frame time beyond the 400 ms stall");
            float next = ft.RecordPresentEvent(4242u, back + period, f, 3, 0xD3UL);
            Check(next > 16f && next < 17.5f, "kernel cadence resumes after the return (" + next.ToString("0.0") + " ms)");
        }
    }

    // F-1/F-5: frames and events that FPS never sees must be counted, without changing what FPS counts.
    static void FpsLossCounterChecks()
    {
        long f = 10000000L, period = f / 60;
        var ft = NewFpsTracker();
        long t = f;
        for (int i = 0; i < 30; i++) { t += period; ft.RecordPresentEvent(4242u, t, f, 1, 0xD1UL); }
        Check(ft.LateFramesDropped == 0, "no late frame counted on an in-order stream");
        float late = ft.RecordPresentEvent(4242u, t - period / 2, f, 1, 0xD1UL);
        float dup = ft.RecordPresentEvent(4242u, t, f, 1, 0xD1UL);
        Check(late == 0f && dup == 0f, "late and duplicate frames are still dropped from FPS");
        Check(ft.LateFramesDropped == 2, "late and duplicate frames are counted (" + ft.LateFramesDropped + ")");
        float next = ft.RecordPresentEvent(4242u, t + period, f, 1, 0xD1UL);
        Check(next > 16f && next < 17.5f, "the stream continues unchanged after a late frame");
        ft.RecordPresentEvent(9999u, 1, f, 1, 0xD1UL);
        Check(ft.LateFramesDropped == 2, "frames of another process are not counted as late");
        ft.RecordPresentEvent(4242u, t + period - f / 1000, f, 3, 0xD3UL);
        Check(ft.LateFramesDropped == 2, "a copy of a frame on another tier is not counted as late");

        // Same stream with and without late/duplicate events: every counted frame time is identical.
        var clean = NewFpsTracker(); var noisy = NewFpsTracker();
        long q = f; bool same = true;
        for (int i = 0; i < 200; i++)
        {
            q += period + (i % 7) * (f / 2000);
            float a = clean.RecordPresentEvent(4242u, q, f, 1, 0xD1UL);
            float b = noisy.RecordPresentEvent(4242u, q, f, 1, 0xD1UL);
            if (i % 5 == 0) { noisy.RecordPresentEvent(4242u, q, f, 1, 0xD1UL); noisy.RecordPresentEvent(4242u, q - period / 3, f, 1, 0xD1UL); }
            if (a != b) same = false;
        }
        Check(same && noisy.LateFramesDropped == 80 && clean.LateFramesDropped == 0, "late events change only the counter, not the frame times");

        // What "late" counts, one kind of extra event at a time (Orion T-10): 300 frames, an extra event after each of
        // the last 100. The tier is compared, not the surface, and an equal timestamp is enough.
        long step = f / 60;
        Func<long, int, ulong, uint, long> extra = (delta, tier, surface, pid) =>
        {
            var x = NewFpsTracker(); long at = f; int intervals = 0;
            for (int i = 0; i < 300; i++)
            {
                at += step;
                if (x.RecordPresentEvent(4242u, at, f, 1, 1UL) > 0f) intervals++;
                if (i >= 200 && pid != 0) x.RecordPresentEvent(pid, at + delta, f, tier, surface);
            }
            Check(intervals == 299, "extra events do not cost a frame (" + delta + ", tier " + tier + ", surface " + surface + ")");
            return x.LateFramesDropped;
        };
        Check(extra(0, 1, 1UL, 0u) == 0, "late: nothing without extra events");
        Check(extra(-step / 2, 1, 1UL, 4242u) == 100 && extra(0, 1, 1UL, 4242u) == 100, "late: older and equal timestamps of the main surface");
        Check(extra(-step / 2, 1, 2UL, 4242u) == 100 && extra(0, 1, 2UL, 4242u) == 100, "late: older and equal timestamps of a helper surface in the same stream");
        Check(extra(step / 2, 1, 2UL, 4242u) == 0, "late: newer events of a helper surface are not counted");
        Check(extra(-step / 2, 3, 1UL, 4242u) == 0 && extra(-step / 2, 1, 1UL, 9999u) == 0, "late: another tier or process is not counted");

        Check(FpsTracker.FormatLossCounters(3, 2u, 1u, true) == "late=3 events=2 rtbuffers=1", "loss counter text");
        Check(FpsTracker.FormatLossCounters(0, 0u, 0u, false) == "late=0 events=-- rtbuffers=--", "loss counter text before an ETW query");

        var s = new SystemSnapshot { Cpu = new SensorMetric("cpu", "CPU", "CPU"), Gpu = new SensorMetric("gpu", "GPU", "GPU"),
            FpsTrackingActive = true, EtwLossStatus = "late=3 events=2 rtbuffers=1" };
        string rep = HardwareReport.Format(s, new ReportState(), "--");
        Check(rep.Contains("late=3 events=2 rtbuffers=1"), "report shows the ETW loss counters");
        bool language = UiText.English;
        try
        {
            UiText.English = true;
            Check(HardwareReport.Format(s, new ReportState(), "--").Contains("not lost game frames"), "report says what late is not (EN)");
            UiText.English = false;
            Check(HardwareReport.Format(s, new ReportState(), "--").Contains("oyun karesi kaybı değildir"), "report says what late is not (TR)");
        }
        finally { UiText.English = language; }
        s.FpsTrackingActive = false;
        Check(!HardwareReport.Format(s, new ReportState(), "--").Contains("rtbuffers"), "no loss counters while ETW is inactive");
    }

    // Cached NVML idle snapshot after an Optimus wake. Sequences are measured (temperature C, power mW).
    static void WakeSettleChecks()
    {
        const NativeSensorEngine.SettleVerdict P = NativeSensorEngine.SettleVerdict.Publish,
            B = NativeSensorEngine.SettleVerdict.Blank, S = NativeSensorEngine.SettleVerdict.Skip;
        long hz = 1000, t = 1000000;
        var s = new NativeSensorEngine.WakeSettle();
        Check(s.Decide(t, hz, 36, true, 21000, -1) == P, "never armed: every reading published");

        // 2026-12-20 cold wake: 42 C / 6100 mW snapshot, 42 C / 13948 mW, then fresh 36 C at ~21 W.
        s.ObservePower(4, t); s.ObservePower(1, t);
        Check(s.Armed && s.FromWake, "D3->D0 arms");
        Check(s.Decide(t, hz, 42, true, 6100, -1) == B, "first reading after D3->D0 is blanked");
        Check(s.Decide(t + 100, hz, 42, true, 13948, -1) == B, "moving power with the same temperature is not fresh");
        Check(s.Decide(t + 200, hz, 36, true, 21175, -1) == P && !s.Armed, "a different temperature is published");
        Check(s.Note != null && s.Note.Contains("settle=temp first=42C/6100mW held=2"), "settle is logged: " + s.Note);
        s.Note = null;
        Check(s.Decide(t + 3000, hz, 42, true, 6100, -1) == S, "the snapshot pair coming back in D0 is skipped");
        Check(s.Decide(t + 3100, hz, 42, true, 6101, -1) == P, "same temperature, other mW: published (pair rule only)");
        Check(s.Decide(t + 3200, hz, 36, true, 6100, -1) == P, "same mW, other temperature: published (pair rule only)");

        // 2026-12-19 19:25 (reviewer case): 75 C at 6104 mW, then several reads in the ~13.5 W phase.
        s.ObservePower(4, t + 5000); s.ObservePower(1, t + 9000);
        Check(s.Decide(t + 9000, hz, 75, true, 6104, -1) == B, "19:25 snapshot blanked");
        bool any = false;
        uint[] ramp = { 13544, 13610, 13702, 13801, 13950 };
        for (int i = 0; i < ramp.Length; i++) any |= s.Decide(t + 9100 + i * 100, hz, 75, true, ramp[i], -1) != B;
        Check(!any, "75 C is not published while only the power ramps");
        Check(s.Decide(t + 9700, hz, 34, true, 20695, -1) == P, "fresh 34 C after the ramp is published");

        // Power read failures while armed do not disarm (the next stale read stays held).
        s.ObservePower(4, t + 20000); s.ObservePower(1, t + 21000);
        Check(s.Decide(t + 21000, hz, 42, false, 0, -1) == B, "failed power read on the first poll: blank");
        Check(s.Decide(t + 21100, hz, 42, true, 6100, -1) == B && s.Armed, "stale read after a failed power read is held");
        Check(s.Decide(t + 21200, hz, 37, false, 0, -1) == P, "a moved temperature is published without power");

        // D3 -> unknown -> D0 still arms; unknown -> D0 and D0 -> D0 do not.
        var e = new NativeSensorEngine.WakeSettle();
        e.ObservePower(1, t); e.ObservePower(0, t); e.ObservePower(1, t);
        Check(!e.Armed, "unknown->D0 and D0->D0 do not arm");
        e.ObservePower(4, t); e.ObservePower(0, t); e.ObservePower(1, t);
        Check(e.Armed, "D3->unknown->D0 arms");
        // Resume: D0 before suspend, D0 after; the engine reports suspend as D3 (review round 3).
        var r = new NativeSensorEngine.WakeSettle();
        r.ObservePower(1, t); r.ObservePower(4, t); r.ObservePower(1, t + 100);
        Check(r.Armed && r.FromWake, "resume with D0 on both sides arms");

        // Bound, constant GPU: published after the bound and never skipped later.
        var c = new NativeSensorEngine.WakeSettle();
        c.Arm(t, false);
        Check(!c.FromWake, "start/resume arm is not a wake");
        NativeSensorEngine.SettleVerdict v = B;
        long tc = t;
        for (; tc <= t + (NativeSensorEngine.WakeSettle.MaxHoldSeconds + 1) * hz && v == B; tc += 500) v = c.Decide(tc, hz, 40, true, 15000, -1);
        Check(v == P && tc - t > NativeSensorEngine.WakeSettle.MaxHoldSeconds * hz && tc - t <= (NativeSensorEngine.WakeSettle.MaxHoldSeconds + 1) * hz,
            "steady temperature is published right after " + NativeSensorEngine.WakeSettle.MaxHoldSeconds + " s");
        Check(c.Note != null && c.Note.Contains("settle=bound") && c.Note.Contains("powerMoved=False"), "bound is logged: " + c.Note);
        Check(c.Decide(tc + 5000, hz, 40, true, 15000, -1) == P, "constant GPU stays published");

        // Bound with live power: the exact snapshot pair is still skipped afterwards, other readings are not.
        var l = new NativeSensorEngine.WakeSettle();
        l.Arm(t, false);
        l.Decide(t, hz, 40, true, 6100, -1);
        l.Decide(t + 1000, hz, 40, true, 7300, -1);
        Check(l.Decide(t + 10500, hz, 40, true, 6100, -1) == S, "at the bound the snapshot pair itself is not published");
        Check(l.Decide(t + 11000, hz, 40, true, 7400, -1) == P, "live reading with the same temperature is published");
        Check(l.Decide(t + 12000, hz, 40, true, 6100, -1) == S, "snapshot pair skipped later too");

        Check(l.Decide(t + 30000, hz, 40, true, 6100, -1) == S, "pair skipped until the window ends");
        Check(l.Decide(t + 30000 + NativeSensorEngine.WakeSettle.SkipWindowSeconds * hz, hz, 40, true, 6100, -1) == P,
            "a power value frozen at the snapshot mW is published after the skip window");

        // The bound counts from the first read, not from Arm (reviewer: late first Ready read).
        var late = new NativeSensorEngine.WakeSettle();
        late.Arm(t, false);
        Check(late.Decide(t + 20000, hz, 42, true, 6100, -1) == B, "late first read is the snapshot");
        Check(late.Decide(t + 20500, hz, 42, true, 6100, -1) == B && late.Armed, "a stale read 0.5 s later is still held");

        // NVAPI cross-check, h2 (hot sleep, 2026-12-20): NVML 40 C / 6100 mW while NVAPI core read 51.3; next NVML 51.
        var x = new NativeSensorEngine.WakeSettle();
        x.ObservePower(4, t); x.ObservePower(1, t);
        Check(x.Decide(t, hz, 40, true, 6100, 51) == B, "stale 40 C with NVAPI at 51 is held");
        Check(x.Decide(t + 100, hz, 51, true, 21424, 52) == P, "fresh 51 C is published by the temperature rule");
        // h2 edge 9: snapshot 43 C equals the real 43 (NVAPI 42.7 -> 43): published at once, not after the bound.
        x.ObservePower(4, t + 1000); x.ObservePower(1, t + 2000);
        Check(x.Decide(t + 2000, hz, 43, true, 6100, 43) == P && !x.Armed, "steady temperature confirmed by NVAPI is published on the first read");
        Check(x.Note != null && x.Note.StartsWith("settle=cross"), "cross settle is logged: " + x.Note);
        // B4: the confirmed temperature came with the snapshot power value; that power value is not published.
        Check(x.IsSnapshotPower(t + 2000, hz, 43, true, 6100) && !x.IsSnapshotPower(t + 2100, hz, 43, true, 21013),
            "snapshot mW is recognised, a live mW is not");
        Check(!x.IsSnapshotPower(t + 2000 + NativeSensorEngine.WakeSettle.SkipWindowSeconds * hz + 1, hz, 43, true, 6100),
            "snapshot mW only within the window");
        // Steady but unconfirmed first, confirmed on a later read.
        x.ObservePower(4, t + 3000); x.ObservePower(1, t + 4000);
        Check(x.Decide(t + 4000, hz, 40, true, 6100, 42) == B, "edge 1: stale 40 with NVAPI 41.8 held");
        Check(x.Decide(t + 4100, hz, 40, true, 13498, -1) == B, "no NVAPI value: temperature rule");
        Check(x.Decide(t + 4200, hz, 40, true, 21158, 40) == P, "same temperature confirmed by NVAPI later is published");
        // The snapshot pair is not skipped when NVAPI confirms it.
        Check(x.Decide(t + 5000, hz, 40, true, 6100, 40) == P, "pair rule yields to a confirming NVAPI value");
        Check(x.Decide(t + 5100, hz, 40, true, 6100, 44) == S, "pair rule still skips when NVAPI disagrees");
        Check(NvApiFanReader.ResolveNvidiaCoreChannel("NVIDIA GeForce RTX 3060 Laptop GPU") == 0, "Ampere core channel 0 (measured)");
        Check(NvApiFanReader.ResolveNvidiaCoreChannel("NVIDIA GeForce RTX 5070") == 1, "Blackwell core channel 1");
        Check(NvApiFanReader.ResolveNvidiaCoreChannel("GeForce RTX 4060 Laptop GPU") == 0 && NvApiFanReader.ResolveNvidiaCoreChannel("NVIDIA GeForce RTX 2070") == 0,
            "Ada and Turing core channel 0 (LibreHardwareMonitor mapping, not measured here)");
        Check(NvApiFanReader.ResolveNvidiaCoreChannel(null) == -1, "no name: no cross-check");
        Check(NvApiFanReader.ResolveNvidiaCoreChannel("NVIDIA RTX A2000") == -1, "unmapped GPU: no cross-check");

        // No power support at all: the temperature rule alone.
        var n = new NativeSensorEngine.WakeSettle();
        n.Arm(t, true);
        Check(n.Decide(t, hz, 42, false, 0, -1) == B && n.Decide(t + 500, hz, 36, false, 0, -1) == P, "no power reading: temperature rule only");
        Check(n.Decide(t + 1000, hz, 42, false, 0, -1) == P, "no power reading: no pair rule");

        // Astra P1-2 (25c2de1 audit): 40 C / 20 W snapshot, live 41 C / 85 W, then live 41 C / 20 W.
        var pw = new NativeSensorEngine.WakeSettle();
        pw.Arm(t, true);
        Check(pw.Decide(t, hz, 40, true, 20000, -1) == B && pw.Decide(t + 500, hz, 41, true, 85000, -1) == P, "P1-2 setup: snapshot held, 41 C published");
        Check(!pw.IsSnapshotPower(t + 1000, hz, 41, true, 20000), "a live 20 W at another temperature is not the snapshot power");
        Check(pw.IsSnapshotPower(t + 1000, hz, 40, true, 20000), "the snapshot pair itself is still recognised");

        // Astra P1-3: NVML stuck at 75 C while NVAPI reads 35 C; time alone must not publish it.
        var dis = new NativeSensorEngine.WakeSettle();
        dis.Arm(t, true);
        v = B;
        for (tc = t; tc <= t + 60 * hz && v == B; tc += 500) v = dis.Decide(tc, hz, 75, true, 6100, 35);
        Check(v == B && dis.Armed, "NVML 75 C contradicted by NVAPI 35 C for 60 s is not published on time alone");
        Check(dis.Decide(t + 61000, hz, 75, true, 6100, -1) == B, "an NVAPI read failure after a contradiction does not let the bound publish it");
        Check(dis.Decide(t + 61500, hz, 36, true, 9000, 35) == P && !dis.Armed, "a moved NVML temperature is published");
        var agree = new NativeSensorEngine.WakeSettle();
        agree.Arm(t, true);
        agree.Decide(t, hz, 75, true, 6100, 35);
        Check(agree.Decide(t + 20000, hz, 75, true, 6100, 75) == P, "NVAPI agreeing later publishes");
        // Reviewer round 1: NVML integer vs rounded NVAPI differ by one at a steady temperature; that is not a
        // contradiction, so the 10 s bound still applies (no open-ended blank on an idle dGPU in D0).
        var off = new NativeSensorEngine.WakeSettle();
        off.Arm(t, true);
        v = B;
        for (tc = t; tc <= t + 12 * hz && v == B; tc += 500) v = off.Decide(tc, hz, 40, true, 15000, 41);
        Check(v == P && tc - t <= 11 * hz, "NVAPI one degree off a steady NVML value: published at the bound");
        // NVAPI contradicts, then stops answering: after its last value is stale the bound applies again.
        var gone = new NativeSensorEngine.WakeSettle();
        gone.Arm(t, true);
        gone.Decide(t, hz, 75, true, 6100, 35);
        v = B;
        for (tc = t + 500; tc <= t + 20 * hz && v == B; tc += 500) v = gone.Decide(tc, hz, 75, true, 6100, -1);
        Check(v == P && tc - t <= 11 * hz, "NVAPI silent after one contradiction: the bound applies");
        // Reviewer round 2: one degree apart is agreement for settling too (same quantization as ContradictC).
        var near = new NativeSensorEngine.WakeSettle();
        near.Arm(t, true);
        Check(near.Decide(t, hz, 40, true, 15000, 41) == P, "NVAPI one degree off settles as agreement");
        // A fixed NVAPI offset (mis-mapped core channel) at a steady NVML value: held, but not for ever. The cap is
        // far above the measured snapshot lifetime (<= 6 s) and above the 60 s P1-3 hold checked above.
        var offset = new NativeSensorEngine.WakeSettle();
        offset.Arm(t, true);
        v = B;
        for (tc = t; tc <= t + 200 * hz && v == B; tc += hz) v = offset.Decide(tc, hz, 40, true, 15000, 47);
        Check(v == P && tc - t > 60 * hz && tc - t <= 122 * hz, "fixed NVAPI offset: published at the hard cap");
        Check(offset.Note != null && offset.Note.Contains("cap"), "hard-cap settle is noted");
        // Astra (ea102fb): NVML moves 75 -> 76 while NVAPI stays at 35. A temperature change is not proof while a fresh
        // NVAPI value still contradicts the new temperature; a change NVAPI agrees with still publishes.
        var moved = new NativeSensorEngine.WakeSettle();
        moved.Arm(t, true);
        Check(moved.Decide(t, hz, 75, true, 6100, 35) == B, "75 C with NVAPI 35: held");
        Check(moved.Decide(t + hz, hz, 76, true, 6100, 35) == B, "NVML 75 -> 76 with NVAPI still 35: still held");
        Check(moved.Decide(t + 2 * hz, hz, 77, true, 6100, -1) == B, "NVML moves while the last NVAPI contradiction is fresh: held");
        Check(moved.Decide(t + 3 * hz, hz, 36, true, 6100, 35) == P, "NVML moves to agree with NVAPI: published");
        var movedOk = new NativeSensorEngine.WakeSettle();
        movedOk.Arm(t, true);
        movedOk.Decide(t, hz, 40, true, 6100, 51);
        Check(movedOk.Decide(t + hz, hz, 51, true, 6100, 51) == P, "h2: NVML moves to the NVAPI value: published");
        var movedNoCross = new NativeSensorEngine.WakeSettle();
        movedNoCross.Arm(t, true);
        movedNoCross.Decide(t, hz, 40, true, 6100, -1);
        Check(movedNoCross.Decide(t + hz, hz, 41, true, 6100, -1) == P, "no NVAPI value: a temperature change publishes");
        // Reviewer round 7: a GPU whose NVAPI core channel reads a fixed +7 C offset, NVML and NVAPI rising together.
        // Both sensors are live, so the moved temperature publishes at once instead of waiting for the 120 s cap.
        var offsetMoving = new NativeSensorEngine.WakeSettle();
        offsetMoving.Arm(t, true);
        Check(offsetMoving.Decide(t, hz, 40, true, 15040, 47) == B, "offset GPU first read: held");
        Check(offsetMoving.Decide(t + hz, hz, 41, true, 15041, 48) == B, "offset GPU, a 1 C move of both is within NVAPI rounding: held");
        Check(offsetMoving.Decide(t + 2 * hz, hz, 42, true, 15042, 49) == P, "offset GPU, NVML and NVAPI move 2 C together: published");
        // Reviewer round 8: a 1 C NVAPI change is rounding jitter, and the two moves must match in size.
        var jitter = new NativeSensorEngine.WakeSettle();
        jitter.Arm(t, true);
        jitter.Decide(t, hz, 75, true, 6100, 35);
        Check(jitter.Decide(t + hz, hz, 76, true, 6100, 36) == B, "75/35 -> 76/36: NVAPI jitter does not count as moving together");
        var lateCross = new NativeSensorEngine.WakeSettle();
        lateCross.Arm(t, true);
        lateCross.Decide(t, hz, 75, true, 6100, -1);
        lateCross.Decide(t + hz, hz, 75, true, 6100, 35);
        Check(lateCross.Decide(t + 2 * hz, hz, 76, true, 6100, 36) == B, "first NVAPI value captured late, then 1 C jitter: held");
        var size = new NativeSensorEngine.WakeSettle();
        size.Arm(t, true);
        size.Decide(t, hz, 75, true, 6100, 35);
        Check(size.Decide(t + hz, hz, 90, true, 6100, 36) == B, "NVML jumps 15 C on a 1 C NVAPI move: held");
        var size2 = new NativeSensorEngine.WakeSettle();
        size2.Arm(t, true);
        size2.Decide(t, hz, 75, true, 6100, 35);
        Check(size2.Decide(t + hz, hz, 90, true, 6100, 38) == B, "NVML moves 15 C, NVAPI 3 C: sizes differ, held");
        var wobble = new NativeSensorEngine.WakeSettle();
        wobble.Arm(t, true);
        wobble.Decide(t, hz, 75, true, 6100, 35);
        wobble.Decide(t + hz, hz, 75, true, 6100, 36);
        wobble.Decide(t + 2 * hz, hz, 75, true, 6100, 35);
        Check(wobble.Decide(t + 3 * hz, hz, 76, true, 6100, 36) == B, "NVAPI wobbles, then NVML moves 1 C: held");
        // NVAPI moving the other way does not count as moving together.
        var opposite = new NativeSensorEngine.WakeSettle();
        opposite.Arm(t, true);
        opposite.Decide(t, hz, 75, true, 6100, 35);
        Check(opposite.Decide(t + hz, hz, 76, true, 6100, 34) == B, "NVML up, NVAPI down and still contradicting: held");
    }

    // ETW flush timer: measured with a fixed-rate Present source, a 1 s timer delivered events
    // 1.5-2.9 s late and the 0.8 s window read ~half the real FPS. 100 ms delivered in ~0.17 s.
    static void FpsFlushChecks()
    {
        uint mode, flush;
        FpsTracker.SelectFlush(19045, false, out mode, out flush);
        Check((mode & FpsTracker.EVENT_TRACE_USE_MS_FLUSH_TIMER) != 0 && (mode & 0x100u) != 0 && flush == 100u,
            "Windows 10: real-time session with a 100 ms flush timer");
        FpsTracker.SelectFlush(9200, false, out mode, out flush);
        Check((mode & FpsTracker.EVENT_TRACE_USE_MS_FLUSH_TIMER) != 0 && flush == 100u, "Windows 8 (9200) supports the millisecond timer");
        FpsTracker.SelectFlush(7601, false, out mode, out flush);
        Check(mode == 0x100u && flush == 1u, "Windows 7 keeps the one-second timer (100 would mean 100 s)");
        FpsTracker.SelectFlush(0, false, out mode, out flush);
        Check(mode == 0x100u && flush == 1u, "unknown Windows build keeps the one-second timer");
        FpsTracker.SelectFlush(22631, true, out mode, out flush);
        Check(mode == 0x100u && flush == 1u, "forceLegacy selects the one-second timer (StartTrace retry path itself needs ETW)");

        // The properties actually passed to StartTraceW carry the selected timer (fails if the session reverts to 1 s).
        var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var tracker = (FpsTracker)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(FpsTracker));
        var create = typeof(FpsTracker).GetMethod("CreateSessionProperties", bf);
        int build = (int)typeof(FpsTracker).GetField("WindowsBuild", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);
        uint wantMode, wantFlush;
        FpsTracker.SelectFlush(build, false, out wantMode, out wantFlush);
        if (create != null)
        {
            object buf = create.Invoke(tracker, null);
            var p = (FpsTracker.EVENT_TRACE_PROPERTIES)buf.GetType().GetField("Properties").GetValue(buf);
            Check(p.LogFileMode == wantMode && p.FlushTimer == wantFlush && (build < 9200 || p.FlushTimer == 100u),
                "session properties use the selected flush timer (build " + build + ": mode=0x" + p.LogFileMode.ToString("X") + " flush=" + p.FlushTimer + ")");
        }
        else Check(false, "CreateSessionProperties found by reflection");

        // Characterizes the 0.8 s window, not the flush setting: delivery in batches of 3x the timer
        // (above the measured p99) must still read the true rate.
        var ft = (FpsTracker)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(FpsTracker));
        Action<string, object> set = (n, v) => typeof(FpsTracker).GetField(n, bf).SetValue(ft, v);
        set("_lock", new object()); set("_frameTicks", new long[8192]); set("_frameTimesMs", new float[72]);
        set("_lowBuf", new float[512]); set("_sortScratch", new float[512]); set("_tierLastTicks", new long[7]); set("_pendTicks", new long[7 * 128]); set("_pendCount", new int[7]); set("_pendBase", new long[7]); set("_pendKey", new ulong[7]); set("_pendMixed", new bool[7]);
        set("_surfKeys", new ulong[16]); set("_surfCounts", new int[16]); set("_surfTotalHits", new int[16]);
        set("_surfLastRate", new int[16]); set("_surfLastTicks", new long[16]); set("_surfPrevTicks", new long[16]);
        set("_surfFirstTicks", new long[16]); set("_surfOriginTicks", new long[16]); set("_foregroundPid", 4242u);
        long f = 10000000L, period = f / 60, batch = f * 3 * FpsTracker.MsFlushTimerMs / 1000; // 3x the timer, above measured p99
        long next = f, deliver = f + batch;
        var pending = new System.Collections.Generic.Queue<long>();
        int samples = 0, exact = 0;
        for (long now = f; now < f * 11; now += f / 1000)
        {
            while (next <= now) { pending.Enqueue(next); next += period; }
            if (now >= deliver) { while (pending.Count > 0) ft.RecordPresentEvent(4242u, pending.Dequeue(), f, 1, 0xAAUL); deliver += batch; }
            if (now >= f * 2 && (now - f) % (f / 10) == 0)
            {
                samples++;
                int v = ft.ComputeCurrentFps(now, f);
                if (v >= 57 && v <= 63) exact++;
            }
        }
        Check(samples > 50 && exact == samples, "60 FPS delivered in " + (3 * FpsTracker.MsFlushTimerMs) + " ms batches reads 57-63 in every sample (" + exact + "/" + samples + ")");
    }

    sealed class FrameStream
    {
        public long Next, Period, End;
        public Action<long> Emit;
        public FrameStream(long start, long period, long end, Action<long> emit) { Next = start; Period = period; End = end; Emit = emit; }
    }

    // Emits every stream's frames in time order, as ETW delivers them.
    static void RunStreams(params FrameStream[] streams)
    {
        while (true)
        {
            FrameStream pick = null;
            foreach (var s in streams)
                if (s.Next < s.End && (pick == null || s.Next < pick.Next)) pick = s;
            if (pick == null) return;
            pick.Emit(pick.Next);
            pick.Next += pick.Period;
        }
    }

    // T-2 (KI-2) and T-1 (KI-1, KI-3): frames are attributed to windows through the DxgKrnl 184 hWindow field.
    // Streams go through OnEventRecord, the same entry point as live ETW.
    static void FpsWindowChecks()
    {
        var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        long f = Stopwatch.Frequency, t0 = 10 * f;
        const uint Game = 100u, Other = 200u;
        const long W = 0x1000, W2 = 0x2000, Child = 0x1100, OtherApp = 0x3000, Dialog = 0x1300;
        var failures = new System.Collections.Generic.List<string>();
        Action<bool, string> soft = (ok, name) => { if (ok) passed++; else failures.Add(name); };
        var applyFg = typeof(FpsTracker).GetMethod("ApplyForeground", bf);
        var rootHook = typeof(FpsTracker).GetField("RootOfHook", bf);
        Func<long, FpsTracker> make = fgHwnd =>
        {
            var t = new FpsTracker(Game);
            if (applyFg != null) applyFg.Invoke(t, new object[] { Game, new IntPtr(fgHwnd) });
            if (rootHook != null)
                rootHook.SetValue(t, (Func<IntPtr, IntPtr>)(h => h.ToInt64() == Child ? new IntPtr(W) : h));
            return t;
        };
        Func<FpsTracker, float> smoothedMs = t => (float)typeof(FpsTracker).GetField("_smoothedFrameTimeMs", bf).GetValue(t);
        Func<int, int, int, bool> within = (v, lo, hi) => v >= lo && v <= hi;
        soft(applyFg != null && rootHook != null, "window attribution seams exist (ApplyForeground, RootOfHook)");

        // --- T-2: same PID, two windows ---
        var a = make(W);
        RunStreams(new FrameStream(t0, f / 35, t0 + 6 * f, ts => a.Kernel184(Game, ts, W)));
        int v1 = a.ComputeCurrentFps(t0 + 6 * f, f);
        soft(within(v1, 34, 36), "T-2 one window at 35 FPS reads 34-36 (" + v1 + ")");

        var b = make(W);
        RunStreams(new FrameStream(t0, f / 35, t0 + 6 * f, ts => b.Kernel184(Game, ts, W)),
                   new FrameStream(t0 + f / 70, f / 35, t0 + 6 * f, ts => b.Kernel184(Game, ts, W2)));
        int v2 = b.ComputeCurrentFps(t0 + 6 * f, f);
        soft(within(v2, 34, 36), "T-2 two windows of one PID at 35+35 FPS read 34-36, not 70 (" + v2 + ")");
        float ms2 = smoothedMs(b);
        soft(ms2 >= 27f && ms2 <= 30f, "T-2 frametime of the foreground window stays ~28.6 ms, not ~14 ms (" + ms2.ToString("0.0") + ")");

        var c = make(Dialog);
        RunStreams(new FrameStream(t0, f / 35, t0 + 6 * f, ts => c.Kernel184(Game, ts, W)),
                   new FrameStream(t0 + f / 70, f / 35, t0 + 6 * f, ts => c.Kernel184(Game, ts, W2)));
        int v3 = c.ComputeCurrentFps(t0 + 6 * f, f);
        soft(within(v3, 34, 36), "T-2 two windows of the foreground PID, neither in front, read one stream 34-36 (" + v3 + ")");

        var d = make(W);
        RunStreams(new FrameStream(t0, f / 30, t0 + 6 * f, ts => d.Kernel184(Game, ts, W)),
                   new FrameStream(t0 + f / 200, f / 100, t0 + 6 * f, ts => d.Kernel184(Game, ts, W2)));
        int v4 = d.ComputeCurrentFps(t0 + 6 * f, f);
        soft(within(v4, 29, 31), "T-2 foreground window 30 FPS next to a 100 FPS second window reads 29-31 (" + v4 + ")");

        var e = make(W);
        RunStreams(new FrameStream(t0, f / 60, t0 + 6 * f, ts => e.PresentFrom(Game, ts, 0xAAUL)),
                   new FrameStream(t0 + f / 5000, f / 60, t0 + 6 * f, ts => e.Kernel184(Game, ts, W)));
        int v5 = e.ComputeCurrentFps(t0 + 6 * f, f);
        soft(within(v5, 59, 61), "T-2 the same 60 frames seen by DXGI and 184 are counted once (" + v5 + ")");

        var g0 = make(W);
        RunStreams(new FrameStream(t0, f / 35, t0 + 6 * f, ts => g0.Kernel184(Game, ts, 0)));
        int v6 = g0.ComputeCurrentFps(t0 + 6 * f, f);
        soft(within(v6, 34, 36), "T-2 foreground PID with hWindow=0 still counts (Astra: no unconditional HWND=0 reject) (" + v6 + ")");

        var r = make(W);
        RunStreams(new FrameStream(t0, f / 60, t0 + 3 * f, ts => r.Kernel184(Game, ts, W)),
                   new FrameStream(t0 + 6 * f, f / 60, t0 + 8 * f, ts => r.Kernel184(Game, ts, W)));
        int v7 = r.ComputeCurrentFps(t0 + 8 * f, f);
        soft(within(v7, 59, 61), "T-2 same HWND resumes after 3 s silence at 60 FPS (" + v7 + ")");

        // --- T-1: window owner and render process differ (KI-3) ---
        var s = make(W);
        RunStreams(new FrameStream(t0, f / 60, t0 + 6 * f, ts => s.Kernel184(Other, ts, W)));
        int v8 = s.ComputeCurrentFps(t0 + 6 * f, f);
        soft(within(v8, 59, 61), "T-1 another process presenting into the foreground window reads 59-61 (" + v8 + ")");

        var ch = make(W);
        RunStreams(new FrameStream(t0, f / 60, t0 + 6 * f, ts => ch.Kernel184(Other, ts, Child)));
        int v9 = ch.ComputeCurrentFps(t0 + 6 * f, f);
        soft(within(v9, 59, 61), "T-1 another process presenting into a child of the foreground window reads 59-61 (" + v9 + ")");

        var rc = make(W);
        RunStreams(new FrameStream(t0, f / 35, t0 + 6 * f, ts => rc.Kernel184(Game, ts, W)),
                   new FrameStream(t0 + f / 70, f / 35, t0 + 6 * f, ts => rc.Kernel184(Other, ts, Child)));
        int vrc = rc.ComputeCurrentFps(t0 + 6 * f, f);
        soft(within(vrc, 34, 36), "T-2 foreground window and its child view at 35+35 read 34-36, not 70 (review P2-a) (" + vrc + ")");

        var ov = make(W);
        RunStreams(new FrameStream(t0, f / 60, t0 + 6 * f, ts => ov.PresentFrom(Game, ts, 0xAAUL)),
                   new FrameStream(t0 + f / 5000, f / 60, t0 + 6 * f, ts => ov.Kernel184(Game, ts, W)),
                   new FrameStream(t0 + f / 400, f / 123, t0 + 6 * f, ts => ov.Kernel184(Other, ts, 0)));
        int v10 = ov.ComputeCurrentFps(t0 + 6 * f, f);
        soft(within(v10, 59, 61), "T-1 a 123 FPS overlay in another PID with hWindow=0 is ignored (RDR2 SocialClubHelper) (" + v10 + ")");

        var oa = make(W);
        RunStreams(new FrameStream(t0, f / 144, t0 + 6 * f, ts => oa.Kernel184(Other, ts, OtherApp)));
        int v11 = oa.ComputeCurrentFps(t0 + 6 * f, f);
        soft(v11 == -1, "T-1 another application's own window is not attributed (" + v11 + ")");

        var bad = make(W);
        RunStreams(new FrameStream(t0, f / 60, t0 + 3 * f, ts => bad.Kernel184(Other, ts, W, 2)),
                   new FrameStream(t0 + 3 * f, f / 60, t0 + 6 * f, ts => bad.Kernel184(Other, ts, W, 1, 40)));
        int v12 = bad.ComputeCurrentFps(t0 + 6 * f, f);
        soft(v12 == -1, "T-1 hWindow is read only from 184 v1 with the measured 44-byte payload (" + v12 + ")");

        // --- T-1: helper surface lock (KI-1, P1-5) ---
        long game = f / 120, helper = f / 60;
        int cells = 0, badCells = 0; string badList = "";
        for (int stall = 260; stall <= 1480; stall += 60)
            for (int phase = 0; phase < 10; phase++)
            {
                var p = make(W);
                long warm = t0 + 2 * f, stallStart = warm, resume = stallStart + stall * f / 1000, end = resume + 2 * f;
                long hStart = stallStart + f / 20 + phase * helper / 10;
                RunStreams(new FrameStream(t0, game, warm, ts => { p.PresentFrom(Game, ts, 0x6A11UL); p.Kernel184(Game, ts + f / 5000, W); }),
                           new FrameStream(hStart, helper, end, ts => { p.PresentFrom(Game, ts, 0x4E1FUL); p.Kernel184(Game, ts + f / 5000, 0); }),
                           new FrameStream(resume, game, end, ts => { p.PresentFrom(Game, ts, 0x6A11UL); p.Kernel184(Game, ts + f / 5000, W); }));
                int v = p.ComputeCurrentFps(end, f);
                cells++;
                if (!within(v, 110, 130)) { badCells++; if (badList.Length < 200) badList += stall + "/" + phase + "=" + v + " "; }
            }
        soft(badCells == 0, "T-1 P1-5 120 FPS game returns after a 260-1480 ms stall next to a 60 FPS helper: " + (cells - badCells) + "/" + cells + " " + badList);

        var st = make(W);
        long sStart = t0 + 2 * f;
        RunStreams(new FrameStream(t0, game, sStart, ts => { st.PresentFrom(Game, ts, 0x6A11UL); st.Kernel184(Game, ts + f / 5000, W); }),
                   new FrameStream(sStart + f / 20, helper, sStart + 3 * f, ts => { st.PresentFrom(Game, ts, 0x4E1FUL); st.Kernel184(Game, ts + f / 5000, 0); }));
        // KI-1 is the lock after the stall. During a stall, a new surface of the same PID cannot be told apart
        // from the game continuing through another source (KI-8), so it is not hidden; the game must win back.
        RunStreams(new FrameStream(sStart + 3 * f, game, sStart + 5 * f, ts => { st.PresentFrom(Game, ts, 0x6A11UL); st.Kernel184(Game, ts + f / 5000, W); }),
                   new FrameStream(sStart + 3 * f + helper / 3, helper, sStart + 5 * f, ts => { st.PresentFrom(Game, ts, 0x4E1FUL); st.Kernel184(Game, ts + f / 5000, 0); }));
        int v13 = st.ComputeCurrentFps(sStart + 5 * f, f);
        soft(within(v13, 110, 130), "T-1 after a 3 s stall with the 60 FPS helper still running, the 120 FPS game is read again (" + v13 + ")");

        var lr = make(W);
        long lStop = t0 + 2 * f;
        RunStreams(new FrameStream(t0, game, lStop, ts => { lr.PresentFrom(Game, ts, 0x6A11UL); lr.Kernel184(Game, ts + f / 5000, W); }),
                   new FrameStream(lStop + f / 20, helper, lStop + 14 * f, ts => { lr.PresentFrom(Game, ts, 0x4E1FUL); lr.Kernel184(Game, ts + f / 5000, 0); }));
        int v14 = lr.ComputeCurrentFps(lStop + 14 * f, f);
        soft(within(v14, 59, 61), "T-1 when the window stream stops for good, the same-PID hWindow=0 stream counts (" + v14 + ")");

        var dg = make(W);
        long dStop = t0 + 2 * f;
        RunStreams(new FrameStream(t0, game, dStop, ts => { dg.PresentFrom(Game, ts, 0x6A11UL); dg.Kernel184(Game, ts + f / 5000, W); }));
        if (applyFg != null) applyFg.Invoke(dg, new object[] { Game, new IntPtr(Dialog) });
        RunStreams(new FrameStream(dStop + f / 20, helper, dStop + 2 * f, ts => { dg.PresentFrom(Game, ts, 0x4E1FUL); dg.Kernel184(Game, ts + f / 5000, 0); }));
        int v15 = dg.ComputeCurrentFps(dStop + 2 * f, f);
        soft(within(v15, 59, 61), "T-1 a new foreground window of the same PID lets its other surfaces count at once (" + v15 + ")");

        // --- Astra 2ed070e audit: KI-8 (source switch blanks the HUD) and KI-9 (two producers, one HWND) ---
        // KI-8: 60 Hz, 120 frames 184 into the foreground window, then 720 frames of the same PID as 184 hWindow=0
        // or as DXGI 42 only. No helper. Sampled at frames 119/359/659/839, as Astra did.
        for (int variant = 0; variant < 2; variant++)
        {
            var k8 = make(W);
            long per = f / 60;
            string got = "";
            bool ok8 = true;
            int offFrames = 0, firstOff = -1, lastOff = -1, minOff = 9999;
            for (int i = 0; i < 840; i++)
            {
                long ts = t0 + i * per;
                if (i < 120) k8.Kernel184(Game, ts, W);
                else if (variant == 0) k8.Kernel184(Game, ts, 0);
                else k8.PresentFrom(Game, ts, 0x6A11UL);
                // Astra 17:36 / Orion 17:03: every sample through the switch, not only the four points.
                if (i >= 60)
                {
                    int ev = k8.ComputeCurrentFps(ts, f);
                    if (!within(ev, 59, 61)) { offFrames++; if (firstOff < 0) firstOff = i; lastOff = i; if (ev < minOff) minOff = ev; }
                }
                if (i == 119 || i == 359 || i == 659 || i == 839)
                {
                    int v = k8.ComputeCurrentFps(ts, f);
                    got += v + " ";
                    if (!within(v, 59, 61)) ok8 = false;
                }
            }
            soft(ok8, "KI-8 window stream continues as " + (variant == 0 ? "184 hWindow=0" : "DXGI only") + " in the same PID: 60 at frames 119/359/659/839 (" + got.Trim() + ")");
            soft(offFrames == 0, "KI-8 " + (variant == 0 ? "184 hWindow=0" : "DXGI only") + " every sample from frame 60 to 839 reads 60 through the switch (" + offFrames + " off, frames " + firstOff + "-" + lastOff + ", min " + (offFrames > 0 ? minOff : 60) + ")");
        }
        {
            // Guard for the KI-8 switch: two DXGI swapchains of the PID waiting while the window stream ends
            // (game 0x6A11 and a helper 0x4E1F, both 60 Hz) must not be summed at the takeover.
            var k8b = make(W);
            long per = f / 60;
            int maxB = 0;
            for (int i = 0; i < 840; i++)
            {
                long ts = t0 + i * per;
                if (i < 120) k8b.Kernel184(Game, ts, W);
                else { k8b.PresentFrom(Game, ts, 0x6A11UL); k8b.PresentFrom(Game, ts + per / 2, 0x4E1FUL); }
                if (i >= 60) { int bv = k8b.ComputeCurrentFps(ts, f); if (bv > maxB) maxB = bv; }
            }
            soft(maxB <= 61, "KI-8 two DXGI swapchains waiting at the switch are not summed (max " + maxB + ")");
        }

        // KI-9: the game (foreground PID) and a helper in another PID both present 60 Hz into the same HWND,
        // half a frame apart, for 14 s. One producer is counted.
        var k9 = make(W);
        long p60 = f / 60;
        RunStreams(new FrameStream(t0, p60, t0 + 14 * f, ts => k9.Kernel184(Game, ts, W)),
                   new FrameStream(t0 + p60 / 2, p60, t0 + 14 * f, ts => k9.Kernel184(Other, ts, W)));
        string got9 = ""; bool ok9 = true;
        foreach (long at in new long[] { t0 + 2 * f, t0 + 6 * f, t0 + 10 * f, t0 + 14 * f })
        {
            int v = k9.ComputeCurrentFps(at, f);
            got9 += v + " ";
            if (!within(v, 59, 61)) ok9 = false;
        }
        soft(ok9, "KI-9 game and another PID presenting 60+60 into one HWND read 60, not 120 (" + got9.Trim() + ")");

        // KI-9 variant: the same, but into a child of the foreground window from another PID.
        var k9c = make(W);
        RunStreams(new FrameStream(t0, p60, t0 + 6 * f, ts => k9c.Kernel184(Game, ts, W)),
                   new FrameStream(t0 + p60 / 2, p60, t0 + 6 * f, ts => k9c.Kernel184(Other, ts, W)),
                   new FrameStream(t0 + p60 / 4, p60, t0 + 6 * f, ts => k9c.Kernel184(Other + 1, ts, Child)));
        int v9c = k9c.ComputeCurrentFps(t0 + 6 * f, f);
        soft(within(v9c, 59, 61), "KI-9 three producers (game, helper, child view) at 60 each read 60 (" + v9c + ")");

        // --- Review of 4423aa0: a foreign producer must not replace the foreground process's own window frames ---
        {
            // F1: game 60, drops to 30 at 4 s; another PID presents 60 into the same window throughout.
            var f1 = make(W);
            RunStreams(new FrameStream(t0, p60, t0 + 4 * f, ts => f1.Kernel184(Game, ts, W)),
                       new FrameStream(t0 + 4 * f, f / 30, t0 + 9 * f, ts => f1.Kernel184(Game, ts, W)),
                       new FrameStream(t0 + p60 / 2, p60, t0 + 9 * f, ts => f1.Kernel184(Other, ts, W)));
            int r1 = f1.ComputeCurrentFps(t0 + 9 * f, f);
            soft(within(r1, 29, 31), "F1 own game 60 -> 30 next to a 60 FPS foreign producer in the same window reads 30 (" + r1 + ")");

            // F2: game 30 first, foreign 60 starts 0.2 s later.
            var f2 = make(W);
            RunStreams(new FrameStream(t0, f / 30, t0 + 6 * f, ts => f2.Kernel184(Game, ts, W)),
                       new FrameStream(t0 + f / 5, p60, t0 + 6 * f, ts => f2.Kernel184(Other, ts, W)));
            int r2 = f2.ComputeCurrentFps(t0 + 6 * f, f);
            soft(within(r2, 29, 31), "F2 own game 30, foreign 60 starting later, reads 30 (" + r2 + ")");

            // F3 / F5: the foreign producer is seen first; the own game at 30 or 50 still wins.
            int[] gameRates = { 30, 50 };
            foreach (int gr in gameRates)
            {
                var f3 = make(W);
                RunStreams(new FrameStream(t0, p60, t0 + 6 * f, ts => f3.Kernel184(Other, ts, W)),
                           new FrameStream(t0 + f / 5, f / gr, t0 + 6 * f, ts => f3.Kernel184(Game, ts, W)));
                int r3 = f3.ComputeCurrentFps(t0 + 6 * f, f);
                soft(within(r3, gr - 1, gr + 1), "F3/F5 foreign 60 seen first, own game " + gr + " reads " + gr + " (" + r3 + ")");
            }

            // F6: own game 30 through DXGI and 184 into W, foreign 60 into W.
            var f6 = make(W);
            RunStreams(new FrameStream(t0, f / 30, t0 + 6 * f, ts => { f6.PresentFrom(Game, ts, 0x6A11UL); f6.Kernel184(Game, ts + f / 5000, W); }),
                       new FrameStream(t0 + f / 7, p60, t0 + 6 * f, ts => f6.Kernel184(Other, ts, W)));
            int r6 = f6.ComputeCurrentFps(t0 + 6 * f, f);
            soft(within(r6, 29, 31), "F6 own game 30 via DXGI+184, foreign 60 into the same window, reads 30 (" + r6 + ")");

            // The foreign producer still counts on its own (KI-3) when the own process presents nothing there.
            var f7 = make(W);
            RunStreams(new FrameStream(t0, f / 30, t0 + 2 * f, ts => f7.Kernel184(Game, ts, W)),
                       new FrameStream(t0 + f / 7, p60, t0 + 6 * f, ts => f7.Kernel184(Other, ts, W)));
            int r7 = f7.ComputeCurrentFps(t0 + 6 * f, f);
            soft(within(r7, 59, 61), "F7 when the own process stops presenting into the window, the foreign producer counts (" + r7 + ")");

            // Review of 69baa24: the own process's frames outrank another producer, also through DXGI.
            // L1: own DXGI 60 (184 hWindow=0, KI-8 pattern), foreign 4 Hz into the window, 1 s stall of the own game.
            var l1 = make(W);
            RunStreams(new FrameStream(t0, p60, t0 + 3 * f, ts => { l1.PresentFrom(Game, ts, 0x6A11UL); l1.Kernel184(Game, ts + f / 5000, 0); }),
                       new FrameStream(t0 + 4 * f, p60, t0 + 9 * f, ts => { l1.PresentFrom(Game, ts, 0x6A11UL); l1.Kernel184(Game, ts + f / 5000, 0); }),
                       new FrameStream(t0 + f / 9, f / 4, t0 + 9 * f, ts => l1.Kernel184(Other, ts, W)));
            int rl1 = l1.ComputeCurrentFps(t0 + 9 * f, f);
            soft(within(rl1, 59, 61), "L1 own DXGI 60 resumes after a 1 s stall next to a 4 Hz foreign producer into the window: 60 (" + rl1 + ")");

            // L2: the 4 Hz foreign producer is seen first; own DXGI only.
            var l2 = make(W);
            RunStreams(new FrameStream(t0, f / 4, t0 + 6 * f, ts => l2.Kernel184(Other, ts, W)),
                       new FrameStream(t0 + f / 9, p60, t0 + 6 * f, ts => l2.PresentFrom(Game, ts, 0x6A11UL)));
            int rl2 = l2.ComputeCurrentFps(t0 + 6 * f, f);
            soft(within(rl2, 59, 61), "L2 foreign 4 Hz into the window seen first, own DXGI 60 reads 60 (" + rl2 + ")");

            // L3: foreign 30 into the window vs own DXGI 60 and own 184 hWindow=0 (integration read 60).
            var l3 = make(W);
            RunStreams(new FrameStream(t0, p60, t0 + 6 * f, ts => { l3.PresentFrom(Game, ts, 0x6A11UL); l3.Kernel184(Game, ts + f / 5000, 0); }),
                       new FrameStream(t0 + f / 9, f / 30, t0 + 6 * f, ts => l3.Kernel184(Other, ts, W)));
            int rl3 = l3.ComputeCurrentFps(t0 + 6 * f, f);
            soft(within(rl3, 59, 61), "L3 foreign 30 into the window next to own DXGI 60 reads 60 (" + rl3 + ")");

            // Orion T-3 #4: DXGI 42 then 184 1 ms later for the same frame, one PID, 35 Hz, 30 s.
            // The switch from DXGI to the window tier must not report the same frame as a second raw interval.
            var dup = make(W);
            int intervals = 0;
            dup.RawFrameRecorded = (pid, ms) => { intervals++; };
            long p35 = f / 35;
            RunStreams(new FrameStream(t0, p35, t0 + 1050 * p35, ts => { dup.PresentFrom(Game, ts, 0x6A11UL); dup.Kernel184(Game, ts + f / 1000, W); }));
            soft(intervals == 1049, "Orion #4 1050 frames seen by DXGI and 184 report 1049 raw intervals, the tier switch adds none (" + intervals + ")");

            // Sparse foreground window next to a fast same-PID window: the foreground window is read (T-2 rule).
            foreach (int hz in new int[] { 4, 6, 8 })
            {
                var sp = make(W);
                RunStreams(new FrameStream(t0, f / hz, t0 + 8 * f, ts => sp.Kernel184(Game, ts, W)),
                           new FrameStream(t0 + f / 500, f / 144, t0 + 8 * f, ts => sp.Kernel184(Game, ts, W2)));
                int rs = sp.ComputeCurrentFps(t0 + 8 * f, f);
                soft(within(rs, hz - 1, hz + 1), "sparse foreground window " + hz + " Hz next to a 144 FPS same-PID window reads " + hz + " (" + rs + ")");
            }
        }

        if (failures.Count > 0)
            throw new Exception("FpsWindowChecks " + failures.Count + " failed:\n  " + string.Join("\n  ", failures.ToArray()));
    }

    // NVML faults inside nvml.dll if called while PnP removes the NVIDIA adapter (measured, uncatchable AV).
    // Only a QUERYREMOVE on an open device handle arrives before the driver stops.
    static void NvidiaRemovalChecks()
    {
        // Mapping only; the release itself is measured on hardware (pnputil /restart-device).
        Check(NativeSensorEngine.ClassifyHandleEvent(NativeSensorEngine.CmActionQueryRemove, true) == NativeSensorEngine.RemovalStep.Release, "QUERYREMOVE maps to release");
        Check(NativeSensorEngine.ClassifyHandleEvent(NativeSensorEngine.CmActionRemovePending, true) == NativeSensorEngine.RemovalStep.Release &&
              NativeSensorEngine.ClassifyHandleEvent(NativeSensorEngine.CmActionRemoveComplete, true) == NativeSensorEngine.RemovalStep.Release, "surprise removal events map to release");
        Check(NativeSensorEngine.ClassifyHandleEvent(NativeSensorEngine.CmActionQueryRemoveFailed, true) == NativeSensorEngine.RemovalStep.Reopen, "vetoed removal maps to reopen");
        Check(NativeSensorEngine.ClassifyHandleEvent(NativeSensorEngine.CmActionInterfaceArrival, true) == NativeSensorEngine.RemovalStep.None &&
              NativeSensorEngine.ClassifyHandleEvent(6, true) == NativeSensorEngine.RemovalStep.None, "other handle events are ignored");
        Check(NativeSensorEngine.ClassifyHandleEvent(NativeSensorEngine.CmActionRemoveComplete, false) == NativeSensorEngine.RemovalStep.None &&
              NativeSensorEngine.ClassifyHandleEvent(NativeSensorEngine.CmActionQueryRemoveFailed, false) == NativeSensorEngine.RemovalStep.None,
              "late event for a dropped watch does not release a reconnected NVML");

        string link = @"\\?\PCI#VEN_10DE&DEV_2520#4&f03c69c&0&0008#{5b45201d-f2f2-4f3b-85bb-30ff1f953599}";
        byte[] ev = new byte[24 + (link.Length + 1) * 2];
        System.Text.Encoding.Unicode.GetBytes(link).CopyTo(ev, 24);
        IntPtr mem = System.Runtime.InteropServices.Marshal.AllocHGlobal(ev.Length + 8);
        try
        {
            for (int i = 0; i < 8; i++) System.Runtime.InteropServices.Marshal.WriteByte(mem, ev.Length + i, (byte)'X');
            System.Runtime.InteropServices.Marshal.Copy(ev, 0, mem, ev.Length);
            Check(NativeSensorEngine.ReadInterfaceEventPath(mem, (uint)ev.Length) == link, "interface event symlink read at offset 24, stops at NUL");
            Check(NativeSensorEngine.ReadInterfaceEventPath(mem, 26) == null && NativeSensorEngine.ReadInterfaceEventPath(IntPtr.Zero, 400) == null, "short or empty event data ignored");
            Check(NativeSensorEngine.ReadInterfaceEventPath(mem, 24 + 10) == link.Substring(0, 5), "never reads past the reported event size");
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(mem); }

        Guid g = new Guid(NativeSensorEngine.DisplayAdapterInterfaceGuid);
        byte[] cf = NativeSensorEngine.BuildInterfaceClassFilter(g);
        Check(cf.Length == 416 && BitConverter.ToInt32(cf, 0) == 416 && BitConverter.ToInt32(cf, 4) == 0 && BitConverter.ToInt32(cf, 8) == 0, "class filter header (DEVICEINTERFACE)");
        byte[] gb = new byte[16]; Array.Copy(cf, 16, gb, 0, 16);
        Check(new Guid(gb) == g, "class filter carries GUID_DEVINTERFACE_DISPLAY_ADAPTER at offset 16");
        byte[] hf = NativeSensorEngine.BuildDeviceHandleFilter(new IntPtr(0x1234));
        Check(hf.Length == 416 && BitConverter.ToInt32(hf, 8) == 1 && BitConverter.ToInt64(hf, 16) == 0x1234, "handle filter (DEVICEHANDLE) carries the handle at offset 16");

        Check(NativeSensorEngine.IsNvidiaInterface(@"\\?\PCI#VEN_10DE&DEV_2520&SUBSYS_16F21043&REV_A1#4&f03c69c&0&0008#{5b45201d-f2f2-4f3b-85bb-30ff1f953599}"), "NVIDIA adapter interface");
        Check(!NativeSensorEngine.IsNvidiaInterface(@"\\?\PCI#VEN_8086&DEV_9A68#3&11583659&0&10#{5b45201d-f2f2-4f3b-85bb-30ff1f953599}") &&
              !NativeSensorEngine.IsNvidiaInterface(null), "Intel or empty interface is not watched");
        var parts = NativeSensorEngine.SplitMultiSz("a\0bc\0\0zz".ToCharArray());
        Check(parts.Count == 2 && parts[0] == "a" && parts[1] == "bc", "multi-sz list stops at the empty string");
        Check(NativeSensorEngine.SplitMultiSz(new char[] { '\0' }).Count == 0 && NativeSensorEngine.SplitMultiSz(null).Count == 0, "empty multi-sz");

        const long F = 1000;
        const long T0 = 7777777;
        Check(!NativeSensorEngine.ShouldRecheckAfterRemoval(T0 + 4999, T0, 0, F), "no interface recheck during the removal itself");
        Check(NativeSensorEngine.ShouldRecheckAfterRemoval(T0 + 5000, T0, 0, F), "first recheck 5 s after removal (surviving second NVIDIA GPU)");
        Check(!NativeSensorEngine.ShouldRecheckAfterRemoval(T0 + 9000, T0, T0 + 5000, F) &&
              NativeSensorEngine.ShouldRecheckAfterRemoval(T0 + 10000, T0, T0 + 5000, F), "rechecks at most every 5 s");
    }

    // Settings and HUD profiles must not get lost without a word.
    static void SettingsLossChecks()
    {
        var two = new System.Collections.Generic.List<HudProfile> { new HudProfile { Name = "Profil 2" }, new HudProfile { Name = "PROFIL 3" } };
        Check(HudProfileStore.SuggestName("Profil ", two) == "Profil 1", "the suggested profile name is not in use");
        two.Add(new HudProfile { Name = "Profil 1" });
        Check(HudProfileStore.SuggestName("Profil ", two) == "Profil 4", "the suggestion goes on after the last used number");
        Check(HudProfileStore.SuggestName("Profil ", null) == "Profil 1", "the first suggested profile name");

        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "VitalsLoss-" + Guid.NewGuid().ToString("N"));
        string ini = System.IO.Path.Combine(dir, "settings.ini");
        var culture = System.Threading.Thread.CurrentThread.CurrentUICulture;
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            // Emptied or filled with zeros by a power cut, one save after a good state.
            foreach (string broken in new[] { "", new string('\0', 300), "\r\n\r\n" })
            {
                var good = new AppSettings { WarnThresholdC = 95, English = true };
                good.SaveTo(ini);
                good.WarnThresholdC = 96;
                good.SaveTo(ini);
                System.IO.File.WriteAllText(ini, broken);
                var back = AppSettings.LoadFrom(ini, false, true);
                Check(back.WarnThresholdC == 95 && back.English, "a damaged settings.ini is replaced by the state before the last change");
                Check(AppSettings.LoadFrom(ini, false, false).WarnThresholdC == 95, "the restored settings are written back");
                Check(back.SaveTo(ini) && back.SaveTo(ini), "saving works after a restore");
                System.IO.File.WriteAllText(ini, broken);
                Check(AppSettings.LoadFrom(ini, false, false).WarnThresholdC == 95, "a damaged file never becomes the backup");
                System.IO.File.Delete(ini);
                Check(AppSettings.LoadFrom(ini, false, true).WarnThresholdC == 95 && System.IO.File.Exists(ini), "a crash between the two renames of a save loses nothing");
                foreach (string f in System.IO.Directory.GetFiles(dir)) System.IO.File.Delete(f);
            }

            // KI-16: cut off in the middle, or not our content at all. The good backup must win and survive every later save.
            foreach (string broken in new[] { "Version=6\r\nDiagnostics=False\r\n", "junk=x\r\n", "Version=6\r\nWarnThresholdC=9", "x", "[a]\r\nb=c" })
            {
                var good = new AppSettings { WarnThresholdC = 97, English = true, HudScalePercent = 150 };
                good.SaveTo(ini);
                good.SaveTo(ini);
                System.IO.File.WriteAllText(ini, broken);
                string label = " (" + broken.Replace("\r\n", "|") + ")";
                AppSettings.LoadFrom(ini, false, false);
                Check(System.IO.File.ReadAllText(ini + ".bak").Contains("WarnThresholdC=97"), "loading leaves the backup alone" + label);
                var back = AppSettings.LoadFrom(ini, false, true);
                Check(back.WarnThresholdC == 97 && back.HudScalePercent == 150 && back.English, "a cut or foreign settings.ini gives the saved settings" + label);
                Check(System.IO.File.ReadAllText(ini + ".bak").Contains("WarnThresholdC=97"), "the repair keeps the good backup" + label);
                System.IO.File.WriteAllText(ini, broken);
                Check(new AppSettings { WarnThresholdC = 80 }.SaveTo(ini) && System.IO.File.ReadAllText(ini + ".bak").Contains("WarnThresholdC=97"),
                    "a save over a cut file keeps the good backup" + label);
                foreach (string f in System.IO.Directory.GetFiles(dir)) System.IO.File.Delete(f);
            }

            // The first save after an upgrade leaves the old format as the backup.
            new AppSettings { WarnThresholdC = 97 }.SaveTo(ini);
            string v5 = System.IO.File.ReadAllText(ini).Replace("Version=6", "Version=5");
            foreach (string cut in new[] { "Version=6\r\nDiagnostics=False\r\n", "junk=x" })
            {
                System.IO.File.WriteAllText(ini + ".bak", v5);
                System.IO.File.WriteAllText(ini, cut);
                var up = AppSettings.LoadFrom(ini, false, true);
                Check(up.WarnThresholdC == 97 && up.SaveTo(ini) && up.SaveTo(ini) && System.IO.File.ReadAllText(ini + ".bak").Contains("WarnThresholdC=97"),
                    "a cut file beside an older backup gives the older settings");
            }
            // Cut inside the last line.
            var order = new AppSettings();
            order.MoveSection(HudSection.Gpu, -1);
            order.SaveTo(ini);
            order.SaveTo(ini);
            string full = System.IO.File.ReadAllText(ini), wanted = string.Join(",", order.HudOrder);
            System.IO.File.WriteAllText(ini, full.Substring(0, full.LastIndexOf("HudOrder=") + 10));
            var cutOrder = AppSettings.LoadFrom(ini, false, true);
            Check(string.Join(",", cutOrder.HudOrder) == wanted && System.IO.File.ReadAllText(ini + ".bak") == full, "a cut inside the last line keeps the HUD order and the backup");
            foreach (string f in System.IO.Directory.GetFiles(dir)) System.IO.File.Delete(f);

            // What a user removed or changed by hand stays; only what is missing comes from the backup.
            new AppSettings { WarnThresholdC = 97, HudScalePercent = 150 }.SaveTo(ini);
            new AppSettings { WarnThresholdC = 97, HudScalePercent = 150 }.SaveTo(ini);
            System.IO.File.WriteAllText(ini, "Version=6\r\nWarnThresholdC=91\r\n");
            var edited = AppSettings.LoadFrom(ini, false, false);
            Check(edited.WarnThresholdC == 91 && edited.HudScalePercent == 150, "a value set by hand beats the backup");
            // Complete files and old formats are read as they are, even beside a newer backup.
            string whole = System.IO.File.ReadAllText(ini + ".bak").Replace("WarnThresholdC=97", "WarnThresholdC=92");
            System.IO.File.WriteAllText(ini, whole.TrimEnd());
            Check(AppSettings.LoadFrom(ini, false, false).WarnThresholdC == 92, "a complete file without its last line break is complete");
            System.IO.File.WriteAllText(ini, "Version=5\r\nWarnThresholdC=88\r\nTrayStyle=1\r\n");
            Check(AppSettings.LoadFrom(ini, false, false).WarnThresholdC == 88, "an old format is not mixed with a newer backup");
            foreach (string f in System.IO.Directory.GetFiles(dir)) System.IO.File.Delete(f);
            System.IO.File.WriteAllText(ini, "WarnThresholdC=88\r\nPollIntervalMs=500\r\n");
            Check(AppSettings.LoadFrom(ini, false, true).WarnThresholdC == 88, "the first format without a version line still loads");
            foreach (string f in System.IO.Directory.GetFiles(dir)) System.IO.File.Delete(f);

            // No backup yet: defaults, but in the language of Windows.
            foreach (string lang in new[] { "en-US", "tr-TR" })
            {
                System.Threading.Thread.CurrentThread.CurrentUICulture = new System.Globalization.CultureInfo(lang);
                System.IO.File.WriteAllText(ini, "");
                Check(AppSettings.LoadFrom(ini, false, false).English == (lang == "en-US"), "an empty settings.ini keeps the language of Windows (" + lang + ")");
            }

            // Held by another program while Vitals starts.
            new AppSettings { WarnThresholdC = 97 }.SaveTo(ini);
            foreach (string f in System.IO.Directory.GetFiles(dir)) if (f != ini) System.IO.File.Delete(f);
            AppSettings locked;
            using (new System.IO.FileStream(ini, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.None))
                locked = AppSettings.LoadFrom(ini, false, true);
            Check(locked.WarnThresholdC == new AppSettings().WarnThresholdC, "an unreadable settings.ini without a backup gives defaults");
            Check(locked.SaveTo(ini) && locked.SaveTo(ini) && locked.SaveTo(ini), "saving works after the lock is gone");
            bool kept = false;
            foreach (string f in System.IO.Directory.GetFiles(dir)) kept |= System.IO.File.ReadAllText(f).Contains("WarnThresholdC=97");
            Check(kept, "settings that could not be read are kept beside the new ones");
        }
        finally
        {
            System.Threading.Thread.CurrentThread.CurrentUICulture = culture;
            System.IO.Directory.Delete(dir, true);
        }
    }

    // KI-25: the profiles the user saved survive a damaged file, and a deleted one does not come back.
    static string ProfileNames(string ini)
    {
        System.Collections.Generic.List<HudProfile> list;
        return HudProfileStore.TryLoadFrom(ini, out list) ? string.Join(",", list.ConvertAll(p => p.Name)) : "refused";
    }

    static bool AddProfile(string ini, HudProfile profile)
    {
        System.Collections.Generic.List<HudProfile> list;
        if (!HudProfileStore.TryLoadFrom(ini, out list)) return false;
        list.Add(profile);
        return HudProfileStore.SaveAllTo(ini, list);
    }

    static void HudProfileLossChecks()
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "VitalsProfiles-" + Guid.NewGuid().ToString("N"));
        string ini = System.IO.Path.Combine(dir, "hud_profiles.ini"), bak = ini + ".bak", old = ini + ".old";
        const string a = "İğne Şarjı 🎮", b = "Çöğüş";
        var none = new System.Collections.Generic.List<HudProfile>();
        Action clear = () => { foreach (string f in System.IO.Directory.GetFiles(dir)) System.IO.File.Delete(f); };
        Action saveBoth = () =>
        {
            clear();
            var s = new AppSettings { HudScalePercent = 150, HudBgOpacityPercent = 40, ShowGpuHotSpot = true, HudCustomX = -1200, HudCustomY = 35 };
            s.MoveSection(HudSection.Gpu, -1);
            AddProfile(ini, HudProfile.CaptureFrom(a, s));
            AddProfile(ini, HudProfile.CaptureFrom(b, new AppSettings()));
        };
        try
        {
            Check(ProfileNames(ini) == "", "first start: no profiles and no error");
            System.IO.Directory.CreateDirectory(dir);
            Check(ProfileNames(ini) == "" && System.IO.Directory.GetFiles(dir).Length == 0, "looking for profiles writes nothing");
            Check(AddProfile(ini, new HudProfile { Name = a }) && System.IO.File.Exists(bak), "the first profile has a backup at once");

            saveBoth();
            byte[] good = System.IO.File.ReadAllBytes(ini);
            string text = System.IO.File.ReadAllText(ini);
            Check(ProfileNames(ini) == a + "," + b, "both profiles are saved");
            var damaged = new System.Collections.Generic.Dictionary<string, byte[]>();
            var utf8 = new System.Text.UTF8Encoding(true);
            damaged["empty"] = new byte[0];
            damaged["only a byte order mark"] = utf8.GetPreamble();
            damaged["zeros"] = new byte[good.Length];
            damaged["junk"] = utf8.GetBytes("junk=x");
            damaged["not UTF-8"] = new byte[] { (byte)'[', (byte)'A', (byte)']', 10, 0xFF, 0xFE, 0xFD };
            damaged["only a name"] = utf8.GetBytes("[" + a + "]\r\n");
            damaged["cut before the second profile"] = utf8.GetBytes(text.Substring(0, text.IndexOf("[" + b + "]")));
            damaged["cut in the second name"] = utf8.GetBytes(text.Substring(0, text.IndexOf("[" + b + "]") + 3));
            damaged["cut in the last value"] = utf8.GetBytes(text.Substring(0, text.LastIndexOf("ShowDeviceName=") + 17));
            byte[] hole = (byte[])good.Clone();
            Array.Clear(hole, good.Length / 2, 64);
            damaged["zeros in the middle"] = hole;
            foreach (var d in damaged)
            {
                saveBoth();
                System.IO.File.WriteAllBytes(bak, good); // the same start for a version without a backup
                System.IO.File.WriteAllBytes(ini, d.Value);
                Check(ProfileNames(ini) == a + "," + b, "a damaged profile file gives the saved profiles: " + d.Key);
                Check(System.Linq.Enumerable.SequenceEqual(System.IO.File.ReadAllBytes(bak), good), "loading leaves the backup alone: " + d.Key);
                Check(AddProfile(ini, new HudProfile { Name = "C" }) && ProfileNames(ini) == a + "," + b + ",C", "saving after a restore keeps all profiles: " + d.Key);
                System.IO.File.WriteAllBytes(ini, d.Value);
                Check(ProfileNames(ini) == a + "," + b + ",C", "damaged again after the restore: " + d.Key);
            }

            // T-53: a damaged section line between a good first and last line. Its profile must not disappear from the backup too.
            string section = "[" + b + "]";
            foreach (string line in new[] { "[" + b + "!", "!" + b + "]", "{" + b + "}", "[" + b, b, "[]", "[" + b + "=", "[" + b + "]x=1" })
            {
                string bad = text.Replace(section, line);
                saveBoth();
                System.IO.File.WriteAllBytes(bak, good);
                System.IO.File.WriteAllText(ini, bad);
                Check(ProfileNames(ini) == a + "," + b, "a damaged section line gives the backup: " + line);
                Check(AddProfile(ini, new HudProfile { Name = "C" }) && ProfileNames(ini) == a + "," + b + ",C" && System.IO.File.ReadAllText(bak).Contains(section) &&
                    System.IO.File.Exists(old) && System.IO.File.ReadAllText(old) == bad, "saving after a damaged section line keeps all profiles: " + line);
                // The same damage in the backup and in a file of an older version, where nothing can restore it.
                clear();
                System.IO.File.WriteAllText(ini, bad);
                System.IO.File.WriteAllText(bak, bad);
                Check(AddProfile(ini, new HudProfile { Name = "C" }) && ProfileNames(ini) == a + ",C" && System.IO.File.Exists(old) && System.IO.File.ReadAllText(old) == bad &&
                    System.IO.File.Exists(bak + ".old"), "both with a damaged section line: the good profile stays and both files are kept: " + line);
                clear();
                string oldBad = bad.Substring(bad.IndexOf('[')).Replace("# end\r\n", "");
                System.IO.File.WriteAllText(ini, oldBad);
                Check(AddProfile(ini, new HudProfile { Name = "C" }) && System.IO.File.Exists(old) && System.IO.File.ReadAllText(old) == oldBad, "an older file with a damaged section line is kept: " + line);
            }
            System.Collections.Generic.List<HudProfile> rest;
            foreach (string line in new[] { "[" + b + "!", "!" + b + "]", "[]" })
            {
                clear();
                System.IO.File.WriteAllText(ini, text.Replace(section, line));
                Check(HudProfileStore.TryLoadFrom(ini, out rest) && rest.Count == 1 && rest[0].HudScalePercent == 150, "the values under a damaged section line do not go to the profile before it: " + line);
            }
            // What people write by hand is no damage.
            saveBoth();
            System.IO.File.WriteAllText(ini, text.Replace(section, "; note [x\r\n# other]\r\n\r\n  " + section + "  \r\nUnknownKey=[1]\r\n").Replace("HudScalePercent=150", "HudScalePercent = 120"));
            Check(HudProfileStore.TryLoadFrom(ini, out rest) && rest.Count == 2 && rest[0].HudScalePercent == 120, "comments, spaces and unknown keys by hand are no damage");

            // Every possible cut, not only the chosen ones.
            saveBoth();
            int wrong = 0, cuts = 0;
            for (int n = 0; n < good.Length; n += 7)
            {
                System.IO.File.WriteAllBytes(bak, good);
                byte[] part = new byte[n];
                Array.Copy(good, part, n);
                System.IO.File.WriteAllBytes(ini, part);
                cuts++;
                if (ProfileNames(ini) != a + "," + b) wrong++;
            }
            Check(wrong == 0, "a file cut anywhere gives both profiles: " + wrong + " of " + cuts + " wrong");

            // The restored profile is whole, and the active one is still found by its name.
            System.IO.File.WriteAllBytes(bak, good);
            System.IO.File.WriteAllText(ini, "");
            System.Collections.Generic.List<HudProfile> list;
            HudProfileStore.TryLoadFrom(ini, out list);
            var target = new AppSettings();
            var wanted = new AppSettings();
            wanted.MoveSection(HudSection.Gpu, -1);
            if (list.Count > 0) list[0].ApplyTo(target);
            Check(target.ActiveHudProfile == a && target.HudScalePercent == 150 && target.HudBgOpacityPercent == 40 && target.ShowGpuHotSpot && target.HudCustomX == -1200 &&
                string.Join(",", target.HudOrder) == string.Join(",", wanted.HudOrder), "a restored profile keeps its name, order and values");

            // Deleted on purpose.
            saveBoth();
            HudProfileStore.TryLoadFrom(ini, out list);
            list.RemoveAt(1);
            Check(HudProfileStore.SaveAllTo(ini, list) && ProfileNames(ini) == a, "a deleted profile stays deleted");
            System.IO.File.WriteAllText(ini, "");
            Check(ProfileNames(ini) == a, "a restore does not bring a deleted profile back");
            HudProfileStore.SaveAllTo(ini, none);
            Check(ProfileNames(ini) == "", "the last profile can be deleted");
            System.IO.File.WriteAllText(ini, "");
            Check(ProfileNames(ini) == "" && AddProfile(ini, new HudProfile { Name = "C" }) && ProfileNames(ini) == "C", "nothing comes back after the last profile was deleted");

            // Files of v0.5.0 to v0.9.1: no first and last line.
            saveBoth();
            string legacy = text.Substring(text.IndexOf('[')).Replace("# end\r\n", "");
            string legacyA = legacy.Substring(0, legacy.IndexOf("[" + b + "]"));
            clear();
            System.IO.File.WriteAllText(ini, legacy, System.Text.Encoding.UTF8);
            Check(ProfileNames(ini) == a + "," + b, "a file of an older version loads");
            Check(AddProfile(ini, new HudProfile { Name = "C" }) && ProfileNames(ini) == a + "," + b + ",C" && !System.IO.File.Exists(old), "a file of an older version is taken over without a copy");
            System.IO.File.WriteAllText(ini, legacyA, System.Text.Encoding.UTF8);
            Check(ProfileNames(ini) == a, "a profile deleted with an older version stays deleted");
            clear();
            System.IO.File.WriteAllText(ini, "", System.Text.Encoding.UTF8);
            Check(ProfileNames(ini) == "" && AddProfile(ini, new HudProfile { Name = "C" }) && !System.IO.File.Exists(old), "an older version's empty list is an empty list");
            saveBoth();
            string byHand = System.IO.File.ReadAllText(ini).Replace("HudScalePercent=150", "HudScalePercent=120") + "[D]\r\nShowFps=True\r\n";
            System.IO.File.WriteAllText(ini, byHand);
            HudProfileStore.TryLoadFrom(ini, out list);
            Check(list.Count == 3 && list[0].HudScalePercent == 120, "changes made by hand count");

            // Only the backup is left when Windows stops between the two renames of a save.
            saveBoth();
            System.IO.File.WriteAllBytes(bak, good);
            System.IO.File.Delete(ini);
            Check(ProfileNames(ini) == a + "," + b, "a missing file with a backup gives the backup");

            // Not readable now is not the same as empty.
            foreach (bool main in new[] { true, false })
            {
                saveBoth();
                System.IO.File.WriteAllBytes(bak, good);
                if (!main) System.IO.File.WriteAllText(ini, "");
                string held = main ? ini : bak;
                using (new System.IO.FileStream(held, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.None))
                {
                    Check(ProfileNames(ini) == "refused" && !AddProfile(ini, new HudProfile { Name = "C" }), "a locked file is not an empty list: " + (main ? "file" : "backup"));
                    Check(!HudProfileStore.SaveAllTo(ini, none), "nothing is written over profiles that cannot be read: " + (main ? "file" : "backup"));
                }
                Check(ProfileNames(ini) == a + "," + b, "all profiles are there after the lock: " + (main ? "file" : "backup"));
            }
            saveBoth();
            System.IO.File.SetAttributes(ini, System.IO.FileAttributes.ReadOnly);
            bool saved = HudProfileStore.SaveAllTo(ini, none);
            System.IO.File.SetAttributes(ini, System.IO.FileAttributes.Normal);
            Check(!saved && ProfileNames(ini) == a + "," + b, "a write-protected file stays as it is");
            saveBoth();
            System.IO.File.WriteAllBytes(bak, good);
            System.IO.File.SetAttributes(bak, System.IO.FileAttributes.ReadOnly);
            saved = AddProfile(ini, new HudProfile { Name = "C" });
            System.IO.File.SetAttributes(bak, System.IO.FileAttributes.Normal);
            Check(saved && ProfileNames(ini) == a + "," + b + ",C", "a backup that cannot be written does not stop the save");

            // Both damaged: what can be read is used, and what was there is kept beside the new file.
            saveBoth();
            string half = text.Substring(0, text.IndexOf("[" + b + "]") + 3);
            System.IO.File.WriteAllText(ini, half);
            System.IO.File.WriteAllText(bak, "junk=2");
            Check(ProfileNames(ini).StartsWith(a), "both damaged: the readable profile is used");
            Check(AddProfile(ini, new HudProfile { Name = "C" }) && System.IO.File.Exists(old) && System.IO.File.ReadAllText(old) == half &&
                System.IO.File.Exists(bak + ".old") && System.IO.File.ReadAllText(bak + ".old") == "junk=2", "both damaged: the old files are kept");
            saveBoth();
            System.IO.File.WriteAllBytes(ini, damaged["not UTF-8"]);
            System.IO.File.WriteAllText(bak, half);
            Check(ProfileNames(ini).StartsWith(a), "both damaged: the backup still has a readable profile");
            saveBoth();
            System.IO.File.WriteAllBytes(ini, damaged["not UTF-8"]);
            System.IO.File.WriteAllBytes(bak, damaged["zeros"]);
            Check(ProfileNames(ini) == "" && AddProfile(ini, new HudProfile { Name = "C" }) && ProfileNames(ini) == "C" &&
                System.IO.File.Exists(old) && System.Linq.Enumerable.SequenceEqual(System.IO.File.ReadAllBytes(old), damaged["not UTF-8"]), "both unreadable: new profiles can be saved and the old file is kept");
            Check(System.IO.Directory.GetFiles(dir, "*.tmp").Length == 0, "no temporary files are left");
        }
        finally
        {
            if (System.IO.Directory.Exists(dir))
            {
                foreach (string f in System.IO.Directory.GetFiles(dir)) System.IO.File.SetAttributes(f, System.IO.FileAttributes.Normal);
                System.IO.Directory.Delete(dir, true);
            }
        }
    }

    // UI-1/UI-2/UI-3: a stray click or Enter must not restart Vitals elevated, and the restart must survive a slow exit.
    static void AdminRestartChecks()
    {
        System.Windows.Forms.Button yes, no;
        System.Windows.Forms.CheckBox skip;
        System.Windows.Forms.Timer guard;
        var nonPublic = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        using (var dlg = TempPulseAppContext.BuildAdminPrompt(VitalsThemes.Get(default(UiThemeId)), out yes, out no, out skip, out guard))
        {
            Check(dlg.AcceptButton != yes, "Enter on the admin prompt does not mean Yes");
            Check(dlg.AcceptButton == no && dlg.CancelButton == no, "Enter and Esc on the admin prompt both mean Not now");
            Check(dlg.ActiveControl == no, "focus on the admin prompt starts on Not now");
            Check(!yes.Enabled, "Yes on the admin prompt starts disabled");
            Check(!skip.Checked, "Do not ask again starts unchecked");
            Check(guard != null && guard.Interval == AdminRestartPolicy.PromptInputGuardMs && !guard.Enabled, "prompt guard waits for the dialog to show");
            typeof(System.Windows.Forms.Form).GetMethod("OnShown", nonPublic).Invoke(dlg, new object[] { EventArgs.Empty });
            Check(guard.Enabled && !yes.Enabled, "showing the prompt starts the guard");
            typeof(System.Windows.Forms.Timer).GetMethod("OnTick", nonPublic).Invoke(guard, new object[] { EventArgs.Empty });
            Check(yes.Enabled && !guard.Enabled, "Yes on the admin prompt is enabled once the guard ends");
        }
        Check(AdminRestartPolicy.PromptInputGuardMs >= 500, "admin prompt ignores input for at least 500 ms");

        foreach (string id in new[] { "admin_fps", "about_admin", "about_exit", "about_reset", "about_update", "about_pawnio", "about_pawnio_repair" })
            Check(AdminRestartPolicy.IsGuardedAction(id, false), "guarded panel action " + id);
        Check(AdminRestartPolicy.IsGuardedAction("close", true) && !AdminRestartPolicy.IsGuardedAction("close", false),
            "the header X is guarded only when it quits Vitals");
        Check(!AdminRestartPolicy.IsGuardedAction("nav_dashboard", true) && !AdminRestartPolicy.IsGuardedAction(null, true), "ordinary panel buttons are not guarded");

        var gate = new PanelClickGate();
        gate.Press("admin_fps", true, false);
        Check(gate.Release("admin_fps") == "admin_fps", "panel button fires on release over the same button");
        gate.Press("admin_fps", true, true);
        Check(gate.Release("admin_fps") == null, "the click that activates the panel cannot restart as admin");
        gate.Press("close", AdminRestartPolicy.IsGuardedAction("close", true), true);
        Check(gate.Release("close") == null, "the click that activates the panel cannot quit Vitals with X");
        gate.Press("nav_dashboard", false, true);
        Check(gate.Release("nav_dashboard") == "nav_dashboard", "the activation click still works for ordinary buttons");
        gate.Press("admin_fps", true, false);
        Check(gate.Release("about_exit") == null, "press on one button and release on another fires nothing");
        gate.Press("admin_fps", true, false);
        Check(gate.Release(null) == null, "dragging off a button cancels it");

        Check(PanelClickGate.IsLeftClientActivation(new IntPtr((0x0201 << 16) | 1)), "left click in the client area is an activation click");
        Check(!PanelClickGate.IsLeftClientActivation(new IntPtr((0x0204 << 16) | 1)) && !PanelClickGate.IsLeftClientActivation(new IntPtr((0x0201 << 16) | 2)),
            "right clicks and caption clicks are not activation clicks");
        int mark = PanelClickGate.MarkTick(0);
        Check(mark != 0 && PanelClickGate.IsRecentActivation(mark + 100, mark), "a press right after activation counts as the activation click");
        Check(!PanelClickGate.IsRecentActivation(mark + PanelClickGate.ActivationWindowMs + 1, mark) && !PanelClickGate.IsRecentActivation(mark, 0),
            "an old activation does not swallow a later click");
        Check(PanelClickGate.IsRecentActivation(int.MinValue + 50, int.MaxValue - 50), "the activation window survives TickCount wrap");
        foreach (int tick in new[] { 0, 1, -1, int.MaxValue, int.MinValue })
            Check(PanelClickGate.IsRecentActivation(tick, PanelClickGate.MarkTick(tick)), "activation and press in the same tick count as the activation click (tick " + tick + ")");

        // The panel must use the gate: fire on release only, never from OnMouseDown.
        string panelSrc = System.IO.File.ReadAllText(System.IO.Path.Combine(
            Environment.GetEnvironmentVariable("VITALS_REPO_ROOT") ?? ".", "src", "MiniPanelForm.cs"));
        int down = panelSrc.IndexOf("protected override void OnMouseDown(", StringComparison.Ordinal);
        int up = panelSrc.IndexOf("protected override void OnMouseUp(", StringComparison.Ordinal);
        int upEnd = panelSrc.IndexOf("protected override", up + 10, StringComparison.Ordinal);
        string downBody = down >= 0 && up > down ? panelSrc.Substring(down, up - down) : "";
        string upBody = up >= 0 && upEnd > up ? panelSrc.Substring(up, upEnd - up) : "";
        Check(downBody.Contains("_clickGate.Press(") && !downBody.Contains("OnClick") && !downBody.Contains("FireButton("),
            "panel OnMouseDown only records the press");
        Check(upBody.Contains("_clickGate.Release(") && upBody.Contains("FireButton("), "panel OnMouseUp fires through the gate");
        Check(downBody.Contains("IsGuardedAction(") && downBody.Contains("IsRecentActivation("), "panel passes guard and activation state to the gate");
        Check(panelSrc.Contains("WM_MOUSEACTIVATE") && panelSrc.Contains("IsLeftClientActivation("), "panel marks activation clicks");

        gate.Press("admin_fps", true, false);
        gate.Cancel();
        Check(gate.Release("admin_fps") == null, "losing focus cancels a pending press");
        Check(gate.Release("admin_fps") == null, "a release without a press fires nothing");

        Check(AdminRestartPolicy.RestartMutexWaitMs >= 10000,
            "elevated restart waits at least 10 s for the old instance to release the mutex");
    }

    // C-1/S-2: the CPU temperature must say where it came from, and statistics must not mix sources.
    static void CpuTempSourceChecks()
    {
        Check(CpuTempSources.IsApproximate(CpuTempSource.ThermalZone) && CpuTempSources.IsApproximate(CpuTempSource.AcpiWmi),
            "ACPI thermal zone CPU temperature is marked approximate");
        Check(!CpuTempSources.IsApproximate(CpuTempSource.IntelPackage) && !CpuTempSources.IsApproximate(CpuTempSource.AmdPackage) &&
            !CpuTempSources.IsApproximate(CpuTempSource.HwInfo) && !CpuTempSources.IsApproximate(CpuTempSource.Afterburner) &&
            !CpuTempSources.IsApproximate(CpuTempSource.None), "package sensors are not marked approximate");
        foreach (CpuTempSource src in Enum.GetValues(typeof(CpuTempSource)))
        {
            string label = CpuTempSources.ReportLabel(src);
            Check(!string.IsNullOrEmpty(label) && label.IndexOf('\\') < 0 && label.IndexOf(':') < 0, "report label for CPU temperature source " + src);
        }

        var m = new SensorMetric("cpu", "CPU", "CPU");
        for (int i = 0; i < 5; i++) m.UpdateTemp(45f + i, "", (int)CpuTempSource.IntelPackage);
        Check(m.MinC == 45f && m.MaxC == 49f && m.History.Count == 5, "CPU statistics build up from one source");
        m.UpdateTemp(78f, "", (int)CpuTempSource.AcpiWmi);
        Check(m.MinC == 78f && m.MaxC == 78f && Math.Abs(m.AvgC - 78f) < 0.01f && m.History.Count == 1,
            "a CPU temperature source change starts min/avg/max and history again");
        m.SetUnavailable("Termal sensör okunamadı");
        m.UpdateTemp(80f, "", (int)CpuTempSource.AcpiWmi);
        Check(m.MinC == 78f && m.MaxC == 80f && m.History.Count == 2, "a gap in the same source keeps its statistics");
        m.UpdateTemp(60f, "", 0);
        Check(m.MinC == 60f && m.MaxC == 60f, "an unspecified source counts as a different source");

        var snap = new SystemSnapshot { Cpu = new SensorMetric("cpu", "CPU", "CPU"), Gpu = new SensorMetric("gpu", "GPU", "GPU") };
        snap.Cpu.UpdateTemp(71.5f, "", (int)CpuTempSource.AcpiWmi);
        snap.CpuTempSource = CpuTempSource.AcpiWmi;
        string rep = HardwareReport.Format(snap, new ReportState(), "--");
        Check(rep.Contains(CpuTempSources.ReportLabel(CpuTempSource.AcpiWmi)) && rep.Contains("approximate"),
            "report names an approximate CPU temperature source");
        snap.CpuTempSource = CpuTempSource.IntelPackage;
        rep = HardwareReport.Format(snap, new ReportState(), "--");
        Check(rep.Contains(CpuTempSources.ReportLabel(CpuTempSource.IntelPackage)) && !rep.Contains("approximate"),
            "report names a package CPU temperature source");

        // 2-arg UpdateTemp (GPU, drives) never resets on its own.
        var g2 = new SensorMetric("gpu", "GPU", "GPU");
        g2.UpdateTemp(50f, ""); g2.UpdateTemp(70f, "");
        Check(g2.MinC == 50f && g2.MaxC == 70f && g2.History.Count == 2, "GPU and drive statistics are not affected by source tracking");

        // A source change after Reset while unavailable still clears the old source's history.
        var mr = new SensorMetric("cpu", "CPU", "CPU");
        mr.UpdateTemp(40f, "", (int)CpuTempSource.IntelPackage);
        mr.UpdateTemp(41f, "", (int)CpuTempSource.IntelPackage);
        mr.SetUnavailable("Termal sensör okunamadı");
        mr.ResetMinMax();
        mr.UpdateTemp(60f, "", (int)CpuTempSource.AcpiWmi);
        Check(mr.History.Count == 1 && mr.MinC == 60f, "source change after reset while unavailable clears history");

        // ShowTemp shows a value without touching statistics.
        var ms = new SensorMetric("cpu", "CPU", "CPU");
        ms.UpdateTemp(50f, "", (int)CpuTempSource.IntelPackage);
        ms.ShowTemp(90f, "");
        Check(ms.Available && ms.CurrentC == 90f && ms.MaxC == 50f && ms.History.Count == 1, "a shown-only reading does not enter statistics");

        // Engine sequences through CpuTempSourceGate.Apply at the default 100 ms poll (ticks = ms).
        const long Tps = 1000;
        Func<SystemSnapshot> newSnap = () => new SystemSnapshot { Cpu = new SensorMetric("cpu", "CPU", "CPU"), Gpu = new SensorMetric("gpu", "GPU", "GPU") };

        // a) HWiNFO glitch: its retry waits 3 s, the thermal zone answers meanwhile, then HWiNFO is back.
        var sa = newSnap(); var ga = new CpuTempSourceGate(); long now = 0;
        for (int i = 0; i < 50; i++, now += 100) CpuTempSourceGate.Apply(sa, ga, true, 70f + (i % 5), CpuTempSource.HwInfo, "", now, Tps);
        for (int i = 0; i < 30; i++, now += 100)
        {
            CpuTempSourceGate.Apply(sa, ga, true, 48f, CpuTempSource.ThermalZone, "", now, Tps);
            Check(sa.Cpu.Available && sa.Cpu.CurrentC == 48f && sa.CpuTempSource == CpuTempSource.ThermalZone,
                "a reading from another source is shown at once with its own source");
        }
        Check(sa.Cpu.MinC == 70f && sa.Cpu.MaxC == 74f && sa.Cpu.History.Count == 50, "a 3 s HWiNFO glitch does not touch the statistics");
        CpuTempSourceGate.Apply(sa, ga, true, 72f, CpuTempSource.HwInfo, "", now, Tps);
        Check(ga.Committed == CpuTempSource.HwInfo && sa.Cpu.History.Count == 51, "statistics continue when the committed source returns");

        // b) The committed source dies and two lower sources alternate: one of them takes over after the window.
        var sb = newSnap(); var gb = new CpuTempSourceGate(); now = 0;
        CpuTempSourceGate.Apply(sb, gb, true, 80f, CpuTempSource.IntelPackage, "", now, Tps);
        bool switched = false;
        for (int i = 1; i <= 80; i++)
        {
            now += 100;
            CpuTempSource alt = (i % 2 == 0) ? CpuTempSource.ThermalZone : CpuTempSource.AcpiWmi;
            CpuTempSourceGate.Apply(sb, gb, true, 50f, alt, "", now, Tps);
            Check(sb.Cpu.CurrentC == 50f && sb.CpuTempSource == alt, "alternating fallback sources are shown live");
            if (gb.Committed != CpuTempSource.IntelPackage) { switched = true; Check(now >= 5000, "takeover waits for the confirmation window"); break; }
        }
        Check(switched && sb.Cpu.MaxC == 50f, "alternating fallback sources still take over the statistics");

        // c) A lower source with misses in between still takes over, and is shown while it answers.
        var sc = newSnap(); var gc = new CpuTempSourceGate(); now = 0;
        CpuTempSourceGate.Apply(sc, gc, true, 80f, CpuTempSource.IntelPackage, "", now, Tps);
        for (int i = 1; i <= 80; i++)
        {
            now += 100;
            bool ok = i % 2 == 0;
            CpuTempSourceGate.Apply(sc, gc, ok, 55f, CpuTempSource.AcpiWmi, "", now, Tps);
            Check(sc.Cpu.Available == ok && (ok ? sc.CpuTempSource == CpuTempSource.AcpiWmi : sc.CpuTempSource == CpuTempSource.None),
                "misses show unavailable, readings show their value");
        }
        Check(gc.Committed == CpuTempSource.AcpiWmi && sc.Cpu.MaxC == 55f, "misses between readings do not block a takeover");

        // d) No reading at all keeps the committed source and its statistics.
        var sd = newSnap(); var gd = new CpuTempSourceGate(); now = 0;
        CpuTempSourceGate.Apply(sd, gd, true, 60f, CpuTempSource.AmdPackage, "", now, Tps);
        for (int i = 0; i < 100; i++) { now += 100; CpuTempSourceGate.Apply(sd, gd, false, 0f, CpuTempSource.None, "", now, Tps); }
        CpuTempSourceGate.Apply(sd, gd, true, 62f, CpuTempSource.AmdPackage, "", now, Tps);
        Check(gd.Committed == CpuTempSource.AmdPackage && sd.Cpu.MinC == 60f && sd.Cpu.MaxC == 62f, "a long gap with no reading keeps the statistics");

        // Screens: approximate values carry "~".
        string panelSrc = System.IO.File.ReadAllText(System.IO.Path.Combine(Environment.GetEnvironmentVariable("VITALS_REPO_ROOT") ?? ".", "src", "PanelDashboardLayouts.cs"));
        var sv = newSnap();
        CpuTempSourceGate.Apply(sv, new CpuTempSourceGate(), true, 45.4f, CpuTempSource.ThermalZone, "", 0, Tps);
        Check(CpuTempSources.Format(sv, "{0:0}°C") == "~45°C" && CpuTempSources.IsMarked(sv), "approximate CPU temperature is marked on screen");
        sv.CpuTempSource = CpuTempSource.IntelPackage;
        Check(CpuTempSources.Format(sv, "{0:0}°C") == "45°C" && !CpuTempSources.IsMarked(sv), "package CPU temperature has no marker");
        int markedCalls = System.Text.RegularExpressions.Regex.Matches(panelSrc, @"CpuTempSources\.IsMarked\(snap\)").Count;
        Check(markedCalls >= 6, "panel CPU cells that format the value themselves get the approximate flag (" + markedCalls + ")");
        Check(System.Text.RegularExpressions.Regex.Matches(panelSrc, System.Text.RegularExpressions.Regex.Escape("(approx ? \"~\" : \"\")")).Count >= 6,
            "panel draw helpers put the marker on the value, not only in the title");
        string programSrc = System.IO.File.ReadAllText(System.IO.Path.Combine(Environment.GetEnvironmentVariable("VITALS_REPO_ROOT") ?? ".", "src", "Program.cs"));
        Check(programSrc.Contains("\"CPU (~ACPI)\""), "overheat alert names an approximate CPU temperature");

        var gw = new CpuTempSourceGate();
        Check(Math.Abs(gw.ConfirmWindowSeconds - 5.0) < 0.001, "takeover window is 5 s at fast polling");
        gw.NotePoll(1000, 1000); gw.NotePoll(3000, 1000);
        Check(Math.Abs(gw.ConfirmWindowSeconds - 7.0) < 0.001, "takeover window stretches past the fallback retry at 2 s polling");
        gw.NotePoll(60000, 1000);
        Check(Math.Abs(gw.ConfirmWindowSeconds - 7.0) < 0.001, "a stall does not stretch the takeover window past the 2 s poll maximum");
        Check(!panelSrc.Contains("string.Format(\"{0:0}°C\", snap.Cpu.CurrentC)") && !panelSrc.Contains("string.Format(\"{0:0}°\", snap.Cpu.CurrentC)"),
            "panel layouts format the CPU temperature through the marker helper");
        string overlaySrc = System.IO.File.ReadAllText(System.IO.Path.Combine(Environment.GetEnvironmentVariable("VITALS_REPO_ROOT") ?? ".", "src", "OverlayForm.cs"));
        Check(overlaySrc.Contains("CpuTempSources.Format(snap") && !overlaySrc.Contains("string.Format(\"{0:0}°\", snap.Cpu.CurrentC)"),
            "the HUD formats the CPU temperature through the marker helper");

        // Report: no source row before any source is known.
        var sn = newSnap(); sn.Cpu.UpdateTemp(50f, "");
        Check(!HardwareReport.Format(sn, new ReportState(), "--").Contains("CPU temp source") &&
            !HardwareReport.Format(sn, new ReportState(), "--").Contains("CPU sıcaklık kaynağı"), "report omits an unknown CPU temperature source");

        // Game session: package readings win over ACPI readings; ACPI only sessions are marked approximate.
        Func<int, GameSessionSummary> runSession = acpiFrom =>
        {
            var gst = new GameSessionTracker();
            var gs = newSnap();
            double t = 0.0;
            for (int k = 0; k < 100; k++)
            {
                bool acpi = k >= acpiFrom;
                gs.Fps = 200; gs.FrameTimeMs = 5f;
                gs.CpuTempSource = acpi ? CpuTempSource.AcpiWmi : CpuTempSource.IntelPackage;
                gs.Cpu.UpdateTemp(acpi ? 55f : 90f, "", (int)gs.CpuTempSource);
                gst.ObserveSample(t, 5150, "cs2", gs);
                for (int f = 0; f < 10; f++) gst.RecordRawFrame(5150, 5f);
                t += 0.5;
            }
            gs.Fps = -1; gs.FrameTimeMs = 0f;
            gst.ObserveSample(t + 35.0, 0, null, gs);
            return gst.LastCompleted;
        };
        var sum = runSession(10);
        Check(sum != null && sum.HasCpuTemp && sum.CpuMaxC == 55f && sum.CpuTempApproximate,
            "a short package stretch does not stand in for a mostly ACPI session");
        sum = runSession(90);
        Check(sum != null && sum.HasCpuTemp && sum.CpuMaxC == 90f && Math.Abs(sum.CpuAvgC - 90f) < 0.01f && !sum.CpuTempApproximate,
            "game session keeps package readings and does not mix in a late ACPI fallback");
        sum = runSession(0);
        Check(sum != null && sum.HasCpuTemp && sum.CpuMaxC == 55f && sum.CpuTempApproximate &&
            sum.FormatText(true).Contains("approx") && sum.FormatText(false).Contains("yaklaşık"),
            "game session with only ACPI readings is marked approximate");
    }

    static void Main()
    {
        AdminRestartChecks();
        SettingsLossChecks();
        HudProfileLossChecks();
        CpuTempSourceChecks();
        UpdateChecks();
        StudioChecks();
        DiskHealthChecks();
        SensorGuardChecks();
        ClevoDetectionChecks();
        CpuPowerProfileChecks();
        LaptopFanChecks();
        ReportChecks();
        DiagnosticChecks();
        FallbackChecks();
        CompatibilityChecks();
        ThermalChecks();
        var settings = new AppSettings();
        var power = new RunningStats();
        power.Record(6f);
        power.Record(21f);
        power.Reset();
        Check(power.HasStats && power.Avg == 21f && power.Min == 21f, "active reset");
        power.Reset(false);
        Check(!power.HasStats && power.Avg == 0f, "sleep reset");
        power.Record(7f);
        Check(power.Avg == 7f && power.Max == 7f, "no stale power on wake");
        Check(RamCleaner.FreedMb(1500, -1) < 0 && RamCleaner.FreedMb(-1, 200) < 0, "missing RAM sample");
        Check(RamCleaner.FreedMb(100, 110) == 0 && RamCleaner.FreedMb(110, 100) == 10, "RAM delta");
        Check(UiText.FrameMs(-1) == "--" && UiText.FrameMs(float.NaN) == "--" && UiText.FrameMs(10) != "--", "frame time fallback");
        Check(HudProfileStore.SanitizeName(new string('a', 21) + "🎮").Length == 21, "profile Unicode boundary");
        settings.ActiveHudProfile = "Test";
        settings.ApplyHudPreset(0);
        Check(settings.ActiveHudProfile == "", "preset clears previous profile");
        settings.MoveSection(HudSection.Gpu, -1);
        var custom = settings.HudOrder.ToArray();
        for (int i = 0; i < 1000; i++) settings.NormalizeHudOrder();
        Check(settings.HudOrder.Count == custom.Length && settings.HudOrder[0] == HudSection.Gpu, "custom order");
        for (int i = 0; i < custom.Length; i++) Check(settings.HudOrder[i] == custom[i], "preserve order");
        settings.HudOrder[1] = settings.HudOrder[0];
        settings.HudOrder[2] = (HudSection)999;
        settings.NormalizeHudOrder();
        Check(settings.HudOrder.Count == 9 && settings.HudOrder[0] == HudSection.Gpu, "repair order");
        foreach (var section in custom) Check(settings.HudOrder.Contains(section), "restore missing section");

        using (var left = OverlayForm.CreateHudFormat(StringAlignment.Near))
        using (var right = OverlayForm.CreateHudFormat(StringAlignment.Far))
        using (var icon = new Bitmap(32, 32))
        using (var graphics = Graphics.FromImage(icon))
        {
            TrayIconRenderer.DrawPreview(graphics, new Rectangle(0, 0, 32, 32), (TrayIconStyle)0,
                VitalsThemes.Get(settings.UiTheme), "42", "CPU", Color.Blue, 0.5f);
            Check(left.Alignment == StringAlignment.Near && left.LineAlignment == StringAlignment.Near,
                "tray rendering preserves top-left HUD anchor");
            Check(right.Alignment == StringAlignment.Far && right.LineAlignment == StringAlignment.Near,
                "box values use the same row origin");
            Check(left.FormatFlags == right.FormatFlags && (left.FormatFlags & StringFormatFlags.NoWrap) != 0,
                "consistent single-line HUD metrics");
        }
        Size screen = new Size(1366, 768);
        Check(OverlayForm.FitHud(1785, 34, screen) == new Size(1366, 26), "strip");
        Check(OverlayForm.FitHud(500, 1000, screen) == new Size(384, 768), "box");
        Check(OverlayForm.FitHud(420, 200, screen) == new Size(420, 200), "no upscale");

        Check(NativeSensorEngine.ClassifyNvml(false, 0, 0, 0) == State.Sleeping, "sleep hint");
        Check(NativeSensorEngine.ClassifyNvml(false, 0, 41, 0) == State.Ready, "wake");
        Check(NativeSensorEngine.ClassifyNvml(true, 0, 0, 0) == State.Unknown, "desktop");
        Check(NativeSensorEngine.ClassifyNvml(false, 999, 0, 0) == State.Unknown, "ambiguous");
        Check(NativeSensorEngine.ClassifyNvml(false, 15, 0, 0) == State.Lost, "lost device");
        Check(NativeSensorEngine.ClassifyNvml(false, 0, 40, 1) == State.Lost, "driver reset");
        Check(NativeSensorEngine.ClassifyNvml(true, 0, 40, 3) == State.Ready, "optional pstate");

        OptimusStartupChecks();
        NvidiaRemovalChecks();
        FpsFlushChecks();
        WakeSettleChecks();
        NvidiaReturnChecks();
        SnapshotSkipChecks();
        FpsTierReturnChecks();
        FpsLossCounterChecks();
        FpsWindowChecks();

        var policy = new NativeSensorEngine.GpuPollPolicy();
        long hz = Stopwatch.Frequency;
        Check(policy.ShouldRead(0, 1), "D0 active");
        policy.Observe(0, true);
        Check(policy.ShouldRead(hz / 2, 1), "brief idle keeps normal cadence");
        policy.Observe(hz, true);
        Check(policy.Quiet && !policy.ShouldRead(hz + hz / 2, 1), "stop frequent idle probes");
        Check(policy.ShouldRead(3 * hz, 1), "D0 sample due");
        policy.Observe(3 * hz, true);
        Check(!policy.ShouldRead(4 * hz, 4), "D3 stops polling");
        Check(!policy.ShouldRead(10 * hz, 4), "no timer wakeup");
        Check(policy.ShouldRead(10 * hz + 1, 1), "D0 resumes immediately");
        Check(!policy.ShouldRead(11 * hz, 2) && !policy.ShouldRead(12 * hz, 3), "D1 and D2");
        Check(policy.ShouldRead(13 * hz, 0), "missing power data falls back");
        policy.Observe(13 * hz, true);
        policy.Observe(14 * hz, true);
        policy.Observe(16 * hz, false);
        Check(!policy.Quiet && policy.ShouldRead(16 * hz + 1, 1), "active restores normal cadence");
        var probe = new SystemSnapshot { Gpu = new SensorMetric("gpu", "GPU", "test") };
        probe.Gpu.UpdateTemp(43, "old");
        probe.Gpu.SetUnavailable("sleep");
        Check(!probe.Gpu.Available && string.IsNullOrEmpty(probe.Gpu.Subtitle), "no stale subtitle");
        Check(probe.Gpu.MaxC == 43 && probe.Gpu.UnavailableReason == "sleep", "preserve stats and reason");
        var trace = new NativeSensorEngine.WakeTrace();
        trace.Observe(0, 4, State.Sleeping, probe);
        probe.Gpu.UpdateTemp(58, "first");
        probe.GpuPowerAvailable = true;
        probe.GpuPowerWatts = 6.101f;
        trace.Observe(hz, 1, State.Ready, probe);
        Check(trace.Take() == null && probe.Gpu.Subtitle == "first", "live first sample before comparison");
        probe.Gpu.UpdateTemp(43, "next");
        probe.GpuPowerWatts = 21.001f;
        var thread = System.Threading.Thread.CurrentThread;
        var original = thread.CurrentCulture;
        try
        {
            thread.CurrentCulture = new System.Globalization.CultureInfo("tr-TR");
            trace.Observe(hz + (hz + 3) / 4, 1, State.Ready, probe);
            string pair = trace.Take();
            Check(pair.Contains("firstC=58 firstW=6.101 ") && pair.Contains("nextC=43 nextW=21.001"), "invariant wake pair");
            Check(pair.Contains("nextMs=250 ") && trace.Take() == null, "one pair per wake");
        }
        finally { thread.CurrentCulture = original; }
        trace.Observe(2 * hz, 1, State.Ready, probe);
        Check(trace.Take() == null && probe.Gpu.MaxC == 58, "continuous D0 keeps real maxima");
        trace.Observe(3 * hz, 4, State.Sleeping, probe);
        trace.Observe(4 * hz, 1, State.Ready, probe);
        trace.Observe(10 * hz, 1, State.Ready, probe);
        Check(trace.Take() == null, "ignore long gaps");
        trace.Observe(11 * hz, 4, State.Sleeping, probe);
        trace.Observe(12 * hz, 1, State.Ready, probe);
        probe.Gpu.SetUnavailable("sleep");
        probe.GpuPowerAvailable = false;
        trace.Observe(13 * hz, 4, State.Sleeping, probe);
        Check(trace.Take().Contains("nextState=Sleeping nextC=-1 nextW=-1"), "brief wake returns to sleep");

        var snap = new SystemSnapshot { CpuPowerWatts = 20 };
        Check(snap.FormatCpuPower("{0:0}W") == "20W", "measured");
        snap.CpuPowerEstimated = true;
        Check(snap.FormatCpuPower("{0:0}W") == "~20W", "estimate");

        using (var tracker = new FpsTracker(42))
        {
            long now = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 100;
            float[] history = new float[72];
            int count, low;
            float ms;
            for (int i = 600; i >= 0; i--) tracker.Present(now - i * step);
            tracker.CopyFrameTimes(history, out count, out ms, out low, 100);
            Check(count == 72 && low == 100 && Math.Abs(ms - 10) < 0.01, "wrapped history");
            tracker.CopyFrameTimes(history, out count, out ms, out low, 70);
            Check(low == 70, "cached percentile cap");
            tracker.Present(now - step);
            tracker.Present(now + 35 * step);
            tracker.CopyFrameTimes(history, out count, out ms, out low, 100);
            Check(Math.Abs(history[71] - 350) < 0.1, "stutter and out-of-order");
            tracker.Present(now + 300 * step);
            tracker.CopyFrameTimes(history, out count, out ms, out low, 100);
            Check(count == 0 && low == -1, "gap resets history");
            tracker.Present(now + 301 * step);
            tracker.CopyFrameTimes(history, out count, out ms, out low, 100);
            Check(count == 1 && low == -1 && Math.Abs(ms - 10) < 0.01, "resume");
        }
        Check(UpdateChecker.FormatStatusMessage(UpdateStatusKind.UpToDateTag, "v0.6.0", 0, false) == "Güncelsin (v0.6.0)", "updater status TR");
        Check(UpdateChecker.FormatStatusMessage(UpdateStatusKind.UpToDateTag, "v0.6.0", 0, true) == "Up to date (v0.6.0)", "updater status EN");
        Check(UpdateChecker.FormatStatusMessage(UpdateStatusKind.Downloading, "", 45, true) == "Downloading update... 45%", "updater download pct EN");
        Check(UpdateChecker.FormatStatusMessage(UpdateStatusKind.UnexpectedResponse, "", 0, true).Contains("Unexpected"), "updater unexpected EN");
        Check(UpdateChecker.FormatStatusMessage(UpdateStatusKind.IntegrityFailed, "", 0, false).Contains("SHA-256"), "updater integrity TR");
        var redirInfo = UpdateChecker.ParseRedirectLocation("https://github.com/ibrahim4505/Vitals/releases/tag/v0.6.0");
        Check(redirInfo != null && redirInfo.Sha256Url == "https://github.com/ibrahim4505/Vitals/releases/download/v0.6.0/SHA256SUMS.txt", "updater sha256 url");
        byte[] sampleBytes = System.Text.Encoding.ASCII.GetBytes("vitals-test-payload");
        string sampleHash;
        using (var sha = System.Security.Cryptography.SHA256.Create())
        {
            byte[] h = sha.ComputeHash(sampleBytes);
            var sb = new System.Text.StringBuilder(64);
            for (int i = 0; i < h.Length; i++) sb.Append(h[i].ToString("x2"));
            sampleHash = sb.ToString();
        }
        string fakeSums = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  Vitals-PC-v0.6.0.zip\n" + sampleHash + "  *Vitals.exe\n";
        Check(UpdateChecker.ParseExpectedSha256(fakeSums, "Vitals.exe") == sampleHash, "parse sha256 sums");
        Check(UpdateChecker.ParseExpectedSha256(fakeSums, "Missing.exe") == null, "parse sha256 missing");
        Check(UpdateChecker.VerifySha256(sampleBytes, sampleHash), "verify sha256 match");
        Check(!UpdateChecker.VerifySha256(System.Text.Encoding.ASCII.GetBytes("tampered"), sampleHash), "verify sha256 mismatch");
        UpdaterChecks.Run(Check);
        Check(!UpdateChecker.IsNewerVersion("0.6.0", "git-abc", "not-a-version"), "invalid version tag rejected");
        Version dummyVer;
        Check(!UpdateChecker.TryParseLooseVersion("not-a-version", out dummyVer) && UpdateChecker.TryParseLooseVersion("v0.6.1", out dummyVer), "version tag parser strict");

        // Fault simulations: NVML TDR reset required (16), GPU lost (15), percent-only fan clear (no OK (-1%)), recovery
        Check(NativeSensorEngine.ClassifyNvml(false, 16, 0, 0) == State.Lost &&
            NativeSensorEngine.ClassifyNvml(true, 0, 45, 16) == State.Lost, "NVML_ERROR_RESET_REQUIRED triggers reconnect");
        Check(NativeSensorEngine.ClassifyNvml(true, 0, 0, 0) == State.Unknown &&
            NativeSensorEngine.ClassifyNvml(false, 0, 200, 0) == State.Unknown, "reject desktop 0C and 200C");
        var pctOnlyFan = new SystemSnapshot {
            Cpu = new SensorMetric("cpu", "CPU", "CPU"), Gpu = new SensorMetric("gpu", "GPU", "RTX"),
            GpuFanAvailable = true, GpuFanRpm = -1, GpuFanPercent = 47
        };
        NativeSensorEngine.ClearGpuFanPercentIfNoRpm(pctOnlyFan);
        string pctClearedRep = HardwareReport.Format(pctOnlyFan, new ReportState { Sources = ReportGpu.NVML, GpuFanSource = "NVML" }, "--");
        Check(!pctOnlyFan.GpuFanAvailable && !pctClearedRep.Contains("-1%") && pctClearedRep.Contains("GPU fan                UNAVAILABLE"), "percent-only GPU fan cleared cleanly without -1%");
        // Second defense in report even if a caller leaves GpuFanAvailable=true with invalid values
        pctOnlyFan.GpuFanAvailable = true;
        pctOnlyFan.GpuFanRpm = -1;
        pctOnlyFan.GpuFanPercent = -1;
        string defenseRep = HardwareReport.Format(pctOnlyFan, new ReportState { Sources = ReportGpu.NVML, GpuFanSource = "NVML" }, "--");
        Check(!defenseRep.Contains("-1%") && defenseRep.Contains("GPU fan                UNAVAILABLE"), "report rejects invalid GPU fan values");
        foreach (int badRpm in new[] { 1, 65535 })
        {
            var badFan = new SystemSnapshot {
                Cpu = new SensorMetric("cpu", "CPU", "CPU"), Gpu = new SensorMetric("gpu", "GPU", "RTX"),
                CpuFanAvailable = true, CpuFanRpm = badRpm, GpuFanAvailable = true, GpuFanRpm = badRpm
            };
            string badRep = HardwareReport.Format(badFan, new ReportState { CpuFanSource = "Test", GpuFanSource = "Test" }, "--");
            Check(badRep.Contains("CPU fan                UNAVAILABLE") && badRep.Contains("GPU fan                UNAVAILABLE"),
                "report rejects out-of-range fan RPM " + badRpm);
        }
        // Valid EC/ACPI RPM is preserved when NVML fan percent is cleared
        var rpmAndPctFan = new SystemSnapshot {
            Cpu = new SensorMetric("cpu", "CPU", "CPU"), Gpu = new SensorMetric("gpu", "GPU", "RTX"),
            GpuFanAvailable = true, GpuFanRpm = 3100, GpuFanPercent = 47
        };
        NativeSensorEngine.ClearGpuFanPercentIfNoRpm(rpmAndPctFan);
        string rpmKeptRep = HardwareReport.Format(rpmAndPctFan, new ReportState { Sources = ReportGpu.NVML, GpuFanSource = "ASUS ACPI" }, "--");
        Check(rpmAndPctFan.GpuFanAvailable && rpmKeptRep.Contains("GPU fan                OK (3100 RPM)"), "valid RPM preserved when GPU fan percent cleared");
        // Simulate Lost (16) -> clear -> subsequent valid Ready sample recovery
        Check(NativeSensorEngine.ClassifyNvml(false, 16, 0, 0) == State.Lost &&
            NativeSensorEngine.ClassifyNvml(false, 0, 44, 0) == State.Ready, "NVML reset recovery transition");
        rpmAndPctFan.Gpu.SetUnavailable("GPU yeniden bağlanıyor");
        Check(!rpmAndPctFan.Gpu.Available, "GPU unavailable during reconnect");
        rpmAndPctFan.Gpu.UpdateTemp(44, "recovered");
        rpmAndPctFan.GpuFanPercent = 38;
        string recoveredRep = HardwareReport.Format(rpmAndPctFan, new ReportState { Sources = ReportGpu.NVML, GpuFanSource = "ASUS ACPI" }, "--");
        Check(rpmAndPctFan.Gpu.Available && recoveredRep.Contains("44 °C") && recoveredRep.Contains("3100 RPM (38%)"), "GPU recovers cleanly after reset");
        var warnHealth = new DiskHealth(85, 4, true);
        Check(warnHealth.Remaining == 15 && warnHealth.WarningText(true) == "SMART warning" &&
            warnHealth.WarningText(false) == "SMART uyarısı", "NVMe SMART critical warning");
        var savedCulture = System.Threading.Thread.CurrentThread.CurrentCulture;
        try
        {
            foreach (string loc in new[] { "de-DE", "ja-JP", "tr-TR", "en-US" })
            {
                System.Threading.Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(loc);
                var locSnap = new SystemSnapshot {
                    Cpu = new SensorMetric("cpu", "CPU", "Test CPU"),
                    Gpu = new SensorMetric("gpu", "GPU", "Test GPU"),
                    CpuPowerWatts = 24.5f, CpuPowerAvailable = true, RamTotalGb = 31.7f, RamSpeedMhz = 4800
                };
                locSnap.Cpu.UpdateTemp(44.5f, "");
                locSnap.Gpu.UpdateTemp(39.0f, "");
                locSnap.SetNvmlVram(8UL << 30, 2UL << 30, 6UL << 30);
                string rep = HardwareReport.Format(locSnap, new ReportState { Model = "Locale " + loc, Sources = ReportGpu.NVML }, "--");
                Check(rep.Contains("Locale " + loc) && rep.Contains("44.5 °C"), "locale safe report " + loc);
            }
        }
        finally { System.Threading.Thread.CurrentThread.CurrentCulture = savedCulture; }
        // NVML v2 VRAM semantics: reserved separated from used, 0% and 100% bounds, no double-subtraction, overflow rejected
        const ulong MiB = 1024UL * 1024UL;
        var v2Snap = new SystemSnapshot();
        Check(v2Snap.SetNvmlVramV2(6144 * MiB, 0, 5994 * MiB, 150 * MiB) && v2Snap.VramAvailable &&
            v2Snap.VramUsedGb == 0f && Math.Abs(v2Snap.VramTotalGb - (5994f / 1024f)) < 0.01f && v2Snap.VramPercent == 0f, "NVML v2 0% idle uses usable total (total - reserved)");
        Check(v2Snap.SetNvmlVramV2(6144 * MiB, 5994 * MiB, 0, 150 * MiB) && v2Snap.VramAvailable &&
            Math.Abs(v2Snap.VramTotalGb - (5994f / 1024f)) < 0.01f && Math.Abs(v2Snap.VramPercent - 100f) < 0.01f, "NVML v2 100% full with reserved hits 100%");
        Check(v2Snap.SetNvmlVramV2(6144 * MiB, 6144 * MiB, 0, 0) && v2Snap.VramAvailable &&
            Math.Abs(v2Snap.VramPercent - 100f) < 0.01f, "NVML v2 100% full boundary");
        Check(v2Snap.SetNvmlVramV2(6144 * MiB, 4096 * MiB, 1898 * MiB, 150 * MiB) && v2Snap.VramAvailable &&
            Math.Abs(v2Snap.VramUsedGb - 4.0f) < 0.01f && Math.Abs(v2Snap.VramTotalGb - (5994f / 1024f)) < 0.01f, "NVML v2 does not double-subtract reserved and reports usable total");
        Check(v2Snap.SetNvmlVramV2(6144 * MiB, 4096 * MiB, 1800 * MiB, 150 * MiB) && v2Snap.VramAvailable &&
            Math.Abs(v2Snap.VramTotalGb - 6.0f) < 0.01f, "NVML v2 falls back to physical total when used+free+reserved < total");
        Check(!v2Snap.SetNvmlVramV2(6144 * MiB, 4096 * MiB, 2000 * MiB, 150 * MiB) && !v2Snap.VramAvailable, "NVML v2 rejects used+free+reserved > total");
        Check(!v2Snap.SetNvmlVramV2(6144 * MiB, 0, 0, 6144 * MiB) || v2Snap.VramTotalGb == 6.0f, "NVML v2 guards reserved == total against zero denominator");

        // Persistent DIBSection HUD surface: reuse across frames, resize/scale changes, and zero GDI leaks
        {
            var set = new AppSettings { HudLayout = OverlayLayout.Strip, HudScalePercent = 100 };
            using (var ov = new OverlayForm(null, set))
            {
                var b1 = ov.EnsureSurfaceForTest(1750, 28);
                var b2 = ov.EnsureSurfaceForTest(1750, 28);
                Check(ReferenceEquals(b1, b2) && b1.Width == 1750 && b1.Height == 28, "HUD DIB surface reused for identical size");
                var b3 = ov.EnsureSurfaceForTest(1920, 34);
                Check(!ReferenceEquals(b2, b3) && b3.Width == 1920 && b3.Height == 34, "HUD DIB surface resizes cleanly on DPI/scale change");
                for (int i = 0; i < 40; i++)
                    ov.EnsureSurfaceForTest(240 + (i % 4) * 20, 140 + (i % 3) * 10);
                var b4 = ov.EnsureSurfaceForTest(260, 150);
                Check(b4.Width == 260 && b4.Height == 150, "HUD DIB surface survives repeated strip/box resizes");
            }
        }
        // Real window intersection check for TOPMOST guard (multi-monitor & negative coordinates)
        Check(OverlayForm.RectsOverlap(0, 0, 1750, 28, 0, 0, 1920, 1080), "overlapping fullscreen game detected");
        Check(!OverlayForm.RectsOverlap(0, 0, 1750, 28, 0, 1040, 1920, 1080), "bottom taskbar does not cover top HUD");
        Check(!OverlayForm.RectsOverlap(0, 0, 1750, 28, 0, 28, 1920, 1080), "edge-touching window does not overlap");
        Check(OverlayForm.RectsOverlap(-1920, 0, -170, 28, -1920, 0, 0, 1080), "negative left monitor overlap detected");
        Check(!OverlayForm.RectsOverlap(-1920, 0, -170, 28, 0, 0, 1920, 1080), "other monitor window does not cover left HUD");
        Check(!OverlayForm.RectsOverlap(0, 0, 0, 28, 0, 0, 1920, 1080), "empty HUD rect never overlaps");
        Version curVer;
        Check(UpdateChecker.TryParseLooseVersion(UpdateChecker.CurrentVersion, out curVer) && curVer >= new Version(0, 7, 0), "centralized CurrentVersion valid");
        Check(PawnIoSuperIoFan.ValidateLockedChannelRpm(0) == 0 &&
            PawnIoSuperIoFan.ValidateLockedChannelRpm(1450) == 1450 &&
            PawnIoSuperIoFan.ValidateLockedChannelRpm(1) < 0 &&
            PawnIoSuperIoFan.ValidateLockedChannelRpm(15000) < 0, "Super I/O locked fan keeps 0 RPM and rejects out-of-range");

        // Partial RAM reporting: 2 installed modules with only 1 detected sensor OR 2 detected with 1 valid reading
        {
            var prSnap = new SystemSnapshot { Cpu = new SensorMetric("cpu", "CPU", "CPU"), Gpu = new SensorMetric("gpu", "GPU", "GPU") };
            var oneDetected = new RamSamples();
            oneDetected.Add(0, 41);
            prSnap.UpdateRamTemps(41, oneDetected);
            var prInfo = new ReportState { Modules = 2, Slots = 1, Smbus = "ok", RamSource = "PawnIO" };
            string prRep = HardwareReport.Format(prSnap, prInfo, "--");
            Check(prRep.Contains("smbus=partial, slots=1/2 (detected=1)") &&
                (prRep.Contains("Only some module") || prRep.Contains("Bazı RAM")), "partial RAM (1 detected of 2 installed)");

            var twoDetectedOneValid = new RamSamples();
            twoDetectedOneValid.Add(0, 41);
            twoDetectedOneValid.Add(1, -1);
            prSnap.UpdateRamTemps(41, twoDetectedOneValid);
            prInfo.Slots = 2;
            string prRep2 = HardwareReport.Format(prSnap, prInfo, "--");
            Check(prRep2.Contains("smbus=partial, slots=1/2") && !prRep2.Contains("(detected="), "partial RAM (1 valid of 2 detected)");
        }

        // Windows WMI Wear disk health: explicit Windows WMI source (never SATA SMART 202, never fake SMART warning)
        {
            var wmiOk = DiskHealth.FromWmiWear((byte)12);
            Check(wmiOk.Available && wmiOk.Source == DiskHealthSource.WindowsWmi && wmiOk.Remaining == 88 &&
                wmiOk.WarningText(true) == "" && !wmiOk.Nvme, "WMI Wear valid 12% -> 88% remaining");
            Check(!DiskHealth.FromWmiWear(null).Available && !DiskHealth.FromWmiWear(105).Available &&
                !DiskHealth.FromWmiWear(-1).Available, "WMI Wear rejects null/out-of-range");
            var wmiSnap = new SystemSnapshot {
                Cpu = new SensorMetric("cpu", "CPU", "CPU"), Gpu = new SensorMetric("gpu", "GPU", "GPU"),
                Drives = new System.Collections.Generic.List<SensorMetric>()
            };
            var d = new SensorMetric("disk", "SSD", "Intel VMD NVMe");
            d.UpdateTemp(38, "");
            d.Health = wmiOk;
            wmiSnap.Drives.Add(d);
            string wmiRep = HardwareReport.Format(wmiSnap, new ReportState(), "--");
            Check(wmiRep.Contains("Windows WMI") && !wmiRep.Contains("SATA SMART 202") && !wmiRep.Contains("SMART warning"),
                "WMI Wear report uses explicit Windows WMI source");

            // Direct NVMe SMART + critical warning is NEVER overwritten by empty or WMI fallback health
            var directWarn = new DiskHealth(15, 0x04, DiskHealthSource.NvmeSmart);
            var mergedEmpty = DiskHealth.Merge(directWarn, new DiskHealth());
            var mergedWmi = DiskHealth.Merge(directWarn, wmiOk);
            Check(mergedEmpty.Source == DiskHealthSource.NvmeSmart && mergedEmpty.Warning == 0x04, "empty WMI preserves direct SMART warning");
            Check(mergedWmi.Source == DiskHealthSource.NvmeSmart && mergedWmi.Warning == 0x04 && mergedWmi.Remaining == 85, "WMI Wear never overwrites direct SMART");
            var fallbackUsed = DiskHealth.Merge(new DiskHealth(), wmiOk);
            Check(fallbackUsed.Source == DiskHealthSource.WindowsWmi && fallbackUsed.Remaining == 88, "WMI Wear used when direct SMART absent");
        }
        // Super I/O startup primary header selection: 0 RPM on CPU header stays locked, never hijacks case fan
        {
            int sel, rpmVal;
            Check(PawnIoSuperIoFan.TrySelectPrimaryChannel(1, 0, out sel, out rpmVal) && sel == 1 && rpmVal == 0, "Super I/O startup locks 0 RPM primary CPU header");
            Check(!PawnIoSuperIoFan.TrySelectPrimaryChannel(1, 1, out sel, out rpmVal) && sel == -1, "Super I/O startup rejects 1 RPM noise");
        }
        // HWiNFO fallback RAM reporting separates valid readings from PawnIO SMBus detected=0
        {
            var fbSnap = new SystemSnapshot { Cpu = new SensorMetric("cpu", "CPU", "CPU"), Gpu = new SensorMetric("gpu", "GPU", "GPU") };
            var both = new RamSamples();
            both.Add(0, 40);
            both.Add(1, 45);
            fbSnap.UpdateRamTemps(45, both);
            var fbInfo = new ReportState { Modules = 2, Slots = 0, Smbus = "no-readable-dimm", RamSource = "HWiNFO" };
            string fbRep = HardwareReport.Format(fbSnap, fbInfo, "--");
            Check(fbRep.Contains("HWiNFO, valid=2/2, smbus=no-readable-dimm, detected=0") && !fbRep.Contains("slots=0"),
                "HWiNFO fallback separates valid=2/2 from PawnIO detected=0");
        }
        // Concise in-memory diagnostic codes for inactive RAPL and failed GPU init (hidden when healthy)
        {
            var diagSnap = new SystemSnapshot {
                Cpu = new SensorMetric("cpu", "CPU", "AMD Ryzen 9"), Gpu = new SensorMetric("gpu", "GPU", "AMD Radeon RX 7900"),
                PawnIoInstalled = true, PawnIoActive = false
            };
            var diagInfo = new ReportState { RaplStatus = "module-error-433", GpuDiag = "ADL2=init-error--1" };
            string diagRep = HardwareReport.Format(diagSnap, diagInfo, "--");
            Check(diagRep.Contains("INSTALLED / INACTIVE (module-error-433)") && diagRep.Contains("ADL2=init-error--1"),
                "inactive RAPL and failed GPU init surface concise codes");
            diagSnap.PawnIoActive = true;
            diagSnap.Gpu.UpdateTemp(50, "");
            string okRep = HardwareReport.Format(diagSnap, diagInfo, "--");
            Check(!okRep.Contains("module-error-433") && !okRep.Contains("ADL2=init-error--1"),
                "diagnostic init codes suppressed when sensors are healthy");
        }
        // Verified SATA SSD profiles (smartmontools drivedb.h): Samsung 177, Kingston 231 (with/without slash), Intel 233, reject unknown
        {
            Check(DiskHealth.DetectSataProfile("Samsung SSD 870 EVO 1TB") == SataWearProfile.Samsung_177 &&
                DiskHealth.DetectSataProfile("Samsung SSD 860 QVO 2TB") == SataWearProfile.Samsung_177 &&
                DiskHealth.DetectSataProfile("Samsung SSD 870 UNKNOWN") == SataWearProfile.None &&
                DiskHealth.DetectSataProfile("Samsung SSD 870 EVO UNKNOWN") == SataWearProfile.None, "Samsung exact series & capacity matching");
            Check(DiskHealth.DetectSataProfile("KINGSTON SA400S37/480G") == SataWearProfile.Kingston_231 &&
                DiskHealth.DetectSataProfile("KINGSTON SA400S37240G") == SataWearProfile.Kingston_231 &&
                DiskHealth.DetectSataProfile("KINGSTON  SA400S37480G") == SataWearProfile.Kingston_231 &&
                DiskHealth.DetectSataProfile("KINGSTON SKC600256G") == SataWearProfile.Kingston_231 &&
                DiskHealth.DetectSataProfile("KINGSTON SUV500480G") == SataWearProfile.Kingston_231 &&
                DiskHealth.DetectSataProfile("KINGSTON SA400S37UNKNOWN") == SataWearProfile.None, "Kingston with/without slash & double space matching");
            Check(DiskHealth.DetectSataProfile("INTEL SSDSC2KB480G8") == SataWearProfile.IntelSata_233 &&
                DiskHealth.DetectSataProfile("INTEL SSDSC2KW256G8") == SataWearProfile.IntelSata_233 &&
                DiskHealth.DetectSataProfile("INTEL SSDSC2UNKNOWN") == SataWearProfile.None &&
                DiskHealth.DetectSataProfile("INTEL SSDSC2BWUNKNOWN") == SataWearProfile.None, "Intel SATA exact family & digits matching");
            Check(DiskHealth.DetectSataProfile("Generic Unknown SATA SSD") == SataWearProfile.None, "reject unknown SATA model");
            // GPU diagnostic vendor matching: Intel GPU never shows AMD ADL2 init error
            Check(NativeSensorEngine.SelectGpuDiag("Intel Arc A770", "init-error--1", "init-error-0x40000001") == "IGCL=init-error-0x40000001", "Intel GPU picks IGCL diag");
            Check(NativeSensorEngine.SelectGpuDiag("AMD Radeon RX 7600S", "init-error--1", "init-error-0x40000001") == "ADL2=init-error--1", "AMD GPU picks ADL2 diag");
            Check(NativeSensorEngine.SelectGpuDiag("GeForce RTX 3060", "init-error--1", "init-error-0x40000001") == null, "NVIDIA GPU ignores AMD/Intel init errors");
            // Read-only SMBus/SPD5118 empty-scan diagnostics
            Check(PawnIoRamTemp.FormatEmptyScanDetail("0x50:mr0=0x00,mr11=0x03", 1, 0) == "0x50:mr0=0x00,mr11=0x03", "SPD5118 MR0/MR11 page diagnostic preserved");
            Check(PawnIoRamTemp.FormatEmptyScanDetail(null, 0, 31) == "io-err-31", "SMBus Win32 IO error diagnostic preserved");
            Check(PawnIoRamTemp.FormatEmptyScanDetail(null, 0, 0) == "no-ack", "SMBus no-ack fallback diagnostic");
            var smSnap = new SystemSnapshot { Cpu = new SensorMetric("cpu", "CPU", "AMD Ryzen 5 7535HS"), Gpu = new SensorMetric("gpu", "GPU", "RTX 3050") };
            string smRep = HardwareReport.Format(smSnap, new ReportState { Smbus = "no-readable-dimm", SmbusDetail = "0x50:mr0=0x00,mr11=0x03" }, "--");
            Check(smRep.Contains("smbus=no-readable-dimm, slots=0, 0x50:mr0=0x00,mr11=0x03"), "HardwareReport surfaces read-only SMBus scan detail");

            // Guarded DDR5 SPD5118 MR11 page-0 reset + rollback tests
            Check(PawnIoRamTemp.ShouldTrySpd5118Page0Reset(true, 0x00, 0x00, 0x07), "DDR5 MR0=0 MR1=0 MR11=7 eligible for page-0 reset");
            Check(!PawnIoRamTemp.ShouldTrySpd5118Page0Reset(false, 0x00, 0x00, 0x07), "DDR4 never attempts MR11 page-0 reset");
            Check(!PawnIoRamTemp.ShouldTrySpd5118Page0Reset(true, 0x00, 0x00, 0x00), "page 0 already selected");
            Check(!PawnIoRamTemp.ShouldTrySpd5118Page0Reset(true, 0x00, 0x00, 0x87) &&
                !PawnIoRamTemp.ShouldTrySpd5118Page0Reset(true, 0x00, 0x00, 0x08), "reject non-legacy/reserved MR11 bits");
            Check(!PawnIoRamTemp.ShouldTrySpd5118Page0Reset(true, 0x51, 0x00, 0x07) &&
                !PawnIoRamTemp.ShouldTrySpd5118Page0Reset(true, 0x00, 0x18, 0x07), "require both MR0=0 and MR1=0");
            // Verified-hardware allowlist: exact ASUS vendor + FA506NC match (rejects FA506NCR, FA506NCG, non-ASUS, empty)
            Check(PawnIoRamTemp.IsVerifiedMr11ResetHardware("ASUS", "ASUS TUF Gaming A15 FA506NC") &&
                PawnIoRamTemp.IsVerifiedMr11ResetHardware("ASUSTeK COMPUTER INC.", "FA506NC") &&
                !PawnIoRamTemp.IsVerifiedMr11ResetHardware("ASUSOther", "ASUS TUF Gaming A15 FA506NC") &&
                !PawnIoRamTemp.IsVerifiedMr11ResetHardware("ASUSTeKOther", "ASUS TUF Gaming A15 FA506NC") &&
                !PawnIoRamTemp.IsVerifiedMr11ResetHardware("Other ASUSTeK Demo", "ASUS TUF Gaming A15 FA506NC") &&
                !PawnIoRamTemp.IsVerifiedMr11ResetHardware("ASUS", "ASUS TUF Gaming A15 FA506NCR") &&
                !PawnIoRamTemp.IsVerifiedMr11ResetHardware("ASUS", "ASUS TUF Gaming A15 FA506NCG") &&
                !PawnIoRamTemp.IsVerifiedMr11ResetHardware("Other", "Other FA506NCXYZ") &&
                !PawnIoRamTemp.IsVerifiedMr11ResetHardware("ASUS", "ASUS TUF Gaming A15 FA507NU") &&
                !PawnIoRamTemp.IsVerifiedMr11ResetHardware("", "ASUS TUF Gaming A15 FA506NC"), "exact ASUS FA506NC MR11 allowlist");
            // Recovery success path: writes 0x00 to 0x0B once, re-reads 0x51/0x18 -> returns true without rollback
            byte mockMr11 = 0x07;
            byte triedMask = 0;
            bool halted = false;
            int writeCount = 0;
            string rNote;
            bool okRec = PawnIoRamTemp.TryRecoverSpd5118Page0(true, true, 0x50, ref triedMask, ref halted, 0x00, 0x00, mockMr11,
                reg => reg == 0x00 ? (byte?)(mockMr11 == 0 ? 0x51 : 0x00) : reg == 0x01 ? (byte?)(mockMr11 == 0 ? 0x18 : 0x00) : null,
                (reg, val) => { writeCount++; if (reg == 0x0B) mockMr11 = val; return true; }, out rNote);
            Check(okRec && mockMr11 == 0x00 && writeCount == 1 && !halted && rNote == "mr11-reset-ok", "SPD5118 MR11 page-0 recovery succeeds once");
            // Repeat attempt on same address blocked by triedMask (0 extra writes)
            bool repeatRec = PawnIoRamTemp.TryRecoverSpd5118Page0(true, true, 0x50, ref triedMask, ref halted, 0x00, 0x00, 0x07,
                reg => (byte?)0x00, (reg, val) => { writeCount++; return true; }, out rNote);
            Check(!repeatRec && writeCount == 1 && rNote == "mr11-already-tried", "per-address mask prevents repeat MR11 writes");
            // Disabled on unverified device (allowWrite=false -> 0 writes)
            byte maskUnv = 0;
            bool haltUnv = false;
            int unvWrites = 0;
            Check(!PawnIoRamTemp.TryRecoverSpd5118Page0(false, true, 0x50, ref maskUnv, ref haltUnv, 0x00, 0x00, 0x07,
                reg => (byte?)0x00, (reg, val) => { unvWrites++; return true; }, out rNote) && unvWrites == 0, "unverified device never writes MR11");
            // Rollback path with read-back verification: restores MR11=0x07 AND confirms 0x0B reads back 0x07
            mockMr11 = 0x07;
            byte maskRb = 0;
            bool haltRb = false;
            writeCount = 0;
            bool badRec = PawnIoRamTemp.TryRecoverSpd5118Page0(true, true, 0x50, ref maskRb, ref haltRb, 0x00, 0x00, mockMr11,
                reg => reg == 0x0B ? (byte?)mockMr11 : (byte?)0xFF,
                (reg, val) => { writeCount++; if (reg == 0x0B) mockMr11 = val; return true; }, out rNote);
            Check(!badRec && mockMr11 == 0x07 && writeCount == 2 && !haltRb && rNote == "mr11-rollback", "non-SPD5118 rolls back and verifies MR11");
            // Rollback write returns true, BUT register stayed at 0x00 on read-back -> unverified rollback HALTS all further writes!
            byte stuckMr11 = 0x07;
            byte maskStuck = 0;
            bool haltStuck = false;
            int stuckWrites = 0;
            bool unvRb = PawnIoRamTemp.TryRecoverSpd5118Page0(true, true, 0x50, ref maskStuck, ref haltStuck, 0x00, 0x00, stuckMr11,
                reg => reg == 0x0B ? (byte?)stuckMr11 : (byte?)0xFF,
                (reg, val) => { stuckWrites++; if (stuckWrites == 1) stuckMr11 = 0x00; return true; }, out rNote);
            Check(!unvRb && haltStuck && rNote == "mr11-rollback-unverified", "unverified MR11 rollback halts further writes");
            // Second address (0x51) is blocked once writeHalted=true (0 writes)
            bool blockedNext = PawnIoRamTemp.TryRecoverSpd5118Page0(true, true, 0x51, ref maskStuck, ref haltStuck, 0x00, 0x00, 0x07,
                reg => (byte?)0x00, (reg, val) => { stuckWrites++; return true; }, out rNote);
            Check(!blockedNext && stuckWrites == 2, "halted state blocks writes on remaining addresses");
            // Rollback write failure explicitly reported as mr11-rollback-failed and halts writes
            byte maskRbFail = 0;
            bool haltRbFail = false;
            int rbCalls = 0;
            bool failRb = PawnIoRamTemp.TryRecoverSpd5118Page0(true, true, 0x50, ref maskRbFail, ref haltRbFail, 0x00, 0x00, 0x07,
                reg => (byte?)0xFF,
                (reg, val) => { rbCalls++; return rbCalls == 1; }, out rNote);
            Check(!failRb && rbCalls == 2 && haltRbFail && rNote == "mr11-rollback-failed", "failed MR11 rollback reports distinct code and halts");
            // Exception during post-write read STILL executes rollback + read-back verify safely
            mockMr11 = 0x07;
            byte maskEx = 0;
            bool haltEx = false;
            int exWrites = 0;
            bool exRec = PawnIoRamTemp.TryRecoverSpd5118Page0(true, true, 0x50, ref maskEx, ref haltEx, 0x00, 0x00, mockMr11,
                reg => { if (reg == 0x0B) return (byte?)mockMr11; throw new InvalidOperationException("sim-io-fault"); },
                (reg, val) => { exWrites++; if (reg == 0x0B) mockMr11 = val; return true; }, out rNote);
            Check(!exRec && mockMr11 == 0x07 && exWrites == 2 && !haltEx && rNote == "mr11-read-err-rollback", "exception during MR11 verify still rolls back and verifies");
            // Sticky rollback error stays visible in HardwareReport even when another DIMM succeeds
            var stickySnap = new SystemSnapshot { Cpu = new SensorMetric("cpu", "CPU", "AMD Ryzen 5 7535HS"), Gpu = new SensorMetric("gpu", "GPU", "RTX 3050") };
            var oneGood = new RamSamples(); oneGood.Add(1, 44);
            stickySnap.UpdateRamTemps(44, oneGood);
            string stickyRep = HardwareReport.Format(stickySnap, new ReportState {
                Modules = 2, Slots = 1, Smbus = "ok", RamSource = "PawnIO", SmbusDetail = "0x50:mr11-rollback-unverified"
            }, "--");
            Check(stickyRep.Contains("0x50:mr11-rollback-unverified"), "sticky MR11 rollback error preserved even when other DIMM succeeds");
            // Sticky MR11 error stays visible even when HWiNFO fallback is the active RAM source
            string stickyHwRep = HardwareReport.Format(stickySnap, new ReportState {
                Modules = 2, Slots = 0, Smbus = "no-readable-dimm", RamSource = "HWiNFO", SmbusDetail = "0x50:mr11-rollback-unverified"
            }, "--");
            Check(stickyHwRep.Contains("HWiNFO") && stickyHwRep.Contains("0x50:mr11-rollback-unverified"), "sticky MR11 error preserved under HWiNFO fallback");
            // Initial write returns false even though register mutated -> halts all further writes & restores!
            byte mutReg = 0x07;
            byte maskInitFail = 0;
            bool haltInitFail = false;
            int initFailCalls = 0;
            bool initFailRes = PawnIoRamTemp.TryRecoverSpd5118Page0(true, true, 0x50, ref maskInitFail, ref haltInitFail, 0x00, 0x00, 0x07,
                reg => reg == 0x0B ? (byte?)mutReg : (byte?)0x00,
                (reg, val) => { initFailCalls++; if (initFailCalls == 1) { mutReg = 0x00; return false; } mutReg = val; return true; }, out rNote);
            Check(!initFailRes && haltInitFail && mutReg == 0x07 && rNote == "mr11-write-failed-rollback", "initial write failure halts writes and restores mutated register");
            // Initial write throws exception -> halts all further writes safely without crashing!
            byte maskInitEx = 0;
            bool haltInitEx = false;
            bool initExRes = PawnIoRamTemp.TryRecoverSpd5118Page0(true, true, 0x50, ref maskInitEx, ref haltInitEx, 0x00, 0x00, 0x07,
                reg => (byte?)0x07,
                (reg, val) => { throw new InvalidOperationException("bus-fault"); }, out rNote);
            Check(!initExRes && haltInitEx && rNote == "mr11-write-err-unchanged", "initial write exception halts writes cleanly");

            Func<byte, byte, byte, byte[]> makeAta = (id, cur, worst) =>
            {
                var buf = new byte[512];
                buf[2] = id; buf[5] = cur; buf[6] = worst;
                int sum = 0; for (int i = 0; i < 511; i++) sum += buf[i];
                buf[511] = (byte)((256 - (sum & 255)) & 255);
                return buf;
            };
            var sam = DiskHealth.Ata(makeAta(177, 94, 94), 0, 512, SataWearProfile.Samsung_177);
            Check(sam.Available && sam.Source == DiskHealthSource.SataSmart177 && sam.Remaining == 94, "Samsung 177 remaining 94%");
            var king = DiskHealth.Ata(makeAta(231, 88, 88), 0, 512, SataWearProfile.Kingston_231);
            Check(king.Available && king.Source == DiskHealthSource.SataSmart231 && king.Remaining == 88, "Kingston 231 remaining 88%");
            var intelS = DiskHealth.Ata(makeAta(233, 99, 99), 0, 512, SataWearProfile.IntelSata_233);
            Check(intelS.Available && intelS.Source == DiskHealthSource.SataSmart233 && intelS.Remaining == 99, "Intel 233 remaining 99%");
            Check(!DiskHealth.Ata(makeAta(177, 90, 95), 0, 512, SataWearProfile.Samsung_177).Available, "reject invalid worst > current");
            Check(!DiskHealth.Ata(makeAta(177, 94, 94), 0, 512, SataWearProfile.None).Available, "reject profile None");

            // Background 30 FPS fan animation & multi-monitor occlusion regression tests
            Check(MiniPanelForm.ShouldRunFanAnimation(true, false, true, true), "fan anim runs when dashboard visible and focused");
            Check(!MiniPanelForm.ShouldRunFanAnimation(true, false, true, false), "fan anim stops when panel unfocused behind game");
            Check(!MiniPanelForm.ShouldRunFanAnimation(false, false, true, true), "fan anim stops when hidden");
            Check(!MiniPanelForm.ShouldRunFanAnimation(true, true, true, true), "fan anim stops when minimized");
            Check(!MiniPanelForm.ShouldRunFanAnimation(true, false, false, true), "fan anim stops outside dashboard view");
            Check(MiniPanelForm.IsRectFullyCoveredBy(100, 100, 900, 700, 0, 0, 1920, 1080), "panel fully covered by same-monitor fullscreen game");
            Check(!MiniPanelForm.IsRectFullyCoveredBy(2000, 100, 2800, 700, 0, 0, 1920, 1080), "panel on second monitor (right) not covered");
            Check(!MiniPanelForm.IsRectFullyCoveredBy(-1500, 100, -700, 700, 0, 0, 1920, 1080), "panel on second monitor (negative X) not covered");
            Check(!MiniPanelForm.IsRectFullyCoveredBy(100, 100, 900, 700, 0, 0, 800, 700), "partially visible panel not treated as fully covered");
            Check(!MiniPanelForm.IsRectFullyCoveredBy(100, 100, 100, 700, 0, 0, 1920, 1080), "empty panel rect not covered");

            // GPU Hot Spot & VRAM temperature generation mapping & report regression tests
            int hsBit, vtBit;
            NvApiFanReader.ResolveNvidiaThermalChannels("NVIDIA GeForce RTX 5070", out hsBit, out vtBit);
            Check(hsBit == -1 && vtBit == 2, "RTX 50 Blackwell disables NVAPI HotSpot and maps VRAM to channel 2");
            NvApiFanReader.ResolveNvidiaThermalChannels("NVIDIA GeForce RTX 4070 Laptop GPU", out hsBit, out vtBit);
            Check(hsBit == 1 && vtBit == 7, "RTX 40 Ada maps HotSpot=1 and VRAM=7");
            NvApiFanReader.ResolveNvidiaThermalChannels("NVIDIA GeForce RTX 3060 Laptop GPU", out hsBit, out vtBit);
            Check(hsBit == 1 && vtBit == 9, "RTX 30 Ampere maps HotSpot=1 and VRAM=9");
            NvApiFanReader.ResolveNvidiaThermalChannels("NVIDIA GeForce RTX 2060", out hsBit, out vtBit);
            Check(hsBit == 1 && vtBit == -1, "RTX 20 Turing maps HotSpot=1 and no NVAPI VRAM");
            NvApiFanReader.ResolveNvidiaThermalChannels("NVIDIA GeForce GTX 1660 Ti", out hsBit, out vtBit);
            Check(hsBit == 1 && vtBit == -1, "GTX 16 Turing maps HotSpot=1 and no NVAPI VRAM");
            NvApiFanReader.ResolveNvidiaThermalChannels("NVIDIA GeForce GTX 1080 Ti", out hsBit, out vtBit);
            Check(hsBit == -1 && vtBit == -1, "Older Pascal GPU returns unmapped (-1, -1)");
            NvApiFanReader.ResolveNvidiaThermalChannels("Quadro RTX 5000", out hsBit, out vtBit);
            Check(hsBit == -1 && vtBit == -1, "Quadro RTX 5000 rejected from GeForce RTX 50 mapping");
            NvApiFanReader.ResolveNvidiaThermalChannels("NVIDIA RTX 5000 Ada Generation", out hsBit, out vtBit);
            Check(hsBit == -1 && vtBit == -1, "RTX 5000 Ada Generation rejected from GeForce RTX 50 mapping");
            NvApiFanReader.ResolveNvidiaThermalChannels("NVIDIA RTX 4000 SFF Ada Generation", out hsBit, out vtBit);
            Check(hsBit == -1 && vtBit == -1, "RTX 4000 Ada rejected from GeForce RTX 40 mapping");
            NvApiFanReader.ResolveNvidiaThermalChannels("NVIDIA RTX A5000", out hsBit, out vtBit);
            Check(hsBit == -1 && vtBit == -1, "Workstation RTX A5000 rejected");
            NvApiFanReader.ResolveNvidiaThermalChannels("", out hsBit, out vtBit);
            Check(hsBit == -1 && vtBit == -1, "Empty GPU name returns unmapped (-1, -1)");

            // HWiNFO/Afterburner GPU matching & label safety tests
            Check(NativeSensorEngine.HwInfoGpuSectionMatches("NVIDIA GeForce RTX 5070", "GPU [#0]: NVIDIA GeForce RTX 5070"), "HWiNFO section matches exact NVIDIA GPU");
            Check(!NativeSensorEngine.HwInfoGpuSectionMatches("NVIDIA GeForce RTX 5070", "GPU [#1]: AMD Radeon(TM) Graphics"), "HWiNFO section rejects AMD iGPU when NVIDIA dGPU is active");
            Check(!NativeSensorEngine.HwInfoGpuSectionMatches("NVIDIA GeForce RTX 5070", "GPU [#0]: NVIDIA GeForce RTX 3060"), "HWiNFO section rejects different NVIDIA model");
            Check(NativeSensorEngine.HwInfoGpuSectionMatches("AMD Radeon RX 7800 XT", "GPU [#0]: AMD Radeon RX 7800 XT"), "HWiNFO section matches AMD Radeon GPU");
            Check(!NativeSensorEngine.HwInfoGpuSectionMatches("AMD Radeon RX 7800 XT", "GPU [#1]: Intel UHD Graphics"), "HWiNFO section rejects Intel iGPU when AMD GPU is active");
            Check(!NativeSensorEngine.HwInfoGpuSectionMatches("NVIDIA GeForce RTX 4070", "GPU [#0]: NVIDIA GeForce RTX 4070 Ti"), "HWiNFO section distinguishes RTX 4070 from RTX 4070 Ti");
            Check(!NativeSensorEngine.HwInfoGpuSectionMatches("AMD Radeon RX 7600S", "GPU [#1]: AMD Radeon(TM) Graphics"), "HWiNFO section rejects Radeon iGPU when RX 7600S is active");
            Check(NativeSensorEngine.HwInfoGpuSectionMatches("AMD Radeon RX 7600S", "GPU [#0]: AMD Radeon RX 7600S"), "HWiNFO section matches exact RX 7600S");
            Check(!NativeSensorEngine.HwInfoGpuSectionMatches("AMD Radeon RX 7800 XT", "GPU [#0]: AMD Radeon RX 7800"), "HWiNFO section distinguishes RX 7800 XT from RX 7800");
            Check(NativeSensorEngine.IsAfterburnerHotSpotLabel("GPU Hot Spot temperature"), "Afterburner accepts explicit Hot Spot label");
            Check(!NativeSensorEngine.IsAfterburnerHotSpotLabel("GPU temperature 2"), "Afterburner rejects ambiguous GPU temperature 2 label");
            Check(!NativeSensorEngine.IsAfterburnerHotSpotLabel("CPU Hot Spot"), "Afterburner rejects CPU Hot Spot label");
            Check(!NativeSensorEngine.IsAfterburnerHotSpotLabel("Hot Spot"), "Afterburner rejects Hot Spot without GPU qualifier");
            Check(NativeSensorEngine.IsAfterburnerVramTempLabel("VRAM temperature") && NativeSensorEngine.IsAfterburnerVramTempLabel("Memory temperature"), "Afterburner accepts GPU VRAM temp labels");
            Check(!NativeSensorEngine.IsAfterburnerVramTempLabel("CPU Memory temperature") && !NativeSensorEngine.IsAfterburnerVramTempLabel("DIMM temperature"), "Afterburner rejects CPU/DIMM memory temp labels");
            Check(NativeSensorEngine.FitsHwInfoSensors(44 + 264 * 4, 44, 264, 4), "FitsHwInfoSensors accepts standard 264-byte HWiNFO sensor entries");
            Check(!NativeSensorEngine.FitsHwInfoSensors(44 + 264 * 4, 44, 263, 4), "FitsHwInfoSensors rejects undersized 263-byte sensor entries");
            Check(NativeSensorEngine.FitsHwInfo(44 + 264 * 4 + 292 * 8, 44 + 264 * 4, 292, 8), "FitsHwInfo accepts standard 292-byte HWiNFO reading entries");
            Check(!NativeSensorEngine.FitsHwInfo(44 + 264 * 4 + 292 * 8, 44 + 264 * 4, 291, 8), "FitsHwInfo rejects undersized 291-byte reading entries");

            Check(NvApiFanReader.IsValidNvApiThermalC(37.3f) && NvApiFanReader.IsValidNvApiThermalC(105f), "valid NVAPI thermal readings accepted");
            Check(!NvApiFanReader.IsValidNvApiThermalC(255f) && !NvApiFanReader.IsValidNvApiThermalC(0f) && !NvApiFanReader.IsValidNvApiThermalC(float.NaN), "Blackwell 255C sentinel and invalid temps rejected");
            Check(AmdAdlReader.IsValidGpuTempC(82) && !AmdAdlReader.IsValidGpuTempC(0) && !AmdAdlReader.IsValidGpuTempC(150), "AMD ADL2 temp bounds enforced");

            var gpuExtraSnap = new SystemSnapshot
            {
                Cpu = new SensorMetric("cpu", "CPU", "Intel Core i5-11400H"),
                Gpu = new SensorMetric("gpu", "GPU", "NVIDIA GeForce RTX 3060 Laptop GPU"),
                GpuHotSpotAvailable = true,
                GpuHotSpotC = 78.5f,
                GpuHotSpotSource = "NVAPI",
                GpuVramTempAvailable = true,
                GpuVramTempC = 74.0f,
                GpuVramTempSource = "NVML"
            };
            gpuExtraSnap.Gpu.UpdateTemp(67f, "");
            string gpuExtraRep = HardwareReport.Format(gpuExtraSnap, new ReportState { Sources = ReportGpu.NVML }, "--");
            Check(gpuExtraRep.Contains("GPU Hot Spot") && gpuExtraRep.Contains("78.5 °C, NVAPI"), "HardwareReport shows GPU Hot Spot with source");
            Check(gpuExtraRep.Contains("GPU VRAM") && gpuExtraRep.Contains("74.0 °C, NVML"), "HardwareReport shows GPU VRAM temp with source");
            Check(gpuExtraRep.Contains("Okunan 3") || gpuExtraRep.Contains("Measured 3"), "HardwareReport counts GPU Hot Spot and VRAM temp in measured sensor totals");
            gpuExtraSnap.Gpu.SetUnavailable("Uyku modunda");
            string gpuSleepRep = HardwareReport.Format(gpuExtraSnap, new ReportState { Sources = ReportGpu.NVML, PowerState = 4 }, "--");
            Check(gpuSleepRep.Contains("GPU Hot Spot") && !gpuSleepRep.Contains("78.5 °C") && !gpuSleepRep.Contains("74.0 °C, NVML"), "HardwareReport shows SLEEPING for Hot Spot and omits stale temps while GPU is sleeping");

            // Step 2B: GPU Hot Spot & VRAM Temp UI + HUD toggles & zero-waste layout regression tests
            var defS = new AppSettings();
            Check(!defS.ShowGpuHotSpot && !defS.ShowGpuVramTemp, "default HUD keeps ShowGpuHotSpot and ShowGpuVramTemp off");
            defS.ShowGpuTemp = defS.ShowGpuLoad = defS.ShowGpuClock = defS.ShowGpuWatt = defS.ShowGpuName = false;
            Check(!defS.IsSectionActive(HudSection.Gpu), "GPU section inactive when all GPU metrics off");
            defS.ShowGpuHotSpot = true;
            Check(defS.IsSectionActive(HudSection.Gpu), "GPU section active when ShowGpuHotSpot enabled");
            var prof = HudProfile.CaptureFrom("test", defS);
            var targetS = new AppSettings();
            prof.ApplyTo(targetS);
            Check(targetS.ShowGpuHotSpot && !targetS.ShowGpuVramTemp, "HudProfile preserves ShowGpuHotSpot/ShowGpuVramTemp independently");

            var uiSnap = new SystemSnapshot { Gpu = new SensorMetric("gpu", "GPU", "RTX 3060") };
            uiSnap.Gpu.UpdateTemp(67f, "");
            uiSnap.GpuHotSpotAvailable = true; uiSnap.GpuHotSpotC = 81f;
            uiSnap.GpuVramTempAvailable = true; uiSnap.GpuVramTempC = 74f;
            Check(PanelDashboardRenderer.FormatGpuExtraTemps(uiSnap, false) == "Hot Spot 81° · VRAM 74°", "wide dashboard formats Hot Spot and VRAM temp");
            Check(PanelDashboardRenderer.FormatGpuExtraTemps(uiSnap, true) == "HS 81° · VT 74°", "compact dashboard formats Hot Spot and VRAM temp");
            uiSnap.GpuVramTempAvailable = false;
            Check(PanelDashboardRenderer.FormatGpuExtraTemps(uiSnap, false) == "Hot Spot 81°", "dashboard omits unavailable VRAM temp");
            uiSnap.Gpu.SetUnavailable("Uyku modunda");
            Check(PanelDashboardRenderer.FormatGpuExtraTemps(uiSnap, false) == "", "dashboard hides Hot Spot and VRAM temp while GPU sleeping");
            Check(UiText.Get("HOT SPOT (°C)") == "HOT SPOT (°C)" && UiText.Get("VRAM SICAKLIĞI").Length > 0, "bilingual UI labels present");

            // Real file disk roundtrip for HudProfileStore (HotSpot only, VRAM only, both)
            string tmpProfPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vitals_prof_test_" + Guid.NewGuid().ToString("N") + ".ini");
            try
            {
                var pHs = new AppSettings { ShowGpuHotSpot = true, ShowGpuVramTemp = false };
                var pVt = new AppSettings { ShowGpuHotSpot = false, ShowGpuVramTemp = true };
                var pBoth = new AppSettings { ShowGpuHotSpot = true, ShowGpuVramTemp = true };
                var toSave = new System.Collections.Generic.List<HudProfile>
                {
                    HudProfile.CaptureFrom("OnlyHS", pHs),
                    HudProfile.CaptureFrom("OnlyVT", pVt),
                    HudProfile.CaptureFrom("Both", pBoth)
                };
                Check(HudProfileStore.SaveAllTo(tmpProfPath, toSave), "HudProfileStore.SaveAllTo writes profiles to disk");
                System.Collections.Generic.List<HudProfile> loaded;
                Check(HudProfileStore.TryLoadFrom(tmpProfPath, out loaded) && loaded.Count == 3, "HudProfileStore.TryLoadFrom reloads all 3 profiles");
                Check(loaded[0].ShowGpuHotSpot && !loaded[0].ShowGpuVramTemp, "disk profile preserves HotSpot-only");
                Check(!loaded[1].ShowGpuHotSpot && loaded[1].ShowGpuVramTemp, "disk profile preserves VRAM-temp-only");
                Check(loaded[2].ShowGpuHotSpot && loaded[2].ShowGpuVramTemp, "disk profile preserves both HotSpot and VRAM temp");

                // Step 3: HUD background opacity (0..100%) + profile disk roundtrip
                var opBase = Color.FromArgb(182, 8, 10, 16);
                Check(OverlayForm.ApplyHudBgOpacity(opBase, 0).A == 0, "0% HUD bg opacity yields transparent alpha 0");
                Check(OverlayForm.ApplyHudBgOpacity(opBase, AppSettings.DefaultHudBgOpacity).A == 182, "default HUD bg opacity preserves exact theme alpha");
                Check(OverlayForm.ApplyHudBgOpacity(opBase, 100).A == 255, "100% HUD bg opacity yields solid alpha 255");
                Check(OverlayForm.ApplyHudBgOpacity(opBase, -20).A == 0 && OverlayForm.ApplyHudBgOpacity(opBase, 180).A == 255, "out-of-range HUD bg opacity clamped safely");
                int a25 = OverlayForm.ApplyHudBgOpacity(opBase, 25).A;
                int a50 = OverlayForm.ApplyHudBgOpacity(opBase, 50).A;
                int a90 = OverlayForm.ApplyHudBgOpacity(opBase, 90).A;
                Check(0 < a25 && a25 < a50 && a50 < 182 && 182 < a90 && a90 < 255, "HUD bg opacity scales monotonically 0..100");

                var opS0 = new AppSettings { HudBgOpacityPercent = 0 };
                var opS100 = new AppSettings { HudBgOpacityPercent = 100 };
                var opProfiles = new System.Collections.Generic.List<HudProfile>
                {
                    HudProfile.CaptureFrom("Transparent", opS0),
                    HudProfile.CaptureFrom("Solid", opS100)
                };
                Check(HudProfileStore.SaveAllTo(tmpProfPath, opProfiles), "HudProfileStore saves HudBgOpacityPercent");
                System.Collections.Generic.List<HudProfile> opLoaded;
                Check(HudProfileStore.TryLoadFrom(tmpProfPath, out opLoaded) && opLoaded.Count == 2, "HudProfileStore reloads opacity profiles");
                Check(opLoaded[0].HudBgOpacityPercent == 0 && opLoaded[1].HudBgOpacityPercent == 100, "disk profiles preserve 0% and 100% HUD bg opacity");
                var opApply = new AppSettings();
                opLoaded[0].ApplyTo(opApply);
                Check(opApply.HudBgOpacityPercent == 0, "HudProfile.ApplyTo restores 0% HUD bg opacity");

                // Step 4: Customizable HUD hotkey validation & formatting regression tests
                var hkDef = new AppSettings();
                Check(hkDef.HudHotkeyModifiers == AppSettings.DefaultHudHotkeyModifiers && hkDef.HudHotkeyKey == AppSettings.DefaultHudHotkeyKey && hkDef.HudHotkeyText == "Alt+O", "default HUD hotkey is Alt+O");
                Check(AppSettings.IsValidHudHotkey(AppSettings.HotkeyModControl | AppSettings.HotkeyModShift, 0x48u), "Ctrl+Shift+H is valid");
                Check(AppSettings.FormatHudHotkey(AppSettings.HotkeyModControl | AppSettings.HotkeyModShift, 0x48u) == "Ctrl+Shift+H", "formats Ctrl+Shift+H cleanly");
                Check(AppSettings.IsValidHudHotkey(0u, 0x78u) && AppSettings.FormatHudHotkey(0u, 0x78u) == "F9", "F9 without modifier is valid");
                Check(!AppSettings.IsValidHudHotkey(0u, 0x4Fu), "bare letter O rejected so typing is never hijacked");
                Check(!AppSettings.IsValidHudHotkey(AppSettings.HotkeyModShift, 0x4Fu), "Shift+O rejected so uppercase typing is never hijacked");
                Check(!AppSettings.IsValidHudHotkey(0x0008u, 0x4Fu), "MOD_WIN rejected");
                Check(!AppSettings.IsValidHudHotkey(AppSettings.HotkeyModAlt, 0x1Bu), "Alt+Esc rejected");

                // Step 5: Zero-disk GameSessionTracker regression tests
                Check(GameSessionTracker.CleanGameName("VALORANT-Win64-Shipping") == "VALORANT", "CleanGameName strips -Win64-Shipping");
                Check(GameSessionTracker.CleanGameName("cs2") == "CS2", "CleanGameName uppercases cs2");
                Check(GameSessionTracker.IsIgnoredProcess("chrome") && GameSessionTracker.IsIgnoredProcess("discord") && GameSessionTracker.IsIgnoredProcess("Vitals"), "ignores browsers/desktop apps");
                Check(!GameSessionTracker.IsIgnoredProcess("VALORANT-Win64-Shipping") && !GameSessionTracker.IsIgnoredProcess("cs2"), "accepts real game executables");

                var gst = new GameSessionTracker();
                var gsSnap = new SystemSnapshot { Cpu = new SensorMetric("cpu", "CPU", "CPU"), Gpu = new SensorMetric("gpu", "GPU", "GPU") };
                // Short 5s session should NOT create a summary
                for (int sec = 0; sec < 10; sec++)
                {
                    gsSnap.Fps = 200; gsSnap.FrameTimeMs = 5.0f;
                    gst.ObserveSample(sec * 0.5, 4242, "cs2", gsSnap);
                }
                gsSnap.Fps = -1; gsSnap.FrameTimeMs = 0f;
                gst.ObserveSample(45.0, 0, null, gsSnap);
                Check(gst.LastCompleted == null, "short <30s session ignored");

                // Full 50s session with 10s Alt-Tab pause + raw per-frame ETW stream + thermal/VRAM/RAM peaks
                double t = 100.0;
                for (int k = 0; k < 80; k++) // 40 seconds at 0.5s step
                {
                    gsSnap.Fps = 250;
                    gsSnap.FrameTimeMs = 4.0f;
                    gsSnap.Cpu.UpdateTemp(k == 50 ? 86f : 72f, "");
                    gsSnap.Gpu.UpdateTemp(k == 60 ? 75f : 64f, "");
                    gsSnap.GpuHotSpotAvailable = true; gsSnap.GpuHotSpotC = 84f;
                    gsSnap.VramAvailable = true; gsSnap.VramUsedGb = 4.2f;
                    gsSnap.RamTotalGb = 32f; gsSnap.RamUsedGb = 13.8f;
                    gst.ObserveSample(t, 9001, "VALORANT-Win64-Shipping", gsSnap);
                    for (int f = 0; f < 10; f++)
                        gst.RecordRawFrame(9001, (k == 40 && f < 2) ? 25.0f : 4.0f);
                    t += 0.5;
                }
                // 10s Alt-Tab pause (<30s grace): must NOT finalize yet
                gsSnap.Fps = -1; gsSnap.FrameTimeMs = 0f;
                gst.ObserveSample(t + 10.0, 0, null, gsSnap);
                Check(gst.LastCompleted == null, "10s Alt-Tab pause does not split game session");
                // Resume for 10s more
                t += 12.0;
                for (int k = 0; k < 20; k++)
                {
                    gsSnap.Fps = 250; gsSnap.FrameTimeMs = 4.0f;
                    gst.ObserveSample(t, 9001, "VALORANT-Win64-Shipping", gsSnap);
                    for (int f = 0; f < 10; f++) gst.RecordRawFrame(9001, 4.0f);
                    t += 0.5;
                }
                // Exit game (>30s grace)
                gsSnap.Fps = -1; gsSnap.FrameTimeMs = 0f;
                gst.ObserveSample(t + 35.0, 0, null, gsSnap);
                var sum = gst.LastCompleted;
                Check(sum != null && sum.GameName == "VALORANT", "completed session records cleaned game name");
                Check(sum != null && sum.AvgFps >= 240 && sum.AvgFps <= 255 && sum.OnePercentLowFps > 0 && sum.PointOnePercentLowFps <= sum.OnePercentLowFps, "session computes Avg, 1% Low and 0.1% Low FPS");
                Check(sum != null && sum.PointOnePercentLowFps <= 50, "single 25ms hitch frame reflected in 0.1% Low FPS");
                Check(sum != null && sum.HasCpuTemp && sum.CpuMaxC == 86f && sum.HasGpuTemp && sum.GpuMaxC == 75f && sum.HasGpuHotSpot && sum.GpuHotSpotMaxC == 84f, "session records CPU/GPU/HotSpot peaks");
                Check(sum != null && sum.HasVram && Math.Abs(sum.MaxVramGb - 4.2f) < 0.01f && sum.HasRam && Math.Abs(sum.MaxRamGb - 13.8f) < 0.01f, "session records max VRAM and RAM");
                Check(sum != null && sum.FormatText(false).Contains("VALORANT") && sum.FormatText(true).Contains("Avg FPS"), "session summary formats in TR and EN");
                gst.DismissLastCompleted();
                Check(gst.LastCompleted == null, "DismissLastCompleted clears summary");

                // Poll-interval invariance: identical 1000-frame stream with 15ms/25ms hitches yields identical Avg/1%/0.1% at 250ms vs 1000ms poll!
                Func<double, GameSessionSummary> runPollTest = pollStep =>
                {
                    var tr = new GameSessionTracker();
                    var sn = new SystemSnapshot { Fps = 200, FrameTimeMs = 5.0f };
                    tr.ObserveSample(0.0, 7777, "cs2", sn);
                    int totalFrames = 1000;
                    int polls = (int)(40.0 / pollStep);
                    int fIdx = 0;
                    for (int p = 1; p <= polls; p++)
                    {
                        double pt = p * pollStep;
                        tr.ObserveSample(pt, 7777, "cs2", sn);
                        int targetF = (int)((long)p * totalFrames / polls);
                        while (fIdx < targetF)
                        {
                            float rawMs = (fIdx == 500 || fIdx == 501) ? 25.0f : ((fIdx % 80 == 0) ? 12.5f : 5.0f);
                            tr.RecordRawFrame(7777, rawMs);
                            fIdx++;
                        }
                    }
                    sn.Fps = -1;
                    tr.ObserveSample(80.0, 0, null, sn);
                    return tr.LastCompleted;
                };
                var sumFast = runPollTest(0.25);
                var sumSlow = runPollTest(1.0);
                Check(sumFast != null && sumSlow != null &&
                      sumFast.AvgFps == sumSlow.AvgFps &&
                      sumFast.OnePercentLowFps == sumSlow.OnePercentLowFps &&
                      sumFast.PointOnePercentLowFps == sumSlow.PointOnePercentLowFps &&
                      sumFast.OnePercentLowFps <= 85 && sumFast.PointOnePercentLowFps <= 45,
                      "raw per-frame session metrics are poll-interval invariant and capture hitches");

                // Settings.SaveTo reports false on unwritable path (directory path instead of file)
                Check(!new AppSettings().SaveTo(System.IO.Path.GetTempPath()), "Settings.SaveTo returns false on write failure");

                // Long hitch boundary tests (100ms, 250ms, 500ms, 2000ms recorded accurately; >2000ms e.g. 2200ms excluded as pause)
                Check(Math.Abs(GameSessionTracker.BucketToMs(GameSessionTracker.MsToBucket(100.0f)) - 100.0f) < 0.05f, "histogram preserves 100ms bucket");
                Check(Math.Abs(GameSessionTracker.BucketToMs(GameSessionTracker.MsToBucket(250.0f)) - 250.0f) < 0.5f, "histogram preserves 250ms bucket without 100ms clamp");
                Check(Math.Abs(GameSessionTracker.BucketToMs(GameSessionTracker.MsToBucket(500.0f)) - 500.0f) < 0.5f, "histogram preserves 500ms bucket");
                Check(Math.Abs(GameSessionTracker.BucketToMs(GameSessionTracker.MsToBucket(2000.0f)) - 2000.0f) < 5.0f, "histogram preserves 2000ms upper boundary");

                Func<float, GameSessionSummary> runHitchTest = hitchMs =>
                {
                    var tr = new GameSessionTracker();
                    var sn = new SystemSnapshot { Fps = 100, FrameTimeMs = 10.0f };
                    for (int s = 0; s <= 35; s++) tr.ObserveSample(s, 8888, "eldenring", sn);
                    for (int i = 0; i < 998; i++) tr.RecordRawFrame(8888, 10.0f);
                    tr.RecordRawFrame(8888, hitchMs);
                    tr.RecordRawFrame(8888, hitchMs); // top 0.2% worst frames -> P99.9 (rank 999/1000) hits hitchMs
                    sn.Fps = -1;
                    tr.ObserveSample(70.0, 0, null, sn);
                    return tr.LastCompleted;
                };
                var sum100 = runHitchTest(100.0f);
                var sum500 = runHitchTest(500.0f);
                var sum2000 = runHitchTest(2000.0f);
                var sum2200 = runHitchTest(2200.0f);
                Check(sum100 != null && sum100.PointOnePercentLowFps == 10, "100ms hitch yields 10 FPS 0.1% Low");
                Check(sum500 != null && sum500.PointOnePercentLowFps == 2 && sum500.AvgFps < sum100.AvgFps, "500ms hitch yields 2 FPS 0.1% Low and lowers Avg FPS");
                Check(sum2000 != null && sum2000.PointOnePercentLowFps == 1 && sum2000.AvgFps < sum500.AvgFps, "2000ms hitch recorded at 1 FPS floor and lowers Avg FPS");
                Check(sum2200 != null && sum2200.PointOnePercentLowFps == 100 && sum2200.AvgFps == 100, "2200ms pause gap excluded from session frametime stats");

                // Hotkey change rollback & conflict race tests
                var hkSet = new AppSettings();
                uint origMods = hkSet.HudHotkeyModifiers;
                uint origKey = hkSet.HudHotkeyKey;
                uint newMods = AppSettings.HotkeyModControl | AppSettings.HotkeyModShift;
                uint newKey = (uint)System.Windows.Forms.Keys.F9;

                // 1) Initial conflict keeps previous settings
                var rConflict = TempPulseAppContext.ApplyHudHotkeyChange(hkSet, newMods, newKey, (m, k) => false, () => true);
                Check(rConflict == HotkeyChangeResult.Conflict && hkSet.HudHotkeyModifiers == origMods && hkSet.HudHotkeyKey == origKey, "hotkey conflict preserves previous hotkey");

                // 2) Save fails, rollback succeeds -> restores previous hotkey
                var rRevertOk = TempPulseAppContext.ApplyHudHotkeyChange(hkSet, newMods, newKey, (m, k) => true, () => false);
                Check(rRevertOk == HotkeyChangeResult.SaveFailedReverted && hkSet.HudHotkeyModifiers == origMods && hkSet.HudHotkeyKey == origKey, "hotkey save failure rolls back when previous hotkey re-registers");

                // 3) Save fails AND rollback fails (race: another app grabbed old hotkey) -> settings stay synced with live active new hotkey
                int regCalls = 0;
                var rRevertFail = TempPulseAppContext.ApplyHudHotkeyChange(hkSet, newMods, newKey, (m, k) => { regCalls++; return regCalls == 1; }, () => false);
                Check(rRevertFail == HotkeyChangeResult.SaveFailedRevertFailed && hkSet.HudHotkeyModifiers == newMods && hkSet.HudHotkeyKey == newKey, "hotkey rollback failure keeps settings synced with live active hotkey");

                // 4) Normal success updates settings
                var rOk = TempPulseAppContext.ApplyHudHotkeyChange(hkSet, origMods, origKey, (m, k) => true, () => true);
                Check(rOk == HotkeyChangeResult.Success && hkSet.HudHotkeyModifiers == origMods && hkSet.HudHotkeyKey == origKey, "hotkey change succeeds when register and save succeed");

                // VRAM temp belongs to HudSection.Vram (not HudSection.Gpu)
                var vramSecSet = new AppSettings();
                vramSecSet.ApplyHudPreset(0);
                vramSecSet.ShowGpuVramTemp = true;
                Check(vramSecSet.IsSectionActive(HudSection.Vram), "ShowGpuVramTemp activates HudSection.Vram");
                Check(!vramSecSet.IsSectionActive(HudSection.Gpu), "ShowGpuVramTemp alone does not activate HudSection.Gpu");

                // Native DPI tray icon renderer renders all 10 styles cleanly
                int nativeTraySz = TrayIconRenderer.QueryNativeTrayIconSize();
                Check(nativeTraySz >= 16 && nativeTraySz <= 64, "native tray icon size within valid DPI bounds");
                using (var trRender = new TrayIconRenderer())
                {
                    bool allStylesOk = true;
                    foreach (TrayIconStyle st in Enum.GetValues(typeof(TrayIconStyle)))
                    {
                        bool ch;
                        var ic = trRender.RenderMetricIfChanged("64", "GPU", Color.White, TempPalette.Cool, 0.64f, false, st, VitalsThemes.Get(UiThemeId.Obsidian), out ch);
                        if (ic == null) { allStylesOk = false; break; }
                    }
                    Check(allStylesOk, "TrayIconRenderer renders all 10 styles cleanly at native DPI size");
                }

                // Legacy Version=5 TrayStyle (0..9) migration -> Version=6 (0..5) real disk roundtrip
                string tmpLegacyIni = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vitals-legacy-tray-" + Guid.NewGuid().ToString("N") + ".ini");
                try
                {
                    // Legacy SplitTag (5) must migrate to StackedTag (2), NOT LogoOnly (5)
                    System.IO.File.WriteAllText(tmpLegacyIni, "Version=5\r\nTrayStyle=5\r\n");
                    var mig5 = AppSettings.LoadFrom(tmpLegacyIni, false, true);
                    Check(mig5.TrayStyle == TrayIconStyle.StackedTag, "legacy v5 TrayStyle=5 (SplitTag) migrates to StackedTag");
                    // Reloading upgraded v6 file preserves StackedTag
                    var mig5Reload = AppSettings.LoadFrom(tmpLegacyIni, false, false);
                    Check(mig5Reload.TrayStyle == TrayIconStyle.StackedTag, "upgraded v6 settings.ini preserves migrated StackedTag");

                    // Legacy SolidBadge (9) migrates to PureColor (1) instead of silently resetting to default
                    System.IO.File.WriteAllText(tmpLegacyIni, "Version=5\r\nTrayStyle=9\r\n");
                    var mig9 = AppSettings.LoadFrom(tmpLegacyIni, false, false);
                    Check(mig9.TrayStyle == TrayIconStyle.PureColor, "legacy v5 TrayStyle=9 (SolidBadge) migrates to PureColor");

                    // Native v6 LogoOnly (5) stays LogoOnly (5)
                    System.IO.File.WriteAllText(tmpLegacyIni, "Version=6\r\nTrayStyle=5\r\n");
                    var v6Logo = AppSettings.LoadFrom(tmpLegacyIni, false, false);
                    Check(v6Logo.TrayStyle == TrayIconStyle.LogoOnly, "v6 TrayStyle=5 stays LogoOnly");

                    // INI key order independence: HudOrder between HudHotkeyModifiers=0 and HudHotkeyKey=F6 must NOT turn F6 into Alt+F6
                    System.IO.File.WriteAllText(tmpLegacyIni, "Version=6\r\nHudHotkeyModifiers=0\r\nHudOrder=0,1,2,3,4,5,6,7,8\r\nHudHotkeyKey=117\r\n");
                    var ordHk = AppSettings.LoadFrom(tmpLegacyIni, false, false);
                    Check(ordHk.HudHotkeyModifiers == 0u && ordHk.HudHotkeyKey == 117u, "INI line ordering preserves F6 hotkey without injecting Alt");
                }
                finally
                {
                    try { if (System.IO.File.Exists(tmpLegacyIni)) System.IO.File.Delete(tmpLegacyIni); } catch { }
                }

                // v0.8.3 maintenance regressions (Astra audit items 1-12)
                // 1) F12 (0x7B) rejected per Microsoft RegisterHotKey docs; F11 (0x7A) accepted
                Check(!AppSettings.IsValidHudHotkey(0, 0x7Bu) && !AppSettings.IsValidHudHotkey(AppSettings.HotkeyModAlt, 0x7Bu), "F12 hotkey rejected as Windows debugger-reserved");
                Check(AppSettings.IsValidHudHotkey(0, 0x7Au), "F11 hotkey remains valid");

                // 2) VLC @ 60 FPS is ignored and never recorded as a game session
                {
                    var vlcTr = new GameSessionTracker();
                    var vlcSn = new SystemSnapshot { Fps = 60, FrameTimeMs = 16.6f };
                    for (int s = 0; s <= 40; s++)
                    {
                        vlcTr.ObserveSample(s, 4242, "vlc", vlcSn);
                        for (int f = 0; f < 5; f++) vlcTr.RecordRawFrame(4242, 16.6f);
                    }
                    vlcSn.Fps = -1;
                    vlcTr.ObserveSample(80, 0, null, vlcSn);
                    Check(vlcTr.LastCompleted == null, "VLC 60 FPS video playback is ignored as non-game");
                }

                // 3) 20s CS2 -> 5s VLC/other app -> 20s CS2 preserves full 40s session (Alt+Tab grace honored)
                {
                    var altTr = new GameSessionTracker();
                    var gSn = new SystemSnapshot { Fps = 120, FrameTimeMs = 8.3f };
                    for (int s = 0; s <= 20; s++)
                    {
                        altTr.ObserveSample(s, 5001, "cs2", gSn);
                        for (int f = 0; f < 5; f++) altTr.RecordRawFrame(5001, 8.3f);
                    }
                    // Brief switch to another high-FPS window (even unknown non-ignored PID) for 5s
                    for (int s = 21; s <= 25; s++)
                        altTr.ObserveSample(s, 5002, "SomeOverlayTool", gSn);
                    // Return to CS2 for 20 more seconds
                    for (int s = 26; s <= 46; s++)
                    {
                        altTr.ObserveSample(s, 5001, "cs2", gSn);
                        for (int f = 0; f < 5; f++) altTr.RecordRawFrame(5001, 8.3f);
                    }
                    gSn.Fps = -1;
                    altTr.ObserveSample(85, 0, null, gSn);
                    Check(altTr.LastCompleted != null && altTr.LastCompleted.GameName == "CS2" && altTr.LastCompleted.Duration.TotalSeconds >= 39.0,
                        "brief app switch mid-game preserves full CS2 session across Alt+Tab");
                }

                // 4) Active game dropping below 15 FPS (12 FPS for 31s) continues session instead of ending early
                {
                    var lowTr = new GameSessionTracker();
                    var sn = new SystemSnapshot { Fps = 60, FrameTimeMs = 16.6f };
                    for (int s = 0; s <= 35; s++)
                    {
                        lowTr.ObserveSample(s, 6001, "cyberpunk2077", sn);
                        for (int f = 0; f < 5; f++) lowTr.RecordRawFrame(6001, 16.6f);
                    }
                    sn.Fps = 12; sn.FrameTimeMs = 83.3f;
                    for (int s = 36; s <= 66; s++)
                    {
                        lowTr.ObserveSample(s, 6001, "cyberpunk2077", sn);
                        for (int f = 0; f < 5; f++) lowTr.RecordRawFrame(6001, 83.3f);
                    }
                    Check(lowTr.LastCompleted == null, "active game at 12 FPS does not prematurely finalize");
                    sn.Fps = -1;
                    lowTr.ObserveSample(105, 0, null, sn);
                    Check(lowTr.LastCompleted != null && lowTr.LastCompleted.Duration.TotalSeconds >= 65.0,
                        "active game includes low-FPS segments in total session duration");
                }

                // 5) Duplicate identical GPU models in HWiNFO are rejected as ambiguous; Desktop vs Laptop distinguished
                Check(NativeSensorEngine.ResolveUniqueHwInfoGpuSensorIndex("GeForce RTX 4070",
                    new[] { "GPU [#0]: NVIDIA GeForce RTX 4070", "GPU [#1]: NVIDIA GeForce RTX 4070" }) == -1,
                    "duplicate identical GPU models in HWiNFO return ambiguous (-1)");
                Check(NativeSensorEngine.ResolveUniqueHwInfoGpuSensorIndex("GeForce RTX 4070",
                    new[] { "GPU [#0]: AMD Radeon(TM) Graphics", "GPU [#1]: NVIDIA GeForce RTX 4070" }) == 1,
                    "unique GPU model in multi-GPU HWiNFO resolves exact section index");
                Check(!NativeSensorEngine.HwInfoGpuSectionMatches("GeForce RTX 5070", "GPU [#0]: NVIDIA GeForce RTX 5070 Laptop GPU"),
                    "Desktop RTX 5070 does not match RTX 5070 Laptop GPU");

                // 6) Empty HUD guard when only unsupported VRAM temp is toggled on awake GPU
                {
                    var onlyVt = new AppSettings();
                    onlyVt.ApplyHudPreset(0);
                    onlyVt.ShowFps = false;
                    onlyVt.ShowGpuVramTemp = true;
                    var awakeNoVt = new SystemSnapshot { Gpu = new SensorMetric("gpu", "GPU", "RTX 3060") };
                    awakeNoVt.Gpu.UpdateTemp(45f, "");
                    awakeNoVt.GpuVramTempAvailable = false;
                    Check(!OverlayForm.HasVisibleHudContent(onlyVt, awakeNoVt, false), "empty HUD suppressed when only unsupported VRAM temp is selected on awake GPU");
                    Check(OverlayForm.HasVisibleHudContent(onlyVt, awakeNoVt, true), "MoveMode keeps HUD visible for positioning");
                    var sleepSnap = new SystemSnapshot(); // Gpu.Available == false (D3 sleep)
                    Check(OverlayForm.HasVisibleHudContent(onlyVt, sleepSnap, false), "sleeping GPU shows placeholder HUD when VRAM temp toggled");
                }

                // 7) NVIDIA D0 idle vs D3 sleep extra temp query gate
                Check(NativeSensorEngine.ShouldQueryNvidiaExtraTemps(false, 0), "D0 awake/idle GPU allows Hot Spot & VRAM temp query");
                Check(!NativeSensorEngine.ShouldQueryNvidiaExtraTemps(true, 0), "D3 sleeping GPU blocks Hot Spot & VRAM temp query (zero wakeups)");
                Check(!NativeSensorEngine.ShouldQueryNvidiaExtraTemps(false, 43), "errored GPU blocks extra temp query");

                // 8) Astra extra audit items 13-16 & 18
                // Item 13: GPU PPT never accepted as CPU power
                Check(!NativeSensorEngine.IsHwInfoCpuPowerLabel("GPU PPT") && !NativeSensorEngine.IsHwInfoCpuPowerLabel("GPU Package Power"),
                    "HWiNFO GPU PPT / GPU power rejected as CPU power");
                Check(NativeSensorEngine.IsHwInfoCpuPowerLabel("CPU Package Power") && NativeSensorEngine.IsHwInfoCpuPowerLabel("CPU PPT") && NativeSensorEngine.IsHwInfoCpuPowerLabel("PPT"),
                    "HWiNFO genuine CPU Package Power / PPT accepted");

                // Item 14: Temperature & power limits rejected as real readings
                Check(NativeSensorEngine.IsHwInfoLimitOrNonReadingLabel("GPU Temperature Limit") &&
                      NativeSensorEngine.IsHwInfoLimitOrNonReadingLabel("GPU Power Limit") &&
                      NativeSensorEngine.IsHwInfoLimitOrNonReadingLabel("GPU Hot Spot Temperature Limit") &&
                      NativeSensorEngine.IsHwInfoLimitOrNonReadingLabel("CPU Package Power Limit") &&
                      !NativeSensorEngine.IsHwInfoCpuPowerLabel("CPU Package Power Limit"),
                    "HWiNFO Limit/Threshold labels rejected across CPU and GPU readers");
                Check(!NativeSensorEngine.IsHwInfoLimitOrNonReadingLabel("GPU Temperature") &&
                      !NativeSensorEngine.IsHwInfoLimitOrNonReadingLabel("GPU Hot Spot Temperature") &&
                      !NativeSensorEngine.IsHwInfoLimitOrNonReadingLabel("Drive Temperature"),
                    "HWiNFO live temperature labels accepted");

                // Item 15: Same-brand different SSDs (Samsung 980 PRO vs Samsung 870 EVO) never cross-match
                Check(NativeSensorEngine.MatchHwInfoDiskSensorIndex("Samsung 980 PRO",
                    new[] { "S.M.A.R.T.: Samsung SSD 870 EVO 1TB" }) == -1,
                    "Samsung 980 PRO does not cross-match Samsung 870 EVO by vendor word alone");
                Check(NativeSensorEngine.MatchHwInfoDiskSensorIndex("Samsung 980 PRO",
                    new[] { "S.M.A.R.T.: Samsung SSD 870 EVO 1TB", "S.M.A.R.T.: Samsung SSD 980 PRO 1TB" }) == 1,
                    "Samsung 980 PRO matches exact 980 PRO section");

                // Item 16: Primary SSD temperature outranks secondary Drive Temperature 2/3
                Check(NativeSensorEngine.ClassifyHwInfoDiskTempPriority("Drive Temperature") >
                      NativeSensorEngine.ClassifyHwInfoDiskTempPriority("Drive Temperature 2"),
                    "primary Drive Temperature outranks Drive Temperature 2");
                Check(NativeSensorEngine.ClassifyHwInfoDiskTempPriority("Drive Warning Temperature") == 0,
                    "Drive Warning Temperature limit excluded from SSD temp");

                // Item 18: Repeated 1s Alt+Tab toggles do NOT inflate active session duration (20s + 10*(1s game + 1s AltTab) = 30s, not 40s)
                {
                    var gapTr = new GameSessionTracker();
                    var gSn = new SystemSnapshot { Fps = 100, FrameTimeMs = 10.0f };
                    var bgSn = new SystemSnapshot { Fps = -1, FrameTimeMs = 0f };
                    double tSec = 0.0;
                    for (int s = 0; s <= 20; s++)
                    {
                        gapTr.ObserveSample(tSec, 7001, "valorant", gSn);
                        for (int f = 0; f < 5; f++) gapTr.RecordRawFrame(7001, 10.0f);
                        tSec += 1.0;
                    }
                    // 10 cycles of: 1s Alt-Tab + 2 samples (1s active span) in game -> +10s active play, 0s Alt-Tab counted
                    for (int k = 0; k < 10; k++)
                    {
                        gapTr.ObserveSample(tSec, 0, null, bgSn);
                        tSec += 1.0;
                        gapTr.ObserveSample(tSec, 7001, "valorant", gSn); // return from Alt-Tab (anchor only)
                        for (int f = 0; f < 5; f++) gapTr.RecordRawFrame(7001, 10.0f);
                        tSec += 1.0;
                        gapTr.ObserveSample(tSec, 7001, "valorant", gSn); // +1.0s real active play
                        for (int f = 0; f < 5; f++) gapTr.RecordRawFrame(7001, 10.0f);
                        tSec += 1.0;
                    }
                    gapTr.ObserveSample(tSec + 35.0, 0, null, bgSn);
                    Check(gapTr.LastCompleted != null &&
                          gapTr.LastCompleted.Duration.TotalSeconds >= 29.5 &&
                          gapTr.LastCompleted.Duration.TotalSeconds <= 30.5,
                        "Alt+Tab gaps do not inflate active game session duration (30s exact, not 40s)");
                }

                // Item 21: Back-to-back games (35s CS2 -> 40s Valorant -> exit) preserves Valorant's full 40s session
                {
                    var b2b = new GameSessionTracker();
                    var gSn = new SystemSnapshot { Fps = 144, FrameTimeMs = 6.9f };
                    var bgSn = new SystemSnapshot { Fps = -1, FrameTimeMs = 0f };
                    for (int s = 0; s <= 35; s++)
                    {
                        b2b.ObserveSample(s, 8101, "cs2", gSn);
                        for (int f = 0; f < 5; f++) b2b.RecordRawFrame(8101, 6.9f);
                    }
                    for (int s = 36; s <= 76; s++)
                    {
                        b2b.ObserveSample(s, 8102, "VALORANT-Win64-Shipping", gSn);
                        for (int f = 0; f < 5; f++) b2b.RecordRawFrame(8102, 6.9f);
                    }
                    b2b.ObserveSample(115, 0, null, bgSn);
                    Check(b2b.LastCompleted != null &&
                          b2b.LastCompleted.GameName == "VALORANT" &&
                          b2b.LastCompleted.Duration.TotalSeconds >= 39.0,
                        "back-to-back games promote candidate session and preserve full 40s Valorant summary");
                }

                // Item 22: Game -> transient launcher -> second game (35s CS2 -> 5s LauncherDemo -> 40s Valorant -> exit)
                {
                    var b2bL = new GameSessionTracker();
                    var gSn = new SystemSnapshot { Fps = 144, FrameTimeMs = 6.9f };
                    var bgSn = new SystemSnapshot { Fps = -1, FrameTimeMs = 0f };
                    for (int s = 0; s <= 35; s++)
                    {
                        b2bL.ObserveSample(s, 8201, "cs2", gSn);
                        for (int f = 0; f < 5; f++) b2bL.RecordRawFrame(8201, 6.9f);
                    }
                    for (int s = 36; s <= 40; s++)
                    {
                        b2bL.ObserveSample(s, 8202, "LauncherDemo", gSn);
                        for (int f = 0; f < 5; f++) b2bL.RecordRawFrame(8202, 6.9f);
                    }
                    for (int s = 41; s <= 81; s++)
                    {
                        b2bL.ObserveSample(s, 8203, "VALORANT-Win64-Shipping", gSn);
                        for (int f = 0; f < 5; f++) b2bL.RecordRawFrame(8203, 6.9f);
                    }
                    b2bL.ObserveSample(120, 0, null, bgSn);
                    Check(b2bL.LastCompleted != null &&
                          b2bL.LastCompleted.GameName == "VALORANT" &&
                          b2bL.LastCompleted.Duration.TotalSeconds >= 39.0,
                        "transient launcher between two games replaces candidate and preserves full 40s Valorant summary");
                }

                // Item 20: NvApiFanReader.ClearCachedTemps preserves probe attempt/cooldown state; ResetThermalProbe resets it
                {
                    using (var nv = new NvApiFanReader())
                    {
                        var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                        var fAtt = typeof(NvApiFanReader).GetField("_thermalProbeAttempts", bf);
                        var fTicks = typeof(NvApiFanReader).GetField("_lastThermalProbeTicks", bf);
                        var fProbed = typeof(NvApiFanReader).GetField("_thermalProbed", bf);
                        fAtt.SetValue(nv, 2);
                        fTicks.SetValue(nv, 123456L);
                        fProbed.SetValue(nv, true);
                        nv.ClearCachedTemps();
                        Check((int)fAtt.GetValue(nv) == 2 && (long)fTicks.GetValue(nv) == 123456L && (bool)fProbed.GetValue(nv),
                            "ClearCachedTemps preserves NVAPI thermal probe retry count and cooldown");
                        nv.ResetThermalProbe();
                        Check((int)fAtt.GetValue(nv) == 0 && (long)fTicks.GetValue(nv) == 0L && !(bool)fProbed.GetValue(nv),
                            "ResetThermalProbe resets NVAPI probe state for genuine D3->D0 wake");
                    }
                }

                // Item 23: Startup hotkey conflict warning survives ToggleHotkeyCapture (Change -> ESC) until a valid hotkey registers
                {
                    var panelObj = (MiniPanelForm)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(MiniPanelForm));
                    var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    var fErr = typeof(MiniPanelForm).GetField("_hotkeyError", bf);
                    panelObj.SetHotkeyStartupConflict();
                    string initialErr = (string)fErr.GetValue(panelObj);
                    panelObj.ToggleHotkeyCapture(); // Click "Change"
                    panelObj.ToggleHotkeyCapture(); // Cancel
                    Check(!string.IsNullOrEmpty(initialErr) && (string)fErr.GetValue(panelObj) == initialErr,
                        "startup hotkey conflict warning survives Change/cancel toggle");
                }

                // Desktop Super I/O & HardwareReport polish (BIOSTAR B650MT IT8613E + Gigabyte H510M PCH error 50)
                {
                    int[] ord8613 = PawnIoSuperIoFan.GetItePreferredOrder(0x8613);
                    int[] ord8689 = PawnIoSuperIoFan.GetItePreferredOrder(0x8689);
                    Check(ord8613 != null && ord8613.Length == 4 && ord8613[0] == 1,
                        "IT8613E skips unwired Fan 1 (0x0D) and starts at Fan 2 (0x0E)");
                    Check(ord8689 != null && ord8689.Length == 5 && ord8689[0] == 0,
                        "other ITE chips keep default Fan 1 (0x0D) primary channel");

                    var mbSnap = new SystemSnapshot
                    {
                        Cpu = new SensorMetric("cpu", "CPU", "11th Gen Intel Core i5-11400") { Available = true, CurrentC = 49f },
                        Gpu = new SensorMetric("gpu", "GPU", "GeForce RTX 3060") { Available = true, CurrentC = 43f },
                        PchTempAvailable = true,
                        IsBoardTemperature = true,
                        PchTempC = 52f,
                        IsAdmin = true
                    };
                    var mbInfo = new ReportState
                    {
                        Model = "Gigabyte H510M K V2",
                        ChipSource = "SuperIO-MB",
                        Pch = "module-error-50",
                        SuperIoChip = "ITE IT8613"
                    };
                    UiText.English = true;
                    string repEn = HardwareReport.Format(mbSnap, mbInfo, "11 (build 26300)");
                    Check(repEn.Contains("OK (52 °C, SuperIO-MB)") && repEn.Contains("Super I/O") && repEn.Contains("ITE IT8613"),
                        "report includes motherboard temperature and Super I/O chip name (EN)");
                    Check(repEn.Contains("does not expose a supported Intel PCH thermal sensor") && !repEn.Contains("driver and module versions"),
                        "PCH module-error-50 shows chipset/BIOS unsupported hint instead of driver version error (EN)");
                    UiText.English = false;
                    string repTr = HardwareReport.Format(mbSnap, mbInfo, "11 (build 26300)");
                    Check(repTr.Contains("Anakart") && repTr.Contains("OK (52 °C, SuperIO-MB)") && repTr.Contains("desteklenen bir Intel PCH sıcaklık sensörü sunmuyor"),
                        "PCH module-error-50 and motherboard temp render cleanly in Turkish");
                }

                // HP OMEN 17-db0xxx: AMD "w/ Radeon" CPU name normalization + optional AllowDdr5Mr11Reset setting & safety halt preservation
                {
                    var omenSnap = new SystemSnapshot
                    {
                        Cpu = new SensorMetric("cpu", "CPU", "AMD Ryzen 7 8845HS w/ Radeon 780M Graphics") { Available = true, CurrentC = 50.5f },
                        Gpu = new SensorMetric("gpu", "GPU", "GeForce RTX 4060 Laptop GPU") { Available = true, CurrentC = 41f },
                        RamType = "DDR5",
                        RamTempAvailable = false,
                        IsAdmin = true
                    };
                    var omenInfo = new ReportState
                    {
                        Model = "HP OMEN Gaming Laptop 17-db0xxx",
                        Smbus = "no-readable-dimm",
                        SmbusDetail = "0x50:mr0=0x00,mr1=0x00,mr11=0x07",
                        Pch = "non-intel"
                    };
                    UiText.English = true;
                    string omenEn = HardwareReport.Format(omenSnap, omenInfo, "11 (build 26300)");
                    Check(omenEn.Contains("AMD Ryzen 7 8845HS with Radeon 780M Graphics"),
                        "AMD Ryzen w/ Radeon CPU name is preserved instead of masked to --");
                    Check(omenEn.Contains("Try enabling RAM temperature sensor"),
                        "MR11 non-zero page diagnostic suggests plain-language RAM wake-up option (EN)");
                    UiText.English = false;
                    string omenTr = HardwareReport.Format(omenSnap, omenInfo, "11 (build 26300)");
                    Check(omenTr.Contains("RAM sıcaklık sensörünü etkinleştirmeyi dene"),
                        "MR11 non-zero page diagnostic suggests plain-language RAM wake-up option (TR)");

                    // Path injection with "w/" still rejected
                    omenSnap.Cpu.Name = "AMD w/ /etc/passwd";
                    string badCpu = HardwareReport.Format(omenSnap, omenInfo, "11 (build 26300)");
                    Check(badCpu.Contains("CPU                    --"),
                        "slash path after w/ is still masked to --");

                    // Ddr5RamWakeMode defaults to Auto, persists cleanly, and migrates v0.8.5 AllowDdr5Mr11Reset safely
                    var defSet = new AppSettings();
                    Check(defSet.Ddr5RamWakeMode == Ddr5RamWakeMode.Auto, "Ddr5RamWakeMode defaults to Auto");
                    string tmpMr11Ini = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vitals_mr11_" + Guid.NewGuid().ToString("N") + ".ini");
                    try
                    {
                        // Auto on verified FA506NC saves as Auto and stays read-only when copied to another PC
                        Check(defSet.SaveTo(tmpMr11Ini), "Ddr5RamWakeMode=Auto saves cleanly");
                        var copiedAuto = AppSettings.LoadFrom(tmpMr11Ini, false, false);
                        Check(copiedAuto.Ddr5RamWakeMode == Ddr5RamWakeMode.Auto &&
                            PawnIoRamTemp.ResolveMr11Page0Reset(copiedAuto.Ddr5RamWakeMode, "ASUSTeK COMPUTER INC.", "ASUS TUF Gaming A15 FA506NC") &&
                            !PawnIoRamTemp.ResolveMr11Page0Reset(copiedAuto.Ddr5RamWakeMode, "HP", "HP OMEN Gaming Laptop 17-db0xxx"),
                            "Saved Auto mode works on verified FA506NC and stays read-only if copied to unverified PC");

                        // Explicit Disabled overrides verified hardware allowlist
                        defSet.Ddr5RamWakeMode = Ddr5RamWakeMode.Disabled;
                        Check(defSet.SaveTo(tmpMr11Ini), "Ddr5RamWakeMode=Disabled saves cleanly");
                        var loadedDis = AppSettings.LoadFrom(tmpMr11Ini, false, false);
                        Check(loadedDis.Ddr5RamWakeMode == Ddr5RamWakeMode.Disabled &&
                            !PawnIoRamTemp.ResolveMr11Page0Reset(loadedDis.Ddr5RamWakeMode, "ASUSTeK COMPUTER INC.", "ASUS TUF Gaming A15 FA506NC"),
                            "Explicit Ddr5RamWakeMode=Disabled overrides verified FA506NC allowlist");

                        // Explicit Enabled persists and enables ONLY the matching host fingerprint (never transfers to another PC)
                        string omenFp = PawnIoRamTemp.ComputeHostFingerprint("HP", "HP OMEN Gaming Laptop 17-db0xxx", "DDR5");
                        defSet.Ddr5RamWakeMode = Ddr5RamWakeMode.Enabled;
                        defSet.Ddr5RamWakeHostId = omenFp;
                        Check(defSet.SaveTo(tmpMr11Ini), "Ddr5RamWakeMode=Enabled + HostId saves cleanly");
                        var loadedEn = AppSettings.LoadFrom(tmpMr11Ini, false, false);
                        Check(loadedEn.Ddr5RamWakeMode == Ddr5RamWakeMode.Enabled && loadedEn.Ddr5RamWakeHostId == omenFp &&
                            PawnIoRamTemp.ResolveMr11Page0Reset(loadedEn.Ddr5RamWakeMode, loadedEn.Ddr5RamWakeHostId, "HP", "HP OMEN Gaming Laptop 17-db0xxx", "DDR5") &&
                            !PawnIoRamTemp.ResolveMr11Page0Reset(loadedEn.Ddr5RamWakeMode, loadedEn.Ddr5RamWakeHostId, "Lenovo", "Legion 5 Pro", "DDR5"),
                            "Explicit Ddr5RamWakeMode=Enabled activates on matching host and stays read-only if copied to another PC");

                        // Legacy v0.8.5 upgrade: AllowDdr5Mr11Reset=False maps to Auto (does not break FA506NC)
                        System.IO.File.WriteAllText(tmpMr11Ini, "Version=6\r\nAllowDdr5Mr11Reset=False\r\n");
                        var v085Default = AppSettings.LoadFrom(tmpMr11Ini, false, false);
                        Check(v085Default.Ddr5RamWakeMode == Ddr5RamWakeMode.Auto &&
                            PawnIoRamTemp.ResolveMr11Page0Reset(v085Default.Ddr5RamWakeMode, "ASUSTeK COMPUTER INC.", "ASUS TUF Gaming A15 FA506NC"),
                            "v0.8.5 default AllowDdr5Mr11Reset=False migrates to Auto without breaking FA506NC");

                        // Legacy v0.8.5 upgrade: AllowDdr5Mr11Reset=True maps to Enabled (keeps HP OMEN opt-in)
                        System.IO.File.WriteAllText(tmpMr11Ini, "Version=6\r\nAllowDdr5Mr11Reset=True\r\n");
                        var v085OptIn = AppSettings.LoadFrom(tmpMr11Ini, false, false);
                        Check(v085OptIn.Ddr5RamWakeMode == Ddr5RamWakeMode.Enabled,
                            "v0.8.5 AllowDdr5Mr11Reset=True migrates to Enabled");

                        // Explicit Ddr5RamWakeMode wins over legacy key regardless of INI line order
                        System.IO.File.WriteAllText(tmpMr11Ini, "Version=6\r\nDdr5RamWakeMode=Disabled\r\nAllowDdr5Mr11Reset=True\r\n");
                        var explicitWins = AppSettings.LoadFrom(tmpMr11Ini, false, false);
                        Check(explicitWins.Ddr5RamWakeMode == Ddr5RamWakeMode.Disabled,
                            "Explicit Ddr5RamWakeMode wins over legacy AllowDdr5Mr11Reset regardless of order");
                    }
                    finally
                    {
                        try { if (System.IO.File.Exists(tmpMr11Ini)) System.IO.File.Delete(tmpMr11Ini); } catch { }
                    }

                    // Live toggle never clears permanent _mr11WriteHalted safety lock or _mr11TriedMask
                    using (var rt = new PawnIoRamTemp(true, 2, false))
                    {
                        var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                        var fHalted = typeof(PawnIoRamTemp).GetField("_mr11WriteHalted", bf);
                        var fScan = typeof(PawnIoRamTemp).GetField("_scanComplete", bf);
                        var fTried = typeof(PawnIoRamTemp).GetField("_mr11TriedMask", bf);
                        fHalted.SetValue(rt, true);
                        fScan.SetValue(rt, true);
                        fTried.SetValue(rt, (byte)0x01);
                        rt.SetAllowMr11Page0Reset(true);
                        Check((bool)fHalted.GetValue(rt) && (bool)fScan.GetValue(rt) && (byte)fTried.GetValue(rt) == 0x01,
                            "SetAllowMr11Page0Reset(true) never clears _mr11WriteHalted or _mr11TriedMask");
                    }

                    // Partial bank (1/2 DIMMs detected, _partialScans exhausted) re-arms partial scan while preserving _mr11TriedMask
                    using (var rtPart = new PawnIoRamTemp(true, 2, false))
                    {
                        var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                        var fSlots = typeof(PawnIoRamTemp).GetField("_slots", bf);
                        var fPartial = typeof(PawnIoRamTemp).GetField("_partialScans", bf);
                        var fLastScan = typeof(PawnIoRamTemp).GetField("_lastScanTicks", bf);
                        var fTried = typeof(PawnIoRamTemp).GetField("_mr11TriedMask", bf);
                        var fHalted = typeof(PawnIoRamTemp).GetField("_mr11WriteHalted", bf);
                        var slotType = typeof(PawnIoRamTemp).GetNestedType("DimmSlot", bf);
                        var slotsList = (System.Collections.IList)fSlots.GetValue(rtPart);
                        slotsList.Clear();
                        object slot0 = Activator.CreateInstance(slotType);
                        slotType.GetField("Address").SetValue(slot0, (byte)0x50);
                        slotType.GetField("IsDdr5").SetValue(slot0, true);
                        slotType.GetField("Temperature").SetValue(slot0, 44f);
                        slotsList.Add(slot0);
                        fPartial.SetValue(rtPart, 2);
                        fLastScan.SetValue(rtPart, System.Diagnostics.Stopwatch.GetTimestamp());
                        fTried.SetValue(rtPart, (byte)0x01); // 0x50 already tried; 0x51 untried
                        fHalted.SetValue(rtPart, false);
                        rtPart.SetAllowMr11Page0Reset(false);
                        rtPart.SetAllowMr11Page0Reset(true);
                        Check(slotsList.Count == 1 && (int)fPartial.GetValue(rtPart) == 0 &&
                            (long)fLastScan.GetValue(rtPart) == 0L && (byte)fTried.GetValue(rtPart) == 0x01,
                            "Live MR11 enable re-arms exhausted partial scan without clearing known slot or _mr11TriedMask");
                        // When all expected DIMMs are already detected, live enable does not re-arm scan
                        object slot1 = Activator.CreateInstance(slotType);
                        slotType.GetField("Address").SetValue(slot1, (byte)0x51);
                        slotType.GetField("IsDdr5").SetValue(slot1, true);
                        slotType.GetField("Temperature").SetValue(slot1, 45f);
                        slotsList.Add(slot1);
                        fPartial.SetValue(rtPart, 2);
                        rtPart.SetAllowMr11Page0Reset(true);
                        Check((int)fPartial.GetValue(rtPart) == 2,
                            "Live MR11 enable does not re-arm partial scan when all expected DIMMs are already detected");
                    }

                    // MR11 Finding 3: Report wake-up hint strictly matches ShouldTrySpd5118Page0Reset filter
                    Check(HardwareReport.IsEligibleMr11WakeupDetail("0x50:mr0=0x00,mr1=0x00,mr11=0x07"),
                        "Valid MR0=00 MR1=00 MR11=07 is eligible for wake-up hint");
                    Check(!HardwareReport.IsEligibleMr11WakeupDetail("0x50:mr0=0x00,mr1=0x00,mr11=0x08"),
                        "Reserved MR11=0x08 is rejected for wake-up hint");
                    Check(!HardwareReport.IsEligibleMr11WakeupDetail("0x50:mr0=0x00,mr11=0x03"),
                        "Missing MR1 is rejected for wake-up hint");
                    Check(!HardwareReport.IsEligibleMr11WakeupDetail("0x50:mr0=0x23,mr1=0x11,mr11=0x03"),
                        "Non-zero MR0/MR1 is rejected for wake-up hint");
                    Check(!HardwareReport.IsEligibleMr11WakeupDetail("0x50:mr0=0x00,mr1=0x00,mr11=0x07,mr11-rollback"),
                        "Rolled-back MR11 detail is rejected for wake-up hint");
                    UiText.English = true;
                    string mr11Bad08 = HardwareReport.Format(omenSnap, new ReportState
                    {
                        Model = "HP OMEN Gaming Laptop 17-db0xxx",
                        Smbus = "no-readable-dimm",
                        SmbusDetail = "0x50:mr0=0x00,mr1=0x00,mr11=0x08",
                        Pch = "non-intel"
                    }, "11 (build 26300)");
                    Check(!mr11Bad08.Contains("Try enabling RAM temperature sensor"),
                        "HardwareReport suppresses MR11 wake-up hint when MR11=0x08");
                    string mr11NoMr1 = HardwareReport.Format(omenSnap, new ReportState
                    {
                        Model = "HP OMEN Gaming Laptop 17-db0xxx",
                        Smbus = "no-readable-dimm",
                        SmbusDetail = "0x50:mr0=0x00,mr11=0x03",
                        Pch = "non-intel"
                    }, "11 (build 26300)");
                    Check(!mr11NoMr1.Contains("Try enabling RAM temperature sensor"),
                        "HardwareReport suppresses MR11 wake-up hint when MR1 is missing");
                    UiText.English = false;

                    // Lossless Deflate decompression of embedded PawnIO modules (null safety + byte-for-byte roundtrip)
                    Check(PawnIoRapl.DecompressModule(null) == null, "DecompressModule handles null stream safely");
                    string[] pawnBins = {
                        "IntelMSR.bin", "AMDFamily17.bin", "SmbusI801.bin", "SmbusPIIX4.bin",
                        "IntelPCHThermal.bin", "LpcIO.bin", "DellSMM.bin", "LpcACPIEC.bin"
                    };
                    string resDir = null;
                    string envRoot = Environment.GetEnvironmentVariable("VITALS_REPO_ROOT");
                    string[] searchRoots = { envRoot, System.IO.Directory.GetCurrentDirectory(), AppDomain.CurrentDomain.BaseDirectory };
                    for (int ri = 0; ri < searchRoots.Length && resDir == null; ri++)
                    {
                        string cur = searchRoots[ri];
                        for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(cur); depth++)
                        {
                            string cand = System.IO.Path.Combine(cur, "src", "res");
                            if (System.IO.Directory.Exists(cand)) { resDir = cand; break; }
                            var parent = System.IO.Directory.GetParent(cur);
                            cur = parent != null ? parent.FullName : null;
                        }
                    }
                    Check(resDir != null, "Locate src/res directory for PawnIO Deflate tests regardless of CWD");
                    if (resDir != null)
                    {
                        for (int bi = 0; bi < pawnBins.Length; bi++)
                        {
                            string binPath = System.IO.Path.Combine(resDir, pawnBins[bi]);
                            byte[] raw = System.IO.File.ReadAllBytes(binPath);
                            using (var cmp = new System.IO.MemoryStream())
                            {
                                using (var ds = new System.IO.Compression.DeflateStream(cmp, System.IO.Compression.CompressionLevel.Optimal, true))
                                    ds.Write(raw, 0, raw.Length);
                                cmp.Position = 0;
                                byte[] dec = PawnIoRapl.DecompressModule(cmp);
                                bool eq = dec != null && dec.Length == raw.Length;
                                for (int k = 0; eq && k < raw.Length; k++) if (dec[k] != raw[k]) eq = false;
                                Check(eq, "Deflate lossless roundtrip matches signed " + pawnBins[bi]);
                            }
                        }
                    }

                    // ETW kernel-side EVENT_FILTER_TYPE_EVENT_ID payload & fallback regression tests
                    Check(FpsTracker.BuildEventIdFilterPayload(null) == null &&
                        FpsTracker.BuildEventIdFilterPayload(new ushort[0]) == null,
                        "BuildEventIdFilterPayload returns null for null/empty event list");
                    byte[] dxgiPayload = FpsTracker.BuildEventIdFilterPayload(new ushort[] { 42, 55 });
                    Check(dxgiPayload != null && dxgiPayload.Length == 8 &&
                        dxgiPayload[0] == 1 && dxgiPayload[1] == 0 && dxgiPayload[2] == 2 && dxgiPayload[3] == 0 &&
                        dxgiPayload[4] == 42 && dxgiPayload[5] == 0 && dxgiPayload[6] == 55 && dxgiPayload[7] == 0,
                        "DXGI EVENT_FILTER_EVENT_ID payload encodes FilterIn=1, Count=2, IDs={42,55}");
                    byte[] dxgPayload = FpsTracker.BuildEventIdFilterPayload(new ushort[] { 184, 171 });
                    Check(dxgPayload != null && dxgPayload.Length == 8 &&
                        dxgPayload[4] == 184 && dxgPayload[6] == 171,
                        "DxgKrnl EVENT_FILTER_EVENT_ID payload encodes IDs={184,171}");
                    Check(System.Runtime.InteropServices.Marshal.SizeOf(typeof(FpsTracker.EVENT_FILTER_DESCRIPTOR)) == 16 &&
                        System.Runtime.InteropServices.Marshal.SizeOf(typeof(FpsTracker.ENABLE_TRACE_PARAMETERS)) == 48,
                        "x64 ETW filter structs match Win32 evntrace.h ABI sizes (16B / 48B)");
                    int filteredCalls = 0;
                    bool appliedOk = false;
                    uint stOk = FpsTracker.EnableProviderWithFallback(ptr =>
                    {
                        filteredCalls++;
                        if (ptr == IntPtr.Zero) return 1u;
                        var tp = (FpsTracker.ENABLE_TRACE_PARAMETERS)System.Runtime.InteropServices.Marshal.PtrToStructure(ptr, typeof(FpsTracker.ENABLE_TRACE_PARAMETERS));
                        var fd = (FpsTracker.EVENT_FILTER_DESCRIPTOR)System.Runtime.InteropServices.Marshal.PtrToStructure(tp.EnableFilterDesc, typeof(FpsTracker.EVENT_FILTER_DESCRIPTOR));
                        return (tp.Version == 2 && tp.FilterDescCount == 1 && fd.Type == FpsTracker.EVENT_FILTER_TYPE_EVENT_ID && fd.Size == 6) ? 0u : 87u;
                    }, new ushort[] { 1 }, out appliedOk);
                    Check(stOk == 0u && appliedOk && filteredCalls == 1,
                        "EnableProviderWithFallback succeeds on first filtered call when supported");
                    int fbCalls = 0;
                    bool appliedFb = true;
                    uint stFb = FpsTracker.EnableProviderWithFallback(ptr =>
                    {
                        fbCalls++;
                        return ptr != IntPtr.Zero ? 50u /* ERROR_NOT_SUPPORTED */ : 0u;
                    }, new ushort[] { 42, 55 }, out appliedFb);
                    Check(stFb == 0u && !appliedFb && fbCalls == 2,
                        "EnableProviderWithFallback safely falls back to unfiltered IntPtr.Zero when kernel filter fails");

                    // Stage 3: Per-session deterministic ETW GUID & strict orphaned session ownership verification
                    Guid gSess1 = FpsTracker.GetSessionGuid(1);
                    Guid gSess2 = FpsTracker.GetSessionGuid(2);
                    Guid gSess5 = FpsTracker.GetSessionGuid(5);
                    Check(gSess1 != Guid.Empty && gSess1 == FpsTracker.GetSessionGuid(1) && gSess1 != gSess2 && gSess2 != gSess5,
                        "Per-Windows-SessionId ETW GUID is deterministic and distinct across users/sessions");
                    var ownedProps = new FpsTracker.EVENT_TRACE_PROPERTIES();
                    ownedProps.Wnode.Guid = gSess5;
                    Check(FpsTracker.ShouldReclaimExistingSession("Vitals_ETW_FPS_5", 5, true, 0u, ownedProps),
                        "Verified per-session Vitals GUID with held mutex is reclaimable");
                    Check(!FpsTracker.ShouldReclaimExistingSession("Vitals_ETW_FPS_5", 5, false, 0u, ownedProps),
                        "Active session (mutex not owned / double-launch) is NEVER reclaimed");
                    Check(!FpsTracker.ShouldReclaimExistingSession("Vitals_ETW_FPS_2", 5, true, 0u, ownedProps),
                        "ETW session belonging to another Windows user session is NEVER reclaimed");
                    var otherUserGuidProps = new FpsTracker.EVENT_TRACE_PROPERTIES();
                    otherUserGuidProps.Wnode.Guid = gSess2;
                    Check(!FpsTracker.ShouldReclaimExistingSession("Vitals_ETW_FPS_5", 5, true, 0u, otherUserGuidProps),
                        "Session carrying another Windows session's GUID is NEVER reclaimed");
                    Check(!FpsTracker.ShouldReclaimExistingSession("PresentMon", 5, true, 0u, ownedProps),
                        "Third-party ETW session name is NEVER reclaimed");
                    Check(!FpsTracker.ShouldReclaimExistingSession("Vitals_ETW_FPS_5", 5, true, 5u /* ACCESS_DENIED */, ownedProps),
                        "Unverified/access-denied ETW query is NEVER reclaimed");
                    var foreignProps = new FpsTracker.EVENT_TRACE_PROPERTIES();
                    foreignProps.Wnode.Guid = Guid.NewGuid();
                    Check(!FpsTracker.ShouldReclaimExistingSession("Vitals_ETW_FPS_5", 5, true, 0u, foreignProps),
                        "Session with foreign/auto-generated GUID is NEVER reclaimed");
                    var emptyGuidProps = new FpsTracker.EVENT_TRACE_PROPERTIES
                    {
                        LogFileMode = 0x00000100u,
                        BufferSize = 8u,
                        FlushTimer = 1u,
                        LogFileNameOffset = 0u
                    };
                    Check(!FpsTracker.ShouldReclaimExistingSession("Vitals_ETW_FPS_5", 5, true, 0u, emptyGuidProps),
                        "Unverified Guid.Empty session is NEVER stopped");

                    // Sleep-resume stale _traceHandle / _sessionHandle cleanup: never stops active session, double-close safe
                    ulong thActive = 1234UL, shActive = 5678UL;
                    int activeClosed = 0, activeStopped = 0;
                    Check(!FpsTracker.CleanupStaleHandles(true, false, ref thActive, ref shActive,
                        _ => activeClosed++, _ => activeStopped++) &&
                        activeClosed == 0 && activeStopped == 0 && thActive == 1234UL && shActive == 5678UL,
                        "CleanupStaleHandles NEVER closes handles of an actively running ETW session");
                    ulong thStale = 1234UL, shStale = 5678UL;
                    int staleClosed = 0, staleStopped = 0;
                    Check(FpsTracker.CleanupStaleHandles(false, false, ref thStale, ref shStale,
                        _ => staleClosed++, _ => staleStopped++) &&
                        staleClosed == 1 && staleStopped == 1 && thStale == ulong.MaxValue && shStale == 0UL,
                        "CleanupStaleHandles closes stale _traceHandle and _sessionHandle once before resume restart");
                    Check(!FpsTracker.CleanupStaleHandles(false, false, ref thStale, ref shStale,
                        _ => staleClosed++, _ => staleStopped++) &&
                        staleClosed == 1 && staleStopped == 1,
                        "CleanupStaleHandles is idempotent and double-close safe");

                    // Package 1 (v0.8.7): ETW Filters report row, multi-surface FPS dedup, 1 FPS, 1.8s stall, transient PID retry, sleep gap split
                    {
                        var etwSnap = new SystemSnapshot { FpsTrackingActive = true, EtwFilterStatus = "DXGI=OK D3D9=OK DxgKrnl=Fallback" };
                        UiText.English = true;
                        string etwRepEn = HardwareReport.Format(etwSnap, new ReportState(), "11 (build 26300)");
                        Check(etwRepEn.Contains("ETW Filters") && etwRepEn.Contains("DXGI=OK D3D9=OK DxgKrnl=Fallback"),
                            "HardwareReport surfaces ETW Filters fallback status (EN)");
                        UiText.English = false;
                        string etwRepTr = HardwareReport.Format(etwSnap, new ReportState(), "11 (build 26300)");
                        Check(etwRepTr.Contains("ETW Filtreleri") && etwRepTr.Contains("DxgKrnl=Fallback"),
                            "HardwareReport surfaces ETW Filters fallback status (TR)");

                        // Multi-surface FPS dedup, 1 FPS, and 1.8s stall tests via FpsTracker.RecordPresentEvent / ComputeCurrentFps
                        var ft = (FpsTracker)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(FpsTracker));
                        var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                        typeof(FpsTracker).GetField("_lock", bf).SetValue(ft, new object());
                        typeof(FpsTracker).GetField("_frameTicks", bf).SetValue(ft, new long[512]);
                        typeof(FpsTracker).GetField("_frameTimesMs", bf).SetValue(ft, new float[60]);
                        typeof(FpsTracker).GetField("_lowBuf", bf).SetValue(ft, new float[256]);
                        typeof(FpsTracker).GetField("_sortScratch", bf).SetValue(ft, new float[256]);
                        typeof(FpsTracker).GetField("_tierLastTicks", bf).SetValue(ft, new long[7]); typeof(FpsTracker).GetField("_pendTicks", bf).SetValue(ft, new long[7 * 128]); typeof(FpsTracker).GetField("_pendCount", bf).SetValue(ft, new int[7]); typeof(FpsTracker).GetField("_pendBase", bf).SetValue(ft, new long[7]); typeof(FpsTracker).GetField("_pendKey", bf).SetValue(ft, new ulong[7]); typeof(FpsTracker).GetField("_pendMixed", bf).SetValue(ft, new bool[7]);
                        typeof(FpsTracker).GetField("_surfKeys", bf).SetValue(ft, new ulong[16]);
                        typeof(FpsTracker).GetField("_surfCounts", bf).SetValue(ft, new int[16]);
                        typeof(FpsTracker).GetField("_surfTotalHits", bf).SetValue(ft, new int[16]);
                        typeof(FpsTracker).GetField("_surfLastRate", bf).SetValue(ft, new int[16]);
                        typeof(FpsTracker).GetField("_surfLastTicks", bf).SetValue(ft, new long[16]);
                        typeof(FpsTracker).GetField("_surfPrevTicks", bf).SetValue(ft, new long[16]);
                        typeof(FpsTracker).GetField("_surfFirstTicks", bf).SetValue(ft, new long[16]);
                        typeof(FpsTracker).GetField("_surfOriginTicks", bf).SetValue(ft, new long[16]);
                        typeof(FpsTracker).GetField("_foregroundPid", bf).SetValue(ft, 4242u);
                        long freq = 10000000L; // 10 MHz

                        // Single surface 120 FPS
                        long tCur = freq;
                        for (int i = 0; i < 60; i++)
                        {
                            tCur += freq / 120;
                            ft.RecordPresentEvent(4242u, tCur, freq, 1, 0xAAAAUL);
                        }
                        int fps120 = ft.ComputeCurrentFps(tCur + (freq / 120), freq);
                        Check(fps120 >= 118 && fps120 <= 122, "Single surface 120 FPS reports ~120 FPS (got " + fps120 + ")");

                        // 1.8s stall after 120 FPS burst must not stay stuck at 120 FPS
                        int fpsStale = ft.ComputeCurrentFps(tCur + (freq * 18 / 10), freq);
                        Check(fpsStale == -1, "1.8s stalled stream clears stale 120 FPS (got " + fpsStale + ")");

                        // Two 60 FPS surfaces in the same PID must report ~60 FPS, NOT 120 FPS
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = freq * 10;
                        for (int i = 0; i < 60; i++)
                        {
                            tCur += freq / 120; // interleaved: surf A every 1/60s, surf B offset by 1/120s
                            ft.RecordPresentEvent(4242u, tCur, freq, 1, (i % 2 == 0) ? 0x1111UL : 0x2222UL);
                        }
                        int fpsDual = ft.ComputeCurrentFps(tCur + (freq / 120), freq);
                        Check(fpsDual >= 58 && fpsDual <= 62, "Two 60 FPS surfaces in same PID report ~60 FPS, not 120 (got " + fpsDual + ")");

                        // 1 FPS stream (1.0s between frames) must report 1 FPS instead of -1
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = freq * 20;
                        ft.RecordPresentEvent(4242u, tCur, freq, 1, 0x3333UL);
                        tCur += freq;
                        ft.RecordPresentEvent(4242u, tCur, freq, 1, 0x3333UL);
                        int fpsOne = ft.ComputeCurrentFps(tCur + (freq / 10), freq);
                        Check(fpsOne == 1, "Single surface 1 FPS reports 1 FPS (got " + fpsOne + ")");

                        // GameSessionTracker: transient PID name lookup failure recovers on retry
                        var gstRetry = new GameSessionTracker();
                        int resolveCalls = 0;
                        gstRetry.ProcessNameResolver = pid => { resolveCalls++; return resolveCalls == 1 ? null : "cs2"; };
                        var gSnap = new SystemSnapshot { Fps = 120 };
                        gstRetry.ObserveAt(0.0, 5050u, gSnap); // transient failure
                        gstRetry.ObserveAt(0.5, 5050u, gSnap); // within 1s backoff
                        Check(resolveCalls == 1, "Transient PID lookup respects 1s retry backoff");
                        for (int s = 0; s < 35; s++)
                        {
                            gstRetry.ObserveAt(1.5 + s, 5050u, gSnap);
                            gstRetry.RecordRawFrame(5050u, 8.33f);
                        }
                        gstRetry.ObserveAt(80.0, 0u, new SystemSnapshot { Fps = -1 });
                        Check(resolveCalls == 2 && gstRetry.LastCompleted != null && gstRetry.LastCompleted.GameName == "CS2",
                            "GameSessionTracker recovers from transient PID lookup failure and records session");

                        // GameSessionTracker: long system sleep gap splits same-PID sessions instead of merging
                        var gstSleep = new GameSessionTracker();
                        for (int s = 0; s < 35; s++)
                        {
                            gstSleep.ObserveSample(100.0 + s, 6060u, "valorant", gSnap);
                            gstSleep.RecordRawFrame(6060u, 5.0f);
                        }
                        // 1-hour sleep gap, then resume into same PID for 10s
                        gstSleep.ObserveSample(3735.0, 6060u, "valorant", gSnap);
                        Check(gstSleep.LastCompleted != null && gstSleep.LastCompleted.GameName == "VALORANT" &&
                            gstSleep.LastCompleted.Duration.TotalSeconds >= 30.0 && gstSleep.LastCompleted.Duration.TotalSeconds < 40.0,
                            "Long system sleep gap finalizes pre-sleep session instead of merging with post-sleep");

                        // Back-to-back 35s CS2 -> 40s Valorant -> exit across 100/101/103/250/501 ms poll intervals
                        double[] b2bIntervals = { 0.100, 0.101, 0.103, 0.250, 0.501 };
                        for (int bi = 0; bi < b2bIntervals.Length; bi++)
                        {
                            double step = b2bIntervals[bi];
                            var gstB2b = new GameSessionTracker();
                            double tB = 10.0;
                            var bSnap = new SystemSnapshot { Fps = 120 };
                            double csEnd = tB + 35.0;
                            while (tB < csEnd)
                            {
                                gstB2b.ObserveSample(tB, 7001u, "cs2", bSnap);
                                gstB2b.RecordRawFrame(7001u, 8.33f);
                                tB += step;
                            }
                            double valEnd = tB + 40.0;
                            while (tB < valEnd)
                            {
                                gstB2b.ObserveSample(tB, 7002u, "valorant", bSnap);
                                gstB2b.RecordRawFrame(7002u, 5.0f);
                                tB += step;
                            }
                            double exitEnd = tB + 40.0;
                            while (tB < exitEnd)
                            {
                                gstB2b.ObserveSample(tB, 0u, null, new SystemSnapshot { Fps = -1 });
                                tB += step;
                            }
                            Check(gstB2b.LastCompleted != null &&
                                gstB2b.LastCompleted.GameName == "VALORANT" &&
                                gstB2b.LastCompleted.Duration.TotalSeconds >= 38.0,
                                "Back-to-back CS2->Valorant records Valorant >=38s at " + (int)(step * 1000) + "ms interval");
                        }

                        // Primary 60 FPS surface + faster 144 FPS helper surface stays locked on primary (~60 FPS)
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = freq * 30;
                        for (int i = 0; i < 20; i++)
                        {
                            tCur += freq / 60;
                            ft.RecordPresentEvent(4242u, tCur, freq, 1, 0x1111UL);
                        }
                        long primBase = tCur;
                        long nextPrimT = primBase + (freq / 60);
                        for (int i = 1; i <= 144; i++)
                        {
                            long helperT = primBase + (i * freq / 144);
                            while (nextPrimT <= helperT)
                            {
                                ft.RecordPresentEvent(4242u, nextPrimT, freq, 1, 0x1111UL);
                                tCur = nextPrimT;
                                nextPrimT += freq / 60;
                            }
                            ft.RecordPresentEvent(4242u, helperT, freq, 1, 0x2222UL);
                        }
                        int fpsLocked60 = ft.ComputeCurrentFps(primBase + freq + (freq / 60), freq);
                        Check(fpsLocked60 >= 55 && fpsLocked60 <= 65,
                            "Primary 60 FPS surface is not hijacked by 144 FPS helper surface (got " + fpsLocked60 + ")");

                        // DXGI_PRESENT_TEST (flag 0x1) events must not produce fake FPS
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = freq * 40;
                        for (int i = 0; i < 60; i++)
                        {
                            tCur += freq / 60;
                            ft.RecordPresentEvent(4242u, tCur, freq, 1, 0x4444UL, FpsTracker.DXGI_PRESENT_TEST);
                        }
                        Check(ft.ComputeCurrentFps(tCur + (freq / 60), freq) == -1,
                            "DXGI_PRESENT_TEST events are excluded and produce no FPS");

                        // Constantly changing surface keys (>8 unique/s) fall back to accepting stream cleanly
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = freq * 50;
                        for (int i = 0; i < 60; i++)
                        {
                            tCur += freq / 60;
                            ft.RecordPresentEvent(4242u, tCur, freq, 1, (ulong)(0x5000 + i));
                        }
                        int fpsChurn = ft.ComputeCurrentFps(tCur + (freq / 60), freq);
                        Check(fpsChurn >= 55 && fpsChurn <= 65,
                            "Constantly changing surface keys fall back to ~60 FPS instead of -1 (got " + fpsChurn + ")");

                        // Precomputed ETW filter status distinguishes OK / Fallback / Failed
                        Check(FpsTracker.BuildFilterStatusText(0u, true, 5u, false, 0u, false) == "DXGI=OK D3D9=Failed DxgKrnl=Fallback",
                            "BuildFilterStatusText distinguishes OK / Failed / Fallback per provider");

                        // 5, 6, and 9 concurrent fixed 60 Hz surfaces in same PID must report ~60 FPS, NOT 300/360/540
                        int[] surfCounts = { 5, 6, 9 };
                        for (int si = 0; si < surfCounts.Length; si++)
                        {
                            int nSurf = surfCounts[si];
                            typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                            long baseTick = freq * (60 + si * 10);
                            long lastTick = baseTick;
                            for (int f = 0; f < 120; f++) // 2 seconds at 60 Hz per surface
                            {
                                for (int k = 0; k < nSurf; k++)
                                {
                                    long ts = baseTick + (f * freq / 60) + (k * freq / (60 * nSurf));
                                    ft.RecordPresentEvent(4242u, ts, freq, 1, (ulong)(0xA000 + k));
                                    lastTick = ts;
                                }
                            }
                            int fpsMulti = ft.ComputeCurrentFps(lastTick + (freq / 60), freq);
                            Check(fpsMulti >= 55 && fpsMulti <= 65,
                                nSurf + " concurrent 60 FPS surfaces report ~60 FPS (got " + fpsMulti + ")");
                        }

                        // Slow 30 FPS helper first (2s) -> 144 FPS game joins alongside (3s): must promote to ~144 FPS
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = freq * 100;
                        for (int i = 0; i < 60; i++) // 2 seconds at 30 FPS
                        {
                            tCur += freq / 30;
                            ft.RecordPresentEvent(4242u, tCur, freq, 1, 0x3001UL);
                        }
                        long promoBase = tCur;
                        long nextHelperT = promoBase + (freq / 30);
                        long lastGameT = promoBase;
                        for (int i = 1; i <= 432; i++) // 3 seconds at 144 FPS
                        {
                            long gameT = promoBase + (i * freq / 144);
                            while (nextHelperT <= gameT)
                            {
                                ft.RecordPresentEvent(4242u, nextHelperT, freq, 1, 0x3001UL);
                                nextHelperT += freq / 30;
                            }
                            ft.RecordPresentEvent(4242u, gameT, freq, 1, 0x1441UL);
                            lastGameT = gameT;
                        }
                        int fpsPromoted = ft.ComputeCurrentFps(lastGameT + (freq / 144), freq);
                        Check(fpsPromoted >= 135 && fpsPromoted <= 155,
                            "Slow 30 FPS helper first promotes to 144 FPS game (got " + fpsPromoted + ")");

                        // Fast 144 FPS game first (2s) -> 30 FPS helper joins alongside (2s): must stay ~144 FPS
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = freq * 120;
                        for (int i = 0; i < 288; i++) // 2 seconds at 144 FPS
                        {
                            tCur += freq / 144;
                            ft.RecordPresentEvent(4242u, tCur, freq, 1, 0x1442UL);
                        }
                        long keepBase = tCur;
                        nextHelperT = keepBase + (freq / 30);
                        for (int i = 1; i <= 288; i++) // 2 seconds at 144 FPS
                        {
                            long gameT = keepBase + (i * freq / 144);
                            while (nextHelperT <= gameT)
                            {
                                ft.RecordPresentEvent(4242u, nextHelperT, freq, 1, 0x3002UL);
                                nextHelperT += freq / 30;
                            }
                            ft.RecordPresentEvent(4242u, gameT, freq, 1, 0x1442UL);
                            lastGameT = gameT;
                        }
                        int fpsKept144 = ft.ComputeCurrentFps(lastGameT + (freq / 144), freq);
                        Check(fpsKept144 >= 135 && fpsKept144 <= 155,
                            "Fast 144 FPS game first stays locked against 30 FPS helper (got " + fpsKept144 + ")");

                        // Finding 1 (Astra 2222822): 10s constant 60 Hz with per-frame changing surface keys keeps 1% Low >= 55
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = freq * 150;
                        long lastChurnT = tCur;
                        for (int i = 0; i < 600; i++)
                        {
                            tCur += freq / 60;
                            ft.RecordPresentEvent(4242u, tCur, freq, 1, (ulong)(0x7000 + i));
                            lastChurnT = tCur;
                        }
                        int fpsChurn10s = ft.ComputeCurrentFps(lastChurnT + (freq / 60), freq);
                        int lowCount10s = (int)typeof(FpsTracker).GetField("_lowCount", bf).GetValue(ft);
                        float[] lowBuf10s = (float[])typeof(FpsTracker).GetField("_lowBuf", bf).GetValue(ft);
                        float[] lowSorted10s = new float[lowCount10s];
                        Array.Copy(lowBuf10s, lowSorted10s, lowCount10s);
                        Array.Sort(lowSorted10s);
                        float p99Ms10s = lowSorted10s[(int)(lowCount10s * 0.99)];
                        int onePctLow10s = (int)Math.Round(1000.0 / p99Ms10s);
                        Check(fpsChurn10s >= 58 && fpsChurn10s <= 62 && onePctLow10s >= 55,
                            "10s per-frame churn fallback stays ~60 FPS with 1% Low >= 55 (fps=" + fpsChurn10s + ", low=" + onePctLow10s + ")");

                        // Finding 2 (Astra 2222822): 40 Hz helper for 6s, then 144 Hz game joins for 2s -> must promote to ~144 FPS
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = freq * 200;
                        for (int i = 0; i < 240; i++) // 6 seconds at 40 FPS
                        {
                            tCur += freq / 40;
                            ft.RecordPresentEvent(4242u, tCur, freq, 1, 0x4001UL);
                        }
                        long delayBase = tCur;
                        long next40T = delayBase + (freq / 40);
                        long last144T = delayBase;
                        for (int i = 1; i <= 288; i++) // 2 seconds at 144 FPS
                        {
                            long gameT = delayBase + (i * freq / 144);
                            while (next40T <= gameT)
                            {
                                ft.RecordPresentEvent(4242u, next40T, freq, 1, 0x4001UL);
                                next40T += freq / 40;
                            }
                            ft.RecordPresentEvent(4242u, gameT, freq, 1, 0x1443UL);
                            last144T = gameT;
                        }
                        int fpsDelayPromo = ft.ComputeCurrentFps(last144T + (freq / 144), freq);
                        Check(fpsDelayPromo >= 135 && fpsDelayPromo <= 155,
                            "Delayed 144 FPS game after 6s of 40 Hz helper promotes to ~144 FPS (got " + fpsDelayPromo + ")");

                        // Finding 3 (Astra 2222822): 17 concurrent fixed 60 Hz surfaces over 2s must report ~60 FPS
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        long base17 = freq * 250;
                        long last17 = base17;
                        for (int f = 0; f < 120; f++)
                        {
                            for (int k = 0; k < 17; k++)
                            {
                                long ts = base17 + (f * freq / 60) + (k * freq / (60 * 17));
                                ft.RecordPresentEvent(4242u, ts, freq, 1, (ulong)(0xB000 + k));
                                last17 = ts;
                            }
                        }
                        int fps17 = ft.ComputeCurrentFps(last17 + (freq / 60), freq);
                        Check(fps17 >= 55 && fps17 <= 65,
                            "17 concurrent 60 FPS surfaces report ~60 FPS (got " + fps17 + ")");
                        // Live cadence around the reported 34 -> 30 -> "--" dropout.
                        // Check every sample after acquisition, not just the final FPS.
                        foreach (int replayHz in new int[] { 10, 15, 20, 23, 24, 25, 30, 34, 60, 144 })
                        {
                            typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                            tCur = freq * 300;
                            for (int f = 0; f < 68; f++) ft.RecordPresentEvent(4242u, tCur += freq / 34, freq, 1, 1);
                            for (int f = 0; f < 30; f++) ft.RecordPresentEvent(4242u, tCur += freq / 30, freq, 1, 1);
                            bool live = true;
                            for (int f = 0; f < replayHz * 7; f++)
                            {
                                tCur += freq / replayHz;
                                float dt = ft.RecordPresentEvent(4242u, tCur, freq, 1, (ulong)(100 + f));
                                if (f >= replayHz && (Math.Abs(ft.ComputeCurrentFps(tCur, freq) - replayHz) > 1 ||
                                    Math.Abs(dt - 1000.0 / replayHz) > 0.1)) live = false;
                            }
                            Check(live, "No blank counter or lost frame samples through key churn at " + replayHz + " Hz");
                        }

                        // A changing stream can settle on two fixed swapchains without a PID change.
                        for (int f = 0; f < 90; f++)
                        {
                            ft.RecordPresentEvent(4242u, tCur += freq / 60, freq, 1, 2);
                            ft.RecordPresentEvent(4242u, tCur += freq / 60, freq, 1, 3);
                        }
                        Check(ft.ComputeCurrentFps(tCur, freq) == 30, "Churn recovery stops summing stable surfaces");
                        for (int f = 0; f < 180; f++)
                        {
                            tCur += freq / 30;
                            ft.RecordPresentEvent(4242u, tCur, freq, 1, (ulong)(10000 + f / 12));
                            if ((f % 12) == 11)
                                Check(ft.ComputeCurrentFps(tCur, freq) == 30, "Rebuilt surface recovered at frame " + f);
                        }

                        foreach (int next in new int[] { 2, 3, 4 })
                        {
                            typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                            for (int f = 0; f < 60; f++) ft.RecordPresentEvent(4242u, tCur += freq / 30, freq, 1, 1);
                            bool live = true;
                            for (int f = 0; f < 180; f++)
                            {
                                tCur += freq / 30;
                                if (f % 30 == 0) ft.RecordPresentEvent(4242u, tCur - 100, freq, 1, 1);
                                ft.RecordPresentEvent(4242u, tCur, freq, next, next == 2 ? 2UL : 0UL);
                                if (f > 30 && ft.ComputeCurrentFps(tCur, freq) != 30) live = false;
                            }
                            Check(live, "Sparse runtime presents do not starve active tier " + next);
                            for (int f = 0; f < 120; f++)
                            {
                                ft.RecordPresentEvent(4242u, tCur += freq / 60, freq, 1, 3);
                                ft.RecordPresentEvent(4242u, tCur + 100, freq, next, 0);
                            }
                            Check(ft.ComputeCurrentFps(tCur, freq) == 60, "Runtime resumes without double counting tier " + next);
                        }
                        Check(ft.RecordPresentEvent(4242u, tCur - freq, freq, 1, 9) == 0 &&
                            ft.ComputeCurrentFps(tCur, freq) == 60, "Late present cannot reset current history");
                        Check(ft.ComputeCurrentFps(tCur + 3 * freq, freq) == -1, "Real stop still clears FPS");
                        Check(ft.LastFpsGap == "no-target-present", "Real stop distinguished from filtered presents");
                        etwSnap.LastFpsGap = ft.LastFpsGap;
                        Check(HardwareReport.Format(etwSnap, new ReportState(), "Windows").Contains("no-target-present"),
                            "Report keeps the last FPS gap after switching windows");
                        var callbackTracker = new FpsTracker(4242u);
                        long realFreq = Stopwatch.Frequency;
                        long endTick = Stopwatch.GetTimestamp();
                        for (int f = 0; f < 120; f++)
                        {
                            long presentTime = endTick - (119 - f) * realFreq / 24;
                            callbackTracker.Present(presentTime - realFreq / 48, 1UL, FpsTracker.DXGI_PRESENT_TEST);
                            callbackTracker.Present(presentTime, (ulong)(100 + f));
                        }
                        Check(callbackTracker.ComputeCurrentFps(endTick, realFreq) == 24,
                            "DXGI callback ignores test presents and follows changing payloads");
                        float[] graph = new float[60];
                        int samples, low;
                        float current;
                        callbackTracker.CopyFrameTimes(graph, out samples, out current, out low, 24);
                        Check(samples == 60 && low == 24 && Math.Abs(current - 41.667f) < 0.1f,
                            "24 FPS graph, 1% low and frame time remain populated");
                        callbackTracker.Dispose();

                        var retryTracker = new FpsTracker(4242u);
                        var retryField = typeof(FpsTracker).GetField("_retryAfter", bf);
                        var exitField = typeof(FpsTracker).GetField("_traceExited", bf);
                        exitField.SetValue(retryTracker, true);
                        retryTracker.RecoverExitedTrace(endTick);
                        Check((long)retryField.GetValue(retryTracker) == 0, "Do not disturb a running trace");
                        typeof(FpsTracker).GetField("_running", bf).SetValue(retryTracker, false);
                        retryTracker.RecoverExitedTrace(endTick);
                        Check((long)retryField.GetValue(retryTracker) == endTick + realFreq, "Exited trace waits before retry");
                        retryField.SetValue(retryTracker, 0L);
                        typeof(FpsTracker).GetField("_restartAttempts", bf).SetValue(retryTracker, 3);
                        retryTracker.RecoverExitedTrace(endTick);
                        Check((long)retryField.GetValue(retryTracker) == 0, "Trace retry budget is bounded");
                        // Finding 8: Stable run >= 60s resets _restartAttempts budget
                        typeof(FpsTracker).GetField("_sessionStartedQpc", bf).SetValue(retryTracker, endTick - realFreq * 61);
                        retryTracker.RecoverExitedTrace(endTick);
                        Check((int)typeof(FpsTracker).GetField("_restartAttempts", bf).GetValue(retryTracker) == 0 &&
                            (long)retryField.GetValue(retryTracker) > 0, "Trace retry budget resets after >=60s stable run");
                        retryTracker.Dispose();

                        // Finding 1: 120 FPS game + 60 FPS helper + 150ms stall must recover to 120 FPS (not lock onto 60 FPS helper)
                        for (int rep = 0; rep < 3; rep++)
                        {
                            typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                            tCur = freq * (400 + rep * 20);
                            long nextHelper = tCur + freq / 60;
                            for (int f = 0; f < 120; f++) // 1s at 120 FPS + 60 FPS helper
                            {
                                tCur += freq / 120;
                                while (nextHelper <= tCur) { ft.RecordPresentEvent(4242u, nextHelper, freq, 1, 0x6001UL); nextHelper += freq / 60; }
                                ft.RecordPresentEvent(4242u, tCur, freq, 1, 0x1201UL);
                            }
                            // 150ms stall on 120 FPS surface while 60 FPS helper continues
                            long stallEnd = tCur + (freq * 15 / 100);
                            while (nextHelper <= stallEnd) { ft.RecordPresentEvent(4242u, nextHelper, freq, 1, 0x6001UL); nextHelper += freq / 60; }
                            tCur = stallEnd;
                            for (int f = 0; f < 120; f++) // 1s back at 120 FPS
                            {
                                tCur += freq / 120;
                                while (nextHelper <= tCur) { ft.RecordPresentEvent(4242u, nextHelper, freq, 1, 0x6001UL); nextHelper += freq / 60; }
                                ft.RecordPresentEvent(4242u, tCur, freq, 1, 0x1201UL);
                            }
                            int fpsAfterStall = ft.ComputeCurrentFps(tCur + (freq / 120), freq);
                            Check(fpsAfterStall >= 115 && fpsAfterStall <= 125,
                                "120 FPS game with 60 FPS helper recovers after 150ms stall (got " + fpsAfterStall + ")");
                        }

                        // Finding 2: 2-5 frame rotating key clusters (every 3 frames) at 30/60/120 FPS + DxgKrnl
                        foreach (int clusterHz in new int[] { 30, 60, 120 })
                        {
                            typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                            tCur = freq * (500 + clusterHz);
                            int nonBlank = 0;
                            for (int f = 0; f < clusterHz * 3; f++)
                            {
                                tCur += freq / clusterHz;
                                ft.RecordPresentEvent(4242u, tCur, freq, 1, (ulong)(0xC000 + (f / 3)));
                                ft.RecordPresentEvent(4242u, tCur + 50, freq, 3, 0UL);
                                if (f >= clusterHz && ft.ComputeCurrentFps(tCur, freq) > 0) nonBlank++;
                            }
                            int clusterFps = ft.ComputeCurrentFps(tCur, freq);
                            Check(nonBlank >= clusterHz * 2 - 2 && Math.Abs(clusterFps - clusterHz) <= 2,
                                "Every-3-frame key rotation at " + clusterHz + " Hz stays live (fps=" + clusterFps + ", live=" + nonBlank + ")");
                        }

                        // Finding 3: 100ms stutter every 12 frames with changing surface keys preserves stutters, 1% Low, and avg FPS
                        typeof(FpsTracker).GetField("_running", bf).SetValue(ft, true);
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        long realNow = Stopwatch.GetTimestamp();
                        long realF = Stopwatch.Frequency;
                        tCur = realNow - realF * 10;
                        int acceptedStutters = 0;
                        for (int f = 0; f < 240; f++)
                        {
                            bool isStutter = (f > 0 && (f % 12) == 0);
                            tCur += isStutter ? (realF / 10) : (realF / 30);
                            float dt = ft.RecordPresentEvent(4242u, tCur, realF, 1, (ulong)(0xD000 + (f / 4)));
                            if (dt >= 90f) acceptedStutters++;
                        }
                        float[] stGraph = new float[60];
                        int stCount, stLow; float stCur;
                        ft.CopyFrameTimes(stGraph, out stCount, out stCur, out stLow, 26);
                        Check(stCount > 0 && acceptedStutters >= 18 && stLow > 0 && stLow <= 12,
                            "Surface transitions preserve 100ms stutters and 1% Low (stutters=" + acceptedStutters + ", low=" + stLow + ")");

                        // Finding 4: No cliff between 500ms and 501ms in ComputeCurrentFps
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = freq * 800;
                        for (int f = 0; f < 60; f++) ft.RecordPresentEvent(4242u, tCur += freq / 60, freq, 1, 1);
                        int fps500 = ft.ComputeCurrentFps(tCur + (freq * 500 / 1000), freq);
                        int fps501 = ft.ComputeCurrentFps(tCur + (freq * 501 / 1000), freq);
                        Check(fps500 == 60 && fps501 == 60,
                            "ComputeCurrentFps has no 500ms->501ms cliff (500ms=" + fps500 + ", 501ms=" + fps501 + ")");

                        // Finding 5: HUD 1% Low matches GameSessionTracker 1-based Ceil(N * 0.99) percentile
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = Stopwatch.GetTimestamp() - realF * 2;
                        for (int f = 0; f < 101; f++)
                        {
                            tCur += (f == 100) ? (realF / 10) : (realF / 100); // 100 intervals: 99 @ 10ms, 1 spike @ 100ms
                            ft.RecordPresentEvent(4242u, tCur, realF, 1, 1);
                        }
                        float[] pGraph = new float[60];
                        int pCount, pLow; float pCur;
                        ft.CopyFrameTimes(pGraph, out pCount, out pCur, out pLow, 92);
                        Check(pLow == 92, "HUD 1% Low uses Ceil(N*0.99) matching GameSessionTracker (got " + pLow + ")");

                        // Finding 6: LastFpsGap populated even when _frameCount < 2
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        ft.LastFpsGap = null;
                        tCur = freq * 850;
                        ft.RecordPresentEvent(4242u, tCur, freq, 1, 1); // only 1 frame
                        ft.ComputeCurrentFps(tCur + freq * 2, freq);
                        Check(ft.LastFpsGap == "no-target-present", "LastFpsGap populated when _frameCount == 1 (got " + ft.LastFpsGap + ")");

                        // Finding 7: Sparse 4 Hz DXGI helper does not starve steady 60 Hz DxgKrnl stream
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = freq * 900;
                        for (int f = 0; f < 120; f++)
                        {
                            tCur += freq / 60;
                            ft.RecordPresentEvent(4242u, tCur, freq, 3, 0UL);
                            if ((f % 15) == 0) ft.RecordPresentEvent(4242u, tCur + 50, freq, 1, 0x9999UL);
                        }
                        int fpsKernel = ft.ComputeCurrentFps(tCur + (freq / 60), freq);
                        Check(fpsKernel >= 58 && fpsKernel <= 62,
                            "Sparse 4 Hz DXGI helper does not starve 60 Hz DxgKrnl stream (got " + fpsKernel + ")");

                        // P1-1: Seamless 30 FPS surface switch (2s old + 1s new) must NOT invent 200ms stutter or 5 FPS 1% Low
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        long p1Now = Stopwatch.GetTimestamp();
                        long p1Freq = Stopwatch.Frequency;
                        tCur = p1Now - p1Freq * 3;
                        float maxSeamlessDt = 0f;
                        for (int f = 0; f < 90; f++)
                        {
                            tCur += p1Freq / 30;
                            ulong k = f < 60 ? 0xE100UL : 0xE200UL;
                            float dt = ft.RecordPresentEvent(4242u, tCur, p1Freq, 1, k);
                            if (dt > maxSeamlessDt) maxSeamlessDt = dt;
                        }
                        int p1Fps = ft.ComputeCurrentFps(tCur + (p1Freq / 30), p1Freq);
                        float[] p1Graph = new float[60];
                        int p1Cnt, p1Low; float p1Cur;
                        ft.CopyFrameTimes(p1Graph, out p1Cnt, out p1Cur, out p1Low, p1Fps);
                        Check(p1Fps == 30 && p1Low == 30 && maxSeamlessDt < 40f,
                            "Seamless 30 FPS surface switch has no fake 200ms stutter (fps=" + p1Fps + ", low=" + p1Low + ", max=" + maxSeamlessDt + ")");

                        // P1-2: 120 FPS game + 60 FPS helper FIRST appearing during 150ms stall must recover to 120 FPS
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = freq * 920;
                        for (int f = 0; f < 120; f++)
                            ft.RecordPresentEvent(4242u, tCur += freq / 120, freq, 1, 0xF120UL);
                        long nextNewHelper = tCur + freq / 120; // helper starts during 150ms stall!
                        long stall150End = tCur + (freq * 15 / 100);
                        while (nextNewHelper <= stall150End)
                        {
                            ft.RecordPresentEvent(4242u, nextNewHelper, freq, 1, 0xF060UL);
                            nextNewHelper += freq / 60;
                        }
                        tCur = stall150End;
                        for (int f = 0; f < 120; f++)
                        {
                            tCur += freq / 120;
                            while (nextNewHelper <= tCur) { ft.RecordPresentEvent(4242u, nextNewHelper, freq, 1, 0xF060UL); nextNewHelper += freq / 60; }
                            ft.RecordPresentEvent(4242u, tCur, freq, 1, 0xF120UL);
                        }
                        int fpsHelperDuringStall = ft.ComputeCurrentFps(tCur + (freq / 120), freq);
                        Check(fpsHelperDuringStall >= 115 && fpsHelperDuringStall <= 125,
                            "120 FPS game recovers when 60 FPS helper first opens during 150ms stall (got " + fpsHelperDuringStall + ")");

                        // P1-3: 4 Hz DXGI arriving 100us BEFORE 60 Hz DxgKrnl must still report ~60 FPS
                        typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                        tCur = freq * 950;
                        for (int f = 0; f < 120; f++)
                        {
                            tCur += freq / 60;
                            if ((f % 15) == 0) ft.RecordPresentEvent(4242u, tCur - (freq / 10000), freq, 1, 0x9998UL);
                            ft.RecordPresentEvent(4242u, tCur, freq, 3, 0UL);
                        }
                        int fpsDxgiBeforeKernel = ft.ComputeCurrentFps(tCur + (freq / 60), freq);
                        Check(fpsDxgiBeforeKernel >= 58 && fpsDxgiBeforeKernel <= 62,
                            "4 Hz DXGI 100us before 60 Hz DxgKrnl yields ~60 FPS (got " + fpsDxgiBeforeKernel + ")");

                        // P1-4: 30 FPS every-5-frame and every-12-frame key rotation + DXGI/tier-3 keeps live HUD & high acceptance
                        foreach (int period in new int[] { 5, 12 })
                        {
                            typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                            tCur = freq * (980 + period);
                            int accepted = 0, blankHud = 0;
                            for (int f = 0; f < 180; f++)
                            {
                                tCur += freq / 30;
                                float dt = ft.RecordPresentEvent(4242u, tCur, freq, 1, (ulong)(0xAA00 + (f / period)));
                                ft.RecordPresentEvent(4242u, tCur + (freq / 10000), freq, 3, 0UL);
                                if (dt > 0f) accepted++;
                                if (f >= 30 && ft.ComputeCurrentFps(tCur, freq) <= 0) blankHud++;
                            }
                            Check(accepted >= 150 && blankHud == 0,
                                "Every-" + period + "-frame rotation keeps live HUD and high acceptance (acc=" + accepted + ", blank=" + blankHud + ")");
                        }

                        // P2-5: 45s every-12-frame rotation records a valid GameSessionTracker summary
                        {
                            typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                            var gst12 = new GameSessionTracker();
                            tCur = freq * 1100;
                            for (int f = 0; f < 1350; f++) // 45s @ 30 FPS
                            {
                                tCur += freq / 30;
                                float dt = ft.RecordPresentEvent(4242u, tCur, freq, 1, (ulong)(0xAB00 + (f / 12)));
                                if (dt >= 0.15f) gst12.RecordRawFrame(4242u, dt);
                                if ((f % 3) == 0)
                                {
                                    int curFps = ft.ComputeCurrentFps(tCur, freq);
                                    gst12.ObserveSample(1100.0 + (f / 30.0), 4242u, "cs2", new SystemSnapshot { Fps = curFps });
                                }
                            }
                            gst12.ObserveSample(1180.0, 0u, null, new SystemSnapshot { Fps = -1 });
                            Check(gst12.LastCompleted != null && gst12.LastCompleted.GameName == "CS2" &&
                                gst12.LastCompleted.Duration.TotalSeconds >= 40.0,
                                "45s every-12-frame rotation records GameSessionTracker summary");
                        }

                        // P1-1 (Astra 76e063b): DxgKrnl 184 (tier 3) -> 171 (tier 4) must stay live at 60 FPS (360/360)
                        {
                            typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                            tCur = freq * 1200;
                            for (int f = 0; f < 120; f++) // 2s @ 60 Hz on tier 3 (184)
                                ft.RecordPresentEvent(4242u, tCur += freq / 60, freq, 3, 0UL);
                            int live360 = 0;
                            for (int f = 0; f < 480; f++) // 8s @ 60 Hz on tier 4 (171)
                            {
                                ft.RecordPresentEvent(4242u, tCur += freq / 60, freq, 4, 0UL);
                                if (f >= 120 && Math.Abs(ft.ComputeCurrentFps(tCur, freq) - 60) <= 2)
                                    live360++;
                            }
                            Check(live360 == 360,
                                "DxgKrnl 184 -> 171 stays live at ~60 FPS for all 360 checks (got " + live360 + "/360)");
                        }

                        // P1-2 (Astra 76e063b): 60 FPS DXGI -> 10 FPS on D3D9 (2), DxgKrnl 184 (3), DxgKrnl 171 (4)
                        foreach (int slowTier in new int[] { 2, 3, 4 })
                        {
                            typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                            tCur = freq * (1250 + slowTier * 20);
                            for (int f = 0; f < 120; f++) // 2s @ 60 Hz DXGI
                                ft.RecordPresentEvent(4242u, tCur += freq / 60, freq, 1, 0x1010UL);
                            for (int f = 0; f < 40; f++) // 4s @ 10 Hz slowTier
                                ft.RecordPresentEvent(4242u, tCur += freq / 10, freq, slowTier, slowTier == 2 ? 0x2020UL : 0UL);
                            int slowFps = ft.ComputeCurrentFps(tCur + (freq / 20), freq);
                            Check(slowFps >= 9 && slowFps <= 11,
                                "60 FPS DXGI -> 10 FPS tier " + slowTier + " reports ~10 FPS (got " + slowFps + ")");
                        }

                        // P1-3 (Astra 76e063b): 120 FPS primary + 60 FPS helper opened during 251/260/275/300ms stall recovers to 120 FPS
                        foreach (int stallMs in new int[] { 251, 260, 275, 300 })
                        {
                            typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                            tCur = freq * (1350 + stallMs);
                            for (int f = 0; f < 120; f++)
                                ft.RecordPresentEvent(4242u, tCur += freq / 120, freq, 1, 0xF120UL);
                            long nextHelperS = tCur + freq / 120;
                            long stallEndS = tCur + (freq * stallMs / 1000);
                            while (nextHelperS <= stallEndS)
                            {
                                ft.RecordPresentEvent(4242u, nextHelperS, freq, 1, 0xF060UL);
                                nextHelperS += freq / 60;
                            }
                            tCur = stallEndS;
                            for (int f = 0; f < 120; f++)
                            {
                                tCur += freq / 120;
                                while (nextHelperS <= tCur) { ft.RecordPresentEvent(4242u, nextHelperS, freq, 1, 0xF060UL); nextHelperS += freq / 60; }
                                ft.RecordPresentEvent(4242u, tCur, freq, 1, 0xF120UL);
                            }
                            int recFps = ft.ComputeCurrentFps(tCur + (freq / 120), freq);
                            Check(recFps >= 115 && recFps <= 125,
                                "120 FPS primary recovers from " + stallMs + "ms stall with helper opened mid-stall (got " + recFps + ")");
                        }

                        // P1-4 (Astra 76e063b): After churn, two fixed surfaces at 20/24/25/28/30/60 Hz never double FPS
                        foreach (int postHz in new int[] { 20, 24, 25, 28, 30, 60 })
                        {
                            typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                            tCur = freq * (1800 + postHz * 10);
                            // Trigger churn
                            for (int f = 0; f < postHz * 2; f++)
                                ft.RecordPresentEvent(4242u, tCur += freq / postHz, freq, 1, (ulong)(0xC100 + f));
                            // Settle onto two fixed surfaces at postHz each for 3 seconds
                            for (int f = 0; f < postHz * 3; f++)
                            {
                                ft.RecordPresentEvent(4242u, tCur += freq / (postHz * 2), freq, 1, 0xD111UL);
                                ft.RecordPresentEvent(4242u, tCur += freq / (postHz * 2), freq, 1, 0xD222UL);
                            }
                            int settledFps = ft.ComputeCurrentFps(tCur + (freq / (postHz * 2)), freq);
                            Check(Math.Abs(settledFps - postHz) <= 2,
                                "Post-churn dual fixed " + postHz + " Hz surfaces report ~" + postHz + " FPS (got " + settledFps + ")");
                        }

                        // P1-5 (Astra 76e063b): 5-frame and 12-frame rotation at 30 FPS has zero fake frametimes and 180/180 steady acceptance
                        foreach (int period in new int[] { 5, 12 })
                        {
                            typeof(FpsTracker).GetMethod("ResetHistory", bf).Invoke(ft, null);
                            tCur = freq * (2600 + period * 10);
                            float maxRotDt = 0f;
                            int steadyAcc = 0, steadyBlank = 0;
                            for (int f = 0; f < 360; f++) // 180 warmup + 180 steady
                            {
                                tCur += freq / 30;
                                float dt = ft.RecordPresentEvent(4242u, tCur, freq, 1, (ulong)(0xBC00 + (f / period)));
                                ft.RecordPresentEvent(4242u, tCur + (freq / 10000), freq, 3, 0UL);
                                if (dt > maxRotDt) maxRotDt = dt;
                                if (f >= 180)
                                {
                                    if (dt > 0f) steadyAcc++;
                                    if (ft.ComputeCurrentFps(tCur, freq) <= 0) steadyBlank++;
                                }
                            }
                            Check(maxRotDt < 40f && steadyAcc == 180 && steadyBlank == 0,
                                "Rotation period " + period + " has no fake frametime and 180/180 steady acceptance (maxDt=" + maxRotDt + ", acc=" + steadyAcc + ", blank=" + steadyBlank + ")");
                        }

                    }

                    // Package 2 (v0.8.7): HWiNFO staleness, Dual NVIDIA PCI Bus ID matching, RTX 50 D3 sleep Hot Spot N/A
                    {
                        long nowU = 1797600000L;
                        Check(NativeSensorEngine.IsHwInfoFresh(nowU - 2, nowU), "Fresh HWiNFO poll_time (2s old) is accepted");
                        Check(!NativeSensorEngine.IsHwInfoFresh(nowU - 60, nowU), "Frozen HWiNFO poll_time (60s old) is rejected");
                        Check(NativeSensorEngine.IsHwInfoFresh(0, nowU), "Synthetic HWiNFO table with poll_time=0 remains supported");

                        int[] buses = { 1, 7 };
                        Check(NvApiFanReader.SelectMatchingGpuIndex(2, 7, i => buses[i]) == 1,
                            "Dual NVIDIA GPU matches exact PCI Bus ID (bus 7 -> index 1)");
                        Check(NvApiFanReader.SelectMatchingGpuIndex(2, 9, i => buses[i]) == -1,
                            "Dual NVIDIA GPU refuses to bind wrong adapter when PCI Bus ID is not found");
                        Check(NvApiFanReader.SelectMatchingGpuIndex(2, -1, i => buses[i]) == -1,
                            "Dual NVIDIA GPU refuses to guess index 0 when expected PCI Bus ID is unknown");
                        Check(NvApiFanReader.SelectMatchingGpuIndex(2, 1, i => 1) == -1,
                            "Dual NVIDIA GPU refuses ambiguous duplicate PCI Bus IDs");
                        Check(NvApiFanReader.SelectMatchingGpuIndex(1, -1, null) == 0,
                            "Single NVIDIA GPU selects index 0 directly");

                        // Same vendor/model/RAM type on two distinct machines must yield distinct fingerprints
                        string fpA = PawnIoRamTemp.ComputeHostFingerprint("HP", "HP OMEN Gaming Laptop 17-db0xxx", "DDR5", "guid-pc-A");
                        string fpB = PawnIoRamTemp.ComputeHostFingerprint("HP", "HP OMEN Gaming Laptop 17-db0xxx", "DDR5", "guid-pc-B");
                        Check(fpA != fpB &&
                            PawnIoRamTemp.ResolveMr11Page0Reset(Ddr5RamWakeMode.Enabled, fpA, "HP", "HP OMEN Gaming Laptop 17-db0xxx", "DDR5", "guid-pc-A") &&
                            !PawnIoRamTemp.ResolveMr11Page0Reset(Ddr5RamWakeMode.Enabled, fpA, "HP", "HP OMEN Gaming Laptop 17-db0xxx", "DDR5", "guid-pc-B"),
                            "Per-machine salt blocks DDR5 opt-in transfer even between two identical laptop models");
                        Check(PawnIoRamTemp.ComputeHostFingerprint("HP", "HP OMEN", "DDR5", "") == "" &&
                            !PawnIoRamTemp.ResolveMr11Page0Reset(Ddr5RamWakeMode.Enabled, fpA, "HP", "HP OMEN", "DDR5", ""),
                            "Missing local machine salt fails closed to read-only on unverified DDR5 host");

                        var rtx50Sleep = new SystemSnapshot
                        {
                            Cpu = new SensorMetric("cpu", "CPU", "Intel Core i5-13450HX") { Available = true, CurrentC = 45f },
                            Gpu = new SensorMetric("gpu", "GPU", "GeForce RTX 5050 Laptop GPU") { Available = false, UnavailableReason = "Uyku modunda" },
                            IsAdmin = true
                        };
                        UiText.English = true;
                        string r50Rep = HardwareReport.Format(rtx50Sleep, new ReportState { Sources = ReportGpu.NVML, PowerState = 4 }, "11 (build 26300)");
                        Check(r50Rep.Contains("GPU Hot Spot           N/A") && r50Rep.Contains("Sleeping 3"),
                            "RTX 50 in D3 sleep reports unsupported Hot Spot as N/A instead of counting as Sleeping");
                        UiText.English = false;
                    }

                    // 200% HUD scale persistence, profile roundtrip, and >200% rejection/clamping
                    string tmpScaleIni = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vitals_scale_" + Guid.NewGuid().ToString("N") + ".ini");
                    try
                    {
                        var scSet = new AppSettings { HudScalePercent = 200 };
                        Check(scSet.SaveTo(tmpScaleIni), "200% HudScalePercent saves cleanly");
                        var scLoaded = AppSettings.LoadFrom(tmpScaleIni, false, false);
                        Check(scLoaded.HudScalePercent == 200, "200% HudScalePercent loads back cleanly");

                        var scProf = HudProfile.CaptureFrom("Large", scSet);
                        var scTarget = new AppSettings();
                        scProf.ApplyTo(scTarget);
                        Check(scTarget.HudScalePercent == 200, "200% HudScalePercent applies cleanly from HudProfile");

                        scProf.HudScalePercent = 250;
                        scProf.ApplyTo(scTarget);
                        Check(scTarget.HudScalePercent == 200, "HudProfile clamps HudScalePercent above 200 to 200");

                        System.IO.File.WriteAllText(tmpScaleIni, "Version=6\r\nHudScalePercent=205\r\n");
                        var scBad = AppSettings.LoadFrom(tmpScaleIni, false, false);
                        Check(scBad.HudScalePercent == 100, "HudScalePercent above 200 is rejected on INI load");
                    }
                    finally
                    {
                        try { if (System.IO.File.Exists(tmpScaleIni)) System.IO.File.Delete(tmpScaleIni); } catch { }
                    }
                }
            }
            finally
            {
                try { System.IO.File.Delete(tmpProfPath); System.IO.File.Delete(tmpProfPath + ".bak"); } catch { }
            }
        }
        DiagnosticsLogRotationChecks();
        HardwareReplay.Run(Check);
        Console.WriteLine("{0} checks passed", passed);
    }

    static void DiagnosticsLogRotationChecks()
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "VitalsDiagLog-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            string path = System.IO.Path.Combine(dir, "diagnostics.log");
            string rotated = AppSettings.RotatedLogPath(path);
            Check(System.IO.Path.GetFileName(rotated) == "diagnostics.1.log", "rotated log is diagnostics.1.log next to the log");
            Check(AppSettings.DiagnosticsLogLimit == 65536, "diagnostics log limit stays 64 KB per file");

            // 10-byte lines, 100-byte limit: exactly 10 lines fit; the 11th rotates.
            const long limit = 100;
            for (int i = 0; i < 10; i++) AppSettings.AppendBoundedLog(path, "L" + i.ToString("D2") + " GPU.\r\n", limit);
            Check(new System.IO.FileInfo(path).Length == limit && !System.IO.File.Exists(rotated),
                "log filled exactly to the limit does not rotate");
            AppSettings.AppendBoundedLog(path, "L10 GPU.\r\n", limit);
            string[] old = System.IO.File.ReadAllLines(rotated);
            string[] cur = System.IO.File.ReadAllLines(path);
            Check(old.Length == 10 && old[0] == "L00 GPU." && old[9] == "L09 GPU.",
                "rotation at the limit keeps every earlier line in diagnostics.1.log");
            Check(cur.Length == 1 && cur[0] == "L10 GPU.", "line past the limit starts a fresh log");

            // Long run of unthrottled settle lines: newest lines survive, both files bounded.
            for (int i = 11; i < 57; i++) AppSettings.AppendBoundedLog(path, "L" + i.ToString("D2") + " Sett\r\n", limit);
            old = System.IO.File.ReadAllLines(rotated);
            cur = System.IO.File.ReadAllLines(path);
            Check(new System.IO.FileInfo(path).Length <= limit && new System.IO.FileInfo(rotated).Length <= limit,
                "log and rotated log each stay within the limit");
            Check(System.IO.Directory.GetFiles(dir).Length == 2, "only one rotated copy is kept");
            Check(cur[cur.Length - 1] == "L56 Sett", "newest line is the last line of the log");
            Check(old.Length == 10 && old[0] == "L40 Sett" && old[9] == "L49 Sett" && cur[0] == "L50 Sett",
                "rotated log holds the ten lines directly before the current log");

            // A line larger than one file is dropped instead of breaking the bound.
            long before = new System.IO.FileInfo(path).Length;
            AppSettings.AppendBoundedLog(path, new string('x', 200) + "\r\n", limit);
            Check(new System.IO.FileInfo(path).Length == before && System.IO.File.ReadAllLines(rotated)[0] == "L40 Sett",
                "oversized line leaves both files untouched");

            // Rotated copy locked by another program: the full log is truncated, logging goes on.
            for (int i = 57; i < 60; i++) AppSettings.AppendBoundedLog(path, "L" + i.ToString("D2") + " Sett\r\n", limit);
            Check(new System.IO.FileInfo(path).Length == limit, "log is full before the locked rotation");
            using (new System.IO.FileStream(rotated, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.None))
                AppSettings.AppendBoundedLog(path, "L60 Lock\r\n", limit);
            cur = System.IO.File.ReadAllLines(path);
            Check(cur.Length == 1 && cur[0] == "L60 Lock" && System.IO.File.ReadAllLines(rotated)[0] == "L40 Sett",
                "locked rotated log: log is truncated with the new line, rotated copy untouched");
            AppSettings.AppendBoundedLog(path, "L61 Free\r\n", limit);
            cur = System.IO.File.ReadAllLines(path);
            Check(cur.Length == 2 && cur[1] == "L61 Free", "logging continues after a failed rotation");

            // Active log held open by a reader without delete sharing (Neon, Windows ExtraQa): the move fails,
            // and the previous archive must survive the failed rotation.
            for (int i = 62; i < 70; i++) AppSettings.AppendBoundedLog(path, "L" + i.ToString("D2") + " Sett\r\n", limit);
            Check(new System.IO.FileInfo(path).Length == limit, "log is full before the reader-locked rotation");
            using (new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite))
                AppSettings.AppendBoundedLog(path, "L70 Read\r\n", limit);
            Check(System.IO.File.Exists(rotated) && System.IO.File.ReadAllLines(rotated)[0] == "L40 Sett",
                "a failed rotation keeps the previous diagnostics.1.log");
            cur = System.IO.File.ReadAllLines(path);
            Check(cur[cur.Length - 1] == "L70 Read" && new System.IO.FileInfo(path).Length <= limit,
                "the new line is still written within the limit");
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, true); } catch { }
        }
    }
}
