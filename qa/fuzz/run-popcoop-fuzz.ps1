# Build and run the PopCoop fuzz target against the hub's coopfuzz framework.
#
# This script never launches the game, never touches an install or save, and never writes into the hub repo:
# the CMake build and every --out folder live under the system temp directory by default.
#
#   .\qa\fuzz\run-popcoop-fuzz.ps1                 # build + clean acceptance (200/200 seeds, 2 min bad_wifi 4p)
#   .\qa\fuzz\run-popcoop-fuzz.ps1 -SkipClean      # build + the five mutation twins
#   .\qa\fuzz\run-popcoop-fuzz.ps1 -SkipBuild      # reuse the existing build
#
# Exit code 0 means every requested check passed. 1 means a check failed. 2 means setup (missing hub, compiler,
# cmake, python).
[CmdletBinding()]
param(
    [string]$Hub = 'C:\coop-anything',
    [int]$Count = 200,
    [int]$TwinCount = 100,
    [string]$BuildDir = (Join-Path $env:TEMP 'popcoop-fuzz-build'),
    [string]$OutDir = (Join-Path $env:TEMP 'popcoop-fuzz-out'),
    [switch]$SkipBuild,
    [switch]$SkipClean,
    [switch]$SkipTwins
)

$ErrorActionPreference = 'Stop'

function Fail-Setup([string]$message) {
    Write-Error $message
    exit 2
}

$Worktree = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$Target = Join-Path $Worktree 'qa\fuzz\popcoop_target.cpp'
$RunPy = Join-Path $Hub 'tools\fuzz\run.py'
$Example = Join-Path $Hub 'tools\fuzz\example\example_target.cpp'
foreach ($p in @($Target, $RunPy, $Example)) {
    if (-not (Test-Path $p)) { Fail-Setup "missing required file: $p" }
}

$Python = (Get-Command python -ErrorAction SilentlyContinue)
if (-not $Python) { Fail-Setup 'python is not on PATH' }

New-Item -ItemType Directory -Force -Path $BuildDir, $OutDir | Out-Null

