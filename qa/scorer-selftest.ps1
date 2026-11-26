# scorer-selftest.ps1 - prove the scorer can FAIL.
#
# Feeds known bad gate output (missing result line, crash text, timeout, empty file, wrong gate
# name, bad exit code) to the real Score-QaGate function and requires each to be rejected. Then a
# known-good fixture must be accepted. Prints SELFTEST PASS only when every case matched.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File qa\scorer-selftest.ps1
#
# PowerShell 5.1, ASCII only.

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'scorer.ps1')

$temp = Join-Path $env:TEMP ('popcoop-qa-selftest-' + $PID)
New-Item -ItemType Directory -Force -Path $temp | Out-Null

function New-Fixture {
    param([string]$Name, [string]$Content)
    $path = Join-Path $temp ($Name + '.log')
    Set-Content -LiteralPath $path -Value $Content -Encoding ASCII
    return $path
}

function New-PassBody {
    param([string]$Gate)
    return @(
        '2026-01-01 00:00:01.000 INFO    some work',
        'GATE NAME: ' + $Gate,
        'GATE RESULT: PASS'
    ) -join "`r`n"
}

$cases = @()

$cases += [pscustomobject]@{
    Name         = 'known-good-fixture'
    File         = (Join-Path $PSScriptRoot 'fixtures\good-gate.log')
    Gate         = 'sample'
    ExitCode     = 0
    TimedOut     = $false
    ExpectedFail = $false
    Expect       = 'PASS'
}
$cases += [pscustomobject]@{
    Name         = 'missing-result-line'
    File         = (New-Fixture 'missing-result' (@('GATE NAME: missing', '2026-01-01 PASS looks fine') -join "`r`n"))
    Gate         = 'missing'
    ExitCode     = 0
    TimedOut     = $false
    ExpectedFail = $false
    Expect       = 'FAIL'
}
$cases += [pscustomobject]@{
    Name         = 'crash-text-with-pass-line'
    File         = (New-Fixture 'crash' (@('Traceback (most recent call last):', '  File "x.py", line 1', 'GATE NAME: crash', 'GATE RESULT: PASS') -join "`r`n"))
    Gate         = 'crash'
    ExitCode     = 0
    TimedOut     = $false
    ExpectedFail = $false
    Expect       = 'FAIL'
}
$cases += [pscustomobject]@{
    Name         = 'timeout'
    File         = (New-Fixture 'timeout' (New-PassBody 'timeout'))
    Gate         = 'timeout'
    ExitCode     = 0
    TimedOut     = $true
    ExpectedFail = $false
    Expect       = 'TIMEOUT'
}
$cases += [pscustomobject]@{
    Name         = 'empty-file'
    File         = (New-Fixture 'empty' '')
    Gate         = 'empty'
    ExitCode     = 0
    TimedOut     = $false
    ExpectedFail = $false
    Expect       = 'FAIL'
}
$cases += [pscustomobject]@{
    Name         = 'missing-file'
    File         = (Join-Path $temp 'does-not-exist.log')
    Gate         = 'absent'
    ExitCode     = 0
    TimedOut     = $false
    ExpectedFail = $false
    Expect       = 'FAIL'
}
$cases += [pscustomobject]@{
    Name         = 'wrong-gate-name'
    File         = (New-Fixture 'wrong-name' (New-PassBody 'some-other-gate'))
    Gate         = 'expected-gate'
    ExitCode     = 0
    TimedOut     = $false
    ExpectedFail = $false
    Expect       = 'FAIL'
}
$cases += [pscustomobject]@{
    Name         = 'pass-line-bad-exit-code'
    File         = (New-Fixture 'bad-exit' (New-PassBody 'bad-exit'))
    Gate         = 'bad-exit'
    ExitCode     = 1
    TimedOut     = $false
    ExpectedFail = $false
    Expect       = 'FAIL'
}
$cases += [pscustomobject]@{
    Name         = 'fail-line'
    File         = (New-Fixture 'fail-line' (@('GATE NAME: fail-line', 'GATE RESULT: FAIL') -join "`r`n"))
    Gate         = 'fail-line'
    ExitCode     = 1
    TimedOut     = $false
    ExpectedFail = $false
    Expect       = 'FAIL'
}
$cases += [pscustomobject]@{
    Name         = 'skip-line'
    File         = (New-Fixture 'skip-line' (@('GATE NAME: skip-line', 'GATE RESULT: SKIP') -join "`r`n"))
    Gate         = 'skip-line'
    ExitCode     = 0
    TimedOut     = $false
    ExpectedFail = $false
    Expect       = 'SKIP'
}

# Mutation twins: the same gate output, judged the other way round.
$cases += [pscustomobject]@{
    Name         = 'mutant-caught'
    File         = (New-Fixture 'mutant-caught' (@('GATE NAME: mutant-caught', 'GATE RESULT: FAIL') -join "`r`n"))
    Gate         = 'mutant-caught'
    ExitCode     = 1
    TimedOut     = $false
    ExpectedFail = $true
    Expect       = 'PASS'
}
$cases += [pscustomobject]@{
    Name         = 'mutant-missed'
    File         = (New-Fixture 'mutant-missed' (New-PassBody 'mutant-missed'))
    Gate         = 'mutant-missed'
    ExitCode     = 0
    TimedOut     = $false
    ExpectedFail = $true
    Expect       = 'FAIL'
}
$cases += [pscustomobject]@{
    Name         = 'mutant-crash-not-caught'
    File         = (New-Fixture 'mutant-crash' (@('System.NullReferenceException: Object reference not set', 'GATE NAME: mutant-crash', 'GATE RESULT: FAIL') -join "`r`n"))
    Gate         = 'mutant-crash'
    ExitCode     = 1
    TimedOut     = $false
    ExpectedFail = $true
    Expect       = 'FAIL'
}
$cases += [pscustomobject]@{
    Name         = 'mutant-timeout-not-caught'
    File         = (New-Fixture 'mutant-timeout' (@('GATE NAME: mutant-timeout', 'GATE RESULT: FAIL') -join "`r`n"))
    Gate         = 'mutant-timeout'
    ExitCode     = 1
    TimedOut     = $true
    ExpectedFail = $true
    Expect       = 'TIMEOUT'
}
$cases += [pscustomobject]@{
    Name         = 'mutant-skip-not-caught'
    File         = (New-Fixture 'mutant-skip' (@('GATE NAME: mutant-skip', 'GATE RESULT: SKIP') -join "`r`n"))
    Gate         = 'mutant-skip'
    ExitCode     = 0
    TimedOut     = $false
    ExpectedFail = $true
    Expect       = 'SKIP'
}

$failed = 0
foreach ($case in $cases) {
    $score = Score-QaGate -GateName $case.Gate -OutputFile $case.File -ExitCode $case.ExitCode `
        -TimedOut $case.TimedOut -ExpectedFail:$case.ExpectedFail
    if ($score.Result -eq $case.Expect) {
        Write-Host ("PASS  {0}: {1} (expected {2})" -f $case.Name, $score.Result, $case.Expect)
    } else {
        $failed++
        Write-Host ("FAIL  {0}: got {1}, expected {2} -- {3}" -f $case.Name, $score.Result, $case.Expect, $score.Detail)
    }
}

Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue

if ($failed -eq 0) {
    Write-Host ("SELFTEST PASS ({0} cases, every bad fixture rejected, good fixture accepted)" -f $cases.Count)
    exit 0
}
Write-Host ("SELFTEST FAIL ({0} of {1} cases wrong)" -f $failed, $cases.Count)
exit 1
