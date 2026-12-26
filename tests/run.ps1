$ErrorActionPreference = "Stop"
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$sources = (Get-ChildItem "$PSScriptRoot\..\src\*.cs").FullName
$replays = @(
    (Join-Path $PSScriptRoot "UpdaterChecks.cs"),
    (Join-Path $PSScriptRoot "SignedReleaseChecks.cs"),
    (Join-Path $PSScriptRoot "Hardware\HardwareReplay.cs"),
    (Join-Path $PSScriptRoot "Hardware\Profiles.cs")
)
$out = Join-Path $env:TEMP ("VitalsChecks-" + [Guid]::NewGuid() + ".exe")
try {
    & $csc /nologo /codepage:65001 /platform:x64 /main:Checks /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll /r:System.IO.Compression.dll "/out:$out" $sources "$PSScriptRoot\Checks.cs" $replays
    if ($LASTEXITCODE) { throw "Test build failed" }
    $env:VITALS_REPO_ROOT = (Resolve-Path "$PSScriptRoot\..").Path
    & $out
    if ($LASTEXITCODE) { throw "Tests failed" }
} finally {
    if (Test-Path $out) { Remove-Item -LiteralPath $out }
}
