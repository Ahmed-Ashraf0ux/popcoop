# scorer.ps1 - decide one gate's result from its log file and exit code.
#
# PASS needs all of these:
#   - the gate printed an explicit "GATE RESULT: PASS" line,
#   - the gate printed its own "GATE NAME: <name>" line,
#   - the exit code is 0,
#   - no crash text in the output.
# A missing result line, empty or missing output, crash text and a wall-clock timeout are never
# a pass. -ExpectedFail inverts PASS and FAIL for mutation twins, but a timeout, a SKIP and a
# crash stay as they are: a crash is not a caught mutant.
#
# PowerShell 5.1, ASCII only.

$script:QaCrashPatterns = @(
    '^Unhandled exception',
    '^Traceback \(most recent call last\)',
    '^System\.(NullReference|AccessViolation|OutOfMemory|InvalidOperation)Exception',
    '^Exception calling "',
    '^FATAL:',
    '^\s*CRASH',
    '^The game has crashed',
    '^Game already running!',
    '^ParserError:',
    '^FileNotFoundError',
    '^At .*\.ps1:\d+'
)

function Get-QaCrashText {
    param([string]$Text)
    foreach ($pattern in $script:QaCrashPatterns) {
        $m = [regex]::Match($Text, $pattern)
        if ($m.Success) { return $m.Value.Trim() }
    }
    return $null
}

function Score-QaGate {
    param(
        [Parameter(Mandatory = $true)][string]$GateName,
        [Parameter(Mandatory = $true)][string]$OutputFile,
        [int]$ExitCode = 0,
        [bool]$TimedOut = $false,
        [switch]$ExpectedFail
    )
    $result = 'FAIL'
    $detail = ''
    $crash = $null

    if ($TimedOut) {
        $result = 'TIMEOUT'
        $detail = 'gate ran past its wall-clock timeout'
    } elseif (-not (Test-Path -LiteralPath $OutputFile)) {
        $result = 'FAIL'
        $detail = 'no output file'
    } else {
        $text = ''
        try { $text = Get-Content -LiteralPath $OutputFile -Raw -ErrorAction Stop } catch { }
        if ($null -eq $text -or ([string]$text).Trim().Length -eq 0) {
            $result = 'FAIL'
            $detail = 'empty output'
        } else {
            $crash = Get-QaCrashText -Text $text
            $nameLine = [regex]::Match($text, '(?m)^GATE NAME:\s*(\S+)\s*$')
            $resLine = [regex]::Match($text, '(?m)^GATE RESULT:\s*(PASS|FAIL|SKIP)\s*$')
            if ($crash) {
                $result = 'FAIL'
                $detail = "crash text in output: $crash"
            } elseif (-not $resLine.Success) {
                $result = 'FAIL'
                $detail = 'no explicit GATE RESULT line'
            } elseif (-not $nameLine.Success) {
                $result = 'FAIL'
                $detail = 'no GATE NAME line'
            } elseif ($nameLine.Groups[1].Value -ne $GateName) {
                $result = 'FAIL'
                $detail = "wrong gate name in output: $($nameLine.Groups[1].Value), expected $GateName"
            } elseif ($resLine.Groups[1].Value -eq 'SKIP') {
                $result = 'SKIP'
                $detail = 'gate printed SKIP'
            } elseif ($resLine.Groups[1].Value -eq 'PASS') {
                if ($ExitCode -ne 0) {
                    $result = 'FAIL'
                    $detail = "PASS line but exit code is $ExitCode"
                } else {
                    $result = 'PASS'
                    $detail = 'explicit PASS line, exit 0, no crash text'
                }
            } else {
                $result = 'FAIL'
                $detail = 'gate printed FAIL'
            }
        }
    }

    if ($ExpectedFail) {
        if ($crash) {
            $detail = 'MUTANT MISSED: a crash is not a caught mutant (' + $detail + ')'
        } elseif ($result -eq 'PASS') {
            $result = 'FAIL'
            $detail = 'MUTANT MISSED: ' + $detail
        } elseif ($result -eq 'FAIL') {
            $result = 'PASS'
            $detail = 'MUTANT CAUGHT: ' + $detail
        }
    }

    return [pscustomobject]@{
        Gate         = $GateName
        Result       = $result
        Detail       = $detail
        ExitCode     = $ExitCode
        TimedOut     = $TimedOut
        ExpectedFail = [bool]$ExpectedFail
        OutputFile   = $OutputFile
    }
}

function Format-QaScore {
    param($Score)
    return ('{0}: {1} ({2})' -f $Score.Gate, $Score.Result, $Score.Detail)
}
