#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Says whether the runner has the .NET SDK the standards CLI builds with.
.DESCRIPTION
    Invoke-Standards.ps1 builds the CLI with the SDK src/global.json names. A runner that has it
    needs nothing more. On one that does not, such as ubuntu-slim, which carries no .NET at all, the
    action installs it with actions/setup-dotnet before it runs the CLI:

        - id: sdk
          shell: pwsh
          run: '& "$env:GITHUB_ACTION_PATH/../_shared/Get-StandardsSdk.ps1"'
        - if: ${{ steps.sdk.outputs.install == 'true' }}
          uses: actions/setup-dotnet@<commit SHA> # vX.Y.Z
          with:
            global-json-file: ${{ steps.sdk.outputs.global-json-file }}

    The SDK is installed beside any the job already has. The calling repository's own global.json
    still chooses the SDK its builds use.

    Writes `install`, 'true' or 'false', and `global-json-file`, the full path of src/global.json, to
    GITHUB_OUTPUT, and returns them.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../src')).Path
$globalJson = Join-Path $source 'global.json'

# dotnet resolves the SDK for the folder it runs in, and fails when global.json names one the
# runner lacks.
$version = $null
if (Get-Command dotnet -CommandType Application -ErrorAction Ignore) {
    Push-Location -LiteralPath $source
    try {
        $version = & dotnet --version 2>$null
        if ($LASTEXITCODE -ne 0) { $version = $null }
    }
    finally {
        Pop-Location
        $global:LASTEXITCODE = 0
    }
}

if ($version) {
    Write-Host "The standards CLI builds with the .NET SDK $version this runner has."
}
else {
    Write-Host "This runner has no .NET SDK that $globalJson accepts, so one is installed to build the standards CLI."
}

$result = [ordered]@{
    install = "$(-not $version)".ToLowerInvariant()
    'global-json-file' = $globalJson
}
if ($env:GITHUB_OUTPUT) {
    $result.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" } | Out-File -LiteralPath $env:GITHUB_OUTPUT -Append -Encoding utf8
}
[pscustomobject]$result