# ---------------------------------------------------------------- build (out of repo)
if (-not $SkipBuild) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $vsPath = $null
    if (Test-Path $vswhere) {
        $vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    }
    $vcvars = if ($vsPath) { Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat' } else { $null }
    $cmakeBin = if ($vsPath) { Join-Path $vsPath 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin' } else { $null }
    if (-not $vcvars -or -not (Test-Path $vcvars)) { Fail-Setup 'vcvars64.bat not found (install Visual Studio C++ build tools)' }
    if (-not (Test-Path (Join-Path $cmakeBin 'cmake.exe'))) { Fail-Setup 'cmake not found in the Visual Studio install' }

    $hubFwd = $Hub -replace '\\', '/'
    $targetFwd = $Target -replace '\\', '/'
    $exampleFwd = $Example -replace '\\', '/'
    $buildFwd = $BuildDir -replace '\\', '/'
    $bat = Join-Path $BuildDir 'build-popcoop-fuzz.bat'
    $lines = @(
        '@echo off',
        "call `"$vcvars`" >nul || exit /b 1",
        "set `"PATH=$cmakeBin;%PATH%`"",
        "cmake -S `"$hubFwd/tools/fuzz`" -B `"$buildFwd`" -G Ninja -DCMAKE_BUILD_TYPE=Release -DCOOPFUZZ_TESTS=OFF -DCOOPFUZZ_TARGET_SOURCES=`"$targetFwd;$exampleFwd`" || exit /b 1",
        "cmake --build `"$buildFwd`" --parallel 1 || exit /b 1"
    )
    Set-Content -Path $bat -Value $lines -Encoding ASCII
    Write-Host "build: $BuildDir"
    cmd /c $bat
    if ($LASTEXITCODE -ne 0) { Fail-Setup 'cmake build failed' }
}

$env:COOPFUZZ_BUILD_DIR = $BuildDir

function Invoke-Fuzz([string]$out, [string]$log, [string[]]$fuzzArgs) {
    New-Item -ItemType Directory -Force -Path $out | Out-Null
    $argv = @('-I', $RunPy, '--target', 'popcoop', '--no-build', '--out', $out) + $fuzzArgs
    & python @argv 2>&1 | Tee-Object -FilePath $log | Out-Host
    return $LASTEXITCODE
}

# ---------------------------------------------------------------- clean acceptance
$cleanOk = $true
if (-not $SkipClean) {
    $cleanOut = Join-Path $OutDir 'clean'
    New-Item -ItemType Directory -Force -Path $cleanOut | Out-Null
    $cases = @(
        @{ Name = '2p'; Args = @('--count', "$Count", '--players', '2') },
        @{ Name = '3p'; Args = @('--count', "$Count", '--players', '3') },
        @{ Name = '4p-bad_wifi-2min'; Args = @('--minutes', '2', '--players', '4', '--profile', 'bad_wifi') }
    )
    foreach ($case in $cases) {
        $log = Join-Path $cleanOut ("clean-" + $case.Name + ".log")
        Write-Host "clean: $($case.Name)"
        $code = Invoke-Fuzz $cleanOut $log $case.Args
        $text = Get-Content $log -Raw
        if ($code -ne 0 -or $text -notmatch 'RESULT: ALL OK') {
            Write-Host "CLEAN FAIL: $($case.Name) (exit $code)"
            $cleanOk = $false
        } else {
            Write-Host "CLEAN OK: $($case.Name)"
        }
    }
}

# ---------------------------------------------------------------- mutation twins
$expected = [ordered]@{
    hp_overwrite      = @('converge', 'stale_applied')
    death_all         = @('converge')
    stale_accept      = @('stale_applied')
    double_apply      = @('double_apply')
    no_position_match = @('converge')
}
$twinOk = $true
$rows = @()
if (-not $SkipTwins) {
    $twinRoot = Join-Path $OutDir 'twins'
    New-Item -ItemType Directory -Force -Path $twinRoot | Out-Null
    foreach ($bug in $expected.Keys) {
        $out = Join-Path $twinRoot $bug
        $log = Join-Path $out 'run.log'
        New-Item -ItemType Directory -Force -Path $out | Out-Null
        Write-Host "twin: $bug"
        $code = Invoke-Fuzz $out $log @('--bug', $bug, '--count', "$TwinCount")
        $text = Get-Content $log -Raw
        $fail = [regex]::Match($text, '(?m)^FAIL seed (\d+) \((\d+) machines\): ([a-z_]+):')
        $shrunk = [regex]::Match($text, 'shrunk \d+ -> (\d+) ops')
        $scenario = [regex]::Match($text, '(?m)^\s+minimized scenario:\s+(.+\.min\.scenario\.json)')
        $report = [regex]::Match($text, '(?m)^\s+report:\s+(.+\.min\.report\.json)')
        $oracle = if ($fail.Success) { $fail.Groups[3].Value } else { '' }
        $ok = ($code -eq 1 -and $fail.Success -and ($expected[$bug] -contains $oracle))
        $replayOk = $false
        if ($ok -and $scenario.Success) {
            $replayLog = Join-Path $out 'replay.log'
            & python -I $RunPy --target popcoop --replay $scenario.Groups[1].Value --no-build --out $out 2>&1 |
                Tee-Object -FilePath $replayLog | Out-Null
            $replayText = Get-Content $replayLog -Raw
            $replayOk = ($LASTEXITCODE -eq 1)
            $named = $false
            foreach ($exp in $expected[$bug]) {
                if ($replayText -match ("VIOLATION " + [regex]::Escape($exp) + " ")) { $named = $true }
            }
            if (-not $named) { $replayOk = $false }
        }
        if (-not $ok -or -not $replayOk) { $twinOk = $false }
        $rows += [pscustomobject]@{
            Bug       = $bug
            Ok        = ($ok -and $replayOk)
            Seed      = if ($fail.Success) { $fail.Groups[1].Value } else { '-' }
            Machines  = if ($fail.Success) { $fail.Groups[2].Value } else { '-' }
            Oracle    = if ($oracle) { $oracle } else { '-' }
            ShrinkOps = if ($shrunk.Success) { $shrunk.Groups[1].Value } else { '-' }
            Scenario  = if ($scenario.Success) { $scenario.Groups[1].Value } else { '-' }
            Report    = if ($report.Success) { $report.Groups[1].Value } else { '-' }
        }
    }
    $rows | Format-Table -AutoSize | Out-String -Width 240 | Write-Host
}

if ($cleanOk -and $twinOk) {
    Write-Host 'RESULT: ALL REQUESTED CHECKS PASSED'
    exit 0
}
Write-Host 'RESULT: FAILED'
exit 1
