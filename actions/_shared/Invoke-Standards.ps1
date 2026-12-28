#!/usr/bin/env pwsh
# Builds the standards CLI from this repository's src and runs it with the arguments given. The
# build is kept for the rest of the job. It restores public packages from nuget.org, so it needs no
# feed credential and no token.

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$source = Join-Path $root 'src'
$temp = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }
$cache = Join-Path $temp 'standards-cli'

# What a build needs of the job's environment: where dotnet and its folders are, and the way to
# nuget.org. MSBuild reads each variable as a property, so a job's VERSION would be the CLI's version
# too, and a step's tokens are for the CLI and not for its build.
$buildVariables = '^(PATH|PATHEXT|HOME|HOMEDRIVE|HOMEPATH|USER|USERNAME|USERPROFILE|APPDATA|LOCALAPPDATA' +
    '|ALLUSERSPROFILE|PROGRAMDATA|(COMMON)?PROGRAMFILES(\(X86\))?|(COMMON)?PROGRAMW6432|SYSTEMROOT|SYSTEMDRIVE' +
    '|WINDIR|COMSPEC|OS|PROCESSOR_ARCHITECTURE|NUMBER_OF_PROCESSORS|TEMP|TMP|TMPDIR|LANG|LC_.+|XDG_.+' +
    '|LD_LIBRARY_PATH|DOTNET_.+|(HTTPS?|ALL|NO)_PROXY|SSL_CERT_(FILE|DIR))$'

# Runs dotnet in src with the CLI's own package folder and only those variables, and returns its
# output. Leaves the exit code in $LASTEXITCODE and the caller's environment as it was.
function Invoke-Dotnet([string[]] $Arguments) {
    $own = @{ NUGET_PACKAGES = (Join-Path $cache 'packages'); DOTNET_NOLOGO = '1'; DOTNET_CLI_USE_MSBUILD_SERVER = '0' }
    $saved = [Environment]::GetEnvironmentVariables()
    Push-Location -LiteralPath $source
    try {
        # $null would reach .NET as an empty value, not as none.
        $saved.Keys | Where-Object { $_ -notmatch $buildVariables } | ForEach-Object { [Environment]::SetEnvironmentVariable($_, [NullString]::Value) }
        $own.Keys | ForEach-Object { [Environment]::SetEnvironmentVariable($_, $own[$_]) }
        & dotnet @Arguments 2>&1
    }
    finally {
        $own.Keys | ForEach-Object { [Environment]::SetEnvironmentVariable($_, [NullString]::Value) }
        $saved.Keys | ForEach-Object { [Environment]::SetEnvironmentVariable($_, $saved[$_]) }
        Pop-Location
    }
}

# The CLI built from src, in a folder named for a hash of everything the build reads.
function Build-FromSource {
    $projectFolder = Join-Path $source 'Standards'
    $inputs = @(Get-ChildItem -LiteralPath $source -File) + @(Get-ChildItem -LiteralPath $projectFolder -File -Recurse |
            Where-Object { [IO.Path]::GetRelativePath($projectFolder, $_.FullName) -notmatch '^(bin|obj)[\\/]' })
    $manifest = foreach ($file in $inputs | Sort-Object { [IO.Path]::GetRelativePath($source, $_.FullName).Replace('\', '/') }) {
        '{0} {1}' -f (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash, [IO.Path]::GetRelativePath($source, $file.FullName).Replace('\', '/')
    }
    $hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($manifest -join "`n"))
    $build = Join-Path $cache "build-$([Convert]::ToHexString($hash).Substring(0, 16).ToLowerInvariant())"
    $cli = Join-Path $build 'bin/Standards/release/standards.dll'
    if (Test-Path -LiteralPath $cli -PathType Leaf) { return $cli }

    # Built beside its final place and renamed, so a build that fails or is cancelled leaves
    # nothing a later step would run.
    $staging = "$build.$([guid]::NewGuid().ToString('n'))"
    $log = Invoke-Dotnet -Arguments @(
        'build', (Join-Path $projectFolder 'Standards.csproj'), '--configuration', 'Release', '--artifacts-path', $staging,
        # Ignore the files MSBuild, NuGet and the compiler look for in every folder above, because a
        # job may check this repository out inside another one.
        '-noAutoResponse', '--configfile', (Join-Path $source 'NuGet.config'),
        '-p:ImportDirectoryBuildTargets=false', '-p:ImportDirectoryPackagesProps=false', '-p:DiscoverGlobalAnalyzerConfigFiles=false',
        # Leave no process behind that outlives the step.
        '-nodeReuse:false', '-p:UseSharedCompilation=false',
        '--verbosity', 'quiet', '-p:RunAnalyzers=false', '-p:TreatWarningsAsErrors=false')
    if ($LASTEXITCODE -ne 0) {
        $log | ForEach-Object { Write-Host $_ }
        $exitCode = $LASTEXITCODE
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
        throw "Could not build the standards CLI from $projectFolder (dotnet build exited with $exitCode). It needs the .NET SDK that src/global.json names."
    }
    try {
        # Not Move-Item, which moves a folder into a destination that exists and reports nothing.
        [IO.Directory]::Move($staging, $build)
    }
    catch {
        # Another process built the same source first. Its build is as good.
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
        if (-not (Test-Path -LiteralPath $cli -PathType Leaf)) { throw }
    }
    Write-Host 'Built the standards CLI from source.'
    $cli
}

# An input that is empty reaches this script as $null, which PowerShell would leave out of the
# CLI's arguments, so the option before it would take the next option as its value.
$arguments = @($args | ForEach-Object { "$_" })

$cli = Build-FromSource

# The settings of the repository this script is in, whatever the calling job's environment says, so
# a caller cannot point a pinned release at another organisation by accident. A repository that runs
# the tool with settings of its own names them with --settings.
$env:STANDARDS_SETTINGS = Join-Path $root 'standards.json'
& dotnet $cli @arguments
exit $LASTEXITCODE
