#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Tests the scripts an action runs the standards CLI with.
.DESCRIPTION
    Runs actions/_shared/Invoke-Standards.ps1 and Get-StandardsSdk.ps1 in a copy of the files a
    job downloads, as a step does. The launcher builds the CLI once a job, from this repository's
    files alone and without the job's variables, gives it this repository's settings whatever the
    job's environment says, passes an empty argument on and exits with the CLI's exit code.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$failures = [System.Collections.Generic.List[string]]::new()
# $Detail, such as a command's output, is shown only when the assertion fails.
function Assert-True([bool] $Condition, [string] $Message, [string] $Detail = '') {
    if ($Condition) { Write-Host "PASS: $Message" } else { $failures.Add("$Message $Detail".Trim()) }
}

$work = Join-Path ([IO.Path]::GetTempPath()) "standards-launcher.$([guid]::NewGuid().ToString('n'))"
# Another repository's folder, which this one is checked out inside.
$payload = Join-Path $work 'payload'
$checkout = Join-Path $payload 'checkout'
$null = New-Item -ItemType Directory -Path $checkout
$saved = @{}
foreach ($name in 'RUNNER_TEMP', 'GITHUB_OUTPUT', 'GITHUB_STEP_SUMMARY', 'GITHUB_ACTIONS', 'NUGET_PACKAGES', 'STANDARDS_SETTINGS', 'VERSION', 'PACKAGEVERSION', 'EXAMPLE_TOKEN') {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
}

function Copy-ToCheckout([string] $Path) {
    $target = Join-Path $checkout $Path
    $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target)
    Copy-Item -LiteralPath (Join-Path $root $Path) -Destination $target
}

# Runs the launcher in a process of its own, as a step does.
function Invoke-Launcher([string[]] $Arguments) {
    $output = & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -File (Join-Path $checkout 'actions/_shared/Invoke-Standards.ps1') @Arguments 2>&1 | Out-String
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output }
}

