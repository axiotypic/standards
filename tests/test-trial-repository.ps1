#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Checks a trial repository that holds this repository's agent standards.
.DESCRIPTION
    tests/fixtures/New-TrialRepository.ps1 builds it. Its markers and records name this repository,
    the check passes on it, and an edited copy, a pin at another release and another organisation's
    pin each fail it.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$failures = [System.Collections.Generic.List[string]]::new()
function Assert-True([bool] $Condition, [string] $Message, [string] $Detail = '') {
    if ($Condition) { Write-Host "PASS: $Message" } else { $failures.Add("$Message $Detail".Trim()) }
}

$source = (Get-Content -Raw -LiteralPath (Join-Path $root 'standards.json') | ConvertFrom-Json).repository
$prefix = (Get-Content -Raw -LiteralPath (Join-Path $root 'eng/data/agent-standards.json') | ConvertFrom-Json).skillPrefix
$work = Join-Path ([IO.Path]::GetTempPath()) "standards-trial.$([guid]::NewGuid().ToString('n'))"
$savedTemp = $env:RUNNER_TEMP
$env:RUNNER_TEMP = Join-Path $work 'temp'
$null = New-Item -ItemType Directory -Path $env:RUNNER_TEMP
$trial = Join-Path $work 'trial'
$skill = ".claude/skills/${prefix}create-pr/SKILL.md"

function Invoke-Check([string[]] $Arguments = @('check')) {
    $output = & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -File (Join-Path $root 'actions/_shared/Invoke-Standards.ps1') @Arguments --target-root $trial 2>&1 | Out-String
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output }
}

# Runs $Change on the trial's $File, checks it, and puts the file back.
function Assert-Refused([string] $File, [scriptblock] $Change, [string] $Expected, [string] $Message) {
    $path = Join-Path $trial $File
    $text = [IO.File]::ReadAllText($path)
    [IO.File]::WriteAllText($path, (& $Change $text))
    try { $result = Invoke-Check } finally { [IO.File]::WriteAllText($path, $text) }
    Assert-True ($result.ExitCode -eq 1 -and $result.Output.Contains($Expected)) $Message $result.Output
}

try {
    & (Join-Path $PSScriptRoot 'fixtures/New-TrialRepository.ps1') -Path $trial -Version 'v1.2.3' | Out-Host

    $agents = [IO.File]::ReadAllText((Join-Path $trial 'AGENTS.md'))
    $state = Get-Content -Raw -LiteralPath (Join-Path $trial 'docs/agents/synced.json') | ConvertFrom-Json
    Assert-True ($agents.Contains("<!-- BEGIN $source agents:shared v1.2.3 -->") -and $agents.Contains("<!-- END $source agents:shared -->")) "The block's markers name $source." $agents
    Assert-True (@($state.tiers | Where-Object tier -CEQ 'shared').source -ceq $source) "...and so does its record."
    foreach ($file in $skill, ".agents/skills/${prefix}create-pr/SKILL.md", 'docs/agents/conventions.md', '.editorconfig', 'eng/scripts/test-spelling.ps1', 'cspell-words.yaml') {
        Assert-True (Test-Path -LiteralPath (Join-Path $trial $file) -PathType Leaf) "The trial has $file."
    }

    $passed = Invoke-Check
    Assert-True ($passed.ExitCode -eq 0) 'The check passes on the trial.' $passed.Output
    $pins = Invoke-Check @('check-pins')
    Assert-True ($pins.ExitCode -eq 0) '...and so does the pin check, away from a release.' $pins.Output

    Assert-Refused 'docs/agents/conventions.md' { param($text) "$text`nLocal edit.`n" } 'docs/agents/conventions.md' 'An edited guide fails the check.'
    Assert-Refused $skill { param($text) $text.Replace('draft', 'ready') } $skill 'An edited skill fails the check.'
    Assert-Refused 'AGENTS.md' { param($text) $text.Replace('agents:shared v1.2.3', 'agents:shared v1.2.4') } 'v1.2.4' "A block at another version fails the check."
    Assert-Refused '.github/workflows/ci.yml' { param($text) $text.Replace('# v1.2.3', '# v1.3.0') } 'v1.3.0' 'A pin at another release fails the check.'
    Assert-Refused '.github/workflows/ci.yml' { param($text) $text.Replace("$source/", 'another-org/standards/') } $source "Another organisation's pin does not count."
}
finally {
    $env:RUNNER_TEMP = $savedTemp
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Host "FAIL: $_" }
    throw "$($failures.Count) trial repository failures."
}
Write-Host 'PASS: the standards copy into a trial repository, and the check guards them.'
