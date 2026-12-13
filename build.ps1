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
    (Join-Path $root "src\TrayIconRenderer.cs"),
    (Join-Path $root "src\TaskbarWidgetForm.cs"),
    (Join-Path $root "src\OverlayForm.cs"),
    (Join-Path $root "src\PanelDashboardLayouts.cs"),
    (Join-Path $root "src\HardwareReport.cs"),
    (Join-Path $root "src\MiniPanelForm.cs"),
    (Join-Path $root "src\Program.cs")
)

$resIntel = ("/resource:" + (Join-Path $root "src\res\IntelMSR.bin") + ",TempPulse.IntelMSR.bin")
$resAmd = ("/resource:" + (Join-Path $root "src\res\AMDFamily17.bin") + ",TempPulse.AMDFamily17.bin")
$resI801 = ("/resource:" + (Join-Path $root "src\res\SmbusI801.bin") + ",TempPulse.SmbusI801.bin")
$resPiix4 = ("/resource:" + (Join-Path $root "src\res\SmbusPIIX4.bin") + ",TempPulse.SmbusPIIX4.bin")
$resPch = ("/resource:" + (Join-Path $root "src\res\IntelPCHThermal.bin") + ",TempPulse.IntelPCHThermal.bin")
$resLpc = ("/resource:" + (Join-Path $root "src\res\LpcIO.bin") + ",TempPulse.LpcIO.bin")
$resDell = ("/resource:" + (Join-Path $root "src\res\DellSMM.bin") + ",TempPulse.DellSMM.bin")
$resAcpiEc = ("/resource:" + (Join-Path $root "src\res\LpcACPIEC.bin") + ",TempPulse.LpcACPIEC.bin")

Write-Host "Vitals derleniyor..."
& $csc `
    /nologo `
    /target:winexe `
    /platform:x64 `
    /optimize+ `
    /utf8output `
    "/win32icon:$iconPath" `
    "/out:$outExe" `
    $resIntel `
    $resAmd `
    $resI801 `
    $resPiix4 `
    $resPch `
    $resLpc `
    $resDell `
    $resAcpiEc `
    /reference:System.dll `
    /reference:System.Core.dll `
    /reference:System.Drawing.dll `
    /reference:System.Windows.Forms.dll `
    /reference:System.Management.dll `
    $sources

if ($LASTEXITCODE -ne 0) {
    throw "Derleme basarisiz oldu (ExitCode=$LASTEXITCODE)"
}

$info = Get-Item $outExe
Write-Host ("Basarili! -> {0} ({1:N1} KB)" -f $info.FullName, ($info.Length / 1024))
