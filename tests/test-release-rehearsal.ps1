#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Rehearses a release of this checkout, and takes it into another repository.
.DESCRIPTION
    Builds release v9.8.7 from a copy of the checkout, in a temporary repository with no remote, so
    nothing is published. Then, from that release, copies the standards into a new repository that
    pins it, and runs the checks as check-agent-standards runs them there. The pin check does
    something only in a release, so nothing else here runs it on this repository's own files.
    Last, it takes the release to that repository again as an organisation's sync does, with the
    commands a sync runs and settings of its own, up to the pull request, which it only reports.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$source = (Get-Content -Raw -LiteralPath (Join-Path $root 'standards.json') | ConvertFrom-Json).repository
$failures = [System.Collections.Generic.List[string]]::new()
# $Detail, such as a command's output, is shown only when the assertion fails.
function Assert-True([bool] $Condition, [string] $Message, [string] $Detail = '') {
    if ($Condition) { Write-Host "PASS: $Message" } else { $failures.Add("$Message $Detail".Trim()) }
}

$work = Join-Path ([IO.Path]::GetTempPath()) "standards-rehearsal.$([guid]::NewGuid().ToString('n'))"
$release = Join-Path $work 'source'
$target = Join-Path $work 'target'
$null = New-Item -ItemType Directory -Path $release, (Join-Path $target '.github/workflows')

