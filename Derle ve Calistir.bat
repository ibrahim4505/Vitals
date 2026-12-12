@echo off
setlocal EnableExtensions DisableDelayedExpansion
title Vitals PC - Derle ve Calistir
pushd "%~dp0" || goto :error
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy RemoteSigned -Command "$ErrorActionPreference='Stop'; $running=Get-Process -Name Vitals -ErrorAction SilentlyContinue; if ($running) { Write-Host 'Vitals acik. Hakkinda > Uygulamadan Cik ile kapat. Derleme otomatik devam edecek.'; $running | Wait-Process }; & '.\build.ps1'; if (-not (Test-Path -LiteralPath '.\Vitals.exe' -PathType Leaf)) { throw 'Vitals.exe bulunamadi.' }; Start-Process -FilePath '.\Vitals.exe'"
if errorlevel 1 goto :error
popd
exit /b 0

:error
echo.
echo Vitals PC baslatilamadi. Yukaridaki hata mesajini kontrol et.
pause
exit /b 1
