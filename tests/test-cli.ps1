#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Runs the standards CLI's own tests, built with analyzers and warnings as errors.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Push-Location -LiteralPath ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../src')))
try {
    & dotnet test --project Standards.Tests/Standards.Tests.csproj
    if ($LASTEXITCODE -ne 0) { throw "The CLI's tests failed: dotnet test exited with $LASTEXITCODE." }
}
finally { Pop-Location }
Write-Host "PASS: the CLI's tests."
