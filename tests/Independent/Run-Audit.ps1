# Windows PowerShell 5.1 or PowerShell 7, x64, no elevation required.
param([Parameter(Mandatory=$true)][string]$Repo)
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path -LiteralPath $Repo).Path
$source = Join-Path $repoRoot 'src'
$native = Join-Path $source 'NativeSensors.cs'
$runner = Join-Path $PSScriptRoot 'Audit.cs'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $csc)) { throw 'Requires x64 Windows .NET Framework C# compiler.' }
$map = 'VitalsAudit_' + [Guid]::NewGuid().ToString('N')
$tmp = Join-Path ([IO.Path]::GetTempPath()) $map
$prevMap = $env:VITALS_TEST_MAP
$null = New-Item -ItemType Directory -Path $tmp
$rc = 2
Push-Location -LiteralPath $tmp
try {
    $env:VITALS_TEST_MAP = $map
    $text = [IO.File]::ReadAllText($native)
    $text = $text.Replace('Global\HWiNFO_SENS_SM2',$map).Replace('Global\\HWiNFO_SENS_SM2',$map).Replace('MAHMSharedMemory',($map + '_M'))
    if ($text.Contains('HWiNFO_SENS_SM2') -or !$text.Contains($map)) { throw 'Shared memory naming has changed. Review the harness first.' }
    $copy = Join-Path $tmp 'NativeSensors.cs'
    [IO.File]::WriteAllText($copy,$text,[Text.Encoding]::UTF8)
    $sources = @(Get-ChildItem -LiteralPath $source -Filter '*.cs' -File | Where-Object { $_.Name -ne 'NativeSensors.cs' } | ForEach-Object { $_.FullName })
    $exe = Join-Path $tmp 'review.exe'
    Write-Output ('NativeSensors SHA256 = ' + (Get-FileHash -LiteralPath $native -Algorithm SHA256).Hash)
    & $csc /nologo /codepage:65001 /optimize+ /platform:x64 /main:VitalsReview /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll /r:System.IO.Compression.dll "/out:$exe" $sources $copy $runner
    if ($LASTEXITCODE -ne 0) { throw 'Compilation failed. Check changed internal API names.' }
    $null = New-Item -ItemType File -Path (Join-Path $tmp 'isolated.flag')
    & $exe
    $rc = $LASTEXITCODE
} finally {
    Pop-Location
    $env:VITALS_TEST_MAP = $prevMap
    Remove-Item -LiteralPath $tmp -Recurse -Force
}
exit $rc
