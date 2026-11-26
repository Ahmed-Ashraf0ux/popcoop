# Installs PopCoop into a Prince of Persia: The Lost Crown folder.
#
# Release package layout (built by build-release.ps1):
#   install.ps1, install.cmd, manifest.json, bepinex\<BepInEx pre.2>.zip,
#   plugin\PopCoop.*.dll, launcher\PopCoop.Launcher.exe
#
# Dev layout (this repo):
#   install.ps1 + src\PopCoop.Loader\bin\Release\net6.0 (BepInEx must already be installed)
#
#   install.ps1 -GameDir "C:\Games\Prince of Persia - The Lost Crown"
#   install.ps1 -GameDir <dir> -Uninstall
param(
    [Parameter(Mandatory = $true)][string]$GameDir,
    [switch]$Uninstall,
    [switch]$NoLauncher
)

$ErrorActionPreference = 'Stop'

$pluginName = 'PopCoop'
$pluginDir = Join-Path $GameDir "BepInEx\plugins\$pluginName"
$configFile = Join-Path $GameDir 'BepInEx\config\BepInEx.cfg'
$marker = Join-Path $GameDir '.popcoop-installed'
$launcherDest = Join-Path $env:LOCALAPPDATA 'PopCoop\Launcher'
$shortcut = Join-Path ([Environment]::GetFolderPath('Desktop')) 'PopCoop.lnk'

if ($Uninstall) {
    if (Test-Path $pluginDir) { Remove-Item $pluginDir -Recurse -Force }
    if (Test-Path $marker) { Remove-Item $marker -Force }
    if (Test-Path $launcherDest) { Remove-Item $launcherDest -Recurse -Force }
    if (Test-Path $shortcut) { Remove-Item $shortcut -Force }
    Write-Host 'PopCoop removed. BepInEx and your saves were left in place.'
    exit 0
}

if (-not (Test-Path (Join-Path $GameDir 'TheLostCrown.exe'))) {
    throw "Not a Prince of Persia: The Lost Crown folder: $GameDir"
}

# Warn (do not block) when the game build differs from the tested one. The handshake is the real
# gate: version, IL2CPP metadata and Addressables catalog must match between the two players.
$manifestPath = Join-Path $PSScriptRoot 'manifest.json'
if (Test-Path $manifestPath) {
    try {
        $manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
        if ($manifest.gameExeSha256) {
            $actual = (Get-FileHash (Join-Path $GameDir 'TheLostCrown.exe') -Algorithm SHA256).Hash
            if ($actual -ne $manifest.gameExeSha256) {
                Write-Warning 'This game build differs from the tested build. Both players must run the same build, or the handshake will reject the session.'
            }
        }
    } catch { }
}

# 1. BepInEx: bundled in the release package, required in the dev layout.
$bepInExDll = Join-Path $GameDir 'BepInEx\core\BepInEx.Unity.IL2CPP.dll'
if (-not (Test-Path $bepInExDll)) {
    $bundleDir = Join-Path $PSScriptRoot 'bepinex'
    $bundle = if (Test-Path $bundleDir) { Get-ChildItem $bundleDir -Filter '*.zip' | Select-Object -First 1 } else { $null }
    if (-not $bundle) {
        throw 'BepInEx 6 (IL2CPP) is not installed and this package has no bundled copy. Use the release zip, or install BepInEx 6.0.0-pre.2 first.'
    }
    Write-Host ('BepInEx not found; installing bundled ' + $bundle.Name)
    Expand-Archive -LiteralPath $bundle.FullName -DestinationPath $GameDir -Force
    if (-not (Test-Path $bepInExDll)) { throw "BepInEx extraction failed: $bepInExDll" }
    Write-Host 'BepInEx 6.0.0-pre.2 installed.'
}

# 2. Plugin files: release layout (plugin\) or the dev build output.
$packagePlugin = Join-Path $PSScriptRoot 'plugin'
$devPlugin = Join-Path $PSScriptRoot 'src\PopCoop.Loader\bin\Release\net6.0'
$pluginSource = if (Test-Path $packagePlugin) { $packagePlugin } elseif (Test-Path $devPlugin) { $devPlugin } else { $null }
if (-not $pluginSource) {
    throw 'Plugin files not found. Build the package, or run: dotnet build src\PopCoop.Loader -c Release'
}

New-Item -ItemType Directory -Force -Path $pluginDir | Out-Null
Copy-Item (Join-Path $pluginSource '*.dll') $pluginDir -Force

# 3. BepInEx settings this build needs. On a fresh install BepInEx.cfg does not exist yet;
#    without UnityLogListening=false the IL2CPP chainloader dies in Il2CppInterop on this build.
$loggingKey = 'UnityLogListening = false'
if (Test-Path $configFile) {
    Copy-Item $configFile "$configFile.popcoop-backup" -Force
    $lines = Get-Content $configFile
    $patched = $false
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^UnityLogListening\s*=') { $lines[$i] = $loggingKey; $patched = $true }
    }
    $lines | Set-Content $configFile -Encoding utf8
    if (-not $patched) { Add-Content $configFile "`r`n[Logging]`r`n$loggingKey" -Encoding utf8 }
    Write-Host 'BepInEx.cfg: UnityLogListening = false'
} else {
    New-Item -ItemType Directory -Force -Path (Split-Path $configFile) | Out-Null
    "[Logging]`r`n`r`n$loggingKey`r`n" | Set-Content $configFile -Encoding utf8
    Write-Host 'BepInEx.cfg created with UnityLogListening = false (first run)'
}

# 4. Launcher: copy out of the package so the friend can delete the zip.
$launcherSource = Join-Path $PSScriptRoot 'launcher'
if (-not $NoLauncher -and (Test-Path (Join-Path $launcherSource 'PopCoop.Launcher.exe'))) {
    New-Item -ItemType Directory -Force -Path $launcherDest | Out-Null
    Copy-Item (Join-Path $launcherSource '*') $launcherDest -Recurse -Force
    try {
        $shell = New-Object -ComObject WScript.Shell
        $link = $shell.CreateShortcut($shortcut)
        $link.TargetPath = Join-Path $launcherDest 'PopCoop.Launcher.exe'
        $link.WorkingDirectory = $launcherDest
        $link.IconLocation = Join-Path $launcherDest 'PopCoop.Launcher.exe'
        $link.Save()
        Write-Host "Launcher installed: $launcherDest  (desktop shortcut: PopCoop)"
    } catch {
        Write-Warning ('Launcher copied, but the desktop shortcut failed: ' + $_.Exception.Message)
    }
}

# 5. Marker so uninstall knows this folder was ours.
@{
    installed = (Get-Date).ToString('o')
    version   = '0.1.0'
    gameDir   = $GameDir
    note      = 'UnityLogListening=false is required: the IL2CPP chainloader dies in Il2CppInterop otherwise.'
} | ConvertTo-Json | Set-Content $marker -Encoding utf8

Write-Host ''
Write-Host "PopCoop installed into $pluginDir"
Write-Host 'Start the game with the PopCoop launcher (desktop shortcut), or use the BepInEx console:'
Write-Host '  net host 27015   /   net join <host address> 27015'
