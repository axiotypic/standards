#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Builds a release of another repository that has an action of its own, and a repository that pins it.
.DESCRIPTION
    An organisation's repository can have an action that calls check-pins. The runner downloads one to
    _actions/<owner>/<repository>/<commit>, and this lays out the same folders: the release, with its
    settings and its record of releases, and a caller, whose workflow pins the action at that commit.
    So check-pins passes on the caller. Returns the action's folder.
.PARAMETER Path
    The folder to create. It must not exist yet.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string] $Path)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Path = [IO.Path]::GetFullPath($Path)
if (Test-Path -LiteralPath $Path) { throw "$Path already exists." }

function Write-TrialFile([string] $RelativePath, [string] $Text) {
    $full = Join-Path $Path $RelativePath
    $null = New-Item -ItemType Directory -Path (Split-Path $full) -Force
    [IO.File]::WriteAllText($full, $Text, [Text.UTF8Encoding]::new($false))
}

$commit = '0123456789abcdef' * 4
$release = "_actions/acme-org/hub/$commit"
$settings = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'standards.json') | ConvertFrom-Json -AsHashtable
$settings.repository = 'acme-org/hub'
Write-TrialFile "$release/hub.json" ($settings | ConvertTo-Json -Depth 5)
Write-TrialFile "$release/eng/data/release.json" (@{ version = '1.2.3'; source = 'f' * 64; releases = @() } | ConvertTo-Json)
Write-TrialFile 'caller/.github/workflows/ci.yml' "      - uses: acme-org/hub/actions/check-pins@$commit # v1.2.3`n"
$action = Join-Path $Path "$release/actions/check-pins"
$null = New-Item -ItemType Directory -Path $action -Force
$action