function Invoke-Git([string[]] $Arguments, [string] $Repository = $release) {
    $output = & git -C $Repository @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "git $($Arguments -join ' ') failed: $($output -join "`n")" }
    $output
}

# Runs the release's own copy of the CLI, as its actions do.
function Invoke-Release([string[]] $Arguments) {
    $output = & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -File (Join-Path $release 'actions/_shared/Invoke-Standards.ps1') @Arguments 2>&1 | Out-String
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output }
}

$saved = @{}
foreach ($name in 'GITHUB_OUTPUT', 'GITHUB_STEP_SUMMARY', 'GH_TOKEN', 'GITHUB_TOKEN') {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $null)
}
try {
    # The files as they are now, committed or not, in a repository of this one's commit format.
    foreach ($file in & git -C $root ls-files --cached --others --exclude-standard) {
        $from = Join-Path $root $file
        if (-not (Test-Path -LiteralPath $from -PathType Leaf)) { continue }
        $to = Join-Path $release $file
        $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $to)
        Copy-Item -LiteralPath $from -Destination $to
    }
    $null = Invoke-Git 'init', '--quiet', '--object-format=sha256', '--initial-branch=main'
    $null = Invoke-Git 'config', 'user.name', 'rehearsal'
    $null = Invoke-Git 'config', 'user.email', 'rehearsal@example.invalid'
    $null = Invoke-Git 'config', 'commit.gpgsign', 'false'
    $null = Invoke-Git 'add', '--all'
    $null = Invoke-Git 'commit', '--quiet', '--message', 'feat: everything'
    $null = Invoke-Git 'update-ref', 'refs/remotes/origin/main', 'HEAD'

    $created = Invoke-Release 'release', 'create', '--version', '9.8.7', '--repo-root', $release
    Assert-True ($created.ExitCode -eq 0) 'A release builds from this checkout.' $created.Output
    $null = Invoke-Git 'checkout', '--quiet', 'v9.8.7'
    $commit = "$(Invoke-Git 'rev-parse', 'HEAD')"
    Assert-True ($commit -cmatch '^[0-9a-f]{64}$') '...as a commit with an ID of 64 characters.' $commit
    $own = @(Get-ChildItem -LiteralPath (Join-Path $release 'actions'), (Join-Path $release '.github/workflows') -Recurse -File -Filter '*.yml' |
            Select-String -Pattern "uses:\s*($([regex]::Escape($source))/\S+)" | ForEach-Object { $_.Matches[0].Groups[1].Value })
    Assert-True (@($own | Where-Object { $_ -notmatch '@v9\.8\.7$' }).Count -eq 0) '...in which this repository refers to itself at that release only.' ($own -join ', ')

    [IO.File]::WriteAllText((Join-Path $target 'AGENTS.md'), "# Agent instructions`n")
    $null = New-Item -ItemType Directory -Path (Join-Path $target 'eng/data') -Force
    [IO.File]::WriteAllText((Join-Path $target 'eng/data/agent-standards.json'), "{ `"skillPrefix`": `"abc-`" }`n")
    $workflow = Join-Path $target '.github/workflows/ci.yml'
    $text = "jobs:`n  a:`n    steps:`n      - uses: $source/actions/check-agent-standards@$commit # v9.8.7`n"
    [IO.File]::WriteAllText($workflow, $text)
    $shared = Join-Path $release 'standards/shared'
    $synced = Invoke-Release 'sync', '--source-root', $shared, '--target-root', $target, '--version', 'v9.8.7', '--insert-block'
    Assert-True ($synced.ExitCode -eq 0) 'The release copies its standards into a repository that pins it.' $synced.Output

    # As the action gives them: the ref it runs at, which is the pin, and its own folder.
    $pins = 'check-pins', '--target-root', $target, '--action-ref', $commit, '--action-path', (Join-Path $release 'actions/check-agent-standards')
    $checked = Invoke-Release $pins
    Assert-True ($checked.ExitCode -eq 0 -and $checked.Output.Contains("is a release's commit")) 'Its pin passes, as the release''s commit.' $checked.Output
    $checked = Invoke-Release 'check', '--target-root', $target
    Assert-True ($checked.ExitCode -eq 0) '...and so do its copies.' $checked.Output

    # The main commit the release was made from holds the same standards, but is not the release.
    [IO.File]::WriteAllText($workflow, $text.Replace($commit, "$(Invoke-Git 'rev-parse', 'HEAD^')"))
    $checked = Invoke-Release $pins
    Assert-True ($checked.ExitCode -ne 0 -and $checked.Output.Contains('::error')) 'A pin of the commit under the release fails.' $checked.Output

    # The same repository at an earlier release, with a guide that has changed since.
    $guide = Join-Path $target 'docs/agents/conventions.md'
    $current = [IO.File]::ReadAllText($guide)
    $older = Join-Path $work 'older'
    Copy-Item -LiteralPath $shared -Destination $older -Recurse
    Add-Content -LiteralPath (Join-Path $older 'docs/conventions.md') -Value 'A rule that a later release drops.'
    [IO.File]::WriteAllText($workflow, $text.Replace($commit, '0123456789abcdef' * 4).Replace('v9.8.7', 'v9.8.6'))
    $synced = Invoke-Release 'sync', '--source-root', $older, '--target-root', $target, '--version', 'v9.8.6'
    if ($synced.ExitCode -ne 0) { throw "Could not take the repository back a release: $($synced.Output)" }
    $null = Invoke-Git -Repository $target 'init', '--quiet', '--object-format=sha256', '--initial-branch=main'
    $null = Invoke-Git -Repository $target '-c', 'core.excludesFile=', 'add', '--all'
    $null = Invoke-Git -Repository $target '-c', 'user.name=rehearsal', '-c', 'user.email=rehearsal@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '--quiet', '--message', 'At v9.8.6'

    $synced = Invoke-Release 'sync', '--source-root', $shared, '--target-root', $target, '--version', 'v9.8.7'
    Assert-True ($synced.ExitCode -eq 0) 'A sync takes the release to a repository at an earlier one.' $synced.Output
    $raised = Invoke-Release 'raise-pins', '--target-root', $target, '--version', 'v9.8.7', '--commit', $commit
    Assert-True ($raised.ExitCode -eq 0 -and [IO.File]::ReadAllText($workflow) -ceq $text -and [IO.File]::ReadAllText($guide) -ceq $current) '...and moves its pin to the release''s commit.' $raised.Output
    $checked = Invoke-Release 'check', '--target-root', $target
    Assert-True ($checked.ExitCode -eq 0) '...so the check passes there.' $checked.Output
    # This repository runs no sync, so an organisation that does names settings of its own.
    $settings = Join-Path $work 'standards.json'
    [ordered]@{
        format = 'standards/1'
        repository = $source
        release = @{ app = 'acme-org-release' }
        sync = @{ owners = @('acme-org'); branch = 'acme-org-standards/agent-standards'; title = 'ci: take the standards {version}' }
    } | ConvertTo-Json | Set-Content -LiteralPath $settings
    $publish = 'publish', '--target-root', $target, '--repository', 'acme-org/trial', '--base', 'main', '--version', 'v9.8.7', '--author', 'rehearsal[bot]', '--source-repository', $release, '--dry-run', 'true'
    $published = Invoke-Release ($publish + '--settings', $settings)
    Assert-True ($published.ExitCode -eq 0 -and $published.Output.Contains('docs/agents/conventions.md') -and $published.Output.Contains('Dry run: nothing pushed.')) 'A dry run lists what the pull request would change, and pushes nothing.' $published.Output
    $refused = Invoke-Release $publish
    Assert-True ($refused.ExitCode -ne 0 -and $refused.Output.Contains('has no sync section')) '...and without those settings it stops.' $refused.Output
}
finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Host "FAIL: $_" }
    throw "$($failures.Count) release rehearsal failures."
}
