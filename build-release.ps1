# Builds the PopCoop release folder: PopCoop.Launcher.exe + payload (BepInEx + plugin).
# The launcher is the installer: first run asks for the game exe, then sets itself up and shows
# the Host/Join screen. No terminal, no extra downloads.
#
#   powershell -ExecutionPolicy Bypass -File build-release.ps1 -Version 0.1.0
#   powershell -ExecutionPolicy Bypass -File build-release.ps1 -FrameworkDependent   # smaller
#
# Output: release\PopCoop-<version>.zip
param(
    [string]$Version = '0.1.0',
    [switch]$FrameworkDependent
)

$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$dotnet = Join-Path $root 'tools\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

$releaseDir = Join-Path $root 'release'
$stage = Join-Path $releaseDir ("PopCoop-$Version")
$zip = Join-Path $releaseDir ("PopCoop-$Version.zip")

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null

Write-Host 'Building the plugin...'
& $dotnet build (Join-Path $root 'src\PopCoop.Loader\PopCoop.Loader.csproj') -c Release --verbosity minimal
if ($LASTEXITCODE -ne 0) { throw 'Plugin build failed.' }

$pluginOut = Join-Path $root 'src\PopCoop.Loader\bin\Release\net6.0'
$payload = Join-Path $stage 'payload'
$pluginStage = Join-Path $payload 'plugin'
New-Item -ItemType Directory -Force -Path $pluginStage | Out-Null
Copy-Item (Join-Path $pluginOut 'PopCoop.*.dll') $pluginStage -Force

Write-Host 'Bundling BepInEx 6.0.0-pre.2...'
$bepDir = Join-Path $root 'tools\bepinex-pre2'
$bep = if (Test-Path $bepDir) { Get-ChildItem $bepDir -Filter '*.zip' | Select-Object -First 1 } else { $null }
if (-not $bep) { throw 'BepInEx pre.2 zip not found under tools\bepinex-pre2. Add it before packaging.' }
$bepStage = Join-Path $payload 'bepinex'
New-Item -ItemType Directory -Force -Path $bepStage | Out-Null
Copy-Item $bep.FullName $bepStage -Force

Write-Host 'Publishing the launcher (the installer)...'
$publish = @(
    'publish', (Join-Path $root 'src\PopCoop.Launcher\PopCoop.Launcher.csproj'),
    '-c', 'Release', '-r', 'win-x64', '-o', $stage
)
if ($FrameworkDependent) {
    $publish += @('--self-contained', 'false')
} else {
    $publish += @(
        '--self-contained', 'true',
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true'
    )
}
$publish += @('-p:DebugType=None', '-p:DebugSymbols=false')
& $dotnet @publish
if ($LASTEXITCODE -ne 0) { throw 'Launcher publish failed.' }
Get-ChildItem $stage -Filter '*.pdb' -ErrorAction SilentlyContinue | Remove-Item -Force

# steam_api64.dll is a native dependency; make sure it sits next to the exe even when the
# single-file publish would otherwise hide it.
Copy-Item (Join-Path $root 'src\PopCoop.Launcher\lib\steam_api64.dll') $stage -Force
Copy-Item (Join-Path $root 'src\PopCoop.Launcher\lib\steam_appid.txt') $stage -Force

$readme = @"
PopCoop $Version - co-op for Prince of Persia: The Lost Crown
==============================================================

Both players need the SAME game build (1.4.3+TU16.421692.3046900).

Setup (one time)
----------------
1. Run PopCoop.Launcher.exe.
2. Browse to the folder that contains TheLostCrown.exe.
3. Press "Set up and continue". The launcher installs BepInEx 6.0.0-pre.2 and
   the mod itself. There is no terminal and no other download.
4. It then shows the Host / Join screen.

Play
----
Host: choose Host, press Play. Share the address shown.
Join: choose Join, enter the host address, press Play.

Playing across town
-------------------
- Tailscale or ZeroTier on both PCs (recommended): join the same tailnet/network
  and use the host's virtual address shown in the launcher.
- Or forward UDP 27015 (game) and TCP 27016 (save) to the host and join the
  public IP.

No game files are included. BepInEx is LGPL-2.1; its license is inside
payload\bepinex\*.zip.
"@
$readme | Set-Content (Join-Path $stage 'README.txt') -Encoding utf8

$manifest = @{
    name          = 'PopCoop'
    version       = $Version
    built         = (Get-Date).ToString('o')
    gameExeSha256 = '447BC0A6FB6B36E70F23DE9B6E9E4D8DDE128C2EA1427E93F69AC6B4997B0ED8'
    gameBuild     = '1.4.3+TU16.421692.3046900'
    bepinex       = $bep.Name
    launcher      = if ($FrameworkDependent) { 'framework-dependent (.NET 8 Desktop Runtime)' } else { 'self-contained win-x64' }
} | ConvertTo-Json
$manifest | Set-Content (Join-Path $stage 'manifest.json') -Encoding utf8

Write-Host 'Compressing...'
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path $stage -DestinationPath $zip -CompressionLevel Optimal

$size = (Get-Item $zip).Length / 1MB
Write-Host ''
Write-Host ("Package: {0}  ({1:N1} MB)" -f $zip, $size)
Write-Host 'Send that zip to your friend. They extract it and run PopCoop.Launcher.exe.'
