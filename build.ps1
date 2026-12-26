$ErrorActionPreference = "Stop"

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "csc.exe bulunamadi: $csc"
}

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$outExe = Join-Path $root "Vitals.exe"
$iconPath = Join-Path $root "src\res\Vitals.ico"
$sources = @(
    (Join-Path $root "src\UiText.cs"),
    (Join-Path $root "src\VitalsTheme.cs"),
    (Join-Path $root "src\Settings.cs"),
    (Join-Path $root "src\AdminRestartPolicy.cs"),
    (Join-Path $root "src\PawnIoRapl.cs"),
    (Join-Path $root "src\PawnIoRamTemp.cs"),
    (Join-Path $root "src\PawnIoPchTemp.cs"),
    (Join-Path $root "src\AsusAcpiFanReader.cs"),
    (Join-Path $root "src\PawnIoSuperIoFan.cs"),
    (Join-Path $root "src\PawnIoLaptopEcFan.cs"),
    (Join-Path $root "src\NvApiFanReader.cs"),
    (Join-Path $root "src\UniversalFanReader.cs"),
    (Join-Path $root "src\AmdAdlReader.cs"),
    (Join-Path $root "src\IntelIgclReader.cs"),
    (Join-Path $root "src\NativeSensors.cs"),
    (Join-Path $root "src\FpsTracker.cs"),
    (Join-Path $root "src\GameSessionTracker.cs"),
    (Join-Path $root "src\TrayIconRenderer.cs"),
    (Join-Path $root "src\TaskbarWidgetForm.cs"),
    (Join-Path $root "src\OverlayForm.cs"),
    (Join-Path $root "src\PanelDashboardLayouts.cs"),
    (Join-Path $root "src\HardwareReport.cs"),
    (Join-Path $root "src\UpdateChecker.cs"),
    (Join-Path $root "src\UpdateInstaller.cs"),
    (Join-Path $root "src\SignedRelease.cs"),
    (Join-Path $root "src\MiniPanelForm.cs"),
    (Join-Path $root "src\Program.cs")
)

$resourceNames = @(
    "IntelMSR.bin", "AMDFamily17.bin", "SmbusI801.bin", "SmbusPIIX4.bin",
    "IntelPCHThermal.bin", "LpcIO.bin", "DellSMM.bin", "LpcACPIEC.bin"
)
$resourcePaths = foreach ($name in $resourceNames) { Join-Path $root "src\res\$name" }

function Find-VitalsGit {
    $command = Get-Command git -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { return $command.Source }
    if (-not $env:LOCALAPPDATA) { return }
    $desktop = Join-Path $env:LOCALAPPDATA "GitHubDesktop"
    if (-not (Test-Path -LiteralPath $desktop -PathType Container)) { return }
    $versions = Get-ChildItem -LiteralPath $desktop -Directory -Filter "app-*" |
        Where-Object { $_.Name -match '^app-\d+\.\d+\.\d+(\.\d+)?$' } |
        Sort-Object { [version]$_.Name.Substring(4) } -Descending
    foreach ($version in $versions) {
        $candidate = Join-Path $version.FullName "resources\app\git\cmd\git.exe"
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
}

# Stamp the compiled code once. Never query Git or the filesystem from the report.
function Get-VitalsBuildId {
    if (Test-Path -LiteralPath (Join-Path $root ".git")) {
        try {
            $gitExe = Find-VitalsGit
            if ($gitExe) {
                $revision = & $gitExe -C $root rev-parse --verify HEAD 2>$null
                if ($LASTEXITCODE -eq 0 -and $revision -cmatch '^[0-9a-f]{40}([0-9a-f]{24})?$') {
                    $changes = & $gitExe -C $root status --porcelain --untracked-files=normal -- src build.ps1 2>$null
                    if ($LASTEXITCODE -eq 0 -and -not $changes) {
                        return "git-" + $revision.Substring(0, 12)
                    }
                }
            }
        } catch {
            # A source archive or a restricted repository can still be built.
        }
    }

    # Hash input bytes in build order, excluding paths, usernames and timestamps.
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $inputs = $sources + @($PSCommandPath, $iconPath) + $resourcePaths
        $digests = foreach ($inputFile in $inputs) {
            [BitConverter]::ToString($sha.ComputeHash([IO.File]::ReadAllBytes($inputFile)))
        }
        $digest = $sha.ComputeHash([Text.Encoding]::ASCII.GetBytes(($digests -join "")))
        return "src-" + [BitConverter]::ToString($digest, 0, 6).Replace("-", "").ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }
}

$buildId = Get-VitalsBuildId
Write-Host "Vitals build: $buildId"
$stamp = Join-Path ([IO.Path]::GetTempPath()) ("Vitals-" + [Guid]::NewGuid().ToString("N") + ".cs")
$resTemp = Join-Path ([IO.Path]::GetTempPath()) ("VitalsRes-" + [Guid]::NewGuid().ToString("N"))
try {
    [void](New-Item -ItemType Directory -Path $resTemp -Force)
    $resourceArgs = foreach ($path in $resourcePaths) {
        $name = [IO.Path]::GetFileName($path)
        $outDeflate = Join-Path $resTemp ($name + ".deflate")
        $rawBytes = [IO.File]::ReadAllBytes($path)
        $fs = [IO.File]::Create($outDeflate)
        try {
            $ds = New-Object IO.Compression.DeflateStream($fs, [IO.Compression.CompressionLevel]::Optimal, $true)
            try { $ds.Write($rawBytes, 0, $rawBytes.Length) } finally { $ds.Dispose() }
        } finally {
            $fs.Dispose()
        }
        "/resource:$outDeflate,TempPulse.$name.deflate"
    }
    $code = 'namespace TempPulse { internal static partial class HardwareReport { static partial void ReadBuildId(ref string id) { id = "' + $buildId + '"; } } }'
    [IO.File]::WriteAllText($stamp, $code, [Text.Encoding]::ASCII)
    $sources += $stamp
    Write-Host "Vitals derleniyor..."
    & $csc `
        /nologo `
        /target:winexe `
        /platform:x64 `
        /optimize+ `
        /utf8output `
        /codepage:65001 `
        "/win32icon:$iconPath" `
        "/out:$outExe" `
        $resourceArgs `
        /reference:System.dll `
        /reference:System.Core.dll `
        /reference:System.Drawing.dll `
        /reference:System.Windows.Forms.dll `
        /reference:System.Management.dll `
        /reference:System.IO.Compression.dll `
        $sources

    if ($LASTEXITCODE -ne 0) {
        throw "Derleme basarisiz oldu (ExitCode=$LASTEXITCODE)"
    }
} finally {
    if (Test-Path -LiteralPath $stamp) { Remove-Item -LiteralPath $stamp -Force }
    if (Test-Path -LiteralPath $resTemp) { Remove-Item -LiteralPath $resTemp -Recurse -Force }
}

$info = Get-Item $outExe
Write-Host ("Basarili! -> {0} ({1:N1} KB)" -f $info.FullName, ($info.Length / 1024))
