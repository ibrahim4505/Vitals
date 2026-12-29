# KI-27: how Run-UpdaterE2E.ps1 chooses, waits for and ends processes. Fake process objects only: nothing is started or ended.
# Checks 1 to 11 are those of T-69; the rest is T-73.
# -Script: the version to check. Windows PowerShell 5.1, a few seconds, no elevation.
param([string]$Script = (Join-Path $PSScriptRoot 'Run-UpdaterE2E.ps1'))
$ErrorActionPreference = 'Stop'
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile((Resolve-Path -LiteralPath $Script).Path, [ref]$tokens, [ref]$errors)
if ($errors) { throw $errors[0] }
foreach ($f in $ast.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] }, $false)) { . ([scriptblock]::Create($f.Extent.Text)) }

$root = 'C:\Temp\VitalsUpdaterE2E-0123'
$script:good = 0; $script:bad = 0
function Check([bool]$ok, [string]$name) { if ($ok) { $script:good++; Write-Output "PASS $name" } else { $script:bad++; Write-Output "FAIL $name" } }
# $paths: what one read of Path after the other gives; the last one stays. 'throw' is a refused read.
function Fake([int]$id, [object[]]$paths, [string]$kill = 'ends', [string]$name = 'Vitals') {
    $p = [pscustomobject]@{ Id = $id; ProcessName = $name; Handle = 1; Paths = $paths; Reads = 0; Killed = $false; Gone = $false; OnKill = $kill; Starts = @(100); StartReads = 0 }
    $p | Add-Member ScriptProperty StartTime { $v = $this.Starts[[Math]::Min($this.StartReads, $this.Starts.Count - 1)]; $this.StartReads++; $v }
    $p | Add-Member ScriptProperty Path { $v = $this.Paths[[Math]::Min($this.Reads, $this.Paths.Count - 1)]; $this.Reads++; if ($v -eq 'throw') { throw 'Access is denied' }; $v }
    $p | Add-Member ScriptProperty HasExited { $this.Gone }
    $p | Add-Member ScriptMethod Refresh { }
    $p | Add-Member ScriptMethod WaitForExit { param($ms) $this.Gone }
    $p | Add-Member ScriptMethod Kill {
        if ($this.OnKill -eq 'vanished') { $this.Gone = $true; throw 'The process has exited' }
        if ($this.OnKill -eq 'refused') { throw 'Access is denied' }
        $this.Killed = $true; $this.Gone = $this.OnKill -ne 'stays'
    } -PassThru
}
function Get-Process { if ($script:list -is [string]) { throw $script:list }; $script:list | Where-Object { -not $_.Gone } }
# A new test: $before were running already, and the script has made these installations.
function New-Run([object[]]$before = @()) {
    $script:failed = 0; $script:ended = 0; $script:left = 0
    if (-not (Get-Command Reset-Processes -ErrorAction SilentlyContinue)) { return } # 6849116 and older
    $now = $script:list; $script:list = $before; Reset-Processes; $script:list = $now
    foreach ($exe in $ours, $special) { Add-Owned $exe }
}
function Selected { New-Run; try { (@(Our-Processes) | ForEach-Object { $_.Id }) -join ',' } catch { "error: $_" } }
$ours = "$root\1 Yeni\Vitals.exe"
$tr = -join [char[]](0x011F, 0x00FC, 0x015F, 0x0130)
$special = "$root\2 Yeni\V $tr.exe"

$script:list = @(Fake 1 @($ours, $null)); $r = Selected
Check ($r -eq '1') "a process that closes after its path was read ($r)"
$script:list = @(Fake 1 @($ours)); $null = Selected
Check ($script:list[0].Reads -eq 1) "the path is read once ($($script:list[0].Reads))"
$script:list = @((Fake 1 @($null)), (Fake 2 @('throw')), (Fake 3 @('')), (Fake 4 @($ours))); $r = Selected
Check ($r -eq '4') "no path, a refused path and an empty path are not ours ($r)"
$script:list = @((Fake 1 @("$root-2\Vitals.exe")), (Fake 2 @("${root}4\1 Yeni\Vitals.exe")), (Fake 3 @('C:\Temp\VitalsUpdaterE2E-9999\1 Yeni\Vitals.exe')), (Fake 4 @('C:\Program Files\Vitals\Vitals.exe')), (Fake 5 @("D:$($root.Substring(2))\Vitals.exe"))); $r = Selected
Check ($r -eq '') "neighbour folders, another run and an installed Vitals are not ours ($r)"
$script:list = @((Fake 1 @($ours.ToUpperInvariant())), (Fake 2 @("$root\1 Yeni\Vitals.update-backup.exe") 'ends' 'Vitals.update-backup'), (Fake 3 @("$root\tool.exe") 'ends' 'tool')); $r = Selected
Check ($r -eq '1,2') "the EXE in other letters and the helper are ours, other programs are not ($r)"

