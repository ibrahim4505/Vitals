# Vitals PC roadmap

These priorities are open for discussion. The [hardware table](README.md#verified-real-world-hardware) tracks physical measurements separately from simulated coverage.

## Next checks

| Priority | What to verify | Evidence to publish |
| --- | --- | --- |
| Embedded modules | Match the eight PawnIO binaries to upstream builds | Exact revisions, corresponding sources and redistribution materials in the [component inventory](THIRD_PARTY_NOTICES.md) |
| GPU sensors | Compare temperature, load and power against NVIDIA tooling under sustained load | Paired values with timestamps, driver version, units and observed differences |
| Frame timing | Compare FPS and 1% lows with PresentMon over the same capture interval | Capture settings, treatment of warm-up frames and a summary of discrepancies |
| Laptop fans | Check the MSI Cyborg 15 A13VE at idle and under load | A sanitized hardware report distinguishing unavailable readings from stopped fans |

## Broaden device coverage

- Collect physical reports for Intel Arc, Intel Core Ultra and additional desktop Super I/O controllers.
- Check SATA endurance reporting against vendor tools. Record the drive model and firmware without serial numbers.
- Turn reproducible discrepancies into [regression cases](tests/Hardware/README.md) before changing sensor logic.

## Release checks

Run [CI](.github/workflows/ci.yml), review the executable size, check English and Turkish labels, and document verified changes and known limitations in release notes.

Have a device on this list? [Share a hardware report](CONTRIBUTING.md#share-a-hardware-report) or [suggest a priority](https://github.com/ibrahim4505/Vitals/issues).
