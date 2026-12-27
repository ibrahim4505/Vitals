# Vitals PC

**Ultra-lightweight (~681 KB) Windows 10/11 hardware monitor and real-time gaming HUD overlay.**  
No Electron, no bloated background services, no telemetry, no silent uploads — just a single native x64 executable (~15–25 MB Private Working Set in Task Manager; ~45–55 MB total Working Set including shared Windows/.NET libraries) with 1–3 ms sensor polling.  
*(Measured on Windows 10/11 x64 idle dashboard at the default 250 ms polling interval.)*

> **[Download Latest Beta Release](https://github.com/ibrahim4505/Vitals/releases/latest)** · **[FAQ & Troubleshooting](docs/FAQ.md)** · **[Report Hardware / Issue](https://github.com/ibrahim4505/Vitals/issues/new/choose)**  
> Single `Vitals.exe` · SHA-256 verified 1-click GitHub Releases updater · English & Turkish UI  
> **What's new in v0.9.1 Beta:** [Release notes (English / Türkçe)](docs/release-notes/v0.9.1.md)

---

## Screenshots

### Dashboard
![Vitals PC Dashboard](docs/screenshots/dashboard.png)

### In-Game ETW FPS & Hardware HUD
| Valorant (Top Strip Overlay) | Counter-Strike 2 (Top Strip Overlay) |
| :---: | :---: |
| ![Vitals PC Overlay in Valorant](docs/screenshots/overlay-valorant.jpg) | ![Vitals PC Overlay in CS2](docs/screenshots/overlay-cs2.jpg) |

> *Note: Because Vitals uses a zero-injection native overlay for anti-cheat safety, competitive games should be run in **Borderless Windowed** mode for the HUD to appear on top.*

---

## Key Features

- **Real-time Hardware Monitoring:** CPU temperature, load, clock, and real package power (RAPL via WHQL-signed [PawnIO](https://pawnio.eu/)); GPU temperature, load, clock, VRAM, power, and fan speed (RPM + measured `%`).
- **Optimus / Hybrid GPU Sleep Safe:** Detects `D3` sleep state on NVIDIA Optimus laptops and never wakes a sleeping dGPU.
- **DDR4 / DDR5 Memory & Chipset Thermals:** Reads JEDEC DDR5 `SPD5118` and DDR4 `JC-42.4` DIMM temperatures over SMBus (with mutex synchronization) and Intel PCH temperatures.
- **NVMe & SATA SSD Health:** Temperature, capacity, estimated remaining endurance (`%`), and NVMe SMART critical warnings.
- **Multi-Vendor Laptop & Desktop Fans:** ASUS ATKACPI, Lenovo Legion/LOQ WMI (V1/V2/V3), MSI EC, Clevo, Dell SMM, Super I/O, NVAPI/NVML, ADL2, and IGCL.
- **In-Game Overlay & ETW FPS:** Native DXGI/ETW FPS, 1% Low, and frametime graph — no DLL injection, anti-cheat friendly.
- **Offline Hardware Report & Diagnostics:** One-click anonymized hardware report with plain-language diagnostics, clipboard copy, UTF-8 TXT export, and opt-in GitHub Issue reporting.

---

## Verified Real-World Hardware

| Device | CPU | GPU | RAM Temp | PCH | Fans | SSD |
| :--- | :--- | :--- | :---: | :---: | :---: | :---: |
| **ASUS TUF Gaming F15 (FX506HM)** | Intel i5-11400H | RTX 3060 Laptop (Optimus D3) | N/A (DDR4 no TSOD) | ✅ PawnIO | ✅ ASUS ACPI | ✅ 2× NVMe + Health |
| **ASUS TUF Gaming A15 (FA507NU)** | AMD Ryzen 7 7735HS | RTX 4050 Laptop | ✅ DDR5 (1/1) | N/A (AMD SoC) | ✅ ASUS ACPI | ✅ NVMe |
| **ASUS TUF Gaming A15 (FA506NC)** | AMD Ryzen 5 7535HS | RTX 3050 Laptop (Optimus D3) | ✅ DDR5 (2/2, MR11) | N/A (AMD SoC) | ✅ ASUS ACPI | ✅ 2× NVMe + Health |
| **ASUS TUF Gaming A16 (FA617NSR)** | AMD Ryzen 7 7435HS | AMD Radeon RX 7600S (ADL2) | ✅ DDR5 (1/1) | N/A (AMD SoC) | ✅ ASUS ACPI | ✅ NVMe |
| **Game Garaj Slayer X5T-5050** | Intel i5-13500HX | RTX 5050 Laptop | ✅ DDR5 (2/2) | ✅ PawnIO | ✅ EC | ✅ 2× NVMe |
| **Lenovo LOQ 15IAX9 (83GS)** | Intel i5-12600HX | RTX 4050 Laptop | ✅ DDR5 (2/2) | ➖ BIOS/433 | ✅ Lenovo WMI V3 | ✅ 2× NVMe |
| **MSI Katana GF76 12UC** | Intel i7-12700H | RTX 3050 Laptop | N/A (DDR4 no TSOD) | ✅ PawnIO | ✅ MSI EC | ✅ NVMe |
| **MSI Cyborg 15 A13VE** | Intel i5-13420H | RTX 4050 Laptop | ✅ DDR5 (2/2) | ✅ PawnIO | ⏳ Testing | ✅ NVMe |
| **Gigabyte B850M FORCE (AM5 desktop)** | AMD Ryzen 7 9700X (Zen 5) | GeForce RTX 5070 | ✅ DDR5-6000 (2/2) | N/A (AMD SoC) | ✅ CPU Super I/O, GPU NVAPI | ✅ NVMe + Health |

The first desktop report returned **10/10 readings**. Super I/O reported motherboard temperature and a CPU fan speed of 793 RPM. NVAPI reported the GPU fan at 0 RPM (0%).

### Hardware Support Status (Transparency)
- **Physically Verified:** 9 systems (8 laptops and 1 desktop) listed above (Intel 11–13th Gen, AMD Ryzen 7000 and 9000, NVIDIA RTX 30/40/50, AMD Radeon RX 7600S, DDR5 SMBus, ASUS/Lenovo/MSI fans, Intel/Lexar/WD NVMe).
- **Implemented & Regression-Tested — Awaiting Real-World Reports:** Additional desktop motherboards (Nuvoton/ITE/Fintek Super I/O), Intel Arc GPUs (IGCL), Intel Core Ultra, HP/Acer/Dell/Clevo laptops, and SATA SSD endurance (Samsung 850/860/870, Kingston A400/KC600/UV500, Crucial MX500, Intel SATA). Have one of these? Share a [Hardware Report](https://github.com/ibrahim4505/Vitals/issues/new/choose)!

---

## Verified Sensor Accuracy (Cross-Checked vs. HWiNFO64)

Simultaneous 2-second aligned readings on **ASUS TUF Gaming F15 (FX506HM, Intel Core i5-11400H)** comparing Vitals PC (PawnIO RAPL + NVMe SMART) directly against **HWiNFO64** under idle and steady 4-thread CPU load:

| Metric | Vitals PC | HWiNFO64 | Delta |
| :--- | :---: | :---: | :---: |
| **CPU Package Temp (Idle)** | `34–38 °C` | `33–38 °C` | `0–1 °C` |
| **CPU Package Temp (4-Thread Load)** | `45–46 °C` | `45 °C` | `0–1 °C` |
| **CPU Package Power (Idle)** | `6.50 W` | `5.92 W` | `0.58 W` |
| **CPU Package Power (Steady Load)** | `22.13–22.25 W` | `22.11–22.62 W` | **`0.14–0.49 W` (0.6–2.1%)** |
| **Intel PCH Temperature** | `66–67 °C` | `66–67 °C` | `0–1 °C` |
| **Intel NVMe SSD (C:) Temp & Endurance** | `26 °C · 93%` | `26 °C · 93%` | `0 °C · 0%` |
| **Lexar NVMe SSD (D:) Temp & Endurance** | `39 °C · 97%` | `39 °C · 97%` | `0 °C · 0%` |
| **Optimus dGPU Sleep State** | `D3 (Sleeping)` | `D3 (Sleeping)` | Never woken |

> *Note: Both tools read hardware MSR/SMART counters; results are verified on the listed hardware above. Active GPU load (`nvidia-smi`) and in-game FPS / 1% Low (`PresentMon`) cross-checks are planned next.*

---

## Requirements & Optional Driver

- **OS:** Windows 10 / Windows 11 (64-bit, .NET Framework 4.x built into Windows)
- **Administrator Rights (Optional):** Required for ETW FPS tracking and PawnIO direct sensor access.
- **[PawnIO](https://pawnio.eu/) (Optional, WHQL-signed):** Enables real Intel/AMD CPU RAPL wattage, DDR4/DDR5 SMBus temperatures, Intel PCH temperature, and EC/Super I/O fans.

---

## Build & Test from Source

```powershell
# Run all 1,300+ unit & virtual hardware regression checks
powershell -ExecutionPolicy Bypass -File .\tests\run.ps1

# Compile standalone Vitals.exe (uses built-in Windows .NET csc.exe)
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

---

## Contributing

Have hardware we haven't tested yet? Start with the [hardware report guide](CONTRIBUTING.md#share-a-hardware-report). We also welcome regression tests, translations and fixes.

[Contributor guide](CONTRIBUTING.md) · [Roadmap](ROADMAP.md) · [Report a security issue](SECURITY.md)

## Privacy & License

- **Privacy:** Vitals never collects analytics, never uploads logs, and never reads personal files. Hardware reports explicitly exclude usernames, machine names, serial numbers, IP/MAC addresses, and file paths.
- **License:** The original Vitals PC code and documentation are available under the [MIT License](LICENSE). The embedded PawnIO modules retain their own license. See [third-party notices](THIRD_PARTY_NOTICES.md) before distributing a build.
