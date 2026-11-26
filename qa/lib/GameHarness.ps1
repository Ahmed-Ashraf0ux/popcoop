# GameHarness.ps1 - live two-client harness for the PopCoop QA suite.
#
# Owns every process it starts (pid, image path, creation time), refuses to start while a game
# process it did not start is running, applies the second-instance guard only for the duration of
# a run and reverts it in a finally block, and proves the owner save was not written.
#
# Nothing here launches a game by itself. A gate calls Start-QaGameClient or Start-QaCoopPair.
# Static analysis and the self-tests never reach that code path.
#
# PowerShell 5.1, ASCII only.

$ErrorActionPreference = 'Stop'

if (-not ('QaWindow' -as [type])) {
    Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class QaWindow {
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
}
"@
}

$script:Qa = [pscustomobject]@{
    Evidence            = $null
    LogFile             = $null
    SuiteLog            = $null
    GateName            = $null
    GateDeadline        = $null
    GateResult          = $null
    Owned               = (New-Object System.Collections.ArrayList)
    GuardScript         = $null
    GuardApplied        = $false
    GameA               = $null
    GameB               = $null
    OwnerSave           = $null
    OwnerSaveHashBefore = $null
    SaveChanged         = $false
    GameSlot            = $false
    GameSlotOwner       = $null
    HubRoot             = $null
    Bridge              = $null
    Python              = 'python'
    UserHwnd            = 0
}

