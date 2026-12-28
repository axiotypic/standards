#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Offline tests for the shared spelling runner, standards/shared/files/test-spelling.ps1.
.DESCRIPTION
    Each repository that checks spelling runs a copy of the runner, so its tests run here once. A
    fake cspell replays a fixture report and records how it was called, and a fake npm stands in for
    -Install, so nothing is downloaded and cspell need not be installed. The fake runs as a .ps1, in
    the runner's process, and through native shims laid out as npm and pnpm lay out theirs: a .cmd
    on Windows, an executable shell script elsewhere.

    Each case starts PowerShell afresh, so the parts run at once, each in a process and a temporary
    folder of its own.
.PARAMETER Part
    Runs one part. Without it, every part runs.
#>
[CmdletBinding()]
param(
    [ValidateSet('finding', 'version', 'baselines', 'reports', 'install')]
    [string]$Part
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $Part) {
    $parts = (Get-Command -Name $PSCommandPath).Parameters['Part'].Attributes.Where({ $_ -is [ValidateSet] }).ValidValues
    $results = $parts | ForEach-Object -ThrottleLimit 5 -Parallel {
        $output = & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -File $using:PSCommandPath -Part $_ 2>&1
        [pscustomobject]@{ Part = $_; ExitCode = $LASTEXITCODE; Output = $output -join "`n" }
    }
    $results | Sort-Object Part | ForEach-Object { Write-Host $_.Output }
    $failed = @($results | Where-Object ExitCode -NE 0)
    if ($failed.Count -gt 0 -or @($results).Count -ne $parts.Count) {
        Write-Host "Spelling runner FAILED: $(($failed.Part | Sort-Object) -join ', ')."
        exit 1
    }
    return
}

$failures = [System.Collections.Generic.List[string]]::new()
$passCount = 0
# Case-sensitive: an argument or path that differs only in case is a different value.
function Assert-Equal([string]$Name, $Expected, $Actual) {
    if ($Expected -ceq $Actual) { $script:passCount++; Write-Host "PASS: $Name" }
    else { $failures.Add("$Name - expected '$Expected', got '$Actual'") }
}
function Assert-True([string]$Name, $Condition, [string]$Detail = 'expected true') {
    if ($Condition) { $script:passCount++; Write-Host "PASS: $Name" }
    else { $failures.Add("$Name - $Detail") }
}
# The fake cspell's Nth call, or an empty one when it was not called that often.
function Get-Call($Result, [int]$Index) {
    if ($Result.Invocations.Count -gt $Index) { $Result.Invocations[$Index] }
    else { [pscustomobject]@{ arguments = @(); directory = ''; native = $false } }
}

$runner = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../standards/shared/files/test-spelling.ps1'))
$pwsh = (Get-Process -Id $PID).Path
# The real path: macOS links /var to /private/var, and a native process reports where it really runs.
$temporary = [IO.Path]::GetTempPath()
if (-not $IsWindows) { $temporary = & /bin/sh -c 'cd "$1" && pwd -P' sh $temporary }
$work = Join-Path $temporary "spelling-runner-test-$([guid]::NewGuid().ToString('N'))"
$repo = Join-Path $work 'repo'
$bin = Join-Path $work 'bin'
$shims = Join-Path $work 'shims'
$fake = Join-Path $bin 'fake-cspell.ps1'
$reportPath = Join-Path $work 'report.json'
$baselinePath = Join-Path $work 'baseline.json'
$invocationsPath = Join-Path $work 'invocations.jsonl'
$npmCallsPath = Join-Path $work 'npm.txt'
$variables = 'PATH', 'TEST_SPELLING_REPORT', 'TEST_SPELLING_EXIT', 'TEST_SPELLING_VERSION',
    'TEST_SPELLING_VERSION_EXIT', 'TEST_SPELLING_THROW', 'TEST_SPELLING_INVOCATIONS',
    'TEST_SPELLING_WARNING', 'TEST_SPELLING_NATIVE', 'TEST_NPM_CALLS', 'TEST_NPM_EXIT',
    'TEST_NPM_SHIMS', 'TEST_NPM_EMPTY'
$saved = @{}
foreach ($name in $variables) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }

