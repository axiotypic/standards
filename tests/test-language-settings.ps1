#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Checks that PowerShell reads the shared PSScriptAnalyzer settings, and that every rule set there is turned on.
.DESCRIPTION
    PSScriptAnalyzer ignores a rule that has settings without Enable, and says nothing. It runs here as well where the
    module is installed, as it is on GitHub's runners, because it refuses a rule or an option it does not know.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$path = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../standards/shared/files/PSScriptAnalyzerSettings.psd1'))
$settings = Import-PowerShellDataFile -LiteralPath $path
if ($settings.Rules.Count -eq 0) { throw "$path sets no rules." }
foreach ($rule in $settings.Rules.Keys) {
    if ($settings.Rules[$rule]['Enable'] -ne $true) { throw "$path sets $rule and does not turn it on." }
}
Write-Host "PASS: PowerShell reads the settings, which turn on $($settings.Rules.Count) more rules."

if (-not (Get-Module PSScriptAnalyzer -ListAvailable)) {
    Write-Host 'SKIP: PSScriptAnalyzer is not installed, so it did not try them.'
    return
}
$known = (Get-ScriptAnalyzerRule).RuleName
foreach ($rule in @($settings.Rules.Keys) + @($settings.ExcludeRules)) {
    if ($rule -notin $known) { throw "$path names $rule, which PSScriptAnalyzer does not have." }
}
$found = @(Invoke-ScriptAnalyzer -ScriptDefinition ('$a = 1;' + "`n" + "# $('x' * 120)`n" + 'Write-Host $a') -Settings $path)
$expected = 'PSAvoidLongLines', 'PSAvoidSemicolonsAsLineTerminators'
if (Compare-Object ($found.RuleName | Sort-Object) $expected) { throw "The settings found $($found.RuleName -join ', '), not $($expected -join ', ')." }
Write-Host 'PASS: PSScriptAnalyzer knows every rule, and finds what the settings turn on.'