function Get-QaTimeStamp {
    return (Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff')
}

function Write-QaLog {
    param(
        [ValidateSet('INFO', 'PASS', 'FAIL', 'SKIP', 'TIMEOUT', 'WARN')][string]$Kind,
        [string]$Message
    )
    $line = '{0} {1,-7} {2}' -f (Get-QaTimeStamp), $Kind, $Message
    Write-Host $line
    if ($script:Qa.LogFile) {
        Add-Content -LiteralPath $script:Qa.LogFile -Value $line -Encoding ASCII
    }
}

function Assert-QaDeadline {
    if ($script:Qa.GateDeadline -and (Get-Date) -gt $script:Qa.GateDeadline) {
        throw 'GATE TIMEOUT: wall-clock budget for this gate is used up'
    }
}

function Set-QaGateResult {
    param(
        [ValidateSet('PASS', 'FAIL', 'SKIP')][string]$Result,
        [string]$Detail
    )
    $script:Qa.GateResult = $Result
    Write-QaLog $Result $Detail
}

function Get-QaOwnedIds {
    $ids = @()
    foreach ($o in $script:Qa.Owned) { $ids += [int]$o.Id }
    return $ids
}

function Get-QaForeignGameProcesses {
    $owned = Get-QaOwnedIds
    $out = @()
    foreach ($p in @(Get-Process -Name 'TheLostCrown' -ErrorAction SilentlyContinue)) {
        if ($owned -notcontains [int]$p.Id) { $out += $p }
    }
    return $out
}

function Assert-QaNoForeignGame {
    $foreign = @(Get-QaForeignGameProcesses)
    if ($foreign.Count -gt 0) {
        $ids = ($foreign | ForEach-Object { $_.Id }) -join ','
        throw "refusing to start: game process(es) not owned by this run: pid=$ids"
    }
}

function Register-QaOwnedProcess {
    param([System.Diagnostics.Process]$Process)
    if ($null -eq $Process) { return }
    $path = ''
    $start = Get-Date
    for ($try = 0; $try -lt 5 -and -not $path; $try++) {
        try { $Process.Refresh(); $path = $Process.Path } catch { Start-Sleep -Milliseconds 200 }
    }
    try { $start = $Process.StartTime } catch { }
    [void]$script:Qa.Owned.Add([pscustomobject]@{
        Id        = [int]$Process.Id
        Path      = [string]$path
        StartTime = $start
        Process   = $Process
    })
    if ($script:Qa.GameSlot -and $script:Qa.GameSlotOwner) {
        $gs = Join-Path $script:Qa.HubRoot 'tools\gameslot\gameslot.py'
        if (Test-Path -LiteralPath $gs) {
            & $script:Qa.Python -I $gs register-pid --owner $script:Qa.GameSlotOwner --pid $Process.Id 2>&1 | Out-Null
        }
    }
}

function Stop-QaOwnedProcesses {
    param([int]$ProcessId = 0)
    foreach ($o in @($script:Qa.Owned)) {
        if ($ProcessId -ne 0 -and [int]$o.Id -ne $ProcessId) { continue }
        $p = Get-Process -Id $o.Id -ErrorAction SilentlyContinue
        if ($null -eq $p) {
            # A process that exited before cleanup keeps its exit code on the stored object.
            if ($o.Process) {
                try {
                    $o.Process.Refresh()
                    if ($o.Process.HasExited) {
                        Write-QaLog WARN ("owned pid={0} already exited code=0x{1:X8} ({2})" -f $o.Id, $o.Process.ExitCode, $o.Path)
                    }
                } catch { }
            }
            continue
        }
        $same = $true
        try {
            if ($o.Path -and $p.Path -and ($p.Path -ne $o.Path)) { $same = $false }
        } catch { }
        try {
            if ($o.StartTime -and [math]::Abs(($p.StartTime - $o.StartTime).TotalSeconds) -gt 1.0) { $same = $false }
        } catch { }
        if (-not $same) {
            Write-QaLog WARN "not stopping pid=$($o.Id): image or creation time changed (pid reused)"
            continue
        }
        try {
            Stop-Process -Id $o.Id -Force -ErrorAction Stop
            # Stop-Process returns before the kernel has released the image; a relaunch one second
            # later can then trip the game's single-instance check and never write bridge.json.
            for ($w = 0; $w -lt 20; $w++) {
                if (-not (Get-Process -Id $o.Id -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 250
            }
            Write-QaLog INFO "stopped owned pid=$($o.Id) ($($o.Path))"
        } catch {
            Write-QaLog WARN "could not stop owned pid=$($o.Id): $($_.Exception.Message)"
        }
    }
}

function Enter-QaGameSlot {
    param(
        [string]$Owner,
        [int]$WaitSeconds = 900,
        [int]$TtlSeconds = 3600
    )
    $gs = Join-Path $script:Qa.HubRoot 'tools\gameslot\gameslot.py'
    if (-not (Test-Path -LiteralPath $gs)) {
        Write-QaLog SKIP "gameslot not found at $gs; live lanes are not serialized by this run"
        return $false
    }
    $raw = (& $script:Qa.Python -I $gs acquire --owner $Owner --slots 1 --ttl $TtlSeconds --wait $WaitSeconds 2>&1 | Out-String)
    $code = $LASTEXITCODE
    Write-QaLog INFO ("gameslot acquire exit={0}: {1}" -f $code, ($raw -replace '\s+', ' ').Trim())
    if ($code -ne 0) {
        throw "gameslot acquire failed (exit $code); another live lane may own the machine"
    }
    $script:Qa.GameSlot = $true
    $script:Qa.GameSlotOwner = $Owner
    return $true
}

function Exit-QaGameSlot {
    if (-not $script:Qa.GameSlot) { return }
    $gs = Join-Path $script:Qa.HubRoot 'tools\gameslot\gameslot.py'
    if (Test-Path -LiteralPath $gs) {
        $raw = (& $script:Qa.Python -I $gs release --owner $script:Qa.GameSlotOwner 2>&1 | Out-String)
        Write-QaLog INFO ("gameslot release exit={0}: {1}" -f $LASTEXITCODE, ($raw -replace '\s+', ' ').Trim())
    }
    $script:Qa.GameSlot = $false
}

function Start-QaRun {
    param(
        [Parameter(Mandatory = $true)][string]$EvidenceDir,
        [Parameter(Mandatory = $true)][string]$HubRoot,
        [Parameter(Mandatory = $true)][string]$GameA,
        [Parameter(Mandatory = $true)][string]$GameB,
        [Parameter(Mandatory = $true)][string]$OwnerSave,
        [string]$GuardScript,
        [string]$Python = 'python',
        [string]$GameSlotOwner = 'popcoop-qa',
        [switch]$NoGameSlot
    )
    $script:Qa.HubRoot = $HubRoot
    $script:Qa.Bridge = Join-Path $HubRoot 'tools\bridge\bridge_client.py'
    $script:Qa.Python = $Python
    $script:Qa.GameA = $GameA
    $script:Qa.GameB = $GameB
    $script:Qa.OwnerSave = $OwnerSave
    $script:Qa.GuardScript = $GuardScript
    $script:Qa.UserHwnd = [QaWindow]::GetForegroundWindow().ToInt64()

    if (-not (Test-Path -LiteralPath $script:Qa.Bridge)) {
        throw "bridge client not found: $($script:Qa.Bridge)"
    }
    New-Item -ItemType Directory -Force -Path $EvidenceDir | Out-Null
    $script:Qa.Evidence = (Resolve-Path -LiteralPath $EvidenceDir).Path
    $script:Qa.SuiteLog = Join-Path $script:Qa.Evidence 'suite.log'
    $script:Qa.LogFile = $script:Qa.SuiteLog
    Set-Content -LiteralPath $script:Qa.SuiteLog -Value ('# qa suite started ' + (Get-QaTimeStamp)) -Encoding ASCII

    $existing = @(Get-Process -Name 'TheLostCrown' -ErrorAction SilentlyContinue)
    if ($existing.Count -gt 0) {
        $ids = ($existing | ForEach-Object { $_.Id }) -join ','
        Write-QaLog FAIL "refusing to start: pre-existing game process(es) pid=$ids"
        throw "refusing to start: pre-existing game process(es) pid=$ids (close them or let their owner finish)"
    }
    Write-QaLog INFO 'no pre-existing game process'

    if (-not (Test-Path -LiteralPath $OwnerSave)) {
        Write-QaLog FAIL "owner save not found: $OwnerSave"
        throw "owner save not found: $OwnerSave"
    }
    $script:Qa.OwnerSaveHashBefore = (Get-FileHash -LiteralPath $OwnerSave -Algorithm SHA256).Hash
    Write-QaLog INFO "owner save sha256 before: $($script:Qa.OwnerSaveHashBefore)"

    if (-not $NoGameSlot) {
        [void](Enter-QaGameSlot -Owner $GameSlotOwner)
    } else {
        Write-QaLog SKIP 'gameslot lease not taken (-NoGameSlot); a manual lock must serialize live lanes'
    }
}

function Stop-QaRun {
    $script:Qa.LogFile = $script:Qa.SuiteLog
    Stop-QaOwnedProcesses
    if ($script:Qa.GuardApplied) { Disable-QaGuard }
    if ($script:Qa.OwnerSaveHashBefore -and (Test-Path -LiteralPath $script:Qa.OwnerSave)) {
        $after = (Get-FileHash -LiteralPath $script:Qa.OwnerSave -Algorithm SHA256).Hash
        if ($after -ne $script:Qa.OwnerSaveHashBefore) {
            Write-QaLog FAIL "owner save CHANGED: before=$($script:Qa.OwnerSaveHashBefore) after=$after"
            $script:Qa.SaveChanged = $true
        } else {
            Write-QaLog PASS "owner save unchanged: $after"
        }
    }
    Exit-QaGameSlot
    Write-QaLog INFO ('# qa suite ended ' + (Get-QaTimeStamp))
}

function Enable-QaGuard {
    if ($script:Qa.GuardApplied) { return }
    $game = $script:Qa.GameB
    if (-not $script:Qa.GuardScript -or -not (Test-Path -LiteralPath $script:Qa.GuardScript)) {
        Write-QaLog WARN "guard patch helper missing; relying on POPCOOP_MULTI_INSTANCE for the second client"
        return
    }
    if (-not (Test-Path -LiteralPath (Join-Path $game 'GameAssembly.dll'))) {
        throw "guard target has no GameAssembly.dll: $game"
    }
    $raw = (& $script:Qa.Python $script:Qa.GuardScript apply $game 2>&1 | Out-String)
    $code = $LASTEXITCODE
    foreach ($line in ($raw -split "`r?`n")) {
        if ($line.Trim()) { Write-QaLog INFO ('guard: ' + $line.Trim()) }
    }
    if ($code -ne 0) {
        # The write may have landed before the failure. Try to put the bytes back, then stop.
        $revert = (& $script:Qa.Python $script:Qa.GuardScript revert $game 2>&1 | Out-String)
        Write-QaLog FAIL ('guard patch apply failed (exit ' + $code + '); revert attempt: ' + ($revert -replace '\s+', ' ').Trim())
        throw "guard patch apply failed (exit $code)"
    }
    $script:Qa.GuardApplied = $true
}

function Disable-QaGuard {
    if (-not $script:Qa.GuardApplied) { return }
    $game = $script:Qa.GameB
    $code = 1
    $raw = ''
    # The game may still hold GameAssembly.dll for a moment after the kill. Retry instead of
    # letting a Python traceback terminate the gate after its PASS line.
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        for ($try = 0; $try -lt 8; $try++) {
            $raw = (& $script:Qa.Python $script:Qa.GuardScript revert $game 2>&1 | Out-String)
            $code = $LASTEXITCODE
            if ($code -eq 0) { break }
            Start-Sleep -Milliseconds 500
        }
    } finally {
        $ErrorActionPreference = $old
    }
    foreach ($line in ($raw -split "`r?`n")) {
        if ($line.Trim()) { Write-QaLog INFO ('guard: ' + $line.Trim()) }
    }
    if ($code -ne 0) {
        Write-QaLog FAIL "guard patch revert failed (exit $code): $game"
    } else {
        Write-QaLog PASS 'guard patch reverted'
    }
    $script:Qa.GuardApplied = $false
}

function Invoke-QaBridgeExec {
    param(
        [Parameter(Mandatory = $true)][string]$Endpoint,
        [Parameter(Mandatory = $true)][string]$Command,
        [int]$TimeoutSeconds = 30
    )
    $raw = ''
    $code = 1
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $raw = (& $script:Qa.Python -I $script:Qa.Bridge --endpoint $Endpoint --timeout $TimeoutSeconds exec $Command 2>&1 | Out-String)
        $code = $LASTEXITCODE
    } catch {
        $raw = $_.Exception.Message
    } finally {
        $ErrorActionPreference = $old
    }
    $obj = $null
    try { $obj = $raw | ConvertFrom-Json } catch { }
    $ok = $false
    $output = $raw.Trim()
    if ($code -eq 0 -and $obj) {
        # The repo bridge answers {ok,output}; newer hub clients wrap it as {result:{ok,output}}.
        $node = $obj
        if ($obj.PSObject.Properties.Name -contains 'result') { $node = $obj.result }
        if ($node -and ($node.PSObject.Properties.Name -contains 'ok')) {
            $ok = [bool]$node.ok
            if (($node.PSObject.Properties.Name -contains 'output') -and $null -ne $node.output) {
                $output = [string]$node.output
            }
        }
    }
    return [pscustomobject]@{
        Ok        = $ok
        ExitCode  = $code
        TimedOut  = ($code -eq 3)
        Output    = $output
        Raw       = $raw
        Command   = $Command
        Endpoint  = $Endpoint
    }
}

function Wait-QaBridgeReady {
    param([string]$Endpoint, [int]$Seconds = 180)
    $deadline = (Get-Date).AddSeconds($Seconds)
    $last = ''
    while ((Get-Date) -lt $deadline) {
        Assert-QaDeadline
        try {
            $r = Invoke-QaBridgeExec -Endpoint $Endpoint -Command 'ticks 20' -TimeoutSeconds 20
            if ($r.Ok) { return $true }
            $last = $r.Output
        } catch {
            # The bridge client pings on connect with a 5 s budget; a game still binding its
            # main thread can miss it once. Retry instead of failing the whole gate.
            $last = $_.Exception.Message
        }
        Start-Sleep -Seconds 2
    }
    throw "bridge at $Endpoint never answered ticks: $last"
}

function Wait-QaBridgeInfo {
    param(
        [string]$InstallDir,
        [int]$Seconds = 180,
        [string]$PreviousRaw = $null
    )
    $file = Join-Path $InstallDir 'BepInEx\config\popcoop\bridge.json'
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        Assert-QaDeadline
        if (Test-Path -LiteralPath $file) {
            $raw = $null
            try { $raw = [System.IO.File]::ReadAllText($file) } catch { }
            if ($raw -and $raw -ne $PreviousRaw) {
                $info = $null
                try { $info = $raw | ConvertFrom-Json } catch { }
                if ($info -and @($info.endpoints).Count -gt 0 -and $info.endpoints[0]) {
                    return $info
                }
            }
        }
        Start-Sleep -Seconds 1
    }
    throw "no new bridge.json from $InstallDir"
}

function Invoke-QaBridgeScene {
    param([string]$Endpoint)
    $r = Invoke-QaBridgeExec -Endpoint $Endpoint -Command 'scene' -TimeoutSeconds 20
    if (-not $r.Ok) { return '' }
    return $r.Output.Trim()
}

function Wait-QaScene {
    param([string]$Endpoint, [string]$Pattern, [int]$Seconds = 60)
    $deadline = (Get-Date).AddSeconds($Seconds)
    $scene = ''
    while ((Get-Date) -lt $deadline) {
        Assert-QaDeadline
        $scene = Invoke-QaBridgeScene -Endpoint $Endpoint
        if ($scene -match $Pattern) { return $scene }
        Start-Sleep -Seconds 2
    }
    return $scene
}

function Wait-QaFlowInGame {
    param([string]$Endpoint, [int]$Seconds = 140)
    $deadline = (Get-Date).AddSeconds($Seconds)
    $flow = ''
    while ((Get-Date) -lt $deadline) {
        Assert-QaDeadline
        $r = Invoke-QaBridgeExec -Endpoint $Endpoint -Command 'flow' -TimeoutSeconds 20
        $flow = $r.Output
        if ($flow -match 'flow=InGame') { return $true }
        Start-Sleep -Seconds 5
    }
    return $false
}

function Wait-QaConnected {
    param([string[]]$Endpoints, [int]$Seconds = 90)
    $deadline = (Get-Date).AddSeconds($Seconds)
    $last = ''
    while ((Get-Date) -lt $deadline) {
        Assert-QaDeadline
        $all = $true
        foreach ($ep in $Endpoints) {
            $r = Invoke-QaBridgeExec -Endpoint $ep -Command 'net status' -TimeoutSeconds 20
            $last = $r.Output
            if ($r.Output -notmatch 'connected, port') { $all = $false }
        }
        if ($all) { return $true }
        Start-Sleep -Seconds 2
    }
    throw "clients did not connect: $last"
}

function Wait-QaPlayerCount {
    param([string]$Endpoint, [int]$Count = 2, [int]$Seconds = 60)
    $deadline = (Get-Date).AddSeconds($Seconds)
    $seen = -1
    while ((Get-Date) -lt $deadline) {
        Assert-QaDeadline
        $r = Invoke-QaBridgeExec -Endpoint $Endpoint -Command 'findplayer' -TimeoutSeconds 20
        $m = [regex]::Match($r.Output, 'count=(\d+)')
        if ($m.Success) {
            $seen = [int]$m.Groups[1].Value
            if ($seen -eq $Count) { return $true }
        }
        Start-Sleep -Seconds 2
    }
    throw "player count on $Endpoint is $seen, expected $Count"
}

function Start-QaGameClient {
    param(
        [Parameter(Mandatory = $true)][string]$InstallDir,
        [Parameter(Mandatory = $true)][string]$Label,
        [switch]$Second,
        [hashtable]$Environment = @{},
        [string]$TargetScene = 'KIN_BAT_02',
        [string]$LevelCommand = 'KIN_BAT_02',
        [int]$CutsceneWaitSeconds = 100,
        [int]$EnterTimeoutSeconds = 240
    )
    Assert-QaNoForeignGame
    $exe = Join-Path $InstallDir 'TheLostCrown.exe'
    if (-not (Test-Path -LiteralPath $exe)) { throw "game exe not found: $exe" }
    $bridgeFile = Join-Path $InstallDir 'BepInEx\config\popcoop\bridge.json'
    $previous = $null
    if (Test-Path -LiteralPath $bridgeFile) {
        try { $previous = [System.IO.File]::ReadAllText($bridgeFile) } catch { }
    }

    if ($Second) { Enable-QaGuard }

    $saved = @{}
    foreach ($key in $Environment.Keys) { $saved[$key] = [Environment]::GetEnvironmentVariable($key, 'Process') }
    $savedMulti = [Environment]::GetEnvironmentVariable('POPCOOP_MULTI_INSTANCE', 'Process')
    foreach ($key in $Environment.Keys) { [Environment]::SetEnvironmentVariable($key, [string]$Environment[$key], 'Process') }
    if ($Second) { [Environment]::SetEnvironmentVariable('POPCOOP_MULTI_INSTANCE', '1', 'Process') }
    try {
        $proc = Start-Process -FilePath $exe -WorkingDirectory $InstallDir -WindowStyle Minimized `
            -ArgumentList @('-screen-fullscreen', '0', '-screen-width', '640', '-screen-height', '360') -PassThru
    } finally {
        foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key], 'Process') }
        [Environment]::SetEnvironmentVariable('POPCOOP_MULTI_INSTANCE', $savedMulti, 'Process')
    }
    Register-QaOwnedProcess -Process $proc
    Write-QaLog INFO ("$Label launched pid=$($proc.Id) dir=$InstallDir")

    $info = Wait-QaBridgeInfo -InstallDir $InstallDir -Seconds 180 -PreviousRaw $previous
    $endpoint = [string]$info.endpoints[0]
    Write-QaLog INFO "$Label bridge $endpoint pid=$($info.pid)"
    [void](Wait-QaBridgeReady -Endpoint $endpoint -Seconds 180)
    [void](Invoke-QaBridgeExec -Endpoint $endpoint -Command 'winbg' -TimeoutSeconds 20)
    [void](Invoke-QaBridgeExec -Endpoint $endpoint -Command ('givefocus ' + $script:Qa.UserHwnd) -TimeoutSeconds 20)

    [void](Invoke-QaBridgeExec -Endpoint $endpoint -Command 'enterbg' -TimeoutSeconds 20)
    $scene = Wait-QaScene -Endpoint $endpoint -Pattern 'KIN_|CIT_' -Seconds $EnterTimeoutSeconds
    if ($scene -notmatch 'KIN_|CIT_') {
        $status = (Invoke-QaBridgeExec -Endpoint $endpoint -Command 'enterbgstatus' -TimeoutSeconds 20).Output
        throw "$Label did not reach gameplay (scene='$scene' status='$status')"
    }
    Write-QaLog INFO "$Label entered scene=$scene"

    # A story save can resume inside a cutscene; loading another level during it hangs the client.
    Start-Sleep -Seconds $CutsceneWaitSeconds
    if (-not (Wait-QaFlowInGame -Endpoint $endpoint -Seconds 140)) {
        Write-QaLog WARN "$Label flow never reported InGame"
    }
    if ($LevelCommand -and $scene -notmatch $TargetScene) {
        for ($try = 0; $try -lt 20; $try++) {
            Assert-QaDeadline
            $g = Invoke-QaBridgeExec -Endpoint $endpoint -Command "level goto $LevelCommand" -TimeoutSeconds 60
            if ($g.Output -match 'busy') { Start-Sleep -Seconds 4; continue }
            break
        }
        $scene = Wait-QaScene -Endpoint $endpoint -Pattern $TargetScene -Seconds 90
        Write-QaLog INFO "$Label normalised to scene=$scene"
    }
    if ($scene -notmatch $TargetScene) {
        throw "$Label is in scene '$scene', expected '$TargetScene'"
    }

    return [pscustomobject]@{
        Label      = $Label
        InstallDir = $InstallDir
        Endpoint   = $endpoint
        Pid        = [int]$proc.Id
        Scene      = $scene
        Bridge     = $info
    }
}

function Stop-QaGameClient {
    param($Client)
    if ($null -eq $Client) { return }
    Stop-QaOwnedProcesses -ProcessId ([int]$Client.Pid)
}

function Assert-QaCoopMode {
    param($Pair, [string]$Scene = 'KIN_BAT_02')
    $a = $Pair.A.Endpoint
    $b = $Pair.B.Endpoint
    $sa = (Invoke-QaBridgeExec -Endpoint $a -Command 'net status' -TimeoutSeconds 20).Output
    $sb = (Invoke-QaBridgeExec -Endpoint $b -Command 'net status' -TimeoutSeconds 20).Output
    if ($sa -notmatch 'connected, port') { throw "mode assert: host is not connected: $sa" }
    if ($sb -notmatch 'connected, port') { throw "mode assert: client is not connected: $sb" }
    $sceneA = Invoke-QaBridgeScene -Endpoint $a
    $sceneB = Invoke-QaBridgeScene -Endpoint $b
    if ($Scene -and $sceneA -notmatch $Scene) { throw "mode assert: host scene '$sceneA', expected '$Scene'" }
    if ($Scene -and $sceneB -notmatch $Scene) { throw "mode assert: client scene '$sceneB', expected '$Scene'" }
    foreach ($pairEp in @(@('host', $a), @('client', $b))) {
        $r = Invoke-QaBridgeExec -Endpoint $pairEp[1] -Command 'findplayer' -TimeoutSeconds 20
        if ($r.Output -notmatch 'count=2') { throw "mode assert: $($pairEp[0]) has no player 2: $($r.Output)" }
        if ($r.Output -notmatch 'PopCoop Player') { throw "mode assert: $($pairEp[0]) has no clone body" }
    }
    Write-QaLog INFO "mode asserted: both connected, scene=$sceneA, 2 players and a clone on both"
}

function Start-QaCoopPair {
    param(
        [string]$Scene = 'KIN_BAT_02',
        [string]$LevelCommand = 'KIN_BAT_02',
        [hashtable]$HostEnvironment = @{},
        [hashtable]$ClientEnvironment = @{},
        [int]$HostPort = 27015,
        [int]$JoinPort = 27015,
        [string]$HostAddress = '127.0.0.1'
    )
    $a = Start-QaGameClient -InstallDir $script:Qa.GameA -Label 'A' -Environment $HostEnvironment `
        -TargetScene $Scene -LevelCommand $LevelCommand
    [void](Invoke-QaBridgeExec -Endpoint $a.Endpoint -Command "net host $HostPort" -TimeoutSeconds 30)
    Write-QaLog INFO "A hosting on $HostPort"

    $b = Start-QaGameClient -InstallDir $script:Qa.GameB -Label 'B' -Second -Environment $ClientEnvironment `
        -TargetScene $Scene -LevelCommand $LevelCommand
    [void](Invoke-QaBridgeExec -Endpoint $b.Endpoint -Command "net join $HostAddress $JoinPort" -TimeoutSeconds 30)
    Write-QaLog INFO "B joining $HostAddress`:$JoinPort"

    [void](Wait-QaConnected -Endpoints @($a.Endpoint, $b.Endpoint) -Seconds 90)
    [void](Invoke-QaBridgeExec -Endpoint $a.Endpoint -Command 'auto on' -TimeoutSeconds 20)
    [void](Invoke-QaBridgeExec -Endpoint $b.Endpoint -Command 'auto on' -TimeoutSeconds 20)
    [void](Wait-QaPlayerCount -Endpoint $a.Endpoint -Count 2 -Seconds 60)
    [void](Wait-QaPlayerCount -Endpoint $b.Endpoint -Count 2 -Seconds 60)
    $pair = [pscustomobject]@{ A = $a; B = $b; HostPort = $HostPort; JoinPort = $JoinPort }
    Assert-QaCoopMode -Pair $pair -Scene $Scene
    return $pair
}

function Stop-QaCoopPair {
    param($Pair)
    if ($null -eq $Pair) { return }
    Stop-QaGameClient -Client $Pair.B
    Stop-QaGameClient -Client $Pair.A
    if ($script:Qa.GuardApplied) { Start-Sleep -Milliseconds 500; Disable-QaGuard }
}

function Get-QaPlayers {
    param([string]$Endpoint)
    $r = Invoke-QaBridgeExec -Endpoint $Endpoint -Command 'findplayer' -TimeoutSeconds 20
    $count = -1
    $m = [regex]::Match($r.Output, 'count=(\d+)')
    if ($m.Success) { $count = [int]$m.Groups[1].Value }
    $items = @()
    foreach ($line in ($r.Output -split "`r?`n")) {
        $p = [regex]::Match($line, '^(?<name>.+?) type=(?<type>\S+) active=(?<active>True|False) pos=(?<x>-?\d+(?:\.\d+)?),(?<y>-?\d+(?:\.\d+)?),(?<z>-?\d+(?:\.\d+)?)$')
        if ($p.Success) {
            $items += [pscustomobject]@{
                Name   = $p.Groups['name'].Value
                Type   = $p.Groups['type'].Value
                Active = ($p.Groups['active'].Value -eq 'True')
                X      = [double]$p.Groups['x'].Value
                Y      = [double]$p.Groups['y'].Value
                Z      = [double]$p.Groups['z'].Value
            }
        }
    }
    return [pscustomobject]@{ Count = $count; Items = $items; Raw = $r.Output }
}

function Get-QaAnimState {
    param([string]$Endpoint)
    $r = Invoke-QaBridgeExec -Endpoint $Endpoint -Command 'net animstate' -TimeoutSeconds 20
    $current = [regex]::Match($r.Output, 'currentAnim=(\S+)')
    $remote = [regex]::Match($r.Output, 'remoteAnim=(\S+)')
    $local = [regex]::Match($r.Output, 'localAnim=(\S+)')
    $mirror = [regex]::Match($r.Output, 'mirror=(True|False)')
    return [pscustomobject]@{
        CurrentAnim = if ($current.Success) { $current.Groups[1].Value } else { '' }
        RemoteAnim  = if ($remote.Success) { $remote.Groups[1].Value } else { '' }
        LocalAnim   = if ($local.Success) { $local.Groups[1].Value } else { '' }
        Mirror      = if ($mirror.Success) { $mirror.Groups[1].Value } else { '' }
        Raw         = $r.Output
    }
}

function Get-QaActorList {
    param([string]$Endpoint)
    $r = Invoke-QaBridgeExec -Endpoint $Endpoint -Command 'net ailist' -TimeoutSeconds 30
    $count = -1
    $m = [regex]::Match($r.Output, 'ai=(\d+)')
    if ($m.Success) { $count = [int]$m.Groups[1].Value }
    $items = @()
    foreach ($line in ($r.Output -split "`r?`n")) {
        $p = [regex]::Match($line, 'key=(?<key>0x[0-9A-Fa-f]+) name=(?<name>.+?) active=(?<active>True|False) hp=(?<hp>-?\d+(?:\.\d+)?) pos=(?<x>-?\d+(?:\.\d+)?),(?<y>-?\d+(?:\.\d+)?),(?<z>-?\d+(?:\.\d+)?)')
        if ($p.Success) {
            $items += [pscustomobject]@{
                Key    = $p.Groups['key'].Value
                Name   = $p.Groups['name'].Value
                Active = ($p.Groups['active'].Value -eq 'True')
                Hp     = [double]$p.Groups['hp'].Value
                X      = [double]$p.Groups['x'].Value
                Y      = [double]$p.Groups['y'].Value
                Z      = [double]$p.Groups['z'].Value
            }
        }
    }
    return [pscustomobject]@{ Count = $count; Items = $items; Raw = $r.Output }
}

function Get-QaApplied {
    param([string]$Endpoint)
    $r = Invoke-QaBridgeExec -Endpoint $Endpoint -Command 'ie applied' -TimeoutSeconds 20
    $applied = [regex]::Match($r.Output, '(?:^|\s)applied=(\d+)')
    $gpe = [regex]::Match($r.Output, '(?:^|\s)gpeApplied=(\d+)')
    $lastKey = [regex]::Match($r.Output, 'lastKey=(0x[0-9A-Fa-f]+)')
    return [pscustomobject]@{
        Applied     = if ($applied.Success) { [int]$applied.Groups[1].Value } else { -1 }
        GpeApplied  = if ($gpe.Success) { [int]$gpe.Groups[1].Value } else { -1 }
        LastKey     = if ($lastKey.Success) { $lastKey.Groups[1].Value } else { '' }
        Raw         = $r.Output
    }
}

function Get-QaDistance {
    param($P, $Q)
    $dx = $P.X - $Q.X
    $dy = $P.Y - $Q.Y
    $dz = $P.Z - $Q.Z
    return [math]::Sqrt($dx * $dx + $dy * $dy + $dz * $dz)
}

function Get-QaMaxNearestDistance {
    param($A, $B)
    if ($A.Count -eq 0 -or $B.Count -eq 0) { return [double]::MaxValue }
    $max = 0.0
    foreach ($p in $A) {
        $best = [double]::MaxValue
        foreach ($q in $B) {
            $d = Get-QaDistance -P $p -Q $q
            if ($d -lt $best) { $best = $d }
        }
        if ($best -gt $max) { $max = $best }
    }
    return $max
}

function Get-QaNearestPair {
    param($Actor, $Others)
    $best = $null
    $bestD = [double]::MaxValue
    foreach ($q in $Others) {
        $d = Get-QaDistance -P $Actor -Q $q
        if ($d -lt $bestD) { $bestD = $d; $best = $q }
    }
    return [pscustomobject]@{ Actor = $best; Distance = $bestD }
}

function Test-QaEnvSwitchPresent {
    param([string]$RepoRoot, [string]$Name)
    if (-not $RepoRoot -or -not (Test-Path -LiteralPath $RepoRoot)) { return $false }
    $src = Join-Path $RepoRoot 'src'
    if (-not (Test-Path -LiteralPath $src)) { return $false }
    foreach ($f in @(Get-ChildItem -LiteralPath $src -Recurse -File -Filter '*.cs' -ErrorAction SilentlyContinue)) {
        try {
            $text = [System.IO.File]::ReadAllText($f.FullName)
        } catch { continue }
        if ($text -match [regex]::Escape($Name)) { return $true }
    }
    return $false
}

function Invoke-QaGate {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [int]$TimeoutSeconds = 1200,
        [Parameter(Mandatory = $true)][scriptblock]$Body
    )
    $previousLog = $script:Qa.LogFile
    $script:Qa.GateName = $Name
    $script:Qa.GateDeadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $script:Qa.GateResult = $null
    $script:Qa.LogFile = Join-Path $script:Qa.Evidence ($Name + '.log')
    Set-Content -LiteralPath $script:Qa.LogFile -Value ('# gate ' + $Name + ' started ' + (Get-QaTimeStamp)) -Encoding ASCII
    $timedOut = $false
    Write-QaLog INFO "gate $Name started (timeout ${TimeoutSeconds}s)"

    try {
        & $Body
    } catch {
        $message = $_.Exception.Message
        if ($message -like '*GATE TIMEOUT*') {
            $timedOut = $true
            Write-QaLog TIMEOUT $message
        } else {
            Write-QaLog FAIL ("gate threw: " + $message)
            if ($script:Qa.GateResult -eq 'PASS') {
                $script:Qa.GateResult = 'FAIL'
                Write-QaLog FAIL 'the PASS line is withdrawn: the gate threw after it'
            }
        }
    }

    if (-not $script:Qa.GateResult) {
        if ($timedOut) { $script:Qa.GateResult = 'TIMEOUT' }
        else { $script:Qa.GateResult = 'FAIL'; Write-QaLog FAIL 'gate ended without a result line' }
    }
    # A gate that threw before its own cleanup must not leak a game, a relay or the guard patch
    # into the next gate.
    Stop-QaOwnedProcesses
    if ($script:Qa.GuardApplied) { Disable-QaGuard }
    Add-Content -LiteralPath $script:Qa.LogFile -Value ''
    Add-Content -LiteralPath $script:Qa.LogFile -Value ('GATE NAME: ' + $Name)
    Add-Content -LiteralPath $script:Qa.LogFile -Value ('GATE RESULT: ' + $script:Qa.GateResult)
    Add-Content -LiteralPath $script:Qa.LogFile -Value ('# gate ' + $Name + ' ended ' + (Get-QaTimeStamp))

    $result = [pscustomobject]@{
        Gate      = $Name
        Result    = [string]$script:Qa.GateResult
        ExitCode  = 0
        TimedOut  = $timedOut
        Log       = $script:Qa.LogFile
    }
    if ($result.Result -eq 'FAIL' -or $result.Result -eq 'TIMEOUT') { $result.ExitCode = 1 }
    $script:Qa.LogFile = $previousLog
    Write-QaLog INFO ("gate {0} finished: {1}" -f $Name, $result.Result)
    return $result
}

