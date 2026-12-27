# Contributing to Vitals PC

Reports and pull requests in English or Turkish are welcome. For a possible vulnerability, follow [SECURITY.md](SECURITY.md) before posting anything publicly.

## Share a hardware report

1. Check the [verified hardware table](README.md#verified-real-world-hardware) and [existing issues](https://github.com/ibrahim4505/Vitals/issues) for your device.
2. Run the latest beta and generate a hardware report. Review it locally. Remove personal details, serial numbers, paths, account names and network identifiers from any attachments.
3. Open a [hardware report or bug report](https://github.com/ibrahim4505/Vitals/issues/new/choose). Include the Vitals version, Windows build, hardware model, driver versions, whether PawnIO was installed and whether Vitals ran elevated.
4. Describe the workload and expected reading. For example, distinguish a stopped fan reporting 0 RPM from an unavailable sensor. If comparing readings, use the same sensor, units and sampling interval.

## Develop a change

Fork the repository, branch from main and keep each pull request focused. From the repository root on Windows 10 or 11 x64 with .NET Framework 4.x, run the same checks as [CI](.github/workflows/ci.yml).

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\run.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\Independent\Run-Audit.ps1 -Repo .
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

- Add a [hardware replay](tests/Hardware/README.md) for sensor fixes where possible. Keep fixtures anonymous and deterministic.
- Preserve read-only sensor access and avoid waking sleeping GPUs. Keep English and Turkish UI strings in sync.
- For new dependencies, include their origin, revision and license. Update [third-party notices](THIRD_PARTY_NOTICES.md) when changing embedded resources.
- In the pull request, describe the problem, the fix and the checks you ran. Separate physical measurements from simulated results. Mention untested hardware and include cropped screenshots for UI changes.

Submit only work you have the right to contribute under the [MIT License](LICENSE). Identify any separately licensed material explicitly.