try {
    $null = New-Item -ItemType Directory -Path $repo, $bin, $shims, (Join-Path $repo 'eng/spell-check')
    Set-Content -LiteralPath (Join-Path $repo 'cspell.yaml') -Value "version: '0.2'" -Encoding utf8

    @'
@{ arguments = @($args); directory = (Get-Location).Path; native = [bool]$env:TEST_SPELLING_NATIVE } |
    ConvertTo-Json -Compress | Add-Content -LiteralPath $env:TEST_SPELLING_INVOCATIONS
if ($args.Count -eq 1 -and $args[0] -eq '--version') {
    if ($env:TEST_SPELLING_THROW -eq 'version') { throw 'fixture version invocation failed' }
    if ($env:TEST_SPELLING_WARNING) { [Console]::Error.WriteLine($env:TEST_SPELLING_WARNING) }
    Write-Output $env:TEST_SPELLING_VERSION
    exit ([int]$env:TEST_SPELLING_VERSION_EXIT)
}
if ($env:TEST_SPELLING_THROW -eq 'lint') { throw 'fixture lint invocation failed' }
if ($env:TEST_SPELLING_NATIVE) {
    # As its own process, write the report's bytes, as node writes UTF-8 whatever the console.
    $stdout = [Console]::OpenStandardOutput()
    $bytes = [IO.File]::ReadAllBytes($env:TEST_SPELLING_REPORT)
    $stdout.Write($bytes, 0, $bytes.Length)
    $stdout.Flush()
}
else { Get-Content -LiteralPath $env:TEST_SPELLING_REPORT -Raw -Encoding utf8 }
exit ([int]$env:TEST_SPELLING_EXIT)
'@ | Set-Content -LiteralPath $fake -Encoding utf8

    # npm's and pnpm's shims for the fake: a native one that starts it as a process, and a .ps1. On
    # Windows the folder also holds the extensionless shell shim, which Windows cannot run.
    $shell = "#!/bin/sh`nTEST_SPELLING_NATIVE=1 exec '$pwsh' -NoProfile -NonInteractive -File '$fake' `"`$@`"`n"
    [IO.File]::WriteAllText((Join-Path $shims 'cspell'), $shell)
    if ($IsWindows) {
        [IO.File]::WriteAllText((Join-Path $shims 'cspell.cmd'),
            "@set TEST_SPELLING_NATIVE=1`r`n@`"$pwsh`" -NoProfile -NonInteractive -File `"$fake`" %*`r`n")
    }
    else {
        [IO.File]::SetUnixFileMode((Join-Path $shims 'cspell'), [IO.UnixFileMode]'UserRead, UserWrite, UserExecute')
    }
    Copy-Item -LiteralPath $fake -Destination (Join-Path $shims 'cspell.ps1')

    # The fake npm records its arguments, a line per call with a tab between them, and unless told to
    # fail installs the shims where npm's .bin shims go. Not JSON: reading it back would turn the
    # --before date into a DateTime.
    @'
$args -join "`t" | Add-Content -LiteralPath $env:TEST_NPM_CALLS
Write-Output 'added 1 package'
if ([int]$env:TEST_NPM_EXIT -ne 0) { exit ([int]$env:TEST_NPM_EXIT) }
if ($env:TEST_NPM_EMPTY) { exit 0 }
$prefix = $args[[array]::IndexOf($args, '--prefix') + 1]
$target = Join-Path $prefix 'node_modules/.bin'
$null = New-Item -ItemType Directory -Path $target -Force
Get-ChildItem -LiteralPath $env:TEST_NPM_SHIMS | Copy-Item -Destination $target
exit 0
'@ | Set-Content -LiteralPath (Join-Path $bin 'npm.ps1') -Encoding utf8

    $env:TEST_SPELLING_REPORT = $reportPath
    $env:TEST_SPELLING_INVOCATIONS = $invocationsPath
    $env:TEST_SPELLING_NATIVE = $null
    $env:TEST_NPM_CALLS = $npmCallsPath
    $env:TEST_NPM_SHIMS = $shims
    $uri = [UriBuilder]::new([uri]::UriSchemeFile, '', -1, (Join-Path $repo 'docs/example.md')).Uri.AbsoluteUri
    $standardUri = $uri
    # cspell 10 writes a lower-case, percent-encoded drive colon on Windows.
    $uri = [regex]::Replace($uri, '^file:///([A-Za-z]):', {
        param($match)
        'file:///' + $match.Groups[1].Value.ToLowerInvariant() + '%3A'
    })
    $clean = @{ result = @{ files = 1; skippedFiles = 0; issues = 0; errors = 0 }; issues = @() } | ConvertTo-Json -Depth 5
    $typo = @{ result = @{ files = 1; skippedFiles = 0; issues = 1; errors = 0 }
        issues = @(@{ uri = $uri; text = 'speling' }) } | ConvertTo-Json -Depth 5
    '[{"path":"docs/example.md","word":"speling","count":1}]' | Set-Content -LiteralPath $baselinePath -Encoding utf8
    $lintArguments = @('lint', '--config', (Join-Path $repo 'cspell.yaml'), '--root', $repo,
        '--dot', '--no-progress', '--report', 'typos', '--no-cache', '--reporter', '@cspell/cspell-json-reporter')

    # Starts the runner from a folder, so that relative paths are read from the current location
    # rather than the process's, and prints its error as one line: PowerShell's own error view
    # wraps long messages at the console's width.
    $wrapper = Join-Path $work 'run.ps1'
    @'
param([string]$Runner, [string]$From)
Set-Location -LiteralPath $From
try { & $Runner @args; exit 0 }
catch { [Console]::Out.WriteLine("ERROR: $($_.Exception.Message)"); exit 1 }
'@ | Set-Content -LiteralPath $wrapper -Encoding utf8

    function Invoke-Runner(
        [string]$Json,
        [int]$ExitCode = 0,
        [string[]]$Arguments = @('-CspellPath', $fake),
        [string]$Version = '10.7.0',
        [int]$VersionExitCode = 0,
        [string]$Warning,
        [string]$ThrowOn,
        [int]$NpmExitCode = 0,
        [switch]$NpmInstallsNothing,
        # The current location to run from. Without it the runner is given the fixture repository,
        # and runs from outside it, to test that it scans the root it is given.
        [string]$From
    ) {
        Set-Content -LiteralPath $reportPath -Value $Json -Encoding utf8
        Remove-Item -LiteralPath $invocationsPath, $npmCallsPath -Force -ErrorAction SilentlyContinue
        $env:TEST_SPELLING_EXIT = "$ExitCode"
        $env:TEST_SPELLING_VERSION = $Version
        $env:TEST_SPELLING_VERSION_EXIT = "$VersionExitCode"
        $env:TEST_SPELLING_WARNING = $Warning
        $env:TEST_SPELLING_THROW = $ThrowOn
        $env:TEST_NPM_EXIT = "$NpmExitCode"
        $env:TEST_NPM_EMPTY = $NpmInstallsNothing ? '1' : $null
        if (-not $From) { $From = $work; $Arguments = @('-RepositoryRoot', $repo) + $Arguments }
        # The process starts in $work, so a relative path read from the process's folder misses.
        Push-Location -LiteralPath $work
        try {
            $output = & $pwsh -NoProfile -NonInteractive -File $wrapper -Runner $runner -From $From @Arguments 2>&1
            $runnerExitCode = $LASTEXITCODE
        }
        finally { Pop-Location }
        $invocations = @(if (Test-Path -LiteralPath $invocationsPath) { Get-Content -LiteralPath $invocationsPath | ConvertFrom-Json })
        $npmCalls = @(if (Test-Path -LiteralPath $npmCallsPath) { Get-Content -LiteralPath $npmCallsPath | ForEach-Object { , ($_ -split "`t") } })
        [pscustomobject]@{ ExitCode = $runnerExitCode; Output = $output -join "`n"; Invocations = $invocations; NpmCalls = $npmCalls }
    }

    $env:PATH = $bin + [IO.Path]::PathSeparator + $saved['PATH']

    if ($Part -eq 'finding') {
        $help = Get-Help $runner
        Assert-True 'the runner''s help is found' ("$($help.Synopsis)".Contains('common spelling errors') -and
            @($help.parameters.parameter | Where-Object name -eq 'Install').Count -eq 1) "$($help.Synopsis)"

        # Finding cspell.
        $result = Invoke-Runner $clean -Arguments @('-CspellPath', "missing-cspell-$([guid]::NewGuid().ToString('N'))")
        Assert-True 'an unavailable cspell fails with the ways to get one' ($result.ExitCode -ne 0 -and
            $result.Output.Contains('cspell was not found') -and $result.Output.Contains('-Install')) $result.Output

        $result = Invoke-Runner $clean -Arguments @('-CspellPath', $fake, '-Install')
        Assert-True 'a path and -Install together are refused' ($result.ExitCode -ne 0 -and $result.Output.Contains('not both')) $result.Output

        $result = Invoke-Runner $clean -Arguments @('-CspellPath', (Join-Path $shims 'cspell'))
        Assert-Equal 'a path to npm''s shims runs the native one' 0 $result.ExitCode
        Assert-True 'the native shim runs as its own process, not the .ps1 or, on Windows, the shell script' (
            $result.Invocations.Count -eq 2 -and (Get-Call $result 0).native -and (Get-Call $result 1).native) $result.Output
        Assert-Equal 'the native shim scans with the repository''s configuration' ($lintArguments -join "`n") ((Get-Call $result 1).arguments -join "`n")
        Assert-Equal 'the native shim runs in the repository root' $repo (Get-Call $result 1).directory

        $env:PATH = $shims + [IO.Path]::PathSeparator + $saved['PATH']
        $result = Invoke-Runner $clean -Arguments @()
        Assert-Equal 'cspell on PATH is used without a path, as pnpm run puts a workspace''s there' 0 $result.ExitCode
        Assert-True 'cspell on PATH runs the native shim' ($result.Invocations.Count -eq 2 -and (Get-Call $result 1).native) $result.Output
        $env:PATH = $bin + [IO.Path]::PathSeparator + $saved['PATH']

        # Scanning.
        $result = Invoke-Runner $clean
        Assert-Equal 'a clean scan needs no workspace and no baseline' 0 $result.ExitCode
        Assert-Equal 'the version is checked before scanning' '--version' ((Get-Call $result 0).arguments -join ' ')
        Assert-Equal 'the scan uses the repository''s configuration and the JSON reporter' ($lintArguments -join "`n") ((Get-Call $result 1).arguments -join "`n")
        Assert-Equal 'the scan runs from the repository root' $repo (Get-Call $result 1).directory
        Assert-True 'a passing scan names the version and the files it checked' $result.Output.Contains('cspell 10.7.0 checked 1 files') $result.Output

        $result = Invoke-Runner $clean -Arguments @('-RepositoryRoot', '.', '-CspellPath', $fake) -From $repo
        Assert-True 'a relative repository root is read from the current location' ($result.ExitCode -eq 0 -and
            $result.Invocations.Count -eq 2 -and (Get-Call $result 1).directory -ceq $repo) $result.Output

        $bare = Join-Path $work 'bare'
        $null = New-Item -ItemType Directory -Path $bare
        $output = & $pwsh -NoProfile -NonInteractive -File $runner -RepositoryRoot $bare -CspellPath $fake 2>&1
        Assert-True 'a repository without cspell.yaml is refused before cspell runs' ($LASTEXITCODE -ne 0 -and
            ($output -join "`n").Contains('has no cspell.yaml')) ($output -join "`n")

    }

    if ($Part -eq 'version') {
        foreach ($version in @('9.2.0', '10.6.0', '10.7.1', '', 'unknown', "10.7.0`nextra output")) {
            $result = Invoke-Runner $clean -Version $version
            $shown = $version.Replace("`n", '\n')
            Assert-True "version '$shown' is refused with the ways to get 10.7.0" ($result.ExitCode -ne 0 -and
                $result.Output.Contains('not 10.7.0') -and $result.Output.Contains('-Install')) $result.Output
            Assert-Equal "version '$shown' never starts a scan" 1 $result.Invocations.Count
    }

    $result = Invoke-Runner $clean -VersionExitCode 2 -Version 'cannot start: node is too old'
    Assert-True 'a failed version command is refused, with what cspell said' ($result.ExitCode -ne 0 -and
        $result.Output.Contains('version check failed (exit 2)') -and $result.Output.Contains('node is too old')) $result.Output
    Assert-Equal 'a failed version command never starts a scan' 1 $result.Invocations.Count

    $result = Invoke-Runner $clean -Warning 'ExperimentalWarning: a warning on standard error' -Arguments @('-CspellPath', (Join-Path $shims 'cspell'))
    Assert-True 'a warning on standard error is shown, not taken for the version' ($result.ExitCode -eq 0 -and
        $result.Output.Contains('a warning on standard error')) $result.Output

    $result = Invoke-Runner $clean -ThrowOn version
    Assert-True 'a version command that cannot run is reported' ($result.ExitCode -ne 0 -and
        $result.Output.Contains('version check could not run')) $result.Output
    Assert-Equal 'a version command that cannot run never starts a scan' 1 $result.Invocations.Count

    }

    if ($Part -eq 'baselines') {
        $result = Invoke-Runner $clean -ThrowOn lint
        Assert-True 'a scan that cannot run cannot pass on a clean report' ($result.ExitCode -ne 0 -and
            $result.Output.Contains('fixture lint invocation failed')) $result.Output

        $result = Invoke-Runner $typo -ExitCode 1
        Assert-True 'a common typo fails without a baseline, naming its file and word' ($result.ExitCode -ne 0 -and
            $result.Output.Contains("docs/example.md: 'speling' 1 times, permitted 0") -and
            $result.Output.Contains('Found 1 new or increased spelling findings')) $result.Output

        $result = Invoke-Runner $typo -ExitCode 1 -Arguments @('-CspellPath', (Join-Path $shims 'cspell'))
        Assert-True 'a common typo fails through the native shim too' ($result.ExitCode -ne 0 -and
            $result.Output.Contains("docs/example.md: 'speling' 1 times, permitted 0")) $result.Output

        $result = Invoke-Runner $typo -ExitCode 1 -Arguments @('-CspellPath', $fake, '-BaselinePath', $baselinePath)
        Assert-Equal 'a baseline permits its recorded finding' 0 $result.ExitCode

        Copy-Item -LiteralPath $baselinePath -Destination (Join-Path $repo 'eng/spell-check/baseline.json')
        $result = Invoke-Runner $typo -ExitCode 1
        Assert-Equal 'eng/spell-check/baseline.json is the baseline when the repository has one' 0 $result.ExitCode
        $result = Invoke-Runner $typo -ExitCode 1 -Arguments @('-CspellPath', $fake, '-BaselinePath', 'eng/spell-check/baseline.json')
        Assert-Equal 'a relative baseline path is read from the repository root' 0 $result.ExitCode
        Remove-Item -LiteralPath (Join-Path $repo 'eng/spell-check/baseline.json')

        $standardTypo = $typo | ConvertFrom-Json
        $standardTypo.issues[0].uri = $standardUri
        $result = Invoke-Runner ($standardTypo | ConvertTo-Json -Depth 5) -ExitCode 1 -Arguments @('-CspellPath', $fake, '-BaselinePath', $baselinePath)
        Assert-Equal 'standard file URIs give the same repository-relative paths' 0 $result.ExitCode

        # A word outside ASCII must reach the baseline as cspell wrote it, in UTF-8.
        $accented = @{ result = @{ files = 1; skippedFiles = 0; issues = 1; errors = 0 }
            issues = @(@{ uri = $uri; text = "na$([char]0xEF)ve" }) } | ConvertTo-Json -Depth 5
        $accentedBaseline = Join-Path $work 'accented-baseline.json'
        [IO.File]::WriteAllText($accentedBaseline, "[{`"path`":`"docs/example.md`",`"word`":`"na$([char]0xEF)ve`",`"count`":1}]", [Text.UTF8Encoding]::new($false))
        foreach ($cspell in @($fake, (Join-Path $shims 'cspell'))) {
            $result = Invoke-Runner $accented -ExitCode 1 -Arguments @('-CspellPath', $cspell, '-BaselinePath', $accentedBaseline)
            Assert-Equal "a word outside ASCII matches its baseline entry ($([IO.Path]::GetFileName($cspell)))" 0 $result.ExitCode
    }

    $repeated = @{ result = @{ files = 1; skippedFiles = 0; issues = 2; errors = 0 }
        issues = @(@{ uri = $uri; text = 'speling' }, @{ uri = $uri; text = 'Speling' }) } | ConvertTo-Json -Depth 5
    $result = Invoke-Runner $repeated -ExitCode 1 -Arguments @('-CspellPath', $fake, '-BaselinePath', $baselinePath)
    Assert-True 'a baseline does not permit a higher count, in any case' ($result.ExitCode -ne 0 -and
        $result.Output.Contains("docs/example.md: 'speling' 2 times, permitted 1")) $result.Output

    foreach ($invalid in @('[{"path":"docs/example.md","word":"speling","count":0}]', '[{"path":"docs/example.md","word":"speling"}]',
            '[{"path":"a|b","word":"speling","count":1}]', '[{"word":"speling","count":1}]', '[{"path":"docs/example.md","word":"speling","count":"1"}]')) {
        $invalidPath = Join-Path $work 'invalid-baseline.json'
        Set-Content -LiteralPath $invalidPath -Value $invalid -Encoding utf8
        $result = Invoke-Runner $clean -Arguments @('-CspellPath', $fake, '-BaselinePath', $invalidPath)
        Assert-True "baseline $invalid is refused before scanning" ($result.ExitCode -ne 0 -and
            $result.Output.Contains('Invalid spelling baseline entry') -and $result.Invocations.Count -eq 1) $result.Output
    }
    $duplicatePath = Join-Path $work 'duplicate-baseline.json'
    '[{"path":"docs/example.md","word":"speling","count":1},{"path":"docs/example.md","word":"SPELING","count":2}]' |
        Set-Content -LiteralPath $duplicatePath -Encoding utf8
    $result = Invoke-Runner $clean -Arguments @('-CspellPath', $fake, '-BaselinePath', $duplicatePath)
    Assert-True 'a word listed twice for a file is refused' ($result.ExitCode -ne 0 -and $result.Output.Contains('Duplicate spelling baseline entry')) $result.Output

    }

    # Reports that cannot be trusted.
    if ($Part -eq 'reports') {
        $result = Invoke-Runner 'not json' -ExitCode 2
        Assert-True 'a failed scan is refused before its report is read' ($result.ExitCode -ne 0 -and
            $result.Output.Contains('(exit 2)') -and -not $result.Output.Contains('valid JSON')) $result.Output

        $result = Invoke-Runner 'not json'
        Assert-True 'a report that is not JSON is refused' ($result.ExitCode -ne 0 -and $result.Output.Contains('valid JSON report')) $result.Output

        $result = Invoke-Runner '{}'
        Assert-True 'a report without its fields is refused' ($result.ExitCode -ne 0 -and $result.Output.Contains('complete JSON report')) $result.Output

        $empty = @{ result = @{ files = 0; skippedFiles = 0; issues = 0; errors = 0 }; issues = @() } | ConvertTo-Json -Depth 5
        $result = Invoke-Runner $empty
        Assert-True 'a scan of no files cannot pass' ($result.ExitCode -ne 0 -and $result.Output.Contains('did not complete successfully')) $result.Output

        $skipped = @{ result = @{ files = 2; skippedFiles = 2; issues = 0; errors = 0 }; issues = @() } | ConvertTo-Json -Depth 5
        $result = Invoke-Runner $skipped
        Assert-True 'a scan that skipped every file cannot pass' ($result.ExitCode -ne 0 -and $result.Output.Contains('skipped 2')) $result.Output

        $errored = @{ result = @{ files = 2; skippedFiles = 0; issues = 0; errors = 1 }; issues = @() } | ConvertTo-Json -Depth 5
        $result = Invoke-Runner $errored
        Assert-True 'a scan with errors cannot pass' ($result.ExitCode -ne 0 -and $result.Output.Contains('errors 1')) $result.Output

        $truncated = @{ result = @{ files = 1; skippedFiles = 0; issues = 1; errors = 0 }; issues = @() } | ConvertTo-Json -Depth 5
        $result = Invoke-Runner $truncated -ExitCode 1
        Assert-True 'a truncated report cannot hide findings' ($result.ExitCode -ne 0 -and $result.Output.Contains('all reported issues')) $result.Output

    }

    # -Install, with the fake npm on PATH.
    if ($Part -eq 'install') {
        $installPath = Join-Path $work 'tools'
        $folder = Join-Path $installPath 'cspell-10.7.0-20261202'
        $result = Invoke-Runner $clean -Arguments @('-Install', '-InstallPath', $installPath)
        Assert-Equal '-Install installs cspell and scans with it' 0 $result.ExitCode
        Assert-True '-Install runs the native shim npm installed' ($result.Invocations.Count -eq 2 -and (Get-Call $result 1).native) $result.Output
        Assert-Equal '-Install calls npm once' 1 $result.NpmCalls.Count
        $npmArguments = @($result.NpmCalls[0])
        $prefix = $npmArguments[[array]::IndexOf($npmArguments, '--prefix') + 1]
        Assert-Equal 'npm installs exactly 10.7.0' 'cspell@10.7.0' $npmArguments[-1]
        Assert-True 'npm resolves dependencies as published at a fixed date' ($npmArguments -join ' ').Contains('--before 2026-12-02T11:55:00Z') ($npmArguments -join ' ')
        Assert-True 'npm runs no install scripts and writes no lockfile' ($npmArguments -contains '--ignore-scripts' -and
            $npmArguments -contains '--no-package-lock' -and $npmArguments -contains '--no-save') ($npmArguments -join ' ')
        Assert-True 'npm installs into a staging folder beside the version''s folder' ($prefix.StartsWith("$folder.", [StringComparison]::Ordinal)) $prefix
        Assert-True 'the installed cspell is kept in the version''s folder' (Test-Path -LiteralPath (Join-Path $folder 'node_modules/.bin/cspell.ps1')) $folder
        Assert-True 'no staging folder is left behind' (@(Get-ChildItem -LiteralPath $installPath -Directory).Count -eq 1) ((@(Get-ChildItem -LiteralPath $installPath) | ForEach-Object Name) -join ', ')
        Assert-True 'npm''s output is shown, not taken for the cspell to run' $result.Output.Contains('added 1 package') $result.Output

        $result = Invoke-Runner $clean -Arguments @('-Install', '-InstallPath', $installPath)
        Assert-Equal 'a second -Install run reuses the installed cspell' 0 $result.ExitCode
        Assert-Equal 'a second -Install run does not call npm' 0 $result.NpmCalls.Count

        $result = Invoke-Runner $clean -Version '10.5.1' -Arguments @('-Install', '-InstallPath', $installPath)
        Assert-True 'a broken install names the folder to delete' ($result.ExitCode -ne 0 -and $result.Output.Contains("Delete $folder")) $result.Output

        $relativeFrom = Join-Path $work 'relative'
        $null = New-Item -ItemType Directory -Path $relativeFrom
        $result = Invoke-Runner $clean -Arguments @('-RepositoryRoot', $repo, '-Install', '-InstallPath', 'tools') -From $relativeFrom
        Assert-True 'a relative install path is read from the current location' ($result.ExitCode -eq 0 -and
            (Test-Path -LiteralPath (Join-Path $relativeFrom 'tools/cspell-10.7.0-20261202/node_modules/.bin'))) $result.Output

        $emptyPath = Join-Path $work 'empty-tools'
        $emptyFolder = Join-Path $emptyPath 'cspell-10.7.0-20261202'
        $result = Invoke-Runner $clean -NpmInstallsNothing -Arguments @('-Install', '-InstallPath', $emptyPath)
        Assert-True 'an install that brings no cspell names the folder to delete' ($result.ExitCode -ne 0 -and
            $result.Output.Contains("$emptyFolder holds no cspell. Delete it")) $result.Output
        $result = Invoke-Runner $clean -Arguments @('-Install', '-InstallPath', $emptyPath)
        Assert-True 'a folder without cspell is not installed over, and names itself' ($result.ExitCode -ne 0 -and
            $result.Output.Contains("$emptyFolder holds no cspell. Delete it") -and $result.NpmCalls.Count -eq 0) $result.Output

        $failedPath = Join-Path $work 'failed-tools'
        $result = Invoke-Runner $clean -NpmExitCode 3 -Arguments @('-Install', '-InstallPath', $failedPath)
        Assert-True 'a failed npm install fails the run' ($result.ExitCode -ne 0 -and $result.Output.Contains('npm could not install cspell 10.7.0 (exit 3)')) $result.Output
        Assert-True 'a failed npm install leaves no folder to reuse' (@(Get-ChildItem -LiteralPath $failedPath -Force).Count -eq 0) ((@(Get-ChildItem -LiteralPath $failedPath -Force) | ForEach-Object Name) -join ', ')

        Remove-Item -LiteralPath (Join-Path $bin 'npm.ps1')
        $env:PATH = $bin
        $result = Invoke-Runner $clean -Arguments @('-Install', '-InstallPath', (Join-Path $work 'no-npm'))
        Assert-True 'without npm, -Install says what to install' ($result.ExitCode -ne 0 -and $result.Output.Contains('npm was not found')) $result.Output
    }
}
finally {
    foreach ($name in $variables) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}

# A test that asserted nothing must not pass.
if ($failures.Count -gt 0 -or $passCount -eq 0) {
    Write-Host "Spelling runner, $Part, FAILED ($($failures.Count) of $($failures.Count + $passCount) checks):"
    $failures | ForEach-Object { Write-Host "  $_" }
    exit 1
}
Write-Host "Spelling runner, $Part, OK: $passCount checks passed."
