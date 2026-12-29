# KI-27: how Run-UpdaterE2E.ps1 chooses, waits for and ends processes. Fake process objects only: nothing is started or ended.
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
    $p = [pscustomobject]@{ Id = $id; ProcessName = $name; Handle = 1; Paths = $paths; Reads = 0; Killed = $false; Gone = $false; OnKill = $kill }
    $p | Add-Member ScriptProperty Path { $v = $this.Paths[[Math]::Min($this.Reads, $this.Paths.Count - 1)]; $this.Reads++; if ($v -eq 'throw') { throw 'Access is denied' }; $v }
    $p | Add-Member ScriptProperty HasExited { $this.Gone }
    $p | Add-Member ScriptMethod Refresh { }
    $p | Add-Member ScriptMethod WaitForExit { param($ms) $this.Gone }
    $p | Add-Member ScriptMethod Kill {
        if ($this.OnKill -eq 'vanished') { $this.Gone = $true; throw 'The process has exited' }
        if ($this.OnKill -eq 'refused') { throw 'Access is denied' }
        $this.Killed = $true; $this.Gone = $true
    } -PassThru
}
function Get-Process { $script:list | Where-Object { -not $_.Gone } }
function Selected { try { (@(Our-Processes) | ForEach-Object { $_.Id }) -join ',' } catch { "error: $_" } }
$ours = "$root\1 Yeni\Vitals.exe"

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

function Wait-Result([int]$seconds) { $script:failed = 0; try { $out = @(Wait-Idle $seconds) -join ' ' } catch { $out = "error: $_" }; "failed=$($script:failed) $out" }
$script:list = @(Fake 1 @($ours)); $r = Wait-Result 1
Check ($r -match '^failed=1 FAIL') "a process that never closes is a failure, not silence ($r)"
$script:list = @(Fake 1 @("$root-2\Vitals.exe")); $r = Wait-Result 5
Check ($r -eq 'failed=0 ') "a neighbour does not hold up the test ($r)"

$script:list = @((Fake 1 @($ours)), (Fake 2 @($ours) 'vanished'), (Fake 3 @("$root-2\Vitals.exe")), (Fake 4 @('throw')), (Fake 5 @($null)))
$end = $ast.FindAll({ param($n) $n -is [Management.Automation.Language.TryStatementAst] -and $n.Finally -and $n.Parent -is [Management.Automation.Language.NamedBlockAst] }, $true) | Select-Object -Last 1
$stop = $end.Finally.Statements[0].Extent.Text # what the script does with its own processes at the end
$script:failed = 0; $script:ended = 0; try { $r = @(. ([scriptblock]::Create($stop))) -join ' ' } catch { $r = "error: $_" }
Check (($script:list | Where-Object { $_.Killed } | ForEach-Object { $_.Id }) -join ',' -eq '1' -and $r -notmatch 'error') "the end stops its own processes and no other, also when one closes by itself ($r)"
Check ($script:failed -eq 0) 'nothing is left: no failure'
$script:list = @(Fake 1 @($ours) 'refused'); $script:failed = 0; try { $r = @(. ([scriptblock]::Create($stop))) -join ' ' } catch { $r = "error: $_" }
Check ($script:failed -eq 1 -and $r -match '^FAIL') "a process that cannot be stopped is reported ($r)"
$script:list = @(Fake 1 @($ours, 'C:\Program Files\Vitals\Vitals.exe')); try { $null = . ([scriptblock]::Create($stop)) } catch { }
Check (-not $script:list[0].Killed) 'a process number that was given to another program meanwhile is not stopped'

Write-Output "selection passed=$script:good failed=$script:bad"
if ($script:bad) { exit 1 }
