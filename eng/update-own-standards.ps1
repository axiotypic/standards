#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Copies this checkout's own tiers into it, as the sync copies them into other repositories.
.DESCRIPTION
    This repository follows the standards it publishes. Its copies come from the checkout rather
    than from a release, so they are marked v0.0.0. Run this after a change under standards/, and
    commit what it writes. OwnStandardsTests fails when a copy is out of step.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
foreach ($tier in Get-ChildItem -LiteralPath (Join-Path $root 'standards') -Directory | Sort-Object Name) {
    & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -File (Join-Path $root 'actions/_shared/Invoke-Standards.ps1') sync --source-root $tier.FullName --target-root $root --version v0.0.0 --insert-block
    if ($LASTEXITCODE -ne 0) { throw "Could not copy the $($tier.Name) tier." }
}
