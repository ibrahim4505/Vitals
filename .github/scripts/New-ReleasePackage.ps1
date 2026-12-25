# Puts the built EXE, its ZIP and SHA256SUMS.txt into a new folder: exactly the files of a release.
param([Parameter(Mandatory = $true)][string]$Exe, [Parameter(Mandatory = $true)][string]$Tag, [Parameter(Mandatory = $true)][string]$Folder)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Folder) { throw "$Folder already exists" }
$dir = (New-Item -ItemType Directory -Path $Folder).FullName
$out = Join-Path $dir 'Vitals.exe'
$zip = "Vitals-PC-$Tag.zip"
Copy-Item -LiteralPath $Exe -Destination $out
Compress-Archive -LiteralPath $out -DestinationPath (Join-Path $dir $zip) -CompressionLevel Optimal
$exeHash = (Get-FileHash -LiteralPath $out -Algorithm SHA256).Hash.ToLowerInvariant()
$zipHash = (Get-FileHash -LiteralPath (Join-Path $dir $zip) -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText((Join-Path $dir 'SHA256SUMS.txt'), "$exeHash  Vitals.exe`n$zipHash  $zip`n", (New-Object Text.UTF8Encoding $false))
Get-ChildItem -LiteralPath $dir | Select-Object Name, Length
