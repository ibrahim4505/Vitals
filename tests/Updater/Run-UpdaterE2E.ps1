# Updater end-to-end test with real processes. Windows PowerShell 5.1, no elevation.
# Runs its independent groups side by side (about 2 minutes); -Only <group> runs one of them.
# Everything happens in a new folder under %TEMP%: no installed Vitals, settings, registry or network.
# -LegacyRef: commit whose cmd script is used for the first step from v0.9.0 (needs git); empty skips it.
param([string]$LegacyRef = '163631c98f826ae860d86b0eb1dd71b363e0e92e', [string]$Only = '', [string]$BuildDir = '')
$ErrorActionPreference = 'Stop'
$cutSteps = 'staged', 'backup', 'journal', 'parent-exited', 'replace-verified', 'swapped', 'launched'
$undoSteps = 'restore-copied', 'restored', 'rollback-journal'
$tamperSteps = 'parent-exited', 'swapped', 'launched'
$groups = @('slow', 'close', 'lock', 'long', 'legacy') + ($cutSteps | ForEach-Object { "cut-$_" }) + ($undoSteps | ForEach-Object { "undo-$_" }) + @('success', 'crash', 'denied', 'foreign', 'manual', 'encoded', 'killed', 'blocked', 'reopened') + ($tamperSteps | ForEach-Object { "tampered-$_" })
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$refs = '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.Management.dll', '/r:System.IO.Compression.dll'
$root = Join-Path ([IO.Path]::GetTempPath()) ('VitalsUpdaterE2E-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $root
$script:failed = 0; $script:passed = 0; $script:case = 0; $script:ended = 0; $script:left = 0
$tr = -join [char[]](0x011F, 0x00FC, 0x015F, 0x0130)

function Test([bool]$ok, [string]$name) {
    if ($ok) { $script:passed++; Write-Output "PASS $name" } else { $script:failed++; Write-Output "FAIL $name" }
}
function Sha([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
function New-Install([string]$name = "Yeni %TEMP% (a&b)! ^ '$tr'") {
    $script:case++
    $dir = Join-Path $root ("{0} {1}" -f $script:case, $name)
    $null = New-Item -ItemType Directory -Path $dir
    $script:exe = Join-Path $dir 'Vitals.exe'; $script:dir = $dir
    Copy-Item -LiteralPath $builds.A -Destination $script:exe
    Get-ChildItem env:E2E_* | Remove-Item
    $env:E2E_ID = [Guid]::NewGuid().ToString('N'); $env:E2E_NEW = $builds.B; $env:E2E_BAD_VERSION = 'B'
    $script:log = Join-Path $root ("{0}.log" -f $script:case); $env:E2E_LOG = $script:log
    Add-Owned $script:exe
}
# KI-26: the path of the installed EXE gets exactly this length.
function New-LongInstall([int]$length, [string]$file) {
    New-Install; Remove-Item -LiteralPath $script:exe
    $script:dir = Join-Path $script:dir "$tr "
    $script:dir += 'u' * ($length - $file.Length - 1 - $script:dir.Length)
    $null = New-Item -ItemType Directory -Path $script:dir
    $script:exe = Join-Path $script:dir $file
    if ($script:exe.Length -ne $length) { throw "Path length $($script:exe.Length)" }
    Copy-Item -LiteralPath $builds.A -Destination $script:exe
    Add-Owned $script:exe
}
function Start-App([string]$arguments = '') {
    $psi = New-Object Diagnostics.ProcessStartInfo $script:exe, $arguments
    $psi.UseShellExecute = $false
    Start-Own $psi
}
function Start-Own($psi) { $p = [Diagnostics.Process]::Start($psi); if ($p) { Keep $p }; $p }
# The app may be writing: share the file.
function Log-Text {
    if (-not (Test-Path -LiteralPath $script:log)) { return '' }
    for ($i = 0; ; $i++) {
        try {
            $r = New-Object IO.StreamReader ([IO.File]::Open($script:log, 'Open', 'Read', 'ReadWrite'))
            try { return $r.ReadToEnd() } finally { $r.Dispose() }
        } catch { if ($i -ge 50) { throw }; Start-Sleep -Milliseconds 20 }
    }
}
function Wait-Log([string]$pattern, [int]$seconds = 60) {
    $c = [Diagnostics.Stopwatch]::StartNew()
    while ($c.Elapsed.TotalSeconds -lt $seconds) { if ((Log-Text) -match $pattern) { return $true }; Start-Sleep -Milliseconds 100 }
    $false
}
# KI-27: ours are the EXEs this test has installed and their helpers, by full path, whatever they are called.
# owned: these paths. known: processes seen there or started here, held until they have ended. before: running before the test.
# unsure: found by the last scan, and nobody can say whose they are. They are never stopped, but nothing is quiet with them.
function Reset-Processes {
    $script:owned = New-Object 'Collections.Generic.Dictionary[string,string]' ([StringComparer]::OrdinalIgnoreCase)
    $script:known = @{}; $script:unsure = @()
    $script:before = @(Get-Process | ForEach-Object { $_.Id })
}
function Add-Owned([string]$exe) {
    foreach ($path in $exe, [IO.Path]::ChangeExtension($exe, '.update-backup.exe')) { $script:owned[$path] = [IO.Path]::GetFileNameWithoutExtension($path) }
}
function Has-Ended($p) { try { [bool]$p.HasExited } catch { $false } }
# With its handle held Windows cannot give the process number to another program.
function Keep($p) {
    $old = $script:known[$p.Id]
    if ($old -and -not (Has-Ended $old)) { return }
    try { $null = $p.Handle; $script:known[$p.Id] = $p } catch { }
}
# A closing process loses its path between two reads, so each scan reads it once and keeps it as OwnPath.
function Our-Processes {
    $script:unsure = @()
    try { $all = @(Get-Process -ErrorAction Stop) } catch { $script:unsure = @('the process list cannot be read'); return }
    foreach ($p in $all) {
        if (-not ($script:owned.Values -contains $p.ProcessName)) { continue }
        $path = try { $p.Path } catch { $null }
        if ($path) {
            if (-not $script:owned.ContainsKey($path)) { continue }
            Keep $p
            $start = try { $p.StartTime } catch { $null }
            $p | Add-Member -NotePropertyMembers @{ OwnPath = $path; OwnStart = $start } -Force -PassThru
        }
        else {
            $held = $script:known[$p.Id]; if ($held -and -not (Has-Ended $held)) { continue } # Still-Running names it
            if ($script:before -notcontains $p.Id -and -not (Has-Ended $p)) { $script:unsure += "$($p.ProcessName) $($p.Id) (path cannot be read)" }
        }
    }
}
# What has not ended yet, as text. Nothing: every process of this test has ended.
function Still-Running {
    $own = @(Our-Processes); $ids = @($own | ForEach-Object { $_.Id })
    $own | ForEach-Object { "$($_.ProcessName) $($_.Id)" }
    foreach ($id in @($script:known.Keys)) { if ($ids -notcontains $id -and -not (Has-Ended $script:known[$id])) { "process $id (no longer at its path)" } }
    $script:unsure
}
# Ends our processes, or only those of one EXE, and returns how many.
function Stop-Ours([string]$path = '') {
    $n = 0
    foreach ($p in @(Our-Processes)) {
        if ($path -and -not [string]::Equals($p.OwnPath, $path, 'OrdinalIgnoreCase')) { continue }
        try {
            $null = $p.Handle; $p.Refresh() # held, then asked again: only the very process that was chosen
            if (-not [string]::Equals($p.Path, $p.OwnPath, 'OrdinalIgnoreCase') -or $p.StartTime -ne $p.OwnStart) { continue }
            $p.Kill(); if ($p.WaitForExit(5000)) { $n++ }
        } catch { } # closed by itself or refused: the callers look at what is still running
    }
    $n
}
function Close-Test {
    $script:ended += Stop-Ours
    # Another test may just be closing one of its own: up to 2 s to become clear.
    for ($i = 0; $i -lt 20; $i++) { $still = @(Still-Running); if (-not $still.Count) { break }; Start-Sleep -Milliseconds 100 }
    $script:left += $still.Count
    if ($still.Count) { $script:failed++; Write-Output "FAIL still running at the end: $($still -join ', ')" }
}
# A test process that does not close is a failure and must not hold up the run for ever.
function Wait-Exit($p, [int]$seconds = 120) {
    if ($p.WaitForExit($seconds * 1000)) { return }
    $script:failed++; Write-Output "FAIL a test process did not close within $seconds s"
    try { $p.Kill(); $null = $p.WaitForExit(5000) } catch { }
}
function Wait-Idle([int]$seconds = 90) {
    $c = [Diagnostics.Stopwatch]::StartNew(); $quiet = 0
    while ($c.Elapsed.TotalSeconds -lt $seconds) {
        $still = @(Still-Running)
        if ($still.Count -eq 0) { $quiet++; if ($quiet -ge 5) { return } } else { $quiet = 0 }
        Start-Sleep -Milliseconds 100
    }
    $script:failed++; Write-Output "FAIL test processes still running after $seconds s: $($still -join ', ')"
}
function Is-Version([string]$v) { (Test-Path -LiteralPath $script:exe) -and (Sha $script:exe) -eq (Sha $builds[$v]) }
function File-Count { @(Get-ChildItem -LiteralPath $script:dir -Force).Count }
function Want([string]$name) { $name -eq $Only }
Reset-Processes

try {
    $builds = @{}
    if ($BuildDir) { foreach ($v in 'A', 'B', 'C') { $builds[$v] = Join-Path $BuildDir "build-$v.exe" } }
    else {
    $sources = (Get-ChildItem -LiteralPath (Join-Path $repo 'src') -Filter *.cs).FullName + (Join-Path $PSScriptRoot 'FakeVitals.cs')
    foreach ($v in 'A', 'B', 'C') {
        $builds[$v] = Join-Path $root "build-$v.exe"
        & $csc /nologo /nowarn:0649,0169,0414 /codepage:65001 /platform:x64 /target:winexe /main:FakeVitals "/define:VERSION_$v" $refs "/out:$($builds[$v])" $sources
        if ($LASTEXITCODE) { throw 'Build failed' }
    }
    }
    if (-not $Only) {
        # The groups mostly wait for processes and timers, so six at a time do not load the machine.
        $queue = New-Object Collections.Queue (, $groups); $running = @(); $ran = 0
        while ($queue.Count -or $running.Count) {
            while ($queue.Count -and $running.Count -lt 6) {
                $g = $queue.Dequeue(); $out = Join-Path $root "$g.txt"
                $running += @{ Name = $g; Out = $out; P = (Start-Process powershell -PassThru -NoNewWindow -RedirectStandardOutput $out -RedirectStandardError "$out.err" -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-LegacyRef', $LegacyRef, '-Only', $g, '-BuildDir', "`"$root`"") }
            }
            Start-Sleep -Milliseconds 250
            foreach ($r in @($running | Where-Object { $_.P.HasExited })) {
                $text = Get-Content -LiteralPath $r.Out; $text | Where-Object { $_ -notlike 'E2E *' -and $_ -notlike 'processes *' }
                if (($text -join "`n") -match 'processes ended=(\d+) left=(\d+)') { $script:ended += [int]$Matches[1]; $script:left += [int]$Matches[2] }
                $sum = ($text | Where-Object { $_ -like 'E2E *' }) -join ''
                if ($sum -match 'passed=(\d+) failed=(\d+)') { $script:passed += [int]$Matches[1]; $script:failed += [int]$Matches[2]; $ran++ }
                else { $script:failed++; Write-Output "FAIL group $($r.Name) did not finish"; Get-Content -LiteralPath "$($r.Out).err" }
                $running = @($running | Where-Object { $_ -ne $r })
            }
        }
        Write-Output "groups=$ran of $($groups.Count)"
    }

    if (Want 'success') {
        New-Install; $null = Start-App '--update'
        $ok = Wait-Log 'helper-exit 0'; Wait-Idle
        Test ($ok -and (Is-Version B) -and (Log-Text) -match 'B ran') 'success: special-character path, new version runs'
        Test ((File-Count) -eq 1) 'success: no files left'
    }
    if (Want 'crash') {
        New-Install; $env:E2E_MODE = 'throw'; $null = Start-App '--update'
        $ok = Wait-Log 'A ran'; Wait-Idle
        Test ($ok -and (Is-Version A) -and (Log-Text) -match 'A start --update-failed=launch') 'crash: unhandled exception restores and opens the old version'
        Test ((File-Count) -eq 1) 'crash: no files left'
    }
    if (Want 'encoded') {
        # Application.ExecutablePath decodes this name; the updater must not.
        New-Install 'My%20Tools 50%25'; $null = Start-App '--update'
        $ok = Wait-Log 'B ran'; Wait-Idle
        Test ($ok -and (Is-Version B) -and (File-Count) -eq 1) 'encoded: folder name with %20 updates and confirms'
        New-Install; $env:E2E_MODE = 'uithrow'; $null = Start-App '--update'
        $ok = Wait-Log 'A ran'; Wait-Idle
        Test ($ok -and (Is-Version A) -and (Log-Text) -match 'update-failed=launch') 'crash: exception inside the message loop restores the old version'
    }
    if (Want 'killed') {
        New-Install; $env:E2E_MODE = 'slow'; $null = Start-App '--update'
        $null = Wait-Log 'B start'; Start-Sleep -Seconds 2
        $killed = Stop-Ours $script:exe
        Wait-Idle
        Test ($killed -eq 1 -and (Is-Version B) -and (Log-Text) -notmatch 'update-failed' -and (Test-Path -LiteralPath (Join-Path $script:dir 'Vitals.update-backup.exe'))) 'killed: ending a slow new version is no rollback and keeps the backup'
        $env:E2E_MODE = ''; $p = Start-App; Wait-Exit $p; Wait-Idle
        Test ((Is-Version B) -and (File-Count) -eq 1) 'killed: the next start confirms it'
    }
    if (Want 'slow') {
        New-Install; $env:E2E_MODE = 'slow'; $null = Start-App '--update'
        $null = Wait-Log 'B start'; Start-Sleep -Seconds 40
        Test ((Is-Version B) -and (Test-Path -LiteralPath (Join-Path $script:dir 'Vitals.update-backup.exe'))) 'slow: 40 s without UI, new version still running, backup kept'
        $ok = Wait-Log 'B ran'; Wait-Idle
        Test ($ok -and (Is-Version B) -and (Log-Text) -notmatch 'update-failed' -and (File-Count) -eq 1) 'slow: confirmed later, no rollback'
    }
    if (Want 'close') {
        New-Install; $env:E2E_CLOSE_MS = '50000'; $null = Start-App '--update'
        $null = Wait-Log 'handed-over'; Start-Sleep -Seconds 30
        Test (Is-Version A) 'close: old EXE untouched while the app is still closing (30 s)'
        $ok = Wait-Log 'B ran' 80; Wait-Idle
        Test ($ok -and (Is-Version B)) 'close: 50 s shutdown is waited for'
    }
    if (Want 'lock') {
        New-Install; $env:E2E_CLOSE_MS = '1500'; $null = Start-App '--update'
        $null = Wait-Log 'handed-over'
        $scan = [IO.File]::Open($script:exe, 'Open', 'Read', 'Read')
        $null = Wait-Log 'A closed'; Start-Sleep -Seconds 4; $scan.Dispose()
        $ok = Wait-Log 'B ran'; Wait-Idle
        Test ($ok -and (Is-Version B)) 'lock: temporary lock is waited out'

        New-Install; $env:E2E_CLOSE_MS = '1500'; $null = Start-App '--update'
        $null = Wait-Log 'handed-over'
        $scan = [IO.File]::Open($script:exe, 'Open', 'Read', 'Read')
        $ok = Wait-Log 'update-failed=locked' 90; $scan.Dispose(); $null = Wait-Log 'A ran'; Wait-Idle
        Test ($ok -and (Is-Version A) -and (File-Count) -eq 1) 'lock: permanent lock keeps the old version and reports it'
    }
    if (Want 'long') {
        foreach ($file in 'Vitals.exe', "V $tr.exe") {
            New-LongInstall 238 $file; $null = Start-App '--update'; $ok = Wait-Log 'B ran'; Wait-Idle
            Test ($ok -and (Is-Version B) -and (File-Count) -eq 1) "long: $file at 238 characters updates"
            New-LongInstall 238 $file; $env:E2E_MODE = 'throw'; $null = Start-App '--update'; $ok = Wait-Log 'A ran'; Wait-Idle
            Test ($ok -and (Is-Version A) -and (Log-Text) -match 'update-failed=launch' -and (File-Count) -eq 1) "long: $file at 238 characters rolls back"
            New-LongInstall 239 $file; $null = Start-App '--update'; $ok = Wait-Log 'not-writable|prepare-failed|handed-over'; Wait-Idle
            Test ($ok -and (Log-Text) -match 'not-writable' -and (Is-Version A) -and (File-Count) -eq 1) "long: $file at 239 characters is refused before anything is written"
        }
    }
    if (Want 'denied') {
        New-Install
        $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
        $acl = Get-Acl -LiteralPath $script:dir
        $rule = New-Object Security.AccessControl.FileSystemAccessRule $sid, 'CreateFiles,Delete,DeleteSubdirectoriesAndFiles', 'ContainerInherit,ObjectInherit', 'None', 'Deny'
        $acl.AddAccessRule($rule); [IO.Directory]::SetAccessControl($script:dir, $acl)
        try {
            $null = Start-App '--update'; $ok = Wait-Log 'not-writable'; Wait-Idle
            Test ($ok -and (Is-Version A) -and (File-Count) -eq 1) 'denied: read-only folder is refused before anything is written'
            # Unconfirmed update that cannot be undone without rights: Vitals must still open.
            [IO.Directory]::SetAccessControl($script:dir, $($free = Get-Acl -LiteralPath $script:dir; $null = $free.RemoveAccessRule($rule); $free))
            $a = (Sha $builds.A).ToLower(); $b = (Sha $builds.B).ToLower()
            Copy-Item -LiteralPath $builds.A -Destination (Join-Path $script:dir 'Vitals.update-backup.exe'); Copy-Item -LiteralPath $builds.B -Destination $script:exe -Force
            [IO.File]::WriteAllText((Join-Path $script:dir 'Vitals.update-journal'), "vitals-update=1`nold=$a`nnew=$b`nstarts=9`n")
            $deny = Get-Acl -LiteralPath $script:dir; $deny.AddAccessRule($rule); [IO.Directory]::SetAccessControl($script:dir, $deny)
            $p = Start-App; Wait-Exit $p
            Test ((Is-Version B) -and (Log-Text) -match 'B ran' -and (Log-Text) -notmatch 'rollback-requested') 'denied: without rights to restore, Vitals still opens'
        } finally { $free = Get-Acl -LiteralPath $script:dir; $null = $free.RemoveAccessRule($rule); [IO.Directory]::SetAccessControl($script:dir, $free) }
    }
    if (Want 'foreign') {
        New-Install
        # A second installation: its helper must refuse our EXE as parent, and a helper without a valid parent does nothing.
        $backup = Join-Path $script:dir 'Vitals.update-backup.exe'; Copy-Item -LiteralPath $script:exe -Destination $backup
        Copy-Item -LiteralPath $builds.B -Destination (Join-Path $script:dir 'Vitals.update-new')
        $a = (Sha $builds.A).ToLower(); $b = (Sha $builds.B).ToLower()
        $me = Get-Process -Id $PID
        $psi = New-Object Diagnostics.ProcessStartInfo $backup, "--apply-update --old $a --new $b --parent $PID --parent-start $($me.StartTime.ToFileTimeUtc())"
        $psi.UseShellExecute = $false; $p = Start-Own $psi; Wait-Exit $p
        Test ($p.ExitCode -eq 3 -and (Is-Version A)) 'foreign: a helper started by another program refuses'
        $p = Start-App "--apply-update --old $a --new $b --parent $PID --parent-start 1"; Wait-Exit $p
        Test ($p.ExitCode -eq 3 -and (Is-Version A)) 'foreign: the installed EXE is not a helper'
    }
    foreach ($step in $cutSteps) {
        if (Want "cut-$step") {
            foreach ($mode in '', 'throw') {
                New-Install; $env:E2E_CUT = $step; $env:E2E_MODE = $mode
                $null = Start-App '--update'
                $ok = Wait-Log "cut $step"; Wait-Idle
                $whole = (Is-Version A) -or (Is-Version B); $swapped = Is-Version B
                Remove-Item env:E2E_CUT
                for ($i = 0; $i -lt 6; $i++) {
                    $p = Start-App; Wait-Exit $p; Wait-Idle
                    if ((File-Count) -eq 1) { break }
                }
                $want = if ($swapped -and $mode -eq '') { 'B' } else { 'A' }
                Test ($ok -and $whole -and (Is-Version $want) -and (File-Count) -eq 1) "cut: killed after '$step', new version '$mode': EXE complete, ends clean on $want"
            }
        }
    }
    foreach ($step in $undoSteps) {
        if (Want "undo-$step") {
            New-Install; $env:E2E_CUT = $step; $env:E2E_MODE = 'throw'
            $null = Start-App '--update'
            $ok = Wait-Log "cut $step"; Wait-Idle
            $whole = (Is-Version A) -or (Is-Version B)
            Remove-Item env:E2E_CUT
            for ($i = 0; $i -lt 6; $i++) { $p = Start-App; Wait-Exit $p; Wait-Idle; if ((File-Count) -eq 1) { break } }
            Test ($ok -and $whole -and (Is-Version A) -and (File-Count) -eq 1) "cut: rollback killed after '$step' is finished later"
        }
    }
    if (Want 'blocked') {
        # KI-10: rollback blocked, the failed version stays open for 15 s and is closed, then the backup is opened.
        New-Install; $env:E2E_MODE = 'uithrow'; $null = Start-App '--update'
        $null = Wait-Log 'B start'
        $scan = [IO.File]::Open($script:exe, 'Open', 'Read', 'Read')
        $ok = Wait-Log 'update-failed=rollback' 90; $null = Wait-Log 'B ran' 40; Wait-Idle; $scan.Dispose()
        Test ($ok -and (Is-Version B) -and (Test-Path -LiteralPath (Join-Path $script:dir 'Vitals.update-journal')) -and (Sha (Join-Path $script:dir 'Vitals.update-backup.exe')) -eq (Sha $builds.A)) 'blocked: journal and backup survive the start with the message'
        $psi = New-Object Diagnostics.ProcessStartInfo (Join-Path $script:dir 'Vitals.update-backup.exe'); $psi.UseShellExecute = $true
        $null = Start-Own $psi; $ok = Wait-Log 'A ran' 30; Wait-Idle
        Test ($ok -and (Is-Version A) -and (File-Count) -eq 1) 'blocked: opening the backup restores the old version'
    }
    if (Want 'reopened') {
        # KI-10: nothing is visible while the helper retries, so the user opens Vitals again and closes it.
        New-Install; $env:E2E_MODE = 'uithrow'; $null = Start-App '--update'
        $null = Wait-Log 'B start'
        $scan = [IO.File]::Open($script:exe, 'Open', 'Read', 'Read')
        Start-Sleep -Seconds 4; $null = Start-App
        $ok = Wait-Log 'restore-blocked' 20; $null = Wait-Log 'helper-exit 6' 60; $null = Wait-Log 'B ran' 40; Wait-Idle; $scan.Dispose()
        Test ($ok -and (Test-Path -LiteralPath (Join-Path $script:dir 'Vitals.update-journal')) -and (Sha (Join-Path $script:dir 'Vitals.update-backup.exe')) -eq (Sha $builds.A)) 'reopened: a start during the retries keeps journal and backup'
        $null = Start-App; $ok = Wait-Log 'A ran' 40; Wait-Idle
        Test ($ok -and (Is-Version A) -and (File-Count) -eq 1) 'reopened: the next start restores the old version'
    }
    if (Want 'manual') {
        New-Install; $env:E2E_CUT = 'swapped'; $null = Start-App '--update'
        $null = Wait-Log 'cut swapped'; Wait-Idle; Remove-Item env:E2E_CUT
        $psi = New-Object Diagnostics.ProcessStartInfo (Join-Path $script:dir 'Vitals.update-backup.exe'); $psi.UseShellExecute = $true
        $null = Start-Own $psi; $ok = Wait-Log 'A ran'; Wait-Idle
        Test ($ok -and (Is-Version A)) 'manual: opening the backup file restores the old version'
    }

    foreach ($step in $tamperSteps) {
        if (Want "tampered-$step") {
            # KI-15: a program puts its own EXE (C) in the place of Vitals.exe. The helper must not start it.
            New-Install; $env:E2E_FOREIGN = $builds.C; $env:E2E_TAMPER = $step; $env:E2E_MODE = if ($step -eq 'launched') { 'throw' } else { '' }
            $null = Start-App '--update'; $ok = Wait-Log 'helper-exit' 90; Wait-Idle
            Test ($ok -and (Log-Text) -match "tampered $step" -and (Log-Text) -match 'helper-exit \d refused' -and (Log-Text) -notmatch 'C start' -and (Is-Version C) -and (Sha (Join-Path $script:dir 'Vitals.update-backup.exe')) -eq (Sha $builds.A)) "tampered: EXE replaced at '$step' is not started, backup kept"
            Remove-Item env:E2E_TAMPER; $env:E2E_MODE = ''
            $psi = New-Object Diagnostics.ProcessStartInfo (Join-Path $script:dir 'Vitals.update-backup.exe'); $psi.UseShellExecute = $false
            [IO.File]::Delete($script:log); $p = Start-Own $psi; Wait-Exit $p; Wait-Idle
            Test ((Is-Version C) -and (Log-Text) -match 'refused' -and (Log-Text) -notmatch 'C start') "tampered: opening the backup does not start it either ($step)"
            [IO.File]::Delete($script:exe); $p = Start-Own $psi; $ok = Wait-Log 'A ran'; Wait-Idle
            Test ($ok -and (Is-Version A) -and (File-Count) -eq 1) "tampered: after deleting it the backup restores the old version ($step)"
        }
    }

    $git = Get-Command git -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ((Want 'legacy') -and -not ($LegacyRef -and $git)) { Write-Output 'SKIP legacy: needs git on PATH and -LegacyRef' }
    if ((Want 'legacy') -and $LegacyRef -and $git) {
        # The real cmd script of v0.9.0, built from its own source.
        $old = Join-Path $root 'legacy'; $null = New-Item -ItemType Directory -Path $old
        $names = & $git.Source -C $repo ls-tree --name-only $LegacyRef src/ | Where-Object { $_ -like '*.cs' }
        foreach ($n in $names) {
            $out = Join-Path $old ([IO.Path]::GetFileName($n))
            $pr = Start-Process -FilePath $git.Source -ArgumentList "-C `"$repo`" show ${LegacyRef}:$n" -NoNewWindow -Wait -PassThru -RedirectStandardOutput $out
            if ($pr.ExitCode) { throw "git show $n" }
        }
        $driver = Join-Path $old 'Driver.cs'
        [IO.File]::WriteAllText($driver, 'static class Driver { static void Main(string[] a) { System.IO.File.WriteAllText(a[0], TempPulse.UpdateChecker.BuildSwapScript(int.Parse(a[1]), a[2], a[3]), new System.Text.UTF8Encoding(false)); } }')
        $gen = Join-Path $root 'legacy.exe'
        & $csc /nologo /nowarn:0649,0169,0414 /codepage:65001 /platform:x64 /main:Driver $refs "/out:$gen" (Get-ChildItem -LiteralPath $old -Filter *.cs).FullName
        if ($LASTEXITCODE) { throw 'Legacy build failed' }
        function Invoke-Legacy {
            $staged = "$($script:exe).new"; Copy-Item -LiteralPath $builds.B -Destination $staged
            $cmdFile = Join-Path $root ("vitals_update_{0}.cmd" -f $script:case)
            & $gen $cmdFile 999999 $script:exe $staged
            $psi = New-Object Diagnostics.ProcessStartInfo 'cmd.exe', "/c `"$cmdFile`""
            $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
            $p = [Diagnostics.Process]::Start($psi); if (-not $p.WaitForExit(60000)) { $p.Kill() }
        }
        New-Install 'Eski kurulum'; Invoke-Legacy; $ok = Wait-Log 'B ran'; Wait-Idle
        Test ($ok -and (Is-Version B) -and (File-Count) -eq 1) 'legacy: the v0.9.0 script installs the new version'
        [IO.File]::Delete($script:log); $env:E2E_NEW = $builds.C; $null = Start-App '--update'; $ok = Wait-Log 'C ran'; Wait-Idle
        Test ($ok -and (Is-Version C) -and (File-Count) -eq 1) 'legacy: the update after that uses the new updater'

        # Known limits of the first step: v0.9.0 code runs, nothing in a new release can change it.
        New-Install 'Eski bozuk'; $env:E2E_MODE = 'throw'; Invoke-Legacy; $null = Wait-Log 'B start'; Wait-Idle
        Write-Output ("INFO legacy, crashing new version: old version restored = " + (Is-Version A))
        New-Install 'Eski %TEMP% yol'; Invoke-Legacy; Start-Sleep -Seconds 2; Wait-Idle
        Write-Output ("INFO legacy, path with percent signs: updated = " + (Is-Version B) + ", old EXE intact = " + (Is-Version A))
    }
} finally {
    Close-Test
    Get-ChildItem env:E2E_* | Remove-Item
    Start-Sleep -Milliseconds 500
    if ($script:failed) { Get-ChildItem -LiteralPath $root -Filter *.log -ErrorAction SilentlyContinue | ForEach-Object { Write-Output "--- $($_.Name)"; Get-Content -LiteralPath $_.FullName } }
    # A scanner may still hold an EXE that has just run.
    for ($i = 0; $i -lt 40 -and (Test-Path -LiteralPath $root); $i++) {
        try { [IO.Directory]::Delete($root, $true) } catch { Start-Sleep -Milliseconds 250 }
    }
    if (Test-Path -LiteralPath $root) { Write-Output "INFO test folder left behind: $root" }
}
Write-Output "processes ended=$script:ended left=$script:left" # still running when a group was over, and after that
Write-Output "E2E passed=$script:passed failed=$script:failed"
if ($script:failed) { exit 1 }
