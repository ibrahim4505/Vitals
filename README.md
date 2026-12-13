# Vitals PC

**Ultra-lightweight (~660 KB) Windows 10/11 hardware monitor and real-time gaming HUD overlay.**  
No Electron, no bloated background services, no telemetry, no silent uploads — just a single native x64 executable (~15–25 MB Private Working Set in Task Manager; ~45–55 MB total Working Set including shared Windows/.NET libraries) with 1–3 ms sensor polling.  
*(Measured on Windows 10/11 x64 idle dashboard at the default 250 ms polling interval.)*

> **[Download Latest Beta Release](https://github.com/ibrahim4505/Vitals/releases/latest)**  
> Single `Vitals.exe` · SHA-256 verified 1-click GitHub Releases updater · English & Turkish UI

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
| **ASUS TUF Gaming A16 (FA617NSR)** | AMD Ryzen 7 7435HS | AMD Radeon RX 7600S (ADL2) | ✅ DDR5 (1/1) | N/A (AMD SoC) | ✅ ASUS ACPI | ✅ NVMe |
| **Game Garaj Slayer X5T-5050** | Intel i5-13500HX | RTX 5050 Laptop | ✅ DDR5 (2/2) | ✅ PawnIO | ✅ EC | ✅ 2× NVMe |
| **Lenovo LOQ 15IAX9 (83GS)** | Intel i5-12600HX | RTX 4050 Laptop | ✅ DDR5 (2/2) | ➖ BIOS/433 | ✅ Lenovo WMI V3 | ✅ 2× NVMe |
| **MSI Katana GF76 12UC** | Intel i7-12700H | RTX 3050 Laptop | N/A (DDR4 no TSOD) | ✅ PawnIO | ✅ MSI EC | ✅ NVMe |
| **MSI Cyborg 15 A13VE** | Intel i5-13420H | RTX 4050 Laptop | ✅ DDR5 (2/2) | ✅ PawnIO | ⏳ Testing | ✅ NVMe |

---

## Requirements & Optional Driver

- **OS:** Windows 10 / Windows 11 (64-bit, .NET Framework 4.x built into Windows)
- **Administrator Rights (Optional):** Required for ETW FPS tracking and PawnIO direct sensor access.
- **[PawnIO](https://pawnio.eu/) (Optional, WHQL-signed):** Enables real Intel/AMD CPU RAPL wattage, DDR4/DDR5 SMBus temperatures, Intel PCH temperature, and EC/Super I/O fans.

---

## Build & Test from Source

```powershell
# Run all 600+ unit & virtual hardware regression checks
powershell -ExecutionPolicy Bypass -File .\tests\run.ps1

# Compile standalone Vitals.exe (uses built-in Windows .NET csc.exe)
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

---

## Privacy & License

- **Privacy:** Vitals never collects analytics, never uploads logs, and never reads personal files. Hardware reports explicitly exclude usernames, machine names, serial numbers, IP/MAC addresses, and file paths.
- **License:** Source-Available, All Rights Reserved — see [LICENSE](LICENSE).
