$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$ver = '2.8.0'
$modId = 'WatchProbe'

dotnet build "$root\src\$modId" -c Release -v q --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }

$out = Join-Path $root "dist\$modId"
New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item "$root\src\$modId\bin\Release\netstandard2.0\$modId.dll" $out -Force
Copy-Item "$root\src\$modId\$modId.json" $out -Force
Copy-Item "$root\icon.png" $out -Force

$stage = Join-Path $root 'dist\_pack'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
$packDir = Join-Path $stage $modId
New-Item -ItemType Directory -Force $packDir | Out-Null
Copy-Item "$out\*" $packDir -Force

$zip = Join-Path $root "dist\$modId-$ver.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path $packDir -DestinationPath $zip
Remove-Item $stage -Recurse -Force

Write-Host "OK -> $out"
Get-ChildItem $out | Select-Object Name, Length | Format-Table -AutoSize
Write-Host "ZIP -> $zip"
