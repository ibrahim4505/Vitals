# Vitals PC — Frequently Asked Questions (FAQ / SSS)

## English

### 1. Why does Windows SmartScreen warn when running `Vitals.exe`?
Vitals PC is an independent, non-commercial project distributed without a paid EV Code Signing certificate. Every official release is compiled transparently by GitHub Actions directly from this repository and ships with `SHA256SUMS.txt` so you can verify the exact binary hash.

### 2. Why doesn't the in-game HUD appear in Exclusive Fullscreen?
To avoid hooking game processes and reduce anti-cheat conflicts, Vitals **never injects DLLs** into games. Run competitive games in **Borderless Windowed** mode so the native overlay renders cleanly on top.

### 3. Why does RAM temperature say `UNAVAILABLE` on my DDR4 / LPDDR5X laptop?
Most DDR4 laptop SO-DIMMs and soldered LPDDR5X modules do not include a physical thermal sensor (TSOD). When no readable sensor is found on SMBus, Vitals reports `UNAVAILABLE` honestly instead of inventing a value.

### 4. Why does PCH temperature say `N/A (AMD platform)` on Ryzen PCs?
AMD Ryzen processors use a System-on-Chip (SoC) design rather than Intel's separate PCH thermal sensor, so Intel PCH reading does not apply.

### 5. Why does my laptop's NVIDIA GPU say `Sleeping` (`Uyku`)?
On NVIDIA Optimus hybrid laptops, Windows powers down the discrete GPU (`D3` sleep state) when idle to save battery and heat. Vitals detects `D3` passively and **never wakes a sleeping GPU**. Readings resume automatically as soon as a 3D app or game wakes the GPU.

### 6. Do I need Administrator rights or PawnIO?
- **Without Admin / PawnIO:** Vitals still reads GPU (NVML/ADL2/IGCL), NVMe SSD temps & endurance, CPU load/clock, RAM usage, and OEM fans where Windows allows.
- **With Admin + WHQL-signed [PawnIO](https://pawnio.eu/):** Unlocks real Intel/AMD CPU RAPL wattage, DDR4/DDR5 SMBus temperatures, Intel PCH temperature, ETW in-game FPS, and desktop Super I/O / EC fans.
- If PawnIO is installed but inactive (`open-error-2`), repair it via [pawnio.eu](https://pawnio.eu/) and reboot.

### 7. Desktop motherboard CPU fan mapping note
Desktop Super I/O support (`Nuvoton`, `ITE`, `Fintek`) locks onto the primary fan header and never silently switches to another spinning case fan during 0 RPM fan-stop mode. Because motherboard vendors wire headers differently, please share a Hardware Report if your desktop board maps CPU fan to a different channel.

---

## Türkçe (SSS)

- **Windows SmartScreen uyarısı:** Vitals ücretli dijital sertifika olmadan yayınlanan bağımsız bir projedir. Tüm resmî sürümler doğrudan GitHub Actions tarafından bu kaynak koddan derlenir ve `SHA256SUMS.txt` ile doğrulanabilir.
- **Oyun içi HUD görünmüyor:** Anti-cheat güvenliği için DLL enjeksiyonu yapılmaz. Rekabetçi oyunları **Çerçevesiz Pencereli (Borderless Windowed)** modda çalıştırın.
- **RAM sıcaklığı `UNAVAILABLE`:** Çoğu DDR4 laptop modülünde ve lehimli LPDDR5X bellekte fiziksel sıcaklık sensörü yoktur; Vitals sahte değer üretmez.
- **AMD işlemcide PCH `N/A`:** Ryzen SoC mimarisinde ayrı Intel PCH sensörü bulunmadığından normaldir.
- **Ekran kartı `Uyku` yazıyor:** Optimus laptoplarda harici GPU boştayken `D3` uykusundadır; Vitals pil ve ısı için kartı uyandırmaz, oyun açılınca otomatik ölçmeye başlar.
- **Sorun / Yeni Donanım Bildirimi:** Uygulamada **Hakkında → Donanım Raporu → Raporu Kopyala** deyip [GitHub Issues](https://github.com/ibrahim4505/Vitals/issues/new/choose) üzerinden paylaşabilirsiniz.
