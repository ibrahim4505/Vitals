---
description: "Run the independent 38-group Vitals regression audit and report evidence"
---
Review the checked-out Vitals revision without editing the sources or publishing a release. Work from the repository root. Record git rev-parse HEAD and the OS. Use the actual command output, never a previous release's results.

On Windows x64 run each command in a separate process and check both exit codes:
```powershell
powershell.exe -NoProfile -File .\tests\run.ps1
powershell.exe -NoProfile -File .\tests\Independent\Run-Audit.ps1 -Repo .
```

On Linux with Mono (mcs, WinForms, libgdiplus), Python 3, Xvfb and xauth, run the independent suite:
```bash
xvfb-run -a bash tests/Independent/run-mono.sh .
```

Always use the wrappers. They compile a temporary copy of NativeSensors.cs using isolated shared-memory names. Never run Audit.cs standalone. Do not access real sensors or change device settings. No elevation needed.

Report the standard suite separately from the independent suite. Require zero exit status, 38 PASS groups and groups=38 review=0 for the latter. Flag missing groups, REVIEW and HARNESS-ERROR separately. For failures show the exact scenario, expected vs observed, source location and a minimal fix proposal. Never weaken the checks to get a pass. Report unavailable tools or unrun tests explicitly. Synthetic HUD dimensions do not verify visual alignment. Device behavior and the Windows updater swap need separate live tests. Respond in Turkish.