function Wait-Again([int]$seconds) { $script:failed = 0; try { $out = @(Wait-Idle $seconds) -join ' ' } catch { $out = "error: $_" }; "failed=$($script:failed) $out" }
function Wait-Result([int]$seconds) { New-Run; Wait-Again $seconds }
$script:list = @(Fake 1 @($ours)); $r = Wait-Result 1
Check ($r -match '^failed=1 FAIL') "a process that never closes is a failure, not silence ($r)"
$script:list = @(Fake 1 @("$root-2\Vitals.exe")); $r = Wait-Result 5
Check ($r -eq 'failed=0 ') "a neighbour does not hold up the test ($r)"

$script:list = @((Fake 1 @($ours)), (Fake 2 @($ours) 'vanished'), (Fake 3 @("$root-2\Vitals.exe")), (Fake 4 @('throw')), (Fake 5 @($null)))
$end = $ast.FindAll({ param($n) $n -is [Management.Automation.Language.TryStatementAst] -and $n.Finally -and $n.Parent -is [Management.Automation.Language.NamedBlockAst] }, $true) | Select-Object -Last 1
$stop = $end.Finally.Statements[0].Extent.Text # what the script does with its own processes at the end
New-Run @($script:list[3], $script:list[4]) # an installed Vitals with more rights was there before
try { $r = @(. ([scriptblock]::Create($stop))) -join ' ' } catch { $r = "error: $_" }
Check (($script:list | Where-Object { $_.Killed } | ForEach-Object { $_.Id }) -join ',' -eq '1' -and $r -notmatch 'error') "the end stops its own processes and no other, also when one closes by itself ($r)"
Check ($script:failed -eq 0) 'nothing is left: no failure'
$script:list = @(Fake 1 @($ours) 'refused'); New-Run; try { $r = @(. ([scriptblock]::Create($stop))) -join ' ' } catch { $r = "error: $_" }
Check ($script:failed -eq 1 -and $r -match '^FAIL') "a process that cannot be stopped is reported ($r)"
$script:list = @(Fake 1 @($ours, 'C:\Program Files\Vitals\Vitals.exe')); New-Run; try { $null = . ([scriptblock]::Create($stop)) } catch { }
Check (-not $script:list[0].Killed) 'a process number that was given to another program meanwhile is not stopped'

# T-73
function End-Again { try { $r = @(. ([scriptblock]::Create($stop))) -join ' ' } catch { $r = "error: $_" }; "failed=$($script:failed) ended=$($script:ended) left=$($script:left) $r" }
function End-Result { New-Run; End-Again }
function Killed { ($script:list | Where-Object { $_.Killed } | ForEach-Object { $_.Id }) -join ',' }
$helper = "$root\1 Yeni\Vitals.update-backup.exe"; $specialHelper = "$root\2 Yeni\V $tr.update-backup.exe"
$other = "$root\1 Yeni\VitalsOther.exe"
function Four { @((Fake 1 @($ours)), (Fake 2 @($helper) 'ends' 'Vitals.update-backup'), (Fake 3 @($special) 'ends' "V $tr"), (Fake 4 @($specialHelper) 'ends' "V $tr.update-backup")) }

$script:list = Four; $r = Selected
Check ($r -eq '1,2,3,4') "both EXE names and both helpers are ours ($r)"
$script:list = @((Fake 1 @($other) 'ends' 'VitalsOther'), (Fake 2 @("$root\3 Yeni\Vitals.exe")), (Fake 3 @("$root\Vitals.exe"))); $r = Selected
Check ($r -eq '') "another EXE in the test folder, and an EXE nobody installed there, are not ours ($r)"
$script:list = @((Fake 1 @("$root-2\2 Yeni\V $tr.exe") 'ends' "V $tr"), (Fake 2 @("C:\Temp\VitalsUpdaterE2E-9999\2 Yeni\V $tr.update-backup.exe") 'ends' "V $tr.update-backup")); $r = "$(Selected) $(Wait-Result 5)"
Check ($r -eq ' failed=0 ') "the special name in a neighbour folder or another run is not ours ($r)"
foreach ($f in @($special, "V $tr"), @($specialHelper, "V $tr.update-backup")) {
    $script:list = @(Fake 1 @($f[0]) 'ends' $f[1]); $r = Wait-Result 1
    Check ($r -match '^failed=1 FAIL') "the wait does not end while $($f[1]) runs ($r)"
}
$script:list = @(Four) + (Fake 5 @($other) 'ends' 'VitalsOther'); $r = End-Result
Check ((Killed) -eq '1,2,3,4' -and $r -eq 'failed=0 ended=4 left=0 ') "the end stops all four and leaves the other EXE alone ($(Killed); $r)"

