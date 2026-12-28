# At eng/scripts/test-spelling.ps1 this is a synced copy. Change it at its source, which
# docs/agents/synced.json names. check-agent-standards fails on an edit to a copy.

<#
.SYNOPSIS
    Checks documentation, notes and code for common spelling errors with cspell.

.DESCRIPTION
    Scans the repository with its cspell.yaml and fails on any finding its baseline does not permit.
    It needs cspell 10.7.0, and takes it from the first of:

    - -CspellPath, an executable or command name;
    - -Install, which installs that version once, with npm, into a folder of its own;
    - cspell on PATH. `pnpm run` puts a workspace's cspell there, at the version its lockfile pins.

    Without -Install this script downloads nothing.
.PARAMETER CspellPath
    The cspell executable or command name to run.
.PARAMETER Install
    Installs cspell 10.7.0 with npm, unless it is already installed, and runs it. npm resolves its
    dependencies as they were published at a fixed date, and runs no install scripts.
.PARAMETER InstallPath
    Where -Install keeps cspell. Defaults to agent-standards/spelling in the user's local application data.
.PARAMETER BaselinePath
    A JSON file of the findings to permit: each file's path, word and count. Defaults to
    eng/spell-check/baseline.json when the repository has one. A relative path is read from the
    repository root.
.PARAMETER RepositoryRoot
    The repository to scan. Defaults to the checkout that holds this script.
#>

