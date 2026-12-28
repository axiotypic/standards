#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Runs every tests/test-*.ps1, each in its own PowerShell process.
.DESCRIPTION
    A separate process per test keeps one test's fakes, functions and environment from leaking into
    the next. Tests run in parallel; each test's output is printed whole when it finishes, so the
    output of tests running together never interleaves. Reports every failure before exiting
    non-zero.
.PARAMETER ThrottleLimit
    How many tests run at once. Defaults to the number of processors; 1 runs them one at a time.
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 256)]
    [int]$ThrottleLimit = [Environment]::ProcessorCount
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$tests = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot '../tests') -Filter 'test-*.ps1' | Sort-Object Name)
if ($tests.Count -eq 0) {
    throw 'No tests found under tests/.'
}

$pwsh = (Get-Process -Id $PID).Path
$failed = [System.Collections.Generic.List[string]]::new()
$tests | ForEach-Object -ThrottleLimit $ThrottleLimit -Parallel {
    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    $output = & $using:pwsh -NoProfile -NonInteractive -File $_.FullName 2>&1 | Out-String
    [pscustomobject]@{ Name = $_.Name; ExitCode = $LASTEXITCODE; Output = $output; Seconds = $stopwatch.Elapsed.TotalSeconds }
} | ForEach-Object {
    Write-Host ('== {0} ({1:0.0}s)' -f $_.Name, $_.Seconds)
    Write-Host $_.Output.TrimEnd()
    if ($_.ExitCode -ne 0) {
        Write-Host "== $($_.Name) FAILED with exit code $($_.ExitCode)."
        $failed.Add($_.Name)
    }
}

if ($failed.Count -gt 0) {
    throw "Failed: $(($failed | Sort-Object) -join ', ')."
}

Write-Host "All $($tests.Count) test files passed."