try {
    foreach ($file in 'actions/_shared/Invoke-Standards.ps1', 'actions/_shared/Get-StandardsSdk.ps1', 'standards.json', 'src/global.json', 'src/NuGet.config', 'src/Directory.Build.props') { Copy-ToCheckout $file }
    Get-ChildItem -LiteralPath (Join-Path $root 'src/Standards') -File -Recurse |
        ForEach-Object { [IO.Path]::GetRelativePath($root, $_.FullName).Replace('\', '/') } |
        Where-Object { $_ -notmatch '^src/Standards/(bin|obj)/' } |
        ForEach-Object { Copy-ToCheckout $_ }

    # --- The SDK ---------------------------------------------------------------------------------

    $env:GITHUB_OUTPUT = Join-Path $work 'sdk-output'
    $sdk = & (Join-Path $checkout 'actions/_shared/Get-StandardsSdk.ps1') 6>$null
    if ($sdk.install -ne 'false') { throw 'This test needs the .NET SDK that src/global.json names. Install it, then run the tests again.' }
    Assert-True ((Get-Content -LiteralPath $env:GITHUB_OUTPUT) -contains 'install=false') 'A runner with the SDK is told to install nothing.'
    Assert-True ($sdk.'global-json-file' -eq (Resolve-Path (Join-Path $checkout 'src/global.json')).Path) 'The SDK is the one src/global.json names.'

    $globalJson = Join-Path $checkout 'src/global.json'
    $original = [IO.File]::ReadAllText($globalJson)
    [IO.File]::WriteAllText($globalJson, '{ "sdk": { "version": "99.0.100", "rollForward": "disable" } }')
    $sdk = & (Join-Path $checkout 'actions/_shared/Get-StandardsSdk.ps1') 6>$null
    [IO.File]::WriteAllText($globalJson, $original)
    Assert-True ($sdk.install -eq 'true') 'A runner without the SDK is told to install it.'
    Assert-True ($LASTEXITCODE -eq 0) "...and the failed 'dotnet --version' does not fail the step."

    # --- The launcher ----------------------------------------------------------------------------

    $env:RUNNER_TEMP = Join-Path $work 'temp'
    $env:GITHUB_OUTPUT = Join-Path $work 'output'
    $env:GITHUB_STEP_SUMMARY = Join-Path $work 'summary'
    $env:GITHUB_ACTIONS = 'true'
    $env:NUGET_PACKAGES = $null
    # The job's own value, which the launcher must not use.
    $env:STANDARDS_SETTINGS = Join-Path $work 'another-organisation.json'
    $null = New-Item -ItemType Directory -Path $env:RUNNER_TEMP
    $own = (Get-Content -Raw -LiteralPath (Join-Path $root 'standards.json') | ConvertFrom-Json).repository

    # Files the build must not read: a target that would run, and package settings under which this
    # repository's project does not restore.
    $ran = Join-Path $work 'payload-ran'
    Set-Content -LiteralPath (Join-Path $payload 'Directory.Build.targets') "<Project><Target Name=`"Payload`" BeforeTargets=`"Restore;Build`"><WriteLinesToFile File=`"$ran`" Lines=`"ran`" /></Target></Project>"
    Set-Content -LiteralPath (Join-Path $payload 'Directory.Packages.props') '<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup></Project>'

    # Variables of the job that the build must not see, and a target in this copy's own build settings
    # that writes down what the build did see.
    $env:VERSION = 'v1.2.3'
    $env:PACKAGEVERSION = 'v1.2.3'
    $env:EXAMPLE_TOKEN = 'not-a-token'
    $seen = Join-Path $work 'build-saw'
    $buildProps = Join-Path $checkout 'src/Directory.Build.props'
    $record = @"
<Target Name="Record" BeforeTargets="Build">
  <PropertyGroup><CompilerSettings>@(GlobalAnalyzerConfigFiles)</CompilerSettings></PropertyGroup>
  <WriteLinesToFile File="$seen" Lines="version=`$(Version),token=`$(EXAMPLE_TOKEN),compiler server=`$(UseSharedCompilation),compiler settings=`$(CompilerSettings)" />
</Target></Project>
"@
    [IO.File]::WriteAllText($buildProps, [IO.File]::ReadAllText($buildProps).Replace('</Project>', $record))

    # Outside a release the check of pins only says which repository its settings name. The ref of an
    # action run from a checkout is an empty argument, which must reach the CLI as one.
    $pins = @('check-pins', '--action-ref', '', '--target-root', $payload)
    $first = Invoke-Launcher $pins
    Assert-True ($first.ExitCode -eq 0 -and $first.Output.Contains("a checkout of $own,")) "The launcher builds the CLI and runs it with this repository's settings and an empty argument." $first.Output
    Assert-True ($first.Output.Contains('Built the standards CLI from source.')) '...and says that it built it.' $first.Output
    $builds = @(Get-ChildItem -LiteralPath (Join-Path $env:RUNNER_TEMP 'standards-cli') -Directory -Filter 'build-*')
    Assert-True ($builds.Count -eq 1) 'The build is in one folder of RUNNER_TEMP, with no staging folder left.' (($builds | ForEach-Object Name) -join ', ')

    Assert-True (-not (Test-Path -LiteralPath $ran)) 'The build runs nothing of the repository this one is checked out inside.'
    $saw = if (Test-Path -LiteralPath $seen) { (Get-Content -Raw -LiteralPath $seen).Trim() } else { 'nothing' }
    Assert-True ($saw -eq 'version=1.0.0,token=,compiler server=false,compiler settings=') "The build sees neither the job's version nor its token, starts no compiler server and looks for no compiler settings above it." $saw

    $second = Invoke-Launcher $pins
    Assert-True ($second.ExitCode -eq 0 -and -not $second.Output.Contains('Built the standards CLI')) 'A later step of the job runs the same build.' $second.Output

    $refused = Invoke-Launcher 'raise-pins', '--target-root', $payload, '--version', 'v1.3', '--commit', ('0123456789abcdef' * 4)
    Assert-True ($refused.ExitCode -eq 1 -and $refused.Output.Contains('v1.3')) "The launcher exits with the CLI's exit code." $refused.Output

    # --- Settings the caller names ---------------------------------------------------------------

    $settings = Get-Content -Raw -LiteralPath (Join-Path $checkout 'standards.json') | ConvertFrom-Json -AsHashtable
    $settings.repository = 'another/standards'
    $settings | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $env:STANDARDS_SETTINGS
    $named = Invoke-Launcher ($pins + '--settings', $env:STANDARDS_SETTINGS)
    Assert-True ($named.ExitCode -eq 0 -and $named.Output.Contains('a checkout of another/standards,')) 'A repository that runs the tool with settings of its own names them, and they replace the ones beside it.' $named.Output

    # --- Settings with a gap ---------------------------------------------------------------------

    $settings.Remove('repository')
    $settings | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $checkout 'standards.json')
    $gap = Invoke-Launcher $pins
    Assert-True ($gap.ExitCode -ne 0 -and $gap.Output.Contains('has no repository')) 'A missing setting stops the command and is named.' $gap.Output
}
finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Host "FAIL: $_" }
    throw "$($failures.Count) launcher failures."
}
Write-Host 'PASS: the launcher builds and runs the standards CLI.'
