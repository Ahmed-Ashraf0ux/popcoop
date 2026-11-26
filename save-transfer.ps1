# Shared-save helper for two-machine co-op. Run with the game CLOSED.
#
#   .\save-transfer.ps1                      # show this machine's save hash/size
#   .\save-transfer.ps1 -Mode export -File .\host-save.bin
#   .\save-transfer.ps1 -Mode import -File .\host-save.bin
#
# Import backs up the current save first and refuses while the game is running. Saves are still
# per machine: this copies one player's progress to the other, it is not a live shared save.
param(
    [ValidateSet('compare', 'export', 'import')][string]$Mode = 'compare',
    [string]$SavePath = (Join-Path $env:APPDATA 'GSE Saves\2638890\remote\win64_save\data001Slot.bin'),
    [string]$File
)
$ErrorActionPreference = 'Stop'

function Get-Hash([string]$path) { (Get-FileHash -Path $path -Algorithm SHA256).Hash }

if (Get-Process TheLostCrown -ErrorAction SilentlyContinue) {
    throw 'Close The Lost Crown before touching the save.'
}
if (-not (Test-Path $SavePath)) { throw "Save not found: $SavePath" }

switch ($Mode) {
    'compare' {
        $item = Get-Item $SavePath
        [pscustomobject]@{
            Path = $SavePath
            Size = $item.Length
            Modified = $item.LastWriteTime
            Sha256 = Get-Hash $SavePath
        } | Format-List
    }
    'export' {
        if (-not $File) { throw 'Usage: -Mode export -File <path>' }
        Copy-Item $SavePath $File -Force
        "$(Get-Hash $File)  $(Split-Path $File -Leaf)" | Set-Content "$File.sha256" -Encoding ASCII
        Write-Host "Exported $SavePath -> $File"
        Write-Host "SHA-256 $(Get-Hash $File)"
    }
    'import' {
        if (-not $File) { throw 'Usage: -Mode import -File <path>' }
        if (-not (Test-Path $File)) { throw "Import file not found: $File" }
        $hash = Get-Hash $File
        if (Test-Path "$File.sha256") {
            $expected = ((Get-Content "$File.sha256" -Raw) -split '\s+')[0].Trim()
            if ($expected -and $expected -ne $hash) {
                throw "Hash mismatch: file is $hash, manifest says $expected"
            }
        }
        $backup = "$SavePath.popcoop-backup-$(Get-Date -Format yyyyMMdd-HHmmss)"
        Copy-Item $SavePath $backup -Force
        Copy-Item $File $SavePath -Force
        Write-Host "Backed up current save to $backup"
        Write-Host "Imported $File -> $SavePath"
        Write-Host "SHA-256 $(Get-Hash $SavePath)"
    }
}
