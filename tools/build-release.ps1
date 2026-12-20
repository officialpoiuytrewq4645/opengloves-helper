# Builds a release: self-contained app + the SteamVR driver -> out\OpenGlovesHelper-Setup-<version>.exe (+ a zip).
#   tools\build-release.ps1 -Version 0.9.1 [-DriverFolder <built opengloves_helper folder>]
# The driver comes from the opengloves-helper-driver repo (build it there first: build-driver.bat).
param(
    [string] $Version = "0.9.1",
    [string] $DriverFolder = "$PSScriptRoot\..\..\opengloves-driver\builds\ci-default\driver\opengloves_helper",
    [string] $InnoCompiler = "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$ErrorActionPreference = "Stop"
$root = Resolve-Path "$PSScriptRoot\.."
$out = Join-Path $root "out"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force "$out\app", "$out\driver" | Out-Null

if (-not (Test-Path "$DriverFolder\bin\win64\driver_opengloves_helper.dll")) { throw "No built driver at $DriverFolder" }
if (-not (Test-Path $InnoCompiler)) { throw "Inno Setup not found at $InnoCompiler (winget install JRSoftware.InnoSetup)" }

& "$PSScriptRoot\sync-firmware.ps1"

dotnet publish "$root\src\OpenGlovesHelper" -c Release -r win-x64 --self-contained true -p:Version=$Version -o "$out\app"
if ($LASTEXITCODE -ne 0) { throw "publish failed" }
Copy-Item $DriverFolder "$out\driver\opengloves_helper" -Recurse

& $InnoCompiler "/DAppVersion=$Version" "/DSourceDir=$out" "/DOutputDir=$out" "$root\installer\OpenGlovesHelper.iss"
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed" }

# portable zip for people who'd rather not run an installer
Compress-Archive -Path "$out\app", "$out\driver" -DestinationPath "$out\OpenGlovesHelper-$Version-portable.zip"
Get-ChildItem $out -File | Select-Object Name, @{ n = "MB"; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize
