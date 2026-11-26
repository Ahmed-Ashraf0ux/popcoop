# run-live-suite.ps1 - the PopCoop live QA suite: serial gates, owned processes, one summary.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File qa\run-live-suite.ps1 `
#       -GameA C:\popcoop-game -GameB C:\popcoop-game2
#
# Standard run: scorer self-test first (the suite fails if it does not pass), then
# regression, chest, reconnect, enemy-damage, enemy-pos, anim, player-death.
#
#   -Mutant <name>   one gate with a POPCOOP_* switch on; it must FAIL (mutation twin)
#   -Control         host alone does the same health write; the game's own path must respond
#   -Invariants      sample both net ailist at t0/t+3/t+6 and report divergence
#   -Chaos           UDP relay in front of the host, profiles lan..hell, seeds fixed
#   -Animcheck       sample both bridges into animcheck probe streams and analyze them
#
# Exit code 0 = every non-SKIP gate passed, 1 = a FAIL, TIMEOUT or missed mutant.
# No desktop capture, no owner-save writes, no kill by image name.
#
# Follows playbook/automated-qa.md (mutation twins, hollow passes, scorer self-test, own
# processes positively, control before calling a mod bug), playbook/multi-instance-testing.md
# (guard, pid-scoped kills, owner save hash), playbook/in-game-bridge.md (bridge calls with
# timeouts), playbook/network-chaos-testing.md (seeded profiles, stats drops, heal then quiet)
# and playbook/animation-sync-checks.md (probe streams, avatar mapping, compared > 0).
#
# PowerShell 5.1, ASCII only.

[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$HubRoot = 'C:\coop-anything',
    [string]$GameA = 'C:\popcoop-game',
    [string]$GameB = 'C:\popcoop-game2',
    [string]$OwnerSave = '',
    [string]$GuardScript = 'C:\popcoop\local\tools\guard-patch.py',
    [string]$EvidenceDir = '',
    [string]$Python = 'python',
    [int]$HostPort = 27015,
    [int]$JoinPort = 27015,
    [string]$HostAddress = '127.0.0.1',
    [int]$GateTimeoutSeconds = 1200,
    [int]$ChaosSeed = 1,
    [int]$AnimcheckSeconds = 20,
    [int]$AnimcheckHz = 5,
    [ValidateSet('no-actors', 'no-snapshot', 'no-interact',
        'mutant-death-all', 'mutant-clone-triggers', 'mutant-interact-early',
        'mutant-no-character', 'mutant-no-save-transfer', 'mutant-no-choice')]
    [string]$Mutant = '',
    [switch]$Control,
    [switch]$Invariants,
    [switch]$Chaos,
    [switch]$Animcheck,
    [string]$Only = '',
    [string]$GameSlotOwner = 'popcoop-qa',
    [switch]$NoGameSlot
)

$ErrorActionPreference = 'Stop'
$QaRoot = $PSScriptRoot
if (-not $QaRoot) { $QaRoot = Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $RepoRoot) { $RepoRoot = (Resolve-Path (Join-Path $QaRoot '..')).Path }
. (Join-Path $QaRoot 'lib\GameHarness.ps1')
. (Join-Path $QaRoot 'scorer.ps1')

if (-not $OwnerSave) {
    $OwnerSave = Join-Path $env:APPDATA 'GSE Saves\2638890\remote\win64_save\data001Slot.bin'
}
if (-not $EvidenceDir) {
    $EvidenceDir = Join-Path $RepoRoot ('local\evidence\qa-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}

$script:Results = New-Object System.Collections.ArrayList
$script:QaHostEnv = @{}
$script:QaClientEnv = @{}
$script:RunStarted = $false
$script:SuiteFailed = $false

function Add-QaScore {
    param($Score)
    [void]$script:Results.Add($Score)
    return $Score
}

function Invoke-QaScoredGate {
    param(
        [string]$Name,
        [int]$TimeoutSeconds = $GateTimeoutSeconds,
        [scriptblock]$Body,
        [switch]$ExpectedFail
    )
    $gate = Invoke-QaGate -Name $Name -TimeoutSeconds $TimeoutSeconds -Body $Body
    $score = Score-QaGate -GateName $Name -OutputFile $gate.Log -ExitCode $gate.ExitCode `
        -TimedOut $gate.TimedOut -ExpectedFail:$ExpectedFail
    [void](Add-QaScore $score)
    return $score
}

function Invoke-ScorerSelfTestGate {
    $log = Join-Path $script:Qa.Evidence 'scorer-selftest.log'
    $self = Join-Path $QaRoot 'scorer-selftest.ps1'
    $raw = (& powershell -NoProfile -ExecutionPolicy Bypass -File $self 2>&1 | Out-String)
    $code = $LASTEXITCODE
    $verdict = 'FAIL'
    if ($code -eq 0 -and $raw -match 'SELFTEST PASS') { $verdict = 'PASS' }
    $text = $raw.TrimEnd() + "`r`nGATE NAME: scorer-selftest`r`nGATE RESULT: $verdict`r`n"
    Set-Content -LiteralPath $log -Value $text -Encoding ASCII
    foreach ($line in ($raw -split "`r?`n")) {
        if ($line.Trim()) { Write-Host ('  ' + $line.TrimEnd()) }
    }
    $score = Score-QaGate -GateName 'scorer-selftest' -OutputFile $log -ExitCode $code
    [void](Add-QaScore $score)
    return $score
}

function Start-QaPair {
    return Start-QaCoopPair -Scene 'KIN_BAT_02' -LevelCommand 'KIN_BAT_02' `
        -HostEnvironment $script:QaHostEnv -ClientEnvironment $script:QaClientEnv `
        -HostPort $HostPort -JoinPort $JoinPort -HostAddress $HostAddress
}

function Get-QaToggleKey {
    param([string]$Endpoint)
    $scan = (Invoke-QaBridgeExec -Endpoint $Endpoint -Command 'ie scan' -TimeoutSeconds 30).Output
    $m = [regex]::Match($scan, 'key=0x([0-9A-Fa-f]+)(?:(?!key=0x)[\s\S])*?InteractiveElementLogic_ToggleGPE')
    if (-not $m.Success) { return '' }
    return '0x' + $m.Groups[1].Value
}

function Invoke-SpawnTutorialAi {
    param([string]$Endpoint)
    # Same two GPE activations the existing enemy gates use in KIN_BAT_02. If the build moved
    # these elements the gate says SKIP with the reason instead of pretending to test them.
    $keys = @('0x572D38C0FD0D94D7', '0x32A5B7D6C236B3C2')
    foreach ($key in $keys) {
        $r = Invoke-QaBridgeExec -Endpoint $Endpoint -Command ("ie gpeapply $key 1") -TimeoutSeconds 30
        Write-QaLog INFO ("spawn $key -> " + ($r.Output -replace '\s+', ' '))
    }
}

function Invoke-RegressionGate {
    $pair = Start-QaPair
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint
        Write-QaLog INFO "pair: A=$a B=$b"

        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'net intsync off' -TimeoutSeconds 20)
        [void](Invoke-QaBridgeExec -Endpoint $b -Command 'net intsync off' -TimeoutSeconds 20)
        $state = Get-QaAnimState -Endpoint $b
        Write-QaLog INFO ("B before: " + ($state.Raw -replace '\s+', ' '))

        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'testwalk 1 12' -TimeoutSeconds 20)
        $seen = $false
        $mirror = ''
        for ($i = 0; $i -lt 25; $i++) {
            Assert-QaDeadline
            Start-Sleep -Milliseconds 400
            $state = Get-QaAnimState -Endpoint $b
            if ($state.CurrentAnim -match '^(Walk|Run)') { $seen = $true; $mirror = $state.Mirror; break }
        }
        if (-not $seen) {
            Set-QaGateResult FAIL ("B clone never entered Walk/Run (currentAnim='" + $state.CurrentAnim + "')")
            return
        }
        if ($mirror -notmatch 'True|False') {
            Set-QaGateResult FAIL ("B clone has no mirror value: " + ($state.Raw -replace '\s+', ' '))
            return
        }
        Write-QaLog PASS ("clone locomotion: currentAnim=$($state.CurrentAnim) mirror=$mirror")

        $before = $mirror
        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'testwalk -1 8' -TimeoutSeconds 20)
        $flipped = $false
        for ($i = 0; $i -lt 20; $i++) {
            Assert-QaDeadline
            Start-Sleep -Milliseconds 500
            $state = Get-QaAnimState -Endpoint $b
            if ($state.Mirror -match 'True|False' -and $state.Mirror -ne $before) { $flipped = $true; break }
        }
        if (-not $flipped) {
            Set-QaGateResult FAIL ("B clone mirror did not flip after turning (was $before, now '" + $state.Mirror + "')")
            return
        }
        Write-QaLog PASS ("clone facing flipped: $before -> $($state.Mirror)")

        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'testwalk 0 1' -TimeoutSeconds 20)
        $idle = $false
        for ($i = 0; $i -lt 20; $i++) {
            Assert-QaDeadline
            Start-Sleep -Milliseconds 500
            $state = Get-QaAnimState -Endpoint $b
            if ($state.CurrentAnim -match '^Idle') { $idle = $true; break }
        }
        if (-not $idle) {
            Set-QaGateResult FAIL ("B clone did not return to Idle (currentAnim='" + $state.CurrentAnim + "')")
            return
        }
        Write-QaLog PASS 'clone returned to Idle after input stopped'

        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'net intsync on' -TimeoutSeconds 20)
        [void](Invoke-QaBridgeExec -Endpoint $b -Command 'net intsync on' -TimeoutSeconds 20)
        $toggleKey = Get-QaToggleKey -Endpoint $a
        if (-not $toggleKey) {
            Set-QaGateResult FAIL 'no InteractiveElementLogic_ToggleGPE element in the scene to sync'
            return
        }
        $beforeB = Get-QaApplied -Endpoint $b
        # Let the re-enabled interaction wire settle, then retry the trigger: a toggle pressed in
        # the same instant as the command can be lost and the gate would test nothing.
        Start-Sleep -Seconds 2
        $trig = $null
        $afterB = $beforeB
        for ($try = 0; $try -lt 3; $try++) {
            $trig = Invoke-QaBridgeExec -Endpoint $a -Command ("ie triggerlogic $toggleKey") -TimeoutSeconds 30
            Write-QaLog INFO ("A trigger -> " + ($trig.Output -replace '\s+', ' '))
            Start-Sleep -Seconds 3
            $afterB = Get-QaApplied -Endpoint $b
            if ($afterB.Applied -gt $beforeB.Applied) { break }
        }
        Write-QaLog INFO ("B applied before=" + $beforeB.Applied + " after=" + $afterB.Applied + " lastKey=" + $afterB.LastKey)
        if ($afterB.Applied -le $beforeB.Applied) {
            Set-QaGateResult FAIL ("B did not apply A's interaction (applied " + $beforeB.Applied + ' -> ' + $afterB.Applied + ')')
            return
        }
        $keyA = ([regex]::Match($trig.Output, 'key=(0x[0-9A-Fa-f]+)')).Groups[1].Value
        if ($keyA -and $afterB.LastKey -and $keyA -ne $afterB.LastKey) {
            Set-QaGateResult FAIL ("interaction key mismatch: A=$keyA B=" + $afterB.LastKey)
            return
        }
        Set-QaGateResult PASS 'clone walked, turned, idled, and applied the host interaction'
    } finally {
        Stop-QaCoopPair -Pair $pair
    }
}

function Invoke-ChestGate {
    $pair = Start-QaCoopPair -Scene 'CIT_LOW_02' -LevelCommand 'mysterychest' `
        -HostEnvironment $script:QaHostEnv -ClientEnvironment $script:QaClientEnv `
        -HostPort $HostPort -JoinPort $JoinPort -HostAddress $HostAddress
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint
        $chestKey = ''
        for ($i = 0; $i -lt 12; $i++) {
            Assert-QaDeadline
            $scan = (Invoke-QaBridgeExec -Endpoint $a -Command 'ie scan' -TimeoutSeconds 30).Output
            $m = [regex]::Match($scan, 'key=0x([0-9A-Fa-f]+)[\s\S]{0,320}?InteractiveElementLogic_(Chest|CollectibleItem|InventoryItem|Loot)')
            if ($m.Success) { $chestKey = '0x' + $m.Groups[1].Value; break }
            Start-Sleep -Seconds 5
        }
        if (-not $chestKey) {
            Set-QaGateResult FAIL 'no chest or pickup interaction element in CIT_LOW_02'
            return
        }
        # 1) Clone instigator filter: a cloned body overlapping the CIT_LOW_02 WorldPortal must
        #    never fire TriggerLogic or request a portal load. The POPCOOP_MUTANT_CLONE_TRIGGERS
        #    twin removes IsCloneInstigator and breaks this check.
        $portalKey = '0x18DA06CD39B40F9A'
        [void](Invoke-QaBridgeExec -Endpoint $b -Command 'ie settle 0' -TimeoutSeconds 20)
        $appliedA0 = (Invoke-QaBridgeExec -Endpoint $a -Command 'ie applied' -TimeoutSeconds 20).Output
        $portalA0 = if ($appliedA0 -match 'portalLoads=(\d+)') { [int]$Matches[1] } else { 0 }
        $cloneTrig = Invoke-QaBridgeExec -Endpoint $b -Command ("ie triggerclone $portalKey") -TimeoutSeconds 20
        Write-QaLog INFO ("B triggerclone $portalKey -> " + ($cloneTrig.Output -replace '\s+', ' '))
        Start-Sleep -Seconds 2
        $appliedA1 = (Invoke-QaBridgeExec -Endpoint $a -Command 'ie applied' -TimeoutSeconds 20).Output
        $portalA1 = if ($appliedA1 -match 'portalLoads=(\d+)') { [int]$Matches[1] } else { 0 }
        $sceneAfterClone = Invoke-QaBridgeScene -Endpoint $a
        if ($portalA1 -gt $portalA0 -or $sceneAfterClone -notmatch 'CIT_LOW_02') {
            Set-QaGateResult FAIL ("clone instigator fired WorldPortal ($portalA0 -> $portalA1, scene=$sceneAfterClone)")
            return
        }

        # 2) Deferred interaction drain: an interaction arriving while a transition settle window is
        #    open on B must be buffered in DeferredInteractions and applied once settled. The
        #    POPCOOP_MUTANT_INTERACT_EARLY twin applies it before the stable window and drops it.
        $beforeB = Get-QaApplied -Endpoint $b
        [void](Invoke-QaBridgeExec -Endpoint $b -Command 'ie settle 2.5' -TimeoutSeconds 20)
        $complete = Invoke-QaBridgeExec -Endpoint $a -Command ("ie complete $chestKey") -TimeoutSeconds 30
        Write-QaLog INFO ("A complete $chestKey -> " + ($complete.Output -replace '\s+', ' '))
        Start-Sleep -Seconds 5
        $afterB = Get-QaApplied -Endpoint $b
        if ($afterB.Applied -le $beforeB.Applied) {
            Set-QaGateResult FAIL ("B did not apply the chest completion (applied " + $beforeB.Applied + ' -> ' + $afterB.Applied + ')')
            return
        }
        Start-Sleep -Seconds 2
        $scanA = (Invoke-QaBridgeExec -Endpoint $a -Command 'ie scan' -TimeoutSeconds 30).Output
        $scanB = (Invoke-QaBridgeExec -Endpoint $b -Command 'ie scan' -TimeoutSeconds 30).Output
        $stateA = ([regex]::Match($scanA, "key=$chestKey\b[\s\S]{0,240}?state=(\w+)")).Groups[1].Value
        $stateB = ([regex]::Match($scanB, "key=$chestKey\b[\s\S]{0,240}?state=(\w+)")).Groups[1].Value
        if (-not $stateA -or -not $stateB) {
            Set-QaGateResult FAIL "chest state unreadable: A='$stateA' B='$stateB'"
            return
        }
        if ($stateA -ne $stateB) {
            Set-QaGateResult FAIL "chest state mismatch: A=$stateA B=$stateB"
            return
        }
        Set-QaGateResult PASS "chest completion applied on the peer, state=$stateA on both"
    } finally {
        Stop-QaCoopPair -Pair $pair
    }
}

function Invoke-ReconnectGate {
    $pair = Start-QaPair
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint
        $before = Get-QaApplied -Endpoint $b
        $rxBefore = [int]([regex]::Match((Get-QaAnimState -Endpoint $b).Raw, 'rx=(\d+)')).Groups[1].Value
        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'net stop' -TimeoutSeconds 20)
        # The command may be queued behind a long frame; do not sample the client until the host
        # itself reports offline, or the outage was never exercised.
        $stopped = $false
        for ($i = 0; $i -lt 20; $i++) {
            Start-Sleep -Milliseconds 500
            if ((Invoke-QaBridgeExec -Endpoint $a -Command 'net status' -TimeoutSeconds 10).Output -match 'offline') {
                $stopped = $true; break
            }
        }
        if (-not $stopped) {
            Set-QaGateResult FAIL 'host did not report offline after net stop; the outage was not exercised'
            return
        }
        Write-QaLog INFO 'host stopped; client must detect silence and retry'
        # Baseline after the host is offline: packets already in flight at the stop are not an
        # outage leak.
        Start-Sleep -Seconds 1
        $rxBefore = [int]([regex]::Match((Get-QaAnimState -Endpoint $b).Raw, 'rx=(\d+)')).Groups[1].Value
        for ($s = 0; $s -lt 8; $s++) {
            Start-Sleep -Seconds 1
            $sa = (Invoke-QaBridgeExec -Endpoint $a -Command 'net status' -TimeoutSeconds 10).Output
            $sb = (Get-QaAnimState -Endpoint $b).Raw
            $rx = [regex]::Match($sb, 'rx=(\d+)').Groups[1].Value
            $fresh = [regex]::Match($sb, 'fresh=(True|False)').Groups[1].Value
            Write-QaLog INFO ("outage +{0}s host='{1}' client rx={2} fresh={3}" -f ($s + 1), ($sa -replace '\s+', ' ').Trim(), $rx, $fresh)
        }
        $rxMid = [int]([regex]::Match((Get-QaAnimState -Endpoint $b).Raw, 'rx=(\d+)')).Groups[1].Value
        Start-Sleep -Seconds 6
        [void](Invoke-QaBridgeExec -Endpoint $a -Command "net host $HostPort" -TimeoutSeconds 30)
        Write-QaLog INFO "host back on $HostPort"
        [void](Wait-QaConnected -Endpoints @($a, $b) -Seconds 60)
        Start-Sleep -Seconds 4
        $rxAfter = [int]([regex]::Match((Get-QaAnimState -Endpoint $b).Raw, 'rx=(\d+)')).Groups[1].Value
        $after = Get-QaApplied -Endpoint $b
        Write-QaLog INFO ("B rx before=$rxBefore mid-outage=$rxMid after=$rxAfter applied " + $before.Applied + ' -> ' + $after.Applied)
        if ($rxMid -gt $rxBefore) {
            Set-QaGateResult FAIL "client kept receiving snapshots during the outage (rx $rxBefore -> $rxMid); the reconnect path was not exercised"
            return
        }
        if ($rxAfter -le $rxMid) {
            Set-QaGateResult FAIL "client received no snapshots after the host returned (rx $rxMid -> $rxAfter)"
            return
        }
        Set-QaGateResult PASS "client traffic stopped during the outage (rx $rxBefore -> $rxMid) and resumed after the host restarted (rx -> $rxAfter)"
    } finally {
        Stop-QaCoopPair -Pair $pair
    }
}

function Invoke-EnemyDamageGate {
    $pair = Start-QaPair
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint
        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'net actors on' -TimeoutSeconds 20)
        Invoke-SpawnTutorialAi -Endpoint $a
        Start-Sleep -Seconds 12
        $listA = Get-QaActorList -Endpoint $a
        $listB = Get-QaActorList -Endpoint $b
        Write-QaLog INFO ("AI count host=" + $listA.Count + " client=" + $listB.Count)
        if ($listA.Count -lt 1 -or $listB.Count -lt 1) {
            Set-QaGateResult FAIL 'tutorial AI did not spawn on both clients (actor stream or spawn keys)'
            return
        }
        $keyB = $listB.Items[0].Key
        $countA = $listA.Count
        $countB = $listB.Count

        [void](Invoke-QaBridgeExec -Endpoint $b -Command ("net aisethp $keyB 10") -TimeoutSeconds 30)
        $low = $false
        for ($i = 0; $i -lt 12; $i++) {
            Assert-QaDeadline
            Start-Sleep -Seconds 2
            $listA = Get-QaActorList -Endpoint $a
            foreach ($actor in $listA.Items) {
                if ($actor.Hp -lt 0.9) { $low = $true; break }
            }
            if ($low) { break }
        }
        if (-not $low) {
            Set-QaGateResult FAIL 'client damage did not reach the host (no low-hp actor on host)'
            return
        }
        Write-QaLog PASS 'client damage applied on the host'

        # Lower-HP-wins: if the client's copy heals back to full, the host must keep the low value.
        # The POPCOOP_MUTANT_HP_OVERWRITE twin breaks exactly this assertion.
        [void](Invoke-QaBridgeExec -Endpoint $b -Command ("net aisethp $keyB 40") -TimeoutSeconds 30)
        Start-Sleep -Seconds 4
        $stillLow = $false
        foreach ($actor in (Get-QaActorList -Endpoint $a).Items) {
            if ($actor.Hp -lt 0.9) { $stillLow = $true; break }
        }
        if (-not $stillLow) {
            Set-QaGateResult FAIL 'host healed when the client copy returned to full HP (lower-HP rule broken)'
            return
        }
        Write-QaLog PASS 'host kept the lower HP when the client copy healed'

        [void](Invoke-QaBridgeExec -Endpoint $b -Command ("net aisethp $keyB 0") -TimeoutSeconds 30)
        $finalA = $countA
        $finalB = $countB
        for ($i = 0; $i -lt 12; $i++) {
            Assert-QaDeadline
            Start-Sleep -Seconds 2
            $finalA = (Get-QaActorList -Endpoint $a).Count
            $finalB = (Get-QaActorList -Endpoint $b).Count
            if ($finalA -lt $countA -and $finalB -lt $countB) { break }
        }
        if ($finalA -ge $countA -or $finalB -ge $countB) {
            Set-QaGateResult FAIL ("client kill did not propagate: host $countA->$finalA client $countB->$finalB")
            return
        }
        if ((($countA - $finalA) -ne 1) -or (($countB - $finalB) -ne 1)) {
            Set-QaGateResult FAIL ("one kill removed more than one actor: host $countA->$finalA client $countB->$finalB")
            return
        }
        Set-QaGateResult PASS ("two-way enemy health and death: host $countA->$finalA client $countB->$finalB")
    } finally {
        Stop-QaCoopPair -Pair $pair
    }
}

function Invoke-EnemyPosGate {
    $pair = Start-QaPair
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint
        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'net actors on' -TimeoutSeconds 20)
        Invoke-SpawnTutorialAi -Endpoint $a
        Start-Sleep -Seconds 10
        $listA = Get-QaActorList -Endpoint $a
        $listB = Get-QaActorList -Endpoint $b
        if ($listA.Count -lt 1 -or $listB.Count -lt 1) {
            Set-QaGateResult FAIL ("no AI on both clients (host=" + $listA.Count + " client=" + $listB.Count + ')')
            return
        }
        $max = Get-QaMaxNearestDistance -A $listA.Items -B $listB.Items
        for ($i = 0; $i -lt 10; $i++) {
            Assert-QaDeadline
            Start-Sleep -Seconds 3
            $listA = Get-QaActorList -Endpoint $a
            $listB = Get-QaActorList -Endpoint $b
            $max = Get-QaMaxNearestDistance -A $listA.Items -B $listB.Items
            Write-QaLog INFO ("+{0}s max nearest {1:N2} m" -f (($i + 1) * 3), $max)
            if ($max -lt 0.8) { break }
        }
        if ($max -ge 1.0) {
            Set-QaGateResult FAIL ("client AI did not converge to host positions (max nearest {0:N2} m)" -f $max)
            return
        }
        Set-QaGateResult PASS ("enemy positions converged (max nearest {0:N2} m)" -f $max)
    } finally {
        Stop-QaCoopPair -Pair $pair
    }
}

function Invoke-AnimGate {
    $pair = Start-QaPair
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint
        [void](Wait-QaPlayerCount -Endpoint $b -Count 2 -Seconds 30)
        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'net playanim AttackCombo01' -TimeoutSeconds 30)
        $seen = $false
        $state = $null
        for ($i = 0; $i -lt 20; $i++) {
            Assert-QaDeadline
            Start-Sleep -Milliseconds 400
            $state = Get-QaAnimState -Endpoint $b
            if ($state.RemoteAnim -eq 'AttackCombo01') { $seen = $true; break }
        }
        if (-not $seen) {
            Set-QaGateResult FAIL ("peer never reported remoteAnim=AttackCombo01 (last='" + $state.RemoteAnim + "')")
            return
        }
        Write-QaLog PASS 'peer reported the host attack animation'
        $logPath = Join-Path $pair.B.InstallDir 'BepInEx\config\popcoop\plugin.log'
        $hit = $null
        if (Test-Path -LiteralPath $logPath) {
            $hit = Select-String -LiteralPath $logPath -Pattern 'clone remote anim -> AttackCombo01' -ErrorAction SilentlyContinue | Select-Object -Last 1
        }
        if (-not $hit) {
            Set-QaGateResult FAIL "B plugin.log has no 'clone remote anim -> AttackCombo01' line"
            return
        }
        Set-QaGateResult PASS 'clone played the remote animation (bridge and game log agree)'
    } finally {
        Stop-QaCoopPair -Pair $pair
    }
}

function Invoke-PlayerDeathGate {
    $pair = Start-QaPair
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint
        [void](Wait-QaPlayerCount -Endpoint $b -Count 2 -Seconds 30)
        $baseB = (Get-QaPlayers -Endpoint $b).Count
        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'net playerdie' -TimeoutSeconds 20)
        Start-Sleep -Seconds 3
        $deadB = (Get-QaPlayers -Endpoint $b).Count
        Write-QaLog INFO "B players after death: $deadB (was $baseB)"
        if ($deadB -ge $baseB) {
            Set-QaGateResult FAIL "peer did not hide the dead player clone (count $baseB -> $deadB)"
            return
        }
        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'net playerrevive' -TimeoutSeconds 20)
        Start-Sleep -Seconds 3
        $backB = (Get-QaPlayers -Endpoint $b).Count
        Write-QaLog INFO "B players after revive: $backB"
        if ($backB -ne $baseB) {
            Set-QaGateResult FAIL "peer did not restore the clone on respawn (count $baseB -> $backB)"
            return
        }
        Set-QaGateResult PASS 'clone hidden on death and restored on respawn'
    } finally {
        Stop-QaCoopPair -Pair $pair
    }
}

function Invoke-PortalGate {
    $pair = Start-QaPair
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint

        $loaded = $false
        for ($try = 0; $try -lt 20; $try++) {
            Assert-QaDeadline
            $g = Invoke-QaBridgeExec -Endpoint $a -Command 'level goto mysterychest' -TimeoutSeconds 60
            Write-QaLog INFO ("A level goto mysterychest -> " + ($g.Output -replace '\s+', ' '))
            if ($g.Ok) { $loaded = $true; break }
            if ($g.Output -match 'busy') { Start-Sleep -Seconds 4; continue }
            break
        }
        if (-not $loaded) {
            Set-QaGateResult FAIL 'host failed to start level goto mysterychest'
            return
        }

        $sceneA = Wait-QaScene -Endpoint $a -Pattern 'CIT_LOW_02' -Seconds 90
        $sceneB = Wait-QaScene -Endpoint $b -Pattern 'CIT_LOW_02' -Seconds 90
        if ($sceneA -notmatch 'CIT_LOW_02' -or $sceneB -notmatch 'CIT_LOW_02') {
            Set-QaGateResult FAIL "pair did not reach CIT_LOW_02 (A='$sceneA' B='$sceneB')"
            return
        }
        Write-QaLog INFO "both in CIT_LOW_02 (A=$sceneA B=$sceneB); settling 16s"
        Start-Sleep -Seconds 16
        Assert-QaDeadline

        $trig = Invoke-QaBridgeExec -Endpoint $b -Command 'ie triggerlogic 0x18DA06CD39B40F9A' -TimeoutSeconds 30
        Write-QaLog INFO ("B trigger portal -> " + ($trig.Output -replace '\s+', ' '))
        if (-not $trig.Ok) {
            Set-QaGateResult FAIL ("B failed to trigger WorldPortal 0x18DA06CD39B40F9A: " + ($trig.Output -replace '\s+', ' '))
            return
        }

        $destA = Wait-QaScene -Endpoint $a -Pattern 'CIT_LOW_11' -Seconds 90
        $destB = Wait-QaScene -Endpoint $b -Pattern 'CIT_LOW_11' -Seconds 90
        if ($destA -notmatch 'CIT_LOW_11' -or $destB -notmatch 'CIT_LOW_11') {
            Set-QaGateResult FAIL "both did not reach CIT_LOW_11 after portal (A='$destA' B='$destB')"
            return
        }
        Write-QaLog PASS "both reached CIT_LOW_11 (A=$destA B=$destB); holding 10s to verify sync and liveness"

        for ($s = 1; $s -le 5; $s++) {
            Assert-QaDeadline
            Start-Sleep -Seconds 2
            $procA = Get-Process -Id $pair.A.Pid -ErrorAction SilentlyContinue
            $procB = Get-Process -Id $pair.B.Pid -ErrorAction SilentlyContinue
            if ($null -eq $procA -or $null -eq $procB) {
                Set-QaGateResult FAIL ("game process exited during CIT_LOW_11 hold +{0}s (A_alive={1} B_alive={2})" -f ($s * 2), ($null -ne $procA), ($null -ne $procB))
                return
            }
            $sa = (Invoke-QaBridgeExec -Endpoint $a -Command 'net status' -TimeoutSeconds 20).Output
            $sb = (Invoke-QaBridgeExec -Endpoint $b -Command 'net status' -TimeoutSeconds 20).Output
            if ($sa -notmatch 'connected, port' -or $sb -notmatch 'connected, port') {
                Set-QaGateResult FAIL ("connection lost during CIT_LOW_11 hold +{0}s (A='{1}' B='{2}')" -f ($s * 2), ($sa -replace '\s+', ' '), ($sb -replace '\s+', ' '))
                return
            }
            $curA = Invoke-QaBridgeScene -Endpoint $a
            $curB = Invoke-QaBridgeScene -Endpoint $b
            if ($curA -notmatch 'CIT_LOW_11' -or $curB -notmatch 'CIT_LOW_11') {
                Set-QaGateResult FAIL ("scene drifted during CIT_LOW_11 hold +{0}s (A='$curA' B='$curB')" -f ($s * 2))
                return
            }
            Write-QaLog INFO ("CIT_LOW_11 +{0}s A=$curA B=$curB connected=True" -f ($s * 2))
        }

        [void](Wait-QaPlayerCount -Endpoint $a -Count 2 -Seconds 30)
        [void](Wait-QaPlayerCount -Endpoint $b -Count 2 -Seconds 30)
        Assert-QaCoopMode -Pair $pair -Scene 'CIT_LOW_11'
        Set-QaGateResult PASS 'client WorldPortal transitioned both peers from CIT_LOW_02 to CIT_LOW_11 and stayed synced and alive for 10s'
    } finally {
        Stop-QaCoopPair -Pair $pair
    }
}

function Get-QaStoryRead {
    param([string]$Endpoint)
    $r = Invoke-QaBridgeExec -Endpoint $Endpoint -Command 'story read' -TimeoutSeconds 20
    $sync = [regex]::Match($r.Output, 'sync=(on|off)')
    $applied = [regex]::Match($r.Output, 'applied=(\d+)')
    $sent = [regex]::Match($r.Output, 'sent=(\d+)')
    $vision = [regex]::Match($r.Output, 'vision field=([^\s|]+)')
    return [pscustomobject]@{
        Ok      = $r.Ok
        Sync    = if ($sync.Success) { $sync.Groups[1].Value } else { '' }
        Applied = if ($applied.Success) { [int]$applied.Groups[1].Value } else { -1 }
        Sent    = if ($sent.Success) { [int]$sent.Groups[1].Value } else { -1 }
        Vision  = if ($vision.Success) { $vision.Groups[1].Value } else { '' }
        Raw     = $r.Output
    }
}

function Get-QaCombatState {
    param([string]$Endpoint)
    $r = Invoke-QaBridgeExec -Endpoint $Endpoint -Command 'net combat status' -TimeoutSeconds 20
    $enabled = [regex]::Match($r.Output, 'combat=(on|off)')
    $sent = [regex]::Match($r.Output, 'combatSent=(\d+)')
    $applied = [regex]::Match($r.Output, 'combatApplied=(\d+)')
    $dropped = [regex]::Match($r.Output, 'combatDropped=(\d+)')
    return [pscustomobject]@{
        Ok      = $r.Ok
        Enabled = if ($enabled.Success) { $enabled.Groups[1].Value } else { '' }
        Sent    = if ($sent.Success) { [int]$sent.Groups[1].Value } else { -1 }
        Applied = if ($applied.Success) { [int]$applied.Groups[1].Value } else { -1 }
        Dropped = if ($dropped.Success) { [int]$dropped.Groups[1].Value } else { -1 }
        Raw     = $r.Output
    }
}

function Invoke-StoryCombatGate {
    $hostEnv = @{}
    foreach ($k in $script:QaHostEnv.Keys) { $hostEnv[$k] = $script:QaHostEnv[$k] }
    $hostEnv['POPCOOP_STORY_SYNC'] = '1'
    $hostEnv['POPCOOP_HIT_EVENTS'] = '1'

    $clientEnv = @{}
    foreach ($k in $script:QaClientEnv.Keys) { $clientEnv[$k] = $script:QaClientEnv[$k] }
    $clientEnv['POPCOOP_STORY_SYNC'] = '1'
    $clientEnv['POPCOOP_HIT_EVENTS'] = '1'

    $pair = Start-QaCoopPair -Scene 'KIN_BAT_02' -LevelCommand 'KIN_BAT_02' `
        -HostEnvironment $hostEnv -ClientEnvironment $clientEnv `
        -HostPort $HostPort -JoinPort $JoinPort -HostAddress $HostAddress
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint

        $storyA0 = Get-QaStoryRead -Endpoint $a
        $storyB0 = Get-QaStoryRead -Endpoint $b
        Write-QaLog INFO ("story before A: " + ($storyA0.Raw -replace '\s+', ' '))
        Write-QaLog INFO ("story before B: " + ($storyB0.Raw -replace '\s+', ' '))
        if ($storyA0.Sync -ne 'on' -or $storyB0.Sync -ne 'on') {
            Set-QaGateResult FAIL ("story sync not enabled (A=$($storyA0.Sync) B=$($storyB0.Sync))")
            return
        }

        $setVision = Invoke-QaBridgeExec -Endpoint $a -Command 'story set vision 1' -TimeoutSeconds 20
        Write-QaLog INFO ("A story set vision 1 -> " + ($setVision.Output -replace '\s+', ' '))
        if (-not $setVision.Ok) {
            Set-QaGateResult FAIL ("story set vision 1 failed on host: " + ($setVision.Output -replace '\s+', ' '))
            return
        }

        $replicated = $false
        $storyB1 = $storyB0
        for ($i = 0; $i -lt 10; $i++) {
            Assert-QaDeadline
            Start-Sleep -Seconds 2
            $storyB1 = Get-QaStoryRead -Endpoint $b
            if ($storyB1.Vision -eq '1' -and $storyB1.Applied -ge 1 -and ($storyA0.Vision -ne '0' -or $storyB1.Applied -gt $storyB0.Applied)) {
                $replicated = $true
                break
            }
        }
        Write-QaLog INFO ("story after B: " + ($storyB1.Raw -replace '\s+', ' '))
        if (-not $replicated) {
            Set-QaGateResult FAIL ("story set vision did not replicate host -> client (vision=$($storyB1.Vision) applied=$($storyB0.Applied)->$($storyB1.Applied))")
            return
        }
        Write-QaLog PASS ("story set vision replicated host -> client (vision field=1, B applied=$($storyB1.Applied))")

        $combatA0 = Get-QaCombatState -Endpoint $a
        $combatB0 = Get-QaCombatState -Endpoint $b
        Write-QaLog INFO ("combat before A: " + ($combatA0.Raw -replace '\s+', ' '))
        Write-QaLog INFO ("combat before B: " + ($combatB0.Raw -replace '\s+', ' '))
        if ($combatA0.Enabled -ne 'on' -or $combatB0.Enabled -ne 'on') {
            Set-QaGateResult FAIL ("hit events not enabled (A=$($combatA0.Enabled) B=$($combatB0.Enabled))")
            return
        }

        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'net actors on' -TimeoutSeconds 20)
        Invoke-SpawnTutorialAi -Endpoint $a
        Start-Sleep -Seconds 12

        $listA = Get-QaActorList -Endpoint $a
        $listB = Get-QaActorList -Endpoint $b
        Write-QaLog INFO ("AI count host=" + $listA.Count + " client=" + $listB.Count)
        if ($listA.Count -lt 1 -or $listB.Count -lt 1) {
            Set-QaGateResult FAIL 'tutorial AI did not spawn on both clients'
            return
        }

        $activeB = @($listB.Items | Where-Object { $_.Active -and $_.Hp -gt 0.1 })
        $targetB = if ($activeB.Count -gt 0) { $activeB[0] } else { $listB.Items[0] }
        $hitB = Invoke-QaBridgeExec -Endpoint $b -Command ("net aisethp " + $targetB.Key + ' 20') -TimeoutSeconds 30
        Write-QaLog INFO ("B aisethp -> " + ($hitB.Output -replace '\s+', ' '))
        if (-not $hitB.Ok) {
            Set-QaGateResult FAIL ("client aisethp failed: " + ($hitB.Output -replace '\s+', ' '))
            return
        }

        $c2hOk = $false
        $combatA1 = $combatA0
        for ($i = 0; $i -lt 12; $i++) {
            Assert-QaDeadline
            Start-Sleep -Seconds 2
            $combatA1 = Get-QaCombatState -Endpoint $a
            if ($combatA1.Applied -ge 1 -and $combatA1.Applied -gt $combatA0.Applied) {
                $c2hOk = $true
                break
            }
        }
        Write-QaLog INFO ("combat after client->host A: " + ($combatA1.Raw -replace '\s+', ' '))
        if (-not $c2hOk) {
            Set-QaGateResult FAIL ("client -> host hit event did not apply on host (combatApplied $($combatA0.Applied)->$($combatA1.Applied))")
            return
        }
        Write-QaLog PASS ("client -> host combat hit applied (host combatApplied=$($combatA1.Applied))")

        $listA = Get-QaActorList -Endpoint $a
        $fullA = @($listA.Items | Where-Object { $_.Active -and $_.Hp -gt 0.8 })
        $aliveA = @($listA.Items | Where-Object { $_.Active -and $_.Hp -gt 0.15 })
        $targetA = if ($fullA.Count -gt 0) { $fullA[0] } elseif ($aliveA.Count -gt 0) { $aliveA[0] } else { $listA.Items[0] }
        $hpTarget = if ($targetA.Hp -gt 0.6) { 10 } else { 5 }
        $hitA = Invoke-QaBridgeExec -Endpoint $a -Command ("net aisethp " + $targetA.Key + " $hpTarget") -TimeoutSeconds 30
        Write-QaLog INFO ("A aisethp -> " + ($hitA.Output -replace '\s+', ' '))
        if (-not $hitA.Ok) {
            Set-QaGateResult FAIL ("host aisethp failed: " + ($hitA.Output -replace '\s+', ' '))
            return
        }

        $h2cOk = $false
        $combatB1 = $combatB0
        for ($i = 0; $i -lt 12; $i++) {
            Assert-QaDeadline
            Start-Sleep -Seconds 2
            $combatB1 = Get-QaCombatState -Endpoint $b
            if ($combatB1.Applied -ge 1 -and $combatB1.Applied -gt $combatB0.Applied) {
                $h2cOk = $true
                break
            }
        }
        Write-QaLog INFO ("combat after host->client B: " + ($combatB1.Raw -replace '\s+', ' '))
        if (-not $h2cOk) {
            Set-QaGateResult FAIL ("host -> client hit event did not apply on client (combatApplied $($combatB0.Applied)->$($combatB1.Applied))")
            return
        }
        Write-QaLog PASS ("host -> client combat hit applied (client combatApplied=$($combatB1.Applied))")

        Set-QaGateResult PASS ("story vision replicated host->client and combatApplied>=1 both ways (host=$($combatA1.Applied) client=$($combatB1.Applied))")
    } finally {
        Stop-QaCoopPair -Pair $pair
    }
}

function Invoke-CharacterGate {
    $hostEnv = @{}
    foreach ($k in $script:QaHostEnv.Keys) { $hostEnv[$k] = $script:QaHostEnv[$k] }
    $hostEnv['POPCOOP_STORY_SYNC'] = '1'
    $clientEnv = @{}
    foreach ($k in $script:QaClientEnv.Keys) { $clientEnv[$k] = $script:QaClientEnv[$k] }
    $clientEnv['POPCOOP_STORY_SYNC'] = '1'
    $pair = Start-QaCoopPair -Scene 'KIN_BAT_02' -LevelCommand 'KIN_BAT_02' `
        -HostEnvironment $hostEnv -ClientEnvironment $clientEnv `
        -HostPort $HostPort -JoinPort $JoinPort -HostAddress $HostAddress
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint

        # 1) Full unlockable-ability replication (not just the six ability flags).
        $unlock = Invoke-QaBridgeExec -Endpoint $a -Command 'story unlock 13' -TimeoutSeconds 20
        Write-QaLog INFO ("A story unlock 13 -> " + ($unlock.Output -replace '\s+', ' '))
        if (-not $unlock.Ok) {
            Set-QaGateResult FAIL ("host could not unlock DoubleJump: " + ($unlock.Output -replace '\s+', ' '))
            return
        }
        $abilitySeen = $false
        for ($i = 0; $i -lt 10; $i++) {
            Assert-QaDeadline
            Start-Sleep -Seconds 2
            $abilities = (Invoke-QaBridgeExec -Endpoint $b -Command 'story abilities' -TimeoutSeconds 20).Output
            if ($abilities -match 'DoubleJump') { $abilitySeen = $true; break }
        }
        Write-QaLog INFO ("B story abilities -> " + ($abilities -replace '\s+', ' '))
        if (-not $abilitySeen) {
            Set-QaGateResult FAIL 'DoubleJump did not replicate host -> client'
            return
        }
        Write-QaLog PASS 'unlockable ability replicated host -> client'

        # 2) Default model: character progression is per player, so an item granted on the host
        # must NOT appear on the client.
        $before = (Invoke-QaBridgeExec -Endpoint $b -Command 'story inv' -TimeoutSeconds 20).Output
        $beforeMatch = [regex]::Match($before, '4=(\d+)')
        $beforeCount = if ($beforeMatch.Success) { [int]$beforeMatch.Groups[1].Value } else { 0 }

        $giveLocal = Invoke-QaBridgeExec -Endpoint $a -Command 'story give 4 3' -TimeoutSeconds 20
        Write-QaLog INFO ("A story give 4 3 (per-player) -> " + ($giveLocal.Output -replace '\s+', ' '))
        if (-not $giveLocal.Ok) {
            Set-QaGateResult FAIL ("host could not add HaomaFragment: " + ($giveLocal.Output -replace '\s+', ' '))
            return
        }
        Start-Sleep -Seconds 4
        $after = (Invoke-QaBridgeExec -Endpoint $b -Command 'story inv' -TimeoutSeconds 20).Output
        $afterMatch = [regex]::Match($after, '4=(\d+)')
        $afterCount = if ($afterMatch.Success) { [int]$afterMatch.Groups[1].Value } else { 0 }
        if ($afterCount -ne $beforeCount) {
            Set-QaGateResult FAIL ("per-player inventory leaked to the client (HaomaFragment $beforeCount -> $afterCount)")
            return
        }
        Write-QaLog PASS "inventory stayed per-player (HaomaFragment=$beforeCount on both before/after)"

        # 2b) Opt-in shared inventory: both peers enable it, then a host grant must reach the client.
        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'story sharedinv on' -TimeoutSeconds 20)
        [void](Invoke-QaBridgeExec -Endpoint $b -Command 'story sharedinv on' -TimeoutSeconds 20)
        $giveShared = Invoke-QaBridgeExec -Endpoint $a -Command 'story give 5 2' -TimeoutSeconds 20
        Write-QaLog INFO ("A story give 5 2 (shared) -> " + ($giveShared.Output -replace '\s+', ' '))
        $sharedGiven = 0
        $sharedMatch = [regex]::Match($giveShared.Output, '->\s*(\d+)')
        if ($sharedMatch.Success) { $sharedGiven = [int]$sharedMatch.Groups[1].Value }
        if (-not $giveShared.Ok -or $sharedGiven -lt 1) {
            Set-QaGateResult FAIL ("host could not add DamascusOre: " + ($giveShared.Output -replace '\s+', ' '))
            return
        }
        $sharedSeen = $false
        for ($i = 0; $i -lt 10; $i++) {
            Assert-QaDeadline
            Start-Sleep -Seconds 2
            $invShared = (Invoke-QaBridgeExec -Endpoint $b -Command 'story inv' -TimeoutSeconds 20).Output
            $sharedItem = [regex]::Match($invShared, '5=(\d+)')
            if ($sharedItem.Success -and [int]$sharedItem.Groups[1].Value -ge $sharedGiven) { $sharedSeen = $true; break }
        }
        Write-QaLog INFO ("B story inv (shared) -> " + ($invShared -replace '\s+', ' '))
        if (-not $sharedSeen) {
            Set-QaGateResult FAIL ("shared DamascusOre did not reach the client (host=$sharedGiven)")
            return
        }
        Write-QaLog PASS "shared inventory mirrored host -> client (DamascusOre=$sharedGiven)"

        # 3) Dialogue playback: when a conversation is active on both peers, their ids and line
        # positions must agree. If the scene has no active conversation at this point, the command
        # and trigger plumbing are still verified.
        $convA = Invoke-QaBridgeExec -Endpoint $a -Command 'conv' -TimeoutSeconds 20
        $convB = Invoke-QaBridgeExec -Endpoint $b -Command 'conv' -TimeoutSeconds 20
        Write-QaLog INFO ("A conv -> " + ($convA.Output -replace '\s+', ' '))
        Write-QaLog INFO ("B conv -> " + ($convB.Output -replace '\s+', ' '))
        if (-not $convA.Ok -or -not $convB.Ok) {
            Set-QaGateResult FAIL ("conv command failed (A=" + ($convA.Output -replace '\s+', ' ') + " B=" + ($convB.Output -replace '\s+', ' ') + ')')
            return
        }
        if ($convA.Output -match 'active=True' -and $convB.Output -match 'active=True') {
            $idA = [regex]::Match($convA.Output, 'id=(-?\d+)')
            $idB = [regex]::Match($convB.Output, 'id=(-?\d+)')
            if ($idA.Success -and $idB.Success) {
                if ($idA.Groups[1].Value -ne $idB.Groups[1].Value) {
                    Set-QaGateResult FAIL ("conversation ids differ (A=" + $idA.Groups[1].Value + " B=" + $idB.Groups[1].Value + ')')
                    return
                }
                $lineA = [regex]::Match($convA.Output, 'line=(-?\d+)')
                $lineB = [regex]::Match($convB.Output, 'line=(-?\d+)')
                if ($lineA.Success -and $lineB.Success) {
                    $delta = [Math]::Abs([int]$lineA.Groups[1].Value - [int]$lineB.Groups[1].Value)
                    if ($delta -gt 1) {
                        Set-QaGateResult FAIL ("conversation lines diverged by $delta (A=" + $lineA.Groups[1].Value + " B=" + $lineB.Groups[1].Value + ')')
                        return
                    }
                    Write-QaLog PASS ("conversation " + $idA.Groups[1].Value + " line sync A=" + $lineA.Groups[1].Value + " B=" + $lineB.Groups[1].Value)
                }
            }
        } else {
            Write-QaLog INFO 'no active conversation at the check point; trigger and command plumbing verified'
        }

        # 4) Conversation-choice sync: scene choices are not reachable in the test levels, so a
        # real OptionSelector is built in memory. The host picks option 0; the client must apply it.
        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'conv stop' -TimeoutSeconds 20)
        [void](Invoke-QaBridgeExec -Endpoint $b -Command 'conv stop' -TimeoutSeconds 20)
        $testA = Invoke-QaBridgeExec -Endpoint $a -Command 'conv testchoice 8' -TimeoutSeconds 20
        $testB = Invoke-QaBridgeExec -Endpoint $b -Command 'conv testchoice 8' -TimeoutSeconds 20
        Write-QaLog INFO ("A conv testchoice -> " + ($testA.Output -replace '\s+', ' '))
        Write-QaLog INFO ("B conv testchoice -> " + ($testB.Output -replace '\s+', ' '))
        if (-not $testA.Ok -or -not $testB.Ok) {
            Set-QaGateResult FAIL ("test choice did not open (A=" + ($testA.Output -replace '\s+', ' ') + " B=" + ($testB.Output -replace '\s+', ' ') + ')')
            return
        }

        $pick = Invoke-QaBridgeExec -Endpoint $a -Command 'conv pick 0' -TimeoutSeconds 20
        Write-QaLog INFO ("A conv pick 0 -> " + ($pick.Output -replace '\s+', ' '))
        Start-Sleep -Seconds 3

        $choiceA = (Invoke-QaBridgeExec -Endpoint $a -Command 'conv choice' -TimeoutSeconds 20).Output
        $choiceB = (Invoke-QaBridgeExec -Endpoint $b -Command 'conv choice' -TimeoutSeconds 20).Output
        Write-QaLog INFO ("A conv choice -> " + ($choiceA -replace '\s+', ' '))
        Write-QaLog INFO ("B conv choice -> " + ($choiceB -replace '\s+', ' '))
        if ($choiceA -notmatch 'decided=0' -or $choiceA -notmatch 'sent=1') {
            Set-QaGateResult FAIL ("host did not record/send the pick (" + ($choiceA -replace '\s+', ' ') + ')')
            return
        }
        if ($choiceB -notmatch 'decided=0' -or $choiceB -notmatch 'applied=1') {
            Set-QaGateResult FAIL ("client did not apply the pick (" + ($choiceB -replace '\s+', ' ') + ')')
            return
        }
        Write-QaLog PASS 'conversation choice 0 applied on both peers'

        Set-QaGateResult PASS "ability unlock replicated, inventory per-player by default and shared on demand, conversation lines and choices in sync"
    } finally {
        Stop-QaCoopPair -Pair $pair
    }
}

function Invoke-SaveTransferGate {
    $hostEnv = @{}
    foreach ($k in $script:QaHostEnv.Keys) { $hostEnv[$k] = $script:QaHostEnv[$k] }
    $clientEnv = @{}
    foreach ($k in $script:QaClientEnv.Keys) { $clientEnv[$k] = $script:QaClientEnv[$k] }
    $pair = Start-QaCoopPair -Scene 'KIN_BAT_02' -LevelCommand 'KIN_BAT_02' `
        -HostEnvironment $hostEnv -ClientEnvironment $clientEnv `
        -HostPort $HostPort -JoinPort $JoinPort -HostAddress $HostAddress
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint
        $servePort = $HostPort + 1

        $serve = Invoke-QaBridgeExec -Endpoint $a -Command ("save serve $servePort") -TimeoutSeconds 20
        Write-QaLog INFO ("A save serve -> " + ($serve.Output -replace '\s+', ' '))
        if (-not $serve.Ok) {
            Set-QaGateResult FAIL ("host save server failed: " + ($serve.Output -replace '\s+', ' '))
            return
        }

        $pull = Invoke-QaBridgeExec -Endpoint $b -Command ("save pull 127.0.0.1 $servePort") -TimeoutSeconds 60
        Write-QaLog INFO ("B save pull -> " + ($pull.Output -replace '\s+', ' '))
        if (-not $pull.Ok -or $pull.Output -notmatch 'status=Ready') {
            Set-QaGateResult FAIL ("save pull did not stage a ready import: " + ($pull.Output -replace '\s+', ' '))
            return
        }

        $staged = Join-Path $script:Qa.GameB 'BepInEx\config\popcoop\save-import\data001Slot.bin'
        $manifest = Join-Path $script:Qa.GameB 'BepInEx\config\popcoop\save-import\sha256'
        if (-not (Test-Path $staged)) {
            Set-QaGateResult FAIL ("staged save is missing: $staged")
            return
        }
        $stagedHash = (Get-FileHash $staged -Algorithm SHA256).Hash.ToLowerInvariant()
        $liveHash = (Get-FileHash $OwnerSave -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($stagedHash -ne $liveHash) {
            Set-QaGateResult FAIL ("staged save hash $stagedHash does not match the served slot $liveHash")
            return
        }
        Remove-Item $staged -Force -ErrorAction SilentlyContinue
        Remove-Item $manifest -Force -ErrorAction SilentlyContinue

        Set-QaGateResult PASS "save content transferred and staged (sha=$stagedHash), staging cleaned"
    } finally {
        Stop-QaCoopPair -Pair $pair
    }
}

function Invoke-ControlGate {
    $a = Start-QaGameClient -InstallDir $script:Qa.GameA -Label 'A' -Environment $script:QaHostEnv `
        -TargetScene 'KIN_BAT_02' -LevelCommand 'KIN_BAT_02'
    try {
        [void](Invoke-QaBridgeExec -Endpoint $a.Endpoint -Command 'net actors on' -TimeoutSeconds 20)
        Invoke-SpawnTutorialAi -Endpoint $a.Endpoint
        Start-Sleep -Seconds 12
        $list = Get-QaActorList -Endpoint $a.Endpoint
        if ($list.Count -lt 1) {
            Set-QaGateResult SKIP 'control could not run: no tutorial AI spawned in KIN_BAT_02'
            return
        }
        $actor = $list.Items[0]
        $set = Invoke-QaBridgeExec -Endpoint $a.Endpoint -Command ("net aisethp " + $actor.Key + ' 10') -TimeoutSeconds 30
        Write-QaLog INFO ("aisethp -> " + ($set.Output -replace '\s+', ' '))
        if (-not $set.Ok) {
            Set-QaGateResult FAIL ("the game refused aisethp: " + ($set.Output -replace '\s+', ' '))
            return
        }
        $maxMatch = [regex]::Match($set.Output, 'max=(\d+)')
        $afterMatch = [regex]::Match($set.Output, '->\s*([0-9.]+)')
        Start-Sleep -Seconds 2
        $readBack = Get-QaActorList -Endpoint $a.Endpoint
        $observed = $null
        foreach ($item in $readBack.Items) {
            if ($item.Key -eq $actor.Key) { $observed = $item.Hp; break }
        }
        if ($null -eq $observed) {
            Set-QaGateResult FAIL 'aisethp ran but the actor disappeared from net ailist'
            return
        }
        $expected = $null
        if ($maxMatch.Success -and [int]$maxMatch.Groups[1].Value -gt 0) {
            $expected = 10.0 / [double]$maxMatch.Groups[1].Value
        } elseif ($afterMatch.Success) {
            $expected = [double]$afterMatch.Groups[1].Value
        }
        Write-QaLog INFO ("control hp read back: observed=$observed expected=$expected")
        if ($null -eq $expected -or [math]::Abs($observed - $expected) -gt 0.05) {
            Set-QaGateResult FAIL 'the game HP path did not reflect the write (control failed)'
            return
        }
        Set-QaGateResult PASS "game's own HP path responded: hp=$observed (expected $expected); compare the co-op result against this"
    } finally {
        Stop-QaGameClient -Client $a
    }
}

function Invoke-InvariantsGate {
    $pair = Start-QaPair
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint
        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'net actors on' -TimeoutSeconds 20)
        Invoke-SpawnTutorialAi -Endpoint $a
        Start-Sleep -Seconds 10
        Write-QaLog INFO 'settle window done; sampling t0, t+3 s, t+6 s'
        $divergences = @()
        for ($i = 0; $i -lt 3; $i++) {
            Assert-QaDeadline
            if ($i -gt 0) { Start-Sleep -Seconds 3 }
            $listA = Get-QaActorList -Endpoint $a
            $listB = Get-QaActorList -Endpoint $b
            $sceneA = Invoke-QaBridgeScene -Endpoint $a
            $sceneB = Invoke-QaBridgeScene -Endpoint $b
            $aliveA = @($listA.Items | Where-Object { $_.Active -and $_.Hp -gt 0.01 }).Count
            $aliveB = @($listB.Items | Where-Object { $_.Active -and $_.Hp -gt 0.01 }).Count
            $max = Get-QaMaxNearestDistance -A $listA.Items -B $listB.Items
            Write-QaLog INFO ("t+{0}s scene={1}/{2} actors={3}/{4} alive={5}/{6} maxNearest={7:N2}m" -f ($i * 3), $sceneA, $sceneB, $listA.Count, $listB.Count, $aliveA, $aliveB, $max)
            $reasons = @(Get-QaDivergence -ListA $listA -ListB $listB)
            if ($sceneA -ne $sceneB) { $reasons += "scene differs: $sceneA / $sceneB" }
            if ($reasons.Count -gt 0) {
                foreach ($reason in $reasons) { Write-QaLog WARN ("t+{0}s divergence: {1}" -f ($i * 3), $reason) }
                if ($i -gt 0) { $divergences += ("t+" + ($i * 3) + 's ' + $reasons[0]) }
            }
        }
        if ($divergences.Count -gt 0) {
            Set-QaGateResult FAIL ("shared state diverged after the settle window: " + $divergences[0])
            return
        }
        Set-QaGateResult PASS 'actor count, alive, hp and nearest positions agreed in every post-settle sample'
    } finally {
        Stop-QaCoopPair -Pair $pair
    }
}

function Invoke-ChaosCall {
    param([int]$RpcPort, [string]$Method, [string]$ParamsJson = '{}')
    # Talk to the relay's newline JSON-RPC directly. Passing a JSON string through PowerShell to
    # python.exe strips the double quotes and chaos.py rejects it.
    $params = $ParamsJson | ConvertFrom-Json
    $request = @{ jsonrpc = '2.0'; id = 1; method = $Method; params = $params } | ConvertTo-Json -Compress -Depth 8
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        if (-not $client.ConnectAsync('127.0.0.1', $RpcPort).Wait(5000)) {
            throw "chaos RPC connect timeout on $RpcPort"
        }
        $client.ReceiveTimeout = 10000
        $stream = $client.GetStream()
        $writer = New-Object System.IO.StreamWriter($stream)
        $reader = New-Object System.IO.StreamReader($stream)
        $writer.WriteLine($request)
        $writer.Flush()
        $line = $reader.ReadLine()
        if (-not $line) { throw "chaos call $Method returned no reply" }
        $reply = $line | ConvertFrom-Json
        if ($null -ne $reply.error) { throw "chaos call $Method failed: $($reply.error | ConvertTo-Json -Compress)" }
        return $reply.result
    } finally {
        $client.Close()
    }
}

function Invoke-ChaosGate {
    $chaos = Join-Path $script:Qa.HubRoot 'tools\chaos\chaos.py'
    if (-not (Test-Path -LiteralPath $chaos)) {
        Set-QaGateResult SKIP "chaos tool missing: $chaos"
        return
    }
    $infoFile = Join-Path $script:Qa.Evidence 'chaos-info.json'
    $relayLog = Join-Path $script:Qa.Evidence 'chaos-badwifi.jsonl'
    if (Test-Path -LiteralPath $infoFile) { Remove-Item -LiteralPath $infoFile -Force }
    $argLine = '-I "{0}" relay --target 127.0.0.1:{1} --profile bad_wifi --seed {2} --log "{3}" --info-file "{4}"' -f `
        $chaos, $HostPort, $ChaosSeed, $relayLog, $infoFile
    $relay = Start-Process -FilePath $script:Qa.Python -ArgumentList $argLine -PassThru -WindowStyle Hidden
    Register-QaOwnedProcess -Process $relay
    $info = $null
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-Date) -lt $deadline) {
        Assert-QaDeadline
        if (Test-Path -LiteralPath $infoFile) {
            try { $info = Get-Content -LiteralPath $infoFile -Raw | ConvertFrom-Json } catch { }
            if ($info -and $info.listen) { break }
        }
        Start-Sleep -Milliseconds 500
    }
    if (-not $info) {
        Stop-QaOwnedProcesses -ProcessId ([int]$relay.Id)
        Set-QaGateResult FAIL 'chaos relay never wrote its info file'
        return
    }
    $listen = [int]$info.listen
    $rpc = [int]$info.rpc
    Write-QaLog INFO "relay profile=bad_wifi seed=$ChaosSeed listen=$listen rpc=$rpc log=$relayLog"

    $pair = Start-QaCoopPair -Scene 'KIN_BAT_02' -LevelCommand 'KIN_BAT_02' `
        -HostEnvironment $script:QaHostEnv -ClientEnvironment $script:QaClientEnv `
        -HostPort $HostPort -JoinPort $listen -HostAddress $HostAddress
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint
        Write-QaLog INFO "client joined the relay: A=$a B=$b join=$listen"

        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'net actors on' -TimeoutSeconds 20)
        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'net intsync on' -TimeoutSeconds 20)
        [void](Invoke-QaBridgeExec -Endpoint $b -Command 'net intsync on' -TimeoutSeconds 20)
        Invoke-SpawnTutorialAi -Endpoint $a
        Start-Sleep -Seconds 12
        $toggleKey = Get-QaToggleKey -Endpoint $a
        $failures = @()
        $profiles = @('lan', 'good_wifi', 'bad_wifi', 'hell')
        foreach ($profile in $profiles) {
            Assert-QaDeadline
            [void](Invoke-ChaosCall -RpcPort $rpc -Method 'set_profile' -ParamsJson ('{"profile":"' + $profile + '","seed":' + $ChaosSeed + '}'))
            [void](Invoke-ChaosCall -RpcPort $rpc -Method 'reset_stats')
            Start-Sleep -Seconds 2

            [void](Invoke-QaBridgeExec -Endpoint $a -Command 'testwalk 1 3' -TimeoutSeconds 20)
            $moved = $false
            for ($i = 0; $i -lt 10; $i++) {
                Assert-QaDeadline
                Start-Sleep -Milliseconds 400
                $state = Get-QaAnimState -Endpoint $b
                if ($state.CurrentAnim -match '^(Walk|Run)') { $moved = $true; break }
            }

            $applied = $false
            if ($toggleKey) {
                $before = Get-QaApplied -Endpoint $b
                [void](Invoke-QaBridgeExec -Endpoint $a -Command ("ie triggerlogic $toggleKey") -TimeoutSeconds 30)
                Start-Sleep -Seconds 3
                $after = Get-QaApplied -Endpoint $b
                $applied = ($after.Applied -gt $before.Applied)
            }

            $listA = Get-QaActorList -Endpoint $a
            $listB = Get-QaActorList -Endpoint $b
            $nearest = Get-QaMaxNearestDistance -A $listA.Items -B $listB.Items
            $hpBad = 0
            foreach ($actor in $listA.Items) {
                $pairNear = Get-QaNearestPair -Actor $actor -Others $listB.Items
                if ($null -ne $pairNear.Actor -and $pairNear.Distance -le 2.0 -and [math]::Abs($actor.Hp - $pairNear.Actor.Hp) -gt 0.05) { $hpBad++ }
            }

            $sa = (Invoke-QaBridgeExec -Endpoint $a -Command 'net status' -TimeoutSeconds 20).Output
            $sb = (Invoke-QaBridgeExec -Endpoint $b -Command 'net status' -TimeoutSeconds 20).Output
            $connected = ($sa -match 'connected, port') -and ($sb -match 'connected, port')
            $sceneA = Invoke-QaBridgeScene -Endpoint $a
            $sceneB = Invoke-QaBridgeScene -Endpoint $b
            $sameScene = ($sceneA -eq $sceneB)

            $stats = Invoke-ChaosCall -RpcPort $rpc -Method 'stats'
            $drops = [int]$stats.c2s.dropped + [int]$stats.s2c.dropped
            Write-QaLog INFO ("profile={0} seed={1} moved={2} interactionApplied={3} actors={4}/{5} maxNearest={6:N2}m hpMismatch={7} scene={8}/{9} drops={10}" -f `
                $profile, $ChaosSeed, $moved, $applied, $listA.Count, $listB.Count, $nearest, $hpBad, $sceneA, $sceneB, $drops)
            if (-not $moved) { $failures += "${profile}: client clone did not move" }
            if (-not $applied) { $failures += "${profile}: interaction not applied on the client" }
            if ($hpBad -gt 0) { $failures += "${profile}: $hpBad actor hp mismatch(es)" }
            if ($nearest -ge 4.0) { $failures += ("${profile}: nearest actor pair {0:N2} m apart" -f $nearest) }
            if (-not $connected) { $failures += "${profile}: client not connected" }
            if (-not $sameScene) { $failures += "${profile}: scene differs ($sceneA / $sceneB)" }
            if (($profile -eq 'bad_wifi' -or $profile -eq 'hell') -and $drops -le 0) {
                $failures += "${profile}: relay dropped nothing, the bad link never happened"
            }
            # AppliedAt suppresses the same toggle key for 10 s; without this the next profile's
            # interaction is a duplicate of the previous profile, not a loss test.
            if ($profile -ne 'hell') { Start-Sleep -Seconds 11 }
        }

        Write-QaLog INFO 'partition: s2c 4000 ms, then heal and wait for quiet'
        [void](Invoke-ChaosCall -RpcPort $rpc -Method 'partition' -ParamsJson '{"dir":"s2c","on":true,"duration_ms":4000}')
        Start-Sleep -Seconds 5
        [void](Invoke-ChaosCall -RpcPort $rpc -Method 'partition' -ParamsJson '{"dir":"s2c","on":false}')
        [void](Invoke-ChaosCall -RpcPort $rpc -Method 'set_profile' -ParamsJson ('{"profile":"lan","seed":' + $ChaosSeed + '}'))
        Start-Sleep -Seconds 10
        $sa = (Invoke-QaBridgeExec -Endpoint $a -Command 'net status' -TimeoutSeconds 20).Output
        $sb = (Invoke-QaBridgeExec -Endpoint $b -Command 'net status' -TimeoutSeconds 20).Output
        if ($sa -notmatch 'connected, port' -or $sb -notmatch 'connected, port') {
            $failures += 'after partition heal: a client is not connected'
        }
        $sceneA = Invoke-QaBridgeScene -Endpoint $a
        $sceneB = Invoke-QaBridgeScene -Endpoint $b
        if ($sceneA -ne $sceneB) { $failures += "after partition heal: scene differs ($sceneA / $sceneB)" }
        $listA = Get-QaActorList -Endpoint $a
        $listB = Get-QaActorList -Endpoint $b
        $nearest = Get-QaMaxNearestDistance -A $listA.Items -B $listB.Items
        if ($nearest -ge 4.0) { $failures += ("after partition heal: nearest actor pair {0:N2} m apart" -f $nearest) }

        if ($failures.Count -gt 0) {
            Set-QaGateResult FAIL ($failures -join '; ')
            return
        }
        Set-QaGateResult PASS ("profiles lan/good_wifi/bad_wifi/hell with seed $ChaosSeed, s2c partition healed; drops>0 on the bad profiles")
    } finally {
        Stop-QaCoopPair -Pair $pair
        try { [void](Invoke-ChaosCall -RpcPort $rpc -Method 'shutdown') } catch { }
        Start-Sleep -Milliseconds 500
        Stop-QaOwnedProcesses -ProcessId ([int]$relay.Id)
    }
}

function Invoke-AnimcheckGate {
    $animCli = Join-Path $script:Qa.HubRoot 'tools\animcheck\cli.py'
    $profile = Join-Path $QaRoot 'anim-profile.json'
    if (-not (Test-Path -LiteralPath $animCli)) {
        Set-QaGateResult SKIP "animcheck CLI missing: $animCli"
        return
    }
    $hostOut = Join-Path $script:Qa.Evidence 'host.probe.jsonl'
    $clientOut = Join-Path $script:Qa.Evidence 'client.probe.jsonl'
    $metaPath = Join-Path $script:Qa.Evidence 'probe-meta.json'
    $reportJson = Join-Path $script:Qa.Evidence 'anim-report.json'
    $reportHtml = Join-Path $script:Qa.Evidence 'anim-report.html'
    $pair = Start-QaPair
    try {
        $a = $pair.A.Endpoint
        $b = $pair.B.Endpoint
        [void](Invoke-QaBridgeExec -Endpoint $a -Command 'walk 2.4 4' -TimeoutSeconds 20)
        $probe = Join-Path $QaRoot 'probe_bridges.py'
        $raw = (& $script:Qa.Python -I $probe --bridge-client $script:Qa.Bridge `
            --host-endpoint $a --client-endpoint $b `
            --seconds $AnimcheckSeconds --hz $AnimcheckHz `
            --host-out $hostOut --client-out $clientOut --meta $metaPath 2>&1 | Out-String)
        foreach ($line in ($raw -split "`r?`n")) { if ($line.Trim()) { Write-QaLog INFO ('probe: ' + $line.Trim()) } }
        if ($LASTEXITCODE -ne 0) {
            Set-QaGateResult FAIL 'probe could not sample both bridges'
            return
        }
        $meta = Get-Content -LiteralPath $metaPath -Raw | ConvertFrom-Json
        if ([int]$meta.samples -lt 20) {
            Set-QaGateResult FAIL ("probe wrote only " + $meta.samples + ' lines; not enough to compare')
            return
        }
        $ownerRef = [string]$meta.actor_refs.host.local_ref
        $cloneRef = [string]$meta.actor_refs.client.clone_ref
        if (-not $ownerRef -or -not $cloneRef) {
            Set-QaGateResult SKIP 'probe could not identify the host local player and the client clone refs'
            return
        }
        $avatar = 'player=host:' + $ownerRef + '>client:' + $cloneRef
        $analyze = (& $script:Qa.Python -I $animCli analyze ("host=" + $hostOut) ("client=" + $clientOut) `
            --profile $profile --avatar $avatar --json $reportJson --html $reportHtml --delay-ms 350 `
            --assert 'avatar.compared>0' --assert 'avatar.group_mismatch_pct<=25' `
            --assert 'avatar.pos_err_p95<=120' --assert 'avatar.dead_mismatch==0' `
            --assert 'avatar.glitches==0' 2>&1 | Out-String)
        $acode = $LASTEXITCODE
        foreach ($line in ($analyze -split "`r?`n")) { if ($line.Trim()) { Write-QaLog INFO ('animcheck: ' + $line.Trim()) } }
        if ($acode -eq 2) {
            Set-QaGateResult FAIL 'animcheck rejected the arguments or the profile'
            return
        }
        $counters = $null
        if (Test-Path -LiteralPath $reportJson) {
            try {
                $report = Get-Content -LiteralPath $reportJson -Raw | ConvertFrom-Json
                $counters = $report.counters
            } catch { }
        }
        $compared = 0
        if ($counters) { $compared = [int]$counters.'avatar.compared' }
        if ($acode -eq 1) {
            Set-QaGateResult FAIL 'animcheck assertions failed (see anim-report.html)'
            return
        }
        if ($compared -le 0) {
            Set-QaGateResult FAIL 'avatar.compared is 0: a PASS with no comparisons is not a PASS'
            return
        }
        $missing = @($meta.missing_fields)
        Write-QaLog INFO ("measured counters: avatar.compared=$compared group_mismatch_pct=" + $counters.'avatar.group_mismatch_pct' + ' pos_err_p95=' + $counters.'avatar.pos_err_p95')
        if ($missing.Count -gt 0) {
            Set-QaGateResult SKIP ("available comparisons passed (avatar.compared=$compared); probe cannot supply: " + ($missing -join '; '))
            return
        }
        Set-QaGateResult PASS "avatar compared $compared samples with no pose/facing/anim threshold breach"
    } finally {
        Stop-QaCoopPair -Pair $pair
    }
}

$mutantMap = @{
    'no-actors'              = @{ Env = 'POPCOOP_NO_ACTORS'; Host = $true; Client = $false; Gate = 'enemy-damage' }
    'no-snapshot'            = @{ Env = 'POPCOOP_NO_SNAPSHOT'; Host = $true; Client = $false; Gate = 'anim' }
    'no-interact'            = @{ Env = 'POPCOOP_NO_INTERACT'; Host = $true; Client = $true; Gate = 'chest' }
    # The lower-HP twin is proven by the unit test HpMergeTests.Mutation_twin_accepts_the_higher_value;
    # the live gate cannot force a higher remote value after a lower one without instrumenting the
    # game's own health code.
    'mutant-death-all'       = @{ Env = 'POPCOOP_MUTANT_DEATH_ALL'; Host = $false; Client = $true; Gate = 'enemy-damage' }
    'mutant-clone-triggers'  = @{ Env = 'POPCOOP_MUTANT_CLONE_TRIGGERS'; Host = $false; Client = $true; Gate = 'chest' }
    'mutant-interact-early'  = @{ Env = 'POPCOOP_MUTANT_INTERACT_EARLY'; Host = $true; Client = $true; Gate = 'chest' }
    'mutant-no-character'    = @{ Env = 'POPCOOP_MUTANT_NO_CHARACTER'; Host = $true; Client = $false; Gate = 'character' }
    'mutant-no-save-transfer' = @{ Env = 'POPCOOP_MUTANT_NO_SAVE_TRANSFER'; Host = $true; Client = $false; Gate = 'save-transfer' }
    'mutant-no-choice'       = @{ Env = 'POPCOOP_MUTANT_NO_CHOICE'; Host = $true; Client = $false; Gate = 'character' }
}

$gateBodies = @{
    'regression'   = { Invoke-RegressionGate }
    'chest'        = { Invoke-ChestGate }
    'reconnect'    = { Invoke-ReconnectGate }
    'enemy-damage' = { Invoke-EnemyDamageGate }
    'enemy-pos'    = { Invoke-EnemyPosGate }
    'anim'         = { Invoke-AnimGate }
    'player-death' = { Invoke-PlayerDeathGate }
    'portal'       = { Invoke-PortalGate }
    'story-combat' = { Invoke-StoryCombatGate }
    'character'    = { Invoke-CharacterGate }
    'save-transfer' = { Invoke-SaveTransferGate }
    'control'      = { Invoke-ControlGate }
    'invariants'   = { Invoke-InvariantsGate }
    'chaos'        = { Invoke-ChaosGate }
    'animcheck'    = { Invoke-AnimcheckGate }
}

function Invoke-MutantSuite {
    param([string]$Name)
    $spec = $mutantMap[$Name]
    if (-not $spec) { throw "unknown mutant: $Name" }
    if (-not (Test-QaEnvSwitchPresent -RepoRoot $RepoRoot -Name $spec.Env)) {
        $script:MutantSkipEnv = $spec.Env
        $score = Invoke-QaScoredGate -Name ('mutant-' + $Name) -Body {
            Set-QaGateResult SKIP ('switch ' + $script:MutantSkipEnv + ' is not in this build; mutant cannot be judged')
        }
        Write-Host ("MUTANT SKIPPED: {0} ({1} not present in src)" -f $Name, $spec.Env)
        return $score
    }
    $script:QaHostEnv = @{}
    $script:QaClientEnv = @{}
    if ($spec.Host) { $script:QaHostEnv = @{ $spec.Env = '1' } }
    if ($spec.Client) { $script:QaClientEnv = @{ $spec.Env = '1' } }
    Write-QaLog INFO ("mutant {0}: {1}=1 host={2} client={3} gate={4}" -f $Name, $spec.Env, $spec.Host, $spec.Client, $spec.Gate)
    $body = $gateBodies[$spec.Gate]
    $score = Invoke-QaScoredGate -Name ('mutant-' + $Name) -Body $body -ExpectedFail
    $script:QaHostEnv = @{}
    $script:QaClientEnv = @{}
    if ($score.Result -eq 'PASS') {
        Write-Host ("MUTANT CAUGHT: {0} broke {1} (the gate failed as required)" -f $Name, $spec.Gate)
    } elseif ($score.Result -eq 'SKIP') {
        Write-Host ("MUTANT SKIPPED: {0}; base gate for {1} could not run: {2}" -f $Name, $spec.Gate, $score.Detail)
    } else {
        Write-Host ("MUTANT MISSED: {0}; gate {1} did not fail ({2})" -f $Name, $spec.Gate, $score.Detail)
    }
    return $score
}

# ---------------------------------------------------------------------------------------------
# main
# ---------------------------------------------------------------------------------------------
try {
    Start-QaRun -EvidenceDir $EvidenceDir -HubRoot $HubRoot -GameA $GameA -GameB $GameB `
        -OwnerSave $OwnerSave -GuardScript $GuardScript -Python $Python `
        -GameSlotOwner $GameSlotOwner -NoGameSlot:$NoGameSlot
    $script:RunStarted = $true
    Write-QaLog INFO "suite root=$QaRoot hub=$HubRoot gameA=$GameA gameB=$GameB"
    Write-QaLog INFO "owner save=$OwnerSave"

    $selfTest = Invoke-ScorerSelfTestGate
    if ($selfTest.Result -ne 'PASS') {
        $script:SuiteFailed = $true
        Write-QaLog FAIL 'scorer self-test did not pass; the suite stops here so every later PASS is believable'
    } else {
        Write-QaLog PASS 'scorer self-test passed'

        if ($Mutant) {
            $mutantScore = Invoke-MutantSuite -Name $Mutant
            if ($mutantScore.Result -ne 'PASS') {
                $script:SuiteFailed = $true
                Write-QaLog FAIL ("mutant {0} was not caught (result {1}); a skipped or missed twin is not a PASS" -f $Mutant, $mutantScore.Result)
            }
        } else {
            $gateNames = if ($Only) { $Only.Split(',') | ForEach-Object { $_.Trim() } } else { @('regression', 'chest', 'reconnect', 'enemy-damage', 'enemy-pos', 'anim', 'player-death') }
            foreach ($name in $gateNames) {
                [void](Invoke-QaScoredGate -Name $name -TimeoutSeconds $GateTimeoutSeconds -Body $gateBodies[$name])
            }
            if ($Control) { [void](Invoke-QaScoredGate -Name 'control' -Body $gateBodies['control']) }
            if ($Invariants) { [void](Invoke-QaScoredGate -Name 'invariants' -Body $gateBodies['invariants']) }
            if ($Chaos) { [void](Invoke-QaScoredGate -Name 'chaos' -Body $gateBodies['chaos'] -TimeoutSeconds 1800) }
            if ($Animcheck) { [void](Invoke-QaScoredGate -Name 'animcheck' -Body $gateBodies['animcheck']) }
        }
    }
} catch {
    $script:SuiteFailed = $true
    Write-QaLog FAIL ('suite error: ' + $_.Exception.Message)
} finally {
    if ($script:RunStarted) {
        try { Stop-QaRun } catch { Write-Host ('cleanup error: ' + $_.Exception.Message) }
    }
}

Write-Host ''
Write-Host '----------------------------------------'
foreach ($score in $script:Results) {
    Write-Host ("GATE {0}: {1} -- {2}" -f $score.Gate, $score.Result, $score.Detail)
}
if ($script:Qa.SaveChanged) { $script:SuiteFailed = $true }
foreach ($score in $script:Results) {
    if ($score.Result -eq 'FAIL' -or $score.Result -eq 'TIMEOUT') { $script:SuiteFailed = $true }
}
Write-Host ("EVIDENCE: " + $(if ($script:Qa.Evidence) { $script:Qa.Evidence } else { $EvidenceDir }))
if ($script:SuiteFailed) {
    Write-Host 'RESULT: FAIL'
    exit 1
}
Write-Host 'RESULT: PASS'
exit 0
