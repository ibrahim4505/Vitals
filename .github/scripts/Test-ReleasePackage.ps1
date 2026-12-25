# Throws unless the folder is exactly one release: the EXE, a ZIP with only that EXE, and a matching SHA256SUMS.txt.
# Returns the two verified checksums. -SumsHash: SHA-256 of SHA256SUMS.txt as the package job saw it.
param([Parameter(Mandatory = $true)][string]$Folder, [Parameter(Mandatory = $true)][string]$Tag, [string]$SumsHash)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$dir = (Resolve-Path -LiteralPath $Folder).ProviderPath
$zipName = "Vitals-PC-$Tag.zip"
$sums = Join-Path $dir 'SHA256SUMS.txt'
$found = @(Get-ChildItem -LiteralPath $dir -Force | ForEach-Object { $_.Name } | Sort-Object)
$expected = @('SHA256SUMS.txt', 'Vitals.exe', $zipName | Sort-Object)
if (($found -join '|') -cne ($expected -join '|')) { throw "Wrong files in the package: $($found -join ', ')" }

if ($PSBoundParameters.ContainsKey('SumsHash') -and (Get-FileHash -LiteralPath $sums -Algorithm SHA256).Hash.ToLowerInvariant() -cne $SumsHash) {
    throw 'SHA256SUMS.txt is not the one of the package job'
}

# Read as bytes: a byte order mark or another line end is a difference, too.
$lines = @([Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($sums)).Split("`n"))
if ($lines.Count -ne 3 -or $lines[2] -cne '') { throw "SHA256SUMS.txt must have exactly two records" }
$recorded = @{}
foreach ($line in $lines[0..1]) {
    if ($line -cnotmatch '\A([0-9a-f]{64})  ([^\r]+)\z') { throw "SHA256SUMS.txt: not a checksum line: $line" }
    $recorded[$Matches[2]] = $Matches[1]
}
foreach ($name in 'Vitals.exe', $zipName) {
    if ($recorded.Keys -cnotcontains $name) { throw "SHA256SUMS.txt must have $name exactly once" }
    if ((Get-FileHash -LiteralPath (Join-Path $dir $name) -Algorithm SHA256).Hash.ToLowerInvariant() -cne $recorded[$name]) { throw "$name does not match SHA256SUMS.txt" }
}

$exeLength = (Get-Item -LiteralPath (Join-Path $dir 'Vitals.exe')).Length
$inside = $null
try { $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $dir $zipName)) } catch { throw "$zipName cannot be read: $($_.Exception.Message)" }
try {
    try { $entries = @($zip.Entries) } catch { throw "$zipName cannot be read: $($_.Exception.Message)" }
    if ($entries.Count -ne 1) { throw "$zipName must have exactly one file, it has $($entries.Count)" }
    if ($entries[0].FullName -cne 'Vitals.exe') { throw "$zipName must have only Vitals.exe, it has $($entries[0].FullName)" }
    if ($entries[0].Length -eq $exeLength) {
        try {
            $stream = $entries[0].Open()
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $inside = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() } finally { $sha.Dispose(); $stream.Dispose() }
        } catch { throw "$zipName cannot be read: $($_.Exception.Message)" }
    }
    if ($inside -cne $recorded['Vitals.exe']) { throw "Vitals.exe in $zipName is not the released Vitals.exe" }
} finally { $zip.Dispose() }

New-Object psobject -Property @{ Exe = $recorded['Vitals.exe']; Zip = $recorded[$zipName]; ZipName = $zipName }
