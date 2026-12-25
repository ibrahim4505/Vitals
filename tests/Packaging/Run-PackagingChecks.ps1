# Release workflow checks: the packaging and publishing steps run here for real, only "gh" is replaced.
# Windows PowerShell 5.1 or PowerShell 7, less than a minute, no network, nothing is published.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$workflows = Join-Path $repo '.github\workflows'
$scripts = Join-Path $repo '.github\scripts'
$root = Join-Path ([IO.Path]::GetTempPath()) ('VitalsRelease-' + [Guid]::NewGuid().ToString('N'))
$tag = 'v9.8.7'; $zipName = "Vitals-PC-$tag.zip"
$script:passed = 0; $script:failed = 0; $script:n = 0

function Test([bool]$ok, [string]$name) {
    if ($ok) { $script:passed++; Write-Host "PASS $name" } else { $script:failed++; Write-Host "FAIL $name" }
}
function Sha([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() }

# ---- the workflow files, read with the fixed indentation they are written in

function Read-Workflow([string]$name) { [IO.File]::ReadAllText((Join-Path $workflows $name)).Replace("`r`n", "`n") }
function Get-Head([string]$text) { $text.Substring(0, $text.IndexOf("`njobs:`n") + 1) }
function Get-Job([string]$text, [string]$job) {
    $m = [regex]::Match($text, "(?ms)^  $job`:\n(.*?)(?=^  \w|\z)")
    if ($m.Success) { $m.Groups[1].Value } else { '' }
}
function Get-Jobs([string]$text) { [regex]::Matches($text.Substring($text.IndexOf("`njobs:`n") + 1), '(?m)^  ([\w-]+):$') | ForEach-Object { $_.Groups[1].Value } }
function Get-Steps([string]$job) {
    foreach ($m in [regex]::Matches($job, '(?ms)^      - name: ([^\n]*)\n(.*?)(?=^      - |\z)')) {
        $run = [regex]::Match($m.Groups[2].Value, '(?ms)^        run: (?:\|\n(.*)|([^\n]*))')
        $code = if ($run.Groups[1].Success) { [regex]::Replace($run.Groups[1].Value, '(?m)^          ', '') } else { $run.Groups[2].Value }
        New-Object psobject -Property @{ Name = $m.Groups[1].Value; Text = $m.Groups[2].Value; Run = $code }
    }
}

$ci = Read-Workflow 'ci.yml'; $release = Read-Workflow 'release.yml'
$readOnly = "(?m)^permissions:\n  contents: read\n(?!  )"
Test ((Get-Head $ci) -match $readOnly -and $ci -notmatch ':\s*write') 'ci: read-only token'
Test ((Get-Head $release) -match $readOnly) 'release: read-only token unless a job asks for more'
$writers = @(Get-Jobs $release | Where-Object { (Get-Job $release $_) -match ':\s*write' })
Test ($writers.Count -eq 1 -and $writers[0] -eq 'publish' -and [regex]::Matches($release, ':\s*write').Count -eq 1) 'release: only the publish job may write, and only contents'
foreach ($f in 'ci.yml', 'release.yml') {
    $text = Read-Workflow $f
    $uses = @([regex]::Matches($text, '(?m)^\s*(?:- )?uses:\s*(.*)$') | ForEach-Object { $_.Groups[1].Value })
    Test ($uses.Count -gt 0 -and @($uses | Where-Object { $_ -cnotmatch '^actions/[\w-]+@[0-9a-f]{40} # v\d+\.\d+\.\d+$' }).Count -eq 0) "$f`: every action is an official one, pinned to a full commit"
    $steps = @(Get-Jobs $text | ForEach-Object { Get-Steps (Get-Job $text $_) })
    $checkouts = @($steps | Where-Object { $_.Text -match 'actions/checkout@' })
    Test ($checkouts.Count -gt 0 -and @($checkouts | Where-Object { $_.Text -notmatch '(?m)^          persist-credentials: false$' }).Count -eq 0) "$f`: checkout leaves no token behind"
    Test ($text -notmatch 'continue-on-error|always\(\)|failure\(\)') "$f`: no step runs on after a failure"
    Test ((($steps | ForEach-Object { $_.Run }) -join "`n") -notmatch '\$\{\{') "$f`: no expression is pasted into a script"
}
$package = Get-Job $release 'package'; $publish = Get-Job $release 'publish'
Test ($publish -match '(?m)^    needs: package$') 'release: publish waits for package'
Test ($publish -and $publish -notmatch 'build\.ps1|run\.ps1|Run-Audit|csc|New-ReleasePackage') 'release: publish builds and packs nothing again'
Test ([regex]::Matches($release, 'build\.ps1').Count -eq 1) 'release: the EXE is built once'
$order = 'CurrentVersion', 'tests\\run\.ps1', 'Run-Audit\.ps1', '\\build\.ps1', '200KB.*750KB', 'New-ReleasePackage\.ps1', 'Test-ReleasePackage\.ps1', 'upload-artifact@'
$at = @($order | ForEach-Object { [regex]::Match($package, $_).Index })
Test (@($at | Where-Object { $_ -le 0 }).Count -eq 0 -and ($at -join ' ') -eq (($at | Sort-Object) -join ' ')) 'release: version, tests, audit, build, size, package, check and upload in this order'
$guard = '\$exe\.Length -lt 200KB -or \$exe\.Length -gt 750KB', '0x4D', '0x5A', '0x50', '0x45', '-ne 0x8664', '-ne 0x020B'
Test (@($guard | Where-Object { $release -notmatch $_ -or $ci -notmatch $_ }).Count -eq 0) 'both: size and PE checks are kept'

# ---- the package check

function New-Package {
    $script:n++; $dir = Join-Path $root "p$($script:n)"; $null = New-Item -ItemType Directory -Path $dir
    $exe = Join-Path $dir 'Vitals.exe'; $bytes = New-Object byte[] 230000; (New-Object Random $script:n).NextBytes($bytes)
    [IO.File]::WriteAllBytes($exe, $bytes)
    $null = & (Join-Path $scripts 'New-ReleasePackage.ps1') -Exe $exe -Tag $tag -Folder (Join-Path $dir 'dist')
    Join-Path $dir 'dist'
}
function Set-Sums([string]$dir, [string]$text) { [IO.File]::WriteAllText((Join-Path $dir 'SHA256SUMS.txt'), $text, (New-Object Text.UTF8Encoding $false)) }
function Good-Sums([string]$dir) { "$(Sha (Join-Path $dir 'Vitals.exe'))  Vitals.exe`n$(Sha (Join-Path $dir $zipName))  $zipName`n" }
function Line([string]$dir, [int]$i) { (Good-Sums $dir).Split("`n")[$i] + "`n" }
# A ZIP with its own correct checksum: only the look inside can refuse it.
function Set-Zip([string]$dir, [string[]]$names, [byte[][]]$contents) {
    $path = Join-Path $dir $zipName; [IO.File]::Delete($path)
    $z = [IO.Compression.ZipFile]::Open($path, 'Create')
    try {
        for ($i = 0; $i -lt $names.Count; $i++) { $o = $z.CreateEntry($names[$i]).Open(); try { $o.Write($contents[$i], 0, $contents[$i].Length) } finally { $o.Dispose() } }
    } finally { $z.Dispose() }
    Set-Sums $dir (Good-Sums $dir)
}
function Get-Verdict([string]$dir, [hashtable]$more = @{}) {
    try { $r = & (Join-Path $scripts 'Test-ReleasePackage.ps1') -Folder $dir -Tag $tag @more; "ok $($r.Exe) $($r.Zip)" } catch { "refused: $($_.Exception.Message)" }
}
function Refuses([string]$name, [string]$why, [scriptblock]$change) {
    try {
        $dir = New-Package; $exe = [IO.File]::ReadAllBytes((Join-Path $dir 'Vitals.exe'))
        . $change
        $v = Get-Verdict $dir
    } catch { $v = "test error: $($_.Exception.Message)" }
    Test ($v -match "^refused: .*$why") "package: $name ($v)"
}

try {
    $null = New-Item -ItemType Directory -Path $root
    $exists = (Test-Path (Join-Path $scripts 'Test-ReleasePackage.ps1')) -and (Test-Path (Join-Path $scripts 'New-ReleasePackage.ps1'))
    if (-not $exists) { Test $false 'package: nothing checks the package' }
    else {
        $dir = New-Package
        $want = "ok $(Sha (Join-Path $dir 'Vitals.exe')) $(Sha (Join-Path $dir $zipName))"
        Test ((Get-Verdict $dir) -ceq $want) 'package: a correct one is accepted and gives both checksums'
        Test ([IO.File]::ReadAllText((Join-Path $dir 'SHA256SUMS.txt')) -ceq (Good-Sums $dir)) 'package: SHA256SUMS.txt keeps its format'
        $sums = Sha (Join-Path $dir 'SHA256SUMS.txt')
        Test ((Get-Verdict $dir @{ SumsHash = $sums }) -ceq $want) 'package: the checksum handed over by the package job is accepted'
        Test ((Get-Verdict $dir @{ SumsHash = '' }) -match 'refused: .*package job') 'package: an empty handed-over checksum is refused'
        Test ((Get-Verdict $dir @{ SumsHash = '0' * 64 }) -match 'refused: .*package job') 'package: another handed-over checksum is refused'

        Refuses 'changed EXE' 'Vitals\.exe does not match' { $exe[1000] = $exe[1000] -bxor 1; [IO.File]::WriteAllBytes("$dir\Vitals.exe", $exe) }
        Refuses 'changed ZIP' "$zipName does not match" { [IO.File]::AppendAllText("$dir\$zipName", 'x') }
        Refuses 'missing EXE' 'files' { [IO.File]::Delete("$dir\Vitals.exe") }
        Refuses 'missing ZIP' 'files' { [IO.File]::Delete("$dir\$zipName") }
        Refuses 'missing SHA256SUMS.txt' 'files' { [IO.File]::Delete("$dir\SHA256SUMS.txt") }
        Refuses 'an extra file' 'files' { [IO.File]::WriteAllText("$dir\notes.txt", 'x') }
        Refuses 'ZIP of another tag' 'files' { [IO.File]::Move("$dir\$zipName", "$dir\Vitals-PC-v9.8.6.zip") }
        Refuses 'no record of the EXE' 'exactly two' { Set-Sums $dir (Line $dir 1) }
        Refuses 'no record of the ZIP' 'exactly two' { Set-Sums $dir (Line $dir 0) }
        Refuses 'empty record file' 'exactly two' { Set-Sums $dir '' }
        Refuses 'EXE recorded twice' 'exactly two' { Set-Sums $dir ((Line $dir 0) + (Good-Sums $dir)) }
        Refuses 'EXE recorded twice instead of the ZIP' 'exactly once' { Set-Sums $dir ((Line $dir 0) + (Line $dir 0)) }
        Refuses 'EXE recorded twice, the second one wrong' 'exactly two' { Set-Sums $dir ((Good-Sums $dir) + ('0' * 64) + "  Vitals.exe`n") }
        Refuses 'a record of another file' 'exactly two' { Set-Sums $dir ((Good-Sums $dir) + ('0' * 64) + "  other.exe`n") }
        Refuses 'a record of another tag' 'exactly once' { Set-Sums $dir (Good-Sums $dir).Replace($tag, 'v9.8.6') }
        Refuses 'exchanged checksums' 'does not match' { $a = Sha "$dir\Vitals.exe"; $b = Sha "$dir\$zipName"; Set-Sums $dir "$b  Vitals.exe`n$a  $zipName`n" }
        Refuses 'a short checksum' 'not a checksum line' { Set-Sums $dir (Good-Sums $dir).Substring(1) }
        Refuses 'Windows line ends' 'not a checksum line' { Set-Sums $dir (Good-Sums $dir).Replace("`n", "`r`n") }
        Refuses 'a byte order mark' 'not a checksum line' { [IO.File]::WriteAllText("$dir\SHA256SUMS.txt", (Good-Sums $dir), (New-Object Text.UTF8Encoding $true)) }
        Refuses 'ZIP with another EXE' 'not the released' { $other = [byte[]]$exe.Clone(); $other[5] = $other[5] -bxor 1; Set-Zip $dir 'Vitals.exe' (, $other) }
        Refuses 'ZIP with a shorter EXE' 'not the released' { Set-Zip $dir 'Vitals.exe' (, [byte[]]$exe[0..999]) }
        Refuses 'ZIP with a second file' 'exactly one' { Set-Zip $dir 'Vitals.exe', 'readme.txt' ($exe, [byte[]](1, 2)) }
        Refuses 'ZIP with the EXE twice' 'exactly one' { Set-Zip $dir 'Vitals.exe', 'Vitals.exe' ($exe, $exe) }
        Refuses 'ZIP with the EXE in a folder' 'only Vitals\.exe' { Set-Zip $dir 'x/Vitals.exe' (, $exe) }
        Refuses 'ZIP with another name' 'only Vitals\.exe' { Set-Zip $dir 'vitals.exe' (, $exe) }
        Refuses 'empty ZIP' 'exactly one' { Set-Zip $dir @() @() }
        Refuses 'a file that is no ZIP' 'cannot be read' { [IO.File]::WriteAllText("$dir\$zipName", 'no zip'); Set-Sums $dir (Good-Sums $dir) }
        Refuses 'a cut ZIP' 'cannot be read' { $z = [IO.File]::ReadAllBytes("$dir\$zipName"); [IO.File]::WriteAllBytes("$dir\$zipName", [byte[]]$z[0..($z.Length - 40)]); Set-Sums $dir (Good-Sums $dir) }
    }

    # ---- both jobs, step by step as GitHub runs them: a failing step ends the job

    function Invoke-Steps([object[]]$steps, [string]$cwd, [hashtable]$environment) {
        $file = Join-Path $cwd 'step.ps1'; $shell = (Get-Process -Id $PID).Path
        foreach ($k in $environment.Keys) { [Environment]::SetEnvironmentVariable($k, $environment[$k]) }
        try {
            foreach ($step in $steps) {
                # "gh" only writes down what it was asked to do.
                $code = "`$ErrorActionPreference = 'stop'`nfunction gh { [IO.File]::AppendAllText('$cwd\gh.txt', (`$args -join '|') + [char]10); `$global:LASTEXITCODE = 0 }`n" + $step.Run
                [IO.File]::WriteAllText($file, $code, (New-Object Text.UTF8Encoding $true))
                $p = Start-Process -FilePath $shell -ArgumentList "-NoProfile -ExecutionPolicy Bypass -Command `". '$file'`"" -WorkingDirectory $cwd -PassThru -Wait -WindowStyle Hidden
                if ($p.ExitCode) { return "stopped at '$($step.Name)'" }
            }
            'done'
        } finally { foreach ($k in $environment.Keys) { [Environment]::SetEnvironmentVariable($k, $null) } }
    }
    $packSteps = @(Get-Steps $package | Where-Object { $_.Run -match 'ReleasePackage\.ps1' })
    $pubSteps = @(Get-Steps $publish | Where-Object { $_.Run })
    Test ($pubSteps.Count -gt 1 -and $pubSteps[-1].Run -match 'gh release create' -and [regex]::Matches($release, 'gh release').Count -eq 1) 'release: publishing is the last step and has a check before it'
    Test ($pubSteps.Count -gt 0 -and [regex]::Matches($release, 'GH_TOKEN').Count -eq 1 -and $pubSteps[-1].Text -match 'GH_TOKEN') 'release: only the publishing step gets the token'
    function Invoke-Release([scriptblock]$between) {
        $script:n++; $cwd = Join-Path $root "r$($script:n)"; $null = New-Item -ItemType Directory -Path "$cwd\.github"
        Copy-Item -LiteralPath $scripts -Destination "$cwd\.github\scripts" -Recurse
        $bytes = New-Object byte[] 230000; (New-Object Random $script:n).NextBytes($bytes); [IO.File]::WriteAllBytes("$cwd\Vitals.exe", $bytes)
        [IO.File]::WriteAllText("$cwd\output.txt", '')
        $a = Invoke-Steps $packSteps $cwd @{ TAG = $tag; GITHUB_OUTPUT = "$cwd\output.txt" }
        $hash = [regex]::Match([IO.File]::ReadAllText("$cwd\output.txt"), '(?m)^sums=([0-9a-f]{64})\r?$').Groups[1].Value
        $dir = "$cwd\dist"; . $between
        $b = Invoke-Steps $pubSteps $cwd @{ TAG = $tag; SUMS_SHA256 = $hash; GH_TOKEN = 'test'; GH_REPO = 'test/test' }
        $gh = if (Test-Path "$cwd\gh.txt") { [IO.File]::ReadAllText("$cwd\gh.txt") } else { '' }
        New-Object psobject -Property @{ Package = $a; Publish = $b; Hash = $hash; Dir = $dir; Gh = $gh }
    }
    if ($exists -and $packSteps.Count -and $pubSteps.Count -gt 1) {
        $r = Invoke-Release { }
        Test ($r.Package -eq 'done' -and $r.Publish -eq 'done' -and $r.Hash) "run: a correct package goes through ($($r.Package), $($r.Publish))"
        $wanted = "release|create|$tag|", "|dist/$zipName|", '|dist/Vitals.exe|', '|dist/SHA256SUMS.txt|', (Sha "$($r.Dir)\Vitals.exe"), (Sha "$($r.Dir)\$zipName"), "|--title|Vitals PC $tag Beta|", '|--generate-notes'
        Test (@($wanted | Where-Object { -not $r.Gh.Replace('\', '/').Contains($_) }).Count -eq 0) 'run: the release has the three files, both checksums, its title and generated notes'
        $r = Invoke-Release { $b = [IO.File]::ReadAllBytes("$dir\Vitals.exe"); $b[9] = $b[9] -bxor 1; [IO.File]::WriteAllBytes("$dir\Vitals.exe", $b) }
        Test ($r.Package -eq 'done' -and $r.Publish -like 'stopped*' -and -not $r.Gh) "run: an EXE changed between the jobs is not published ($($r.Publish))"
        $r = Invoke-Release { $exe = [byte[]](1..200); [IO.File]::WriteAllBytes("$dir\Vitals.exe", $exe); Set-Zip $dir 'Vitals.exe' (, $exe) }
        Test ($r.Package -eq 'done' -and $r.Publish -like 'stopped*' -and -not $r.Gh) "run: a consistent package that is not the tested one is not published ($($r.Publish))"
        $r = Invoke-Release { [IO.File]::Delete("$dir\SHA256SUMS.txt") }
        Test ($r.Package -eq 'done' -and $r.Publish -like 'stopped*' -and -not $r.Gh) "run: without SHA256SUMS.txt nothing is published ($($r.Publish))"
    } else { Test $false 'run: the two jobs cannot be run' }
} finally {
    if (Test-Path -LiteralPath $root) { [IO.Directory]::Delete($root, $true) }
}
Write-Host "Release checks passed=$script:passed failed=$script:failed"
if ($script:failed) { exit 1 }