function Get-QaDivergence {
    param($ListA, $ListB)
    $reasons = @()
    if ($ListA.Count -ne $ListB.Count) {
        $reasons += ("actor count: host=" + $ListA.Count + " client=" + $ListB.Count)
    }
    foreach ($actor in $ListA.Items) {
        $nearest = Get-QaNearestPair -Actor $actor -Others $ListB.Items
        if ($null -eq $nearest.Actor) { continue }
        if ($nearest.Distance -gt 4.0) {
            $reasons += ("nearest pair {0:N2} m: key={1} pos={2:N1},{3:N1},{4:N1} hp={5:N2}" -f $nearest.Distance, $actor.Key, $actor.X, $actor.Y, $actor.Z, $actor.Hp)
            continue
        }
        if ($nearest.Distance -le 2.0) {
            if ($actor.Active -ne $nearest.Actor.Active) {
                $reasons += ("dead on one only: key={0} pos={1:N1},{2:N1},{3:N1} hp={4:N2} hostActive={5} clientActive={6}" -f $actor.Key, $actor.X, $actor.Y, $actor.Z, $actor.Hp, $actor.Active, $nearest.Actor.Active)
            }
            if ([math]::Abs($actor.Hp - $nearest.Actor.Hp) -gt 0.05) {
                $reasons += ("hp mismatch: key={0} pos={1:N1},{2:N1},{3:N1} hostHp={4:N2} clientHp={5:N2}" -f $actor.Key, $actor.X, $actor.Y, $actor.Z, $actor.Hp, $nearest.Actor.Hp)
            }
        }
    }
    return $reasons
}
