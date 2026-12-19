$ErrorActionPreference = 'Stop'

$packageDirectory = Join-Path $PSScriptRoot 'PackageParts'
$partFiles = @(Get-ChildItem -LiteralPath $packageDirectory -Filter '*.b64' | Sort-Object Name)
if ($partFiles.Count -eq 0) { throw "No VoxelForge package parts found in $packageDirectory" }

$builder = [System.Text.StringBuilder]::new()
foreach ($part in $partFiles) { [void]$builder.Append((Get-Content -LiteralPath $part.FullName -Raw).Trim()) }
try { $archiveBytes = [Convert]::FromBase64String($builder.ToString()) }
catch { throw "The VoxelForge package parts are incomplete or corrupted: $($_.Exception.Message)" }

$archivePath = Join-Path $PSScriptRoot 'VoxelForge_1.5.54_Source.zip'
[System.IO.File]::WriteAllBytes($archivePath, $archiveBytes)
$sourceDirectory = Join-Path $PSScriptRoot 'Source'
if (Test-Path -LiteralPath $sourceDirectory) { Remove-Item -LiteralPath $sourceDirectory -Recurse -Force }
New-Item -ItemType Directory -Path $sourceDirectory | Out-Null
Expand-Archive -LiteralPath $archivePath -DestinationPath $sourceDirectory -Force
Write-Host "VoxelForge 1.5.54 source restored to: $sourceDirectory"