# 7.4 passes a native command's output to a file byte for byte, so cspell's report keeps its UTF-8.
#Requires -Version 7.4
[CmdletBinding()]
param(
    [string]$CspellPath,
    [switch]$Install,
    [string]$InstallPath,
    [string]$BaselinePath,
    [string]$RepositoryRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# cspell exits 1 when it reports findings; the report decides whether they fail.
$PSNativeCommandUseErrorActionPreference = $false

# The cspell every repository runs, which fixes its report's shape and its dictionaries. -Install
# resolves its dependencies as npm had them at $cspellResolvedAt. Choose a cutoff at least a day
# after the release by default, to match the workspace's minimumReleaseAge.
$cspellVersion = '10.7.0'
$cspellResolvedAt = '2026-12-02T11:55:00Z'

function Find-Command {
    param([string]$Name)

    # On Windows, a path finds npm's extensionless shell shim before its .cmd and .ps1, and Windows
    # cannot run the shell shim.
    $extensions = if ($IsWindows) { @($env:PATHEXT -split ';' | Where-Object { $_ }) } else { @() }
    $found = @(Get-Command -Name $Name -CommandType Application, ExternalScript -ErrorAction SilentlyContinue |
        Where-Object { -not $IsWindows -or $_.CommandType -eq 'ExternalScript' -or [IO.Path]::GetExtension($_.Source) -in $extensions })
    if ($found.Count -eq 0) { return }
    # The first folder on PATH wins. In it, prefer npm's or pnpm's native shim to its .ps1 one, which
    # would run inside this process and have its output decoded with the console's code page.
    $folder = Split-Path $found[0].Source
    $inFolder = @($found | Where-Object { (Split-Path $_.Source) -eq $folder })
    $native = @($inFolder | Where-Object CommandType -eq 'Application')
    if ($native.Count -gt 0) { $native[0] } else { $inFolder[0] }
}

function Install-Cspell {
    param([string]$Folder)

    $broken = "$Folder holds no cspell. Delete it and run with -Install again."
    $cspell = Find-Command (Join-Path $Folder 'node_modules/.bin/cspell')
    if ($cspell) { return $cspell }
    if (Test-Path -LiteralPath $Folder) { throw $broken }

    $npm = Find-Command 'npm'
    if (-not $npm) {
        throw "npm was not found. Install Node.js 22.18 or later, which includes npm, to install cspell $cspellVersion."
    }
    $null = New-Item -ItemType Directory -Path (Split-Path $Folder) -Force
    $staging = "$Folder.$([guid]::NewGuid().ToString('N'))"
    try {
        $null = New-Item -ItemType Directory -Path $staging
        # The exact version and the resolution date fix every dependency, so no lockfile is written.
        & $npm.Source install --prefix $staging --no-save --no-package-lock --ignore-scripts --no-audit --no-fund `
            --before $cspellResolvedAt "cspell@$cspellVersion" | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "npm could not install cspell $cspellVersion (exit $LASTEXITCODE)."
        }
        # Another run may have installed the same version meanwhile; its folder is as good as this one.
        try { [IO.Directory]::Move($staging, $Folder) }
        catch { if (-not (Test-Path -LiteralPath $Folder -PathType Container)) { throw } }
    }
    finally {
        if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
    }
    $cspell = Find-Command (Join-Path $Folder 'node_modules/.bin/cspell')
    if (-not $cspell) { throw $broken }
    $cspell
}

function Assert-CspellVersion {
    param([System.Management.Automation.CommandInfo]$Command, [string]$Hint)

    # Only standard output is the version; a warning on standard error is shown, not compared.
    $standardOutput = [System.Collections.Generic.List[string]]::new()
    $standardError = [System.Collections.Generic.List[string]]::new()
    try {
        & $Command.Source --version 2>&1 | ForEach-Object {
            if ($_ -is [System.Management.Automation.ErrorRecord]) { $standardError.Add($_.ToString()) }
            else { $standardOutput.Add([string]$_) }
        }
        $exitCode = $LASTEXITCODE
    }
    catch {
        throw "cspell version check could not run: $($_.Exception.Message) $Hint"
    }
    $found = ($standardOutput -join "`n").Trim()
    $said = (@($standardOutput) + @($standardError) | Where-Object { $_.Trim() }) -join "`n"
    if ($exitCode -ne 0) {
        throw "cspell version check failed (exit $exitCode). Expected cspell $cspellVersion. $Hint cspell said:`n$said"
    }
    if ($found -cne $cspellVersion) {
        throw "cspell $($Command.Source) reported version '$found', not $cspellVersion. $Hint"
    }
    if ($standardError.Count -gt 0) { Write-Warning ($standardError -join "`n") }
}

function Get-SpellingCounts {
    param([object[]]$Issues, [string]$RepoRoot)

    $counts = [System.Collections.Generic.Dictionary[string, int]]::new([StringComparer]::Ordinal)
    foreach ($issue in $Issues) {
        $localPath = ([uri]$issue.uri).LocalPath
        # cspell encodes the Windows drive colon. Uri then leaves a leading slash on its
        # decoded LocalPath; remove it only on Windows, where /v:/... is not the drive root.
        if ($IsWindows -and $localPath -match '^/[A-Za-z]:[/\\]') { $localPath = $localPath.Substring(1) }
        $path = [IO.Path]::GetRelativePath($RepoRoot, $localPath).Replace('\', '/')
        $key = "$path|$($issue.text.ToLowerInvariant())"
        if (-not $counts.ContainsKey($key)) { $counts[$key] = 0 }
        $counts[$key]++
    }
    return ,$counts
}

function Assert-SpellingReport {
    param([object]$Report, [int]$ExitCode)

    if ($ExitCode -notin @(0, 1)) {
        throw "cspell did not complete successfully (exit $ExitCode)."
    }
    try {
        $result = $Report.result
        $errors = $result.errors
        $files = $result.files
        $skippedFiles = $result.skippedFiles
        $issues = $Report.issues
        $issueCount = $result.issues
    }
    catch {
        throw 'cspell did not produce a complete JSON report.'
    }
    if ($errors -ne 0 -or ($files - $skippedFiles) -lt 1) {
        throw "cspell did not complete successfully (exit $ExitCode, errors $errors, files $files, skipped $skippedFiles)."
    }
    if ($issueCount -ne @($issues).Count) {
        throw 'The cspell report does not contain all reported issues.'
    }
}

function Read-SpellingBaseline {
    param([object[]]$Baseline)

    $allowed = [System.Collections.Generic.Dictionary[string, int]]::new([StringComparer]::Ordinal)
    foreach ($entry in $Baseline) {
        # Read each field from the JSON object itself: every PowerShell object answers .Count.
        $fields = @{}
        foreach ($name in 'path', 'word', 'count') {
            $property = if ($entry -is [pscustomobject]) { $entry.PSObject.Properties[$name] }
            $fields[$name] = if ($property) { $property.Value }
        }
        if ($fields.path -isnot [string] -or [string]::IsNullOrWhiteSpace($fields.path) -or $fields.path.Contains('|') -or
            $fields.word -isnot [string] -or [string]::IsNullOrWhiteSpace($fields.word) -or $fields.word.Contains('|') -or
            ($fields.count -isnot [long] -and $fields.count -isnot [int]) -or $fields.count -lt 1) {
            throw 'Invalid spelling baseline entry: each needs a path, a word and a count of at least 1.'
        }
        $key = "$($fields.path)|$($fields.word.ToLowerInvariant())"
        if ($allowed.ContainsKey($key)) { throw "Duplicate spelling baseline entry: $key" }
        $allowed[$key] = $fields.count
    }
    return ,$allowed
}

function Compare-SpellingCounts {
    param(
        [System.Collections.Generic.Dictionary[string, int]]$Actual,
        [System.Collections.Generic.Dictionary[string, int]]$Allowed
    )

    foreach ($key in $Actual.Keys | Sort-Object -CaseSensitive) {
        $limit = if ($Allowed.ContainsKey($key)) { $Allowed[$key] } else { 0 }
        if ($Actual[$key] -gt $limit) {
            $path, $word = $key.Split('|', 2)
            [pscustomobject]@{ Path = $path; Word = $word; Count = $Actual[$key]; Allowed = $limit }
        }
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    if ($Install -and $CspellPath) { throw 'Pass -Install or -CspellPath, not both.' }
    $repoRoot = if ($RepositoryRoot) { $PSCmdlet.GetUnresolvedProviderPathFromPSPath($RepositoryRoot) } else { Join-Path $PSScriptRoot '../..' }
    $repoRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($repoRoot))
    $configPath = Join-Path $repoRoot 'cspell.yaml'
    if (-not (Test-Path -LiteralPath $configPath -PathType Leaf)) {
        throw "$repoRoot has no cspell.yaml to check spelling with."
    }

    if ($Install) {
        if (-not $InstallPath) {
            $data = [Environment]::GetFolderPath('LocalApplicationData')
            if (-not $data) { throw 'This user has no local application data folder. Pass -InstallPath to say where -Install keeps cspell.' }
            $InstallPath = Join-Path $data 'agent-standards/spelling'
        }
        # A new version or resolution date installs into a new folder.
        $folder = Join-Path $PSCmdlet.GetUnresolvedProviderPathFromPSPath($InstallPath) ('cspell-{0}-{1}' -f $cspellVersion, $cspellResolvedAt.Substring(0, 10).Replace('-', ''))
        $command = Install-Cspell $folder
        $hint = "Delete $folder and run with -Install again."
    }
    else {
        $name = $CspellPath ? $CspellPath : 'cspell'
        $command = Find-Command $name
        $hint = "Run with -Install, pass -CspellPath for cspell $cspellVersion, or pin cspell $cspellVersion in the pnpm workspace that runs this script."
        if (-not $command) { throw "cspell was not found as '$name'. $hint" }
    }
    Assert-CspellVersion -Command $command -Hint $hint

    if (-not $BaselinePath) {
        $defaultBaseline = Join-Path $repoRoot 'eng/spell-check/baseline.json'
        if (Test-Path -LiteralPath $defaultBaseline -PathType Leaf) { $BaselinePath = $defaultBaseline }
    }
    elseif (-not [IO.Path]::IsPathRooted($BaselinePath)) {
        $BaselinePath = Join-Path $repoRoot $BaselinePath
    }
    $baseline = if ($BaselinePath) { @(Get-Content -LiteralPath $BaselinePath -Raw | ConvertFrom-Json) } else { @() }
    $allowed = Read-SpellingBaseline $baseline

    $reportPath = [IO.Path]::GetTempFileName()
    $outputEncoding = [Console]::OutputEncoding
    Push-Location -LiteralPath $repoRoot
    try {
        # A .ps1 cspell's output is decoded with this encoding; cspell writes UTF-8. A process with no
        # console keeps its own.
        try { [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false) } catch { }
        & $command.Source lint --config $configPath --root $repoRoot --dot --no-progress `
            --report typos --no-cache --reporter '@cspell/cspell-json-reporter' > $reportPath
        $cspellExitCode = $LASTEXITCODE
        if ($cspellExitCode -notin @(0, 1)) {
            throw "cspell did not complete successfully (exit $cspellExitCode)."
        }
        try { $report = Get-Content -LiteralPath $reportPath -Raw -Encoding utf8 | ConvertFrom-Json }
        catch { throw 'cspell did not produce a valid JSON report.' }
        Assert-SpellingReport -Report $report -ExitCode $cspellExitCode
        $counts = Get-SpellingCounts -Issues @($report.issues) -RepoRoot $repoRoot
        $newFindings = @(Compare-SpellingCounts -Actual $counts -Allowed $allowed)
        if ($newFindings.Count -gt 0) {
            # A line each: a table would drop columns in CI's narrow, TTY-less console.
            foreach ($finding in $newFindings) {
                Write-Host "$($finding.Path): '$($finding.Word)' $($finding.Count) times, permitted $($finding.Allowed)"
            }
            throw "Found $($newFindings.Count) new or increased spelling findings. Correct them or review a narrowly scoped cspell exception."
        }
        Write-Host "cspell $cspellVersion checked $($report.result.files) files: no new common spelling errors; $($report.result.issues) existing occurrences remain."
    }
    finally {
        try { [Console]::OutputEncoding = $outputEncoding } catch { }
        Pop-Location
        Remove-Item -LiteralPath $reportPath -Force
    }
}