# The first path is ours; before the end it is another one, also another one of ours.
foreach ($now in $other, "$root\3 Yeni\Vitals.exe", $helper, $null) {
    $script:list = @(Fake 1 @($ours, $now)); $r = End-Result
    Check ((Killed) -eq '' -and $r -match '^failed=1 ended=0 left=1 FAIL') "path changed to '$(if ($now) { $now.Substring($root.Length) })': not stopped, but reported ($(Killed); $r)"
}
$script:list = @(Fake 1 @($ours)); $script:list[0].Starts = @(100, 200); $r = End-Result
Check ((Killed) -eq '' -and $r -match '^failed=1') "same number and path but another start time: not stopped, but reported ($(Killed); $r)"
$script:list = @((Fake 1 @($ours)), (Fake 2 @($helper) 'ends' 'Vitals.update-backup'), (Fake 3 @($ours, $other)), (Fake 4 @($special) 'ends' "V $tr")); New-Run; $r = Stop-Ours $ours
Check ((Killed) -eq '1' -and $r -eq 1) "the killed group ends only the EXE it names ($(Killed); $r)"
$script:list = @(Fake 1 @($ours) 'stays'); $r = End-Result
Check ($r -match '^failed=1 ended=0 left=1 FAIL') "stopped, but its end was not seen: reported ($r)"

# Nobody can say whose it is: never stopped, never taken for silence, unless it was there before the test.
foreach ($path in $null, 'throw') {
    $what = if ($path) { 'refused' } else { 'empty' }
    $script:list = @(Fake 1 @($path)); $r = "$(Wait-Result 1) / $(End-Result)"
    Check ((Killed) -eq '' -and $r -match '^failed=1 FAIL.* / failed=1 ended=0 left=1 FAIL') "path ${what}: not stopped, no silence ($(Killed); $r)"
    $script:list = @(Fake 1 @($path)); New-Run $script:list; $r = Wait-Again 5
    Check ($r -eq 'failed=0 ') "path ${what}, but running before the test: does not hold it up ($r)"
}
$script:list = @(Fake 1 @($ours, $null)); New-Run; $null = @(Our-Processes); $script:list[0].ProcessName = 'System'; $r = Wait-Again 1
Check ($r -match '^failed=1 FAIL') "a process seen once counts until it has ended, whatever its path and name say now ($r)"
$script:list[0].Gone = $true; $r = Wait-Again 5
Check ($r -eq 'failed=0 ') "and no longer after that ($r)"
$script:list = @(Fake 1 @($ours, $null)); $script:list[0] | Add-Member ScriptProperty Gone { $this.Reads -ge 4 } -Force; $r = Wait-Result 5
Check ($r -eq 'failed=0 ' -and $script:list[0].Reads -ge 4) "a process that closes while its path is already empty is waited for ($r; $($script:list[0].Reads) scans)"
$script:list = @(Fake 1 @($ours)); New-Run; $null = @(Our-Processes); $script:list[0].Gone = $true; $script:list = @(Fake 1 @($null)); $r = Wait-Again 1
Check ($r -match '^failed=1 FAIL') "the number of an ended process, now with a path that cannot be read, is no silence ($r)"
$script:list = 'list refused'; New-Run; $r = "$(Wait-Again 1) / $(End-Result)"
Check ($r -match '^failed=1 FAIL.* / failed=1 ended=0 left=1 FAIL') "a process list that cannot be read is no silence ($r)"

# The real installation functions, with a small file as the EXE.
$root = Join-Path ([IO.Path]::GetTempPath()) ('VitalsSelection-' + [Guid]::NewGuid().ToString('N')); $null = New-Item -ItemType Directory -Path $root
try {
    $builds = @{ A = (Join-Path $root 'a.bin'); B = '' }; [IO.File]::WriteAllText($builds.A, 'x'); $script:case = 0; $script:list = @()
    if (Get-Command Reset-Processes -ErrorAction SilentlyContinue) { Reset-Processes }
    New-Install; $paths = @($script:exe); foreach ($file in 'Vitals.exe', "V $tr.exe") { New-LongInstall 238 $file; $paths += $script:exe }
    $id = 0; $script:list = @(foreach ($x in $paths) { foreach ($y in $x, ($x.Substring(0, $x.Length - 4) + '.update-backup.exe')) { $id++; Fake $id @($y) 'ends' ([IO.Path]::GetFileNameWithoutExtension($y)) } })
    $r = @(Our-Processes | ForEach-Object { $_.Id }) -join ','
    Check ($r -eq '1,2,3,4,5,6') "every installation registers its EXE and its helper ($r)"
} finally { Get-ChildItem env:E2E_* | Remove-Item; [IO.Directory]::Delete($root, $true) }

Write-Output "selection passed=$script:good failed=$script:bad"
if ($script:bad) { exit 1 }
