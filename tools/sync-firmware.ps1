# Copies the OpenGloves Helper firmware from the lucidgloves fork (branch helper-firmware) into firmware\, which the
# app ships next to its exe for "Port my firmware". Run after changing the firmware.
param([string] $FirmwareRepository = "$PSScriptRoot\..\..\lucidgloves")
$source = Join-Path $FirmwareRepository "firmware\lucidgloves-firmware"
$target = Join-Path $PSScriptRoot "..\firmware\lucidgloves-firmware"
if (-not (Test-Path "$source\lucidgloves-firmware.ino")) { throw "no firmware at $source" }
New-Item -ItemType Directory -Force $target | Out-Null
Get-ChildItem $target -File | Remove-Item
Get-ChildItem $source -File | Where-Object { $_.Extension -in '.ino', '.h' -or $_.Name -in 'LICENSE', 'README.md' } | Copy-Item -Destination $target
"synced $((Get-ChildItem $target -File).Count) files from $source"
