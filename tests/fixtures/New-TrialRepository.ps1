#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Builds a trial repository that holds this repository's agent standards, for the tests and CI.
.DESCRIPTION
    A new repository with an AGENTS.md of its own and a workflow that pins this repository, into
    which the standards CLI copies each tier under standards/, with its optional parts, at the
    version pinned, as the sync will. So check-agent-standards passes on it.
.PARAMETER Path
    The folder to create. It must not exist yet.
.PARAMETER Version
    The release to copy and pin.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Path,
    [string] $Version = 'v1.2.3'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$launcher = Join-Path $root 'actions/_shared/Invoke-Standards.ps1'
$source = (Get-Content -Raw -LiteralPath (Join-Path $root 'standards.json') | ConvertFrom-Json).repository
$Path = [IO.Path]::GetFullPath($Path)
if (Test-Path -LiteralPath $Path) { throw "$Path already exists." }

function Write-TrialFile([string] $RelativePath, [string] $Text) {
    $full = Join-Path $Path $RelativePath
    $null = New-Item -ItemType Directory -Path (Split-Path $full) -Force
    [IO.File]::WriteAllText($full, $Text, [Text.UTF8Encoding]::new($false))
}

Write-TrialFile 'AGENTS.md' "# Agent instructions`n`nRepository rules.`n"
# A commit ID of 64 characters, as this repository's are.
Write-TrialFile '.github/workflows/ci.yml' @"
name: ci
on: pull_request
jobs:
  agent-standards:
    runs-on: ubuntu-slim
    steps:
      - uses: $source/actions/check-agent-standards@$('0123456789abcdef' * 4) # $Version

"@

$tiers = @(Get-ChildItem -LiteralPath (Join-Path $root 'standards') -Directory | Sort-Object Name)
# The prefix this repository gives its own skills.
$prefix = (Get-Content -Raw -LiteralPath (Join-Path $root 'eng/data/agent-standards.json') | ConvertFrom-Json).skillPrefix
$options = @{ skillPrefix = $prefix; tiers = @{} }
foreach ($tier in $tiers) {
    $optional = (Get-Content -Raw -LiteralPath (Join-Path $tier.FullName 'tier.json') | ConvertFrom-Json -AsHashtable).optional
    $options.tiers[$tier.Name] = @{ files = @(@($optional.files.Values) + @($optional.blocks.Values) | Sort-Object) }
}
Write-TrialFile 'eng/data/agent-standards.json' ($options | ConvertTo-Json -Depth 5)

foreach ($tier in $tiers) {
    & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -File $launcher sync --source-root $tier.FullName --target-root $Path --version $Version --insert-block
    if ($LASTEXITCODE -ne 0) { throw "Could not copy the $($tier.Name) tier into $Path." }
}
