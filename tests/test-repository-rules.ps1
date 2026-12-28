#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Checks the rules every action and workflow in this repository follows.
.DESCRIPTION
    - Every action or reusable workflow from another repository is pinned to a full commit ID, of 40
      or 64 characters, with its version in a comment, so a moved tag upstream cannot change what
      runs here.
    - No `${{ }}` is interpolated into a `run:` script: values reach scripts through `env:`.
    - No action or script here asks for a feed credential: the CLI builds from public packages.
    - Every script an action or workflow runs exists, and every script beside the actions is run.

    That every reference to this repository's own actions and workflows is
    `<repository>/<path>@main`, naming something that exists, and never `./` in a shared action or
    workflow, is the CLI's to check: src/Standards.Tests, WorkflowReferencesTests.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$source = (Get-Content -Raw -LiteralPath (Join-Path $root 'standards.json') | ConvertFrom-Json).repository
$failures = [System.Collections.Generic.List[string]]::new()

$yamlFiles = @(
    Get-ChildItem -LiteralPath (Join-Path $root 'actions') -Recurse -Include 'action.yml', 'action.yaml'
    Get-ChildItem -LiteralPath (Join-Path $root '.github/workflows') -Include '*.yml', '*.yaml' -Recurse
)
if ($yamlFiles.Count -eq 0) { throw "Found no action or workflow under ${root}: the checks would verify nothing." }

foreach ($file in $yamlFiles) {
    $relative = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\', '/')
    $runIndent = -1
    $number = 0
    foreach ($line in [IO.File]::ReadAllLines($file.FullName)) {
        $number++
        if ($line -match '^\s*(?:-\s+)?uses:\s*(\S+)(.*)$') {
            $target = $Matches[1].Trim('"', "'")
            $rest = $Matches[2]
            $own = $target.StartsWith('./') -or $target.StartsWith("$source/", [StringComparison]::OrdinalIgnoreCase)
            if (-not $own -and $target -notmatch '^docker://.+@sha256:[0-9a-f]{64}$') {
                if ($target -cnotmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+(/[^@]+)?@(?:[0-9a-f]{40}|[0-9a-f]{64})$') {
                    $failures.Add("${relative}:${number}: '$target' is not pinned to a full commit ID.")
                }
                elseif ($rest -notmatch '^\s+#\s*v?\d') {
                    $failures.Add("${relative}:${number}: '$target' needs its version in a comment, such as '# v1.2.3'.")
                }
            }
        }

        # The text of every `run:` value, inline or as a `|` or `>` block.
        if ($runIndent -ge 0) {
            if (-not $line.Trim() -or ($line.Length - $line.TrimStart().Length) -gt $runIndent) {
                if ($line.Contains('${{')) { $failures.Add("${relative}:${number}: interpolates `${{ }} into a run script. Pass it through env:.") }
                continue
            }
            $runIndent = -1
        }
        if ($line -match '^(\s*)((?:-\s+)?)run:\s*(.*)$') {
            $indent = $Matches[1].Length + $Matches[2].Length
            $value = $Matches[3]
            if ($value -match '^[|>][-+0-9]*\s*$') { $runIndent = $indent }
            elseif ($value.Contains('${{')) { $failures.Add("${relative}:${number}: interpolates `${{ }} into a run script. Pass it through env:.") }
        }
    }
}

foreach ($file in Get-ChildItem -LiteralPath (Join-Path $root 'actions') -Recurse -File) {
    if ([IO.File]::ReadAllText($file.FullName) -match 'nuget-password|NuGetPackageSourceCredentials|nuget\.pkg\.github\.com') {
        $failures.Add("$([IO.Path]::GetRelativePath($root, $file.FullName)) names a feed credential, which running the CLI must not need.")
    }
}

# The scripts under actions/ and eng/ that an action or workflow names. A workflow can check this
# repository out in a folder, by a checkout with a path and no repository, and run them from there.
$named = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($file in $yamlFiles) {
    $relative = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\', '/')
    $text = [IO.File]::ReadAllText($file.FullName).ReplaceLineEndings("`n")
    $checkouts = @([regex]::Matches($text, '(?m)^ +uses: actions/checkout@.*\n(?: +with:\n(?<with>(?: {10,}\S.*\n)+))?') | ForEach-Object { $_.Groups['with'].Value } |
            Where-Object { $_ -notmatch '(?m)^ +repository:' -and $_ -match '(?m)^ +path: (?<path>[A-Za-z0-9_-]+)$' } | ForEach-Object { $Matches['path'] })
    foreach ($match in [regex]::Matches($text, '(?<base>\$env:GITHUB_ACTION_PATH/|\./)(?<path>[A-Za-z0-9_./-]+\.ps1)')) {
        $base = if ($match.Groups['base'].Value -eq './') { $root } else { $file.DirectoryName }
        $folder, $rest = $match.Groups['path'].Value -split '/', 2
        $path = if ($base -ceq $root -and $folder -cin $checkouts) { $rest } else { $match.Groups['path'].Value }
        $script = [IO.Path]::GetFullPath((Join-Path $base $path))
        if (Test-Path -LiteralPath $script -PathType Leaf) { $null = $named.Add($script) }
        else { $failures.Add("$relative runs $($match.Groups['path'].Value), which does not exist.") }
    }
}
foreach ($script in Get-ChildItem -LiteralPath (Join-Path $root 'actions') -Recurse -File -Filter '*.ps1') {
    if (-not $named.Contains($script.FullName)) { $failures.Add("$([IO.Path]::GetRelativePath($root, $script.FullName)) is run by no action or workflow.") }
}

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Host "FAIL: $_" }
    throw "$($failures.Count) repository rule failures."
}
Write-Host "PASS: $($yamlFiles.Count) action and workflow files follow the repository rules."
