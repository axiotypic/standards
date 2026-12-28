#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Offline tests of how the action runs the standards CLI, and of the workflow that runs it.
.DESCRIPTION
    An action's logic is the CLI's, which src/Standards.Tests covers, and ci.yml's `actions` job
    runs each action. This checks what neither sees: every input an action declares reaches a
    command, no step is given a token, and CI runs every action.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$failures = [System.Collections.Generic.List[string]]::new()
function Assert-True([bool] $Condition, [string] $Message) {
    if ($Condition) { Write-Host "PASS: $Message" } else { $failures.Add($Message) }
}

# An action's text, and its steps by name.
function Read-Action([string] $Name) {
    $text = [IO.File]::ReadAllText((Join-Path $root "actions/$Name/action.yml")).ReplaceLineEndings("`n")
    $steps = [ordered]@{}
    foreach ($match in [regex]::Matches($text, '(?ms)^    - name: (?<name>[^\n]+)\n(?<body>.*?)(?=^    (?:#|- name: )|\z)')) {
        $steps[$match.Groups['name'].Value] = $match.Groups['body'].Value
    }
    [pscustomobject]@{ Name = $Name; Text = $text; Steps = $steps }
}

$launcher = '& "$env:GITHUB_ACTION_PATH/../_shared/Invoke-Standards.ps1"'
$folders = @(Get-ChildItem -LiteralPath (Join-Path $root 'actions') -Directory | Where-Object Name -NE '_shared' | Sort-Object Name)
Assert-True (($folders.Name -join ' ') -ceq 'check-agent-standards check-pins') 'This test knows every action.'

foreach ($folder in $folders) {
    $action = Read-Action $folder.Name
    $name = $action.Name
    Assert-True (@(Get-ChildItem -LiteralPath $folder.FullName -File).Count -eq 1) "$name is its action.yml alone: its logic is the CLI's."

    $names = @($action.Steps.Keys)
    $runs = @($names | Where-Object { $action.Steps[$_].Contains($launcher) })
    Assert-True ($runs.Count -gt 0) "$name runs the CLI."
    Assert-True ($names[0] -ceq 'Find the .NET SDK' -and $names[1] -ceq 'Install the .NET SDK' -and $action.Steps[1].Contains("if: `${{ steps.sdk.outputs.install == 'true' }}")) '...after it installs the SDK the CLI needs, when the runner lacks it.'

    # Each input reaches a step, and each variable a step sets is read by its script or by the CLI.
    $inputs = [regex]::Match($action.Text, '(?ms)^inputs:\n(.*?)(?=^\S)').Groups[1].Value
    foreach ($inputName in [regex]::Matches($inputs, '(?m)^  ([a-z-]+):$') | ForEach-Object { $_.Groups[1].Value }) {
        Assert-True ([regex]::IsMatch(($action.Steps.Values -join ''), "\`$\{\{[^}]*\binputs\.$([regex]::Escape($inputName))(?![\w-])")) "$name uses its input $inputName."
    }
    foreach ($step in $runs) {
        $body = $action.Steps[$step]
        foreach ($variable in [regex]::Matches($body, '(?m)^        ([A-Z_]+): \$\{\{') | ForEach-Object { $_.Groups[1].Value }) {
            Assert-True $body.Contains("`$env:$variable") "$name, '$step', passes $variable on."
        }
    }

    # An action here only reads files, so it asks its callers for no access.
    Assert-True ($action.Text -notmatch 'secrets\.|github\.token|-token:|_TOKEN:') "$name takes no token."
}

# --- check-agent-standards -------------------------------------------------------------------------

$check = Read-Action 'check-agent-standards'
Assert-True ($check.Steps['Build the standards CLI'] -match '(?m)^      id: tool$' -and $check.Steps['Build the standards CLI'] -notmatch '(?m)^\s+if:') 'The CLI is built in a step of its own, before either check.'
Assert-True ($check.Steps['Check the pins'].Contains('ACTION_REF: ${{ github.action_ref }}') -and $check.Steps['Check the pins'].Contains('--action-path $env:GITHUB_ACTION_PATH')) 'The pin check is given the ref the action runs at, and its path.'
Assert-True ($check.Steps['Check the copied agent standards'].Contains("if: `${{ !cancelled() && steps.tool.outcome == 'success' }}")) 'The copies are checked even when a pin fails, and not when the CLI did not build.'

# --- check-pins ------------------------------------------------------------------------------------

$pins = Read-Action 'check-pins'
Assert-True ($pins.Steps['Check the pins'].Contains('--action-path $env:CALLER_PATH') -and $pins.Steps['Check the pins'].Contains('--settings $env:SETTINGS_PATH')) "The pins are checked with the calling action's folder and settings, not with this action's."
Assert-True ($pins.Text -notmatch '\$\{\{\s*github\.action_ref') "...and not at this action's ref, which is not the caller's."

# --- The workflow ----------------------------------------------------------------------------------

$ci = [IO.File]::ReadAllText((Join-Path $root '.github/workflows/ci.yml')).ReplaceLineEndings("`n")
foreach ($folder in $folders) { Assert-True ($ci.Contains("uses: ./actions/$($folder.Name)")) "CI runs $($folder.Name)." }
$jobs = @([regex]::Matches($ci.Substring($ci.IndexOf("`njobs:")), '(?m)^  ([a-z-]+):$') | ForEach-Object { $_.Groups[1].Value } | Where-Object { $_ -ne 'ci-required' })
Assert-True ($ci.Contains("needs: [$($jobs -join ', ')]")) 'ci-required needs every other job.'

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Host "FAIL: $_" }
    throw "$($failures.Count) action wiring failures."
}
