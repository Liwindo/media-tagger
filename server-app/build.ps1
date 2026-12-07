# Builds the deployable archive via build_archive.cs (.NET 10 file-based app): safe permissions, anonymous,
# reproducible, aborts on personal data/secrets. Runs the builder's self-test (negative controls) first.
#   -WriteContent <file>   also writes the content list of the archive (SHA-256 and path of every packed file)
#   -ExpectContent <file>  stops unless the archive has exactly this content (the list of the tested build)
param([string]$WriteContent, [string]$ExpectContent)
$ErrorActionPreference = 'Continue'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
# paths relative to the caller's folder, before the change of folder below
$contentArgs = @()
if ($WriteContent) { $contentArgs += '--write-content', $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($WriteContent) }
if ($ExpectContent) { $contentArgs += '--expect-content', $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ExpectContent) }
Push-Location $PSScriptRoot
try {
    # --no-cache: always compile the builder from its source. dotnet run reuses its last build when the source is
    # older than that build (e.g. a file restored with its earlier time), which would run a stale leak scan.
    & dotnet run --no-cache build_archive.cs -- --self-test
    if ($LASTEXITCODE -ne 0) { Write-Error 'Self-test of the archive builder failed - no build.'; exit 1 }
    & dotnet run --no-cache build_archive.cs -- @contentArgs
    exit $LASTEXITCODE
}
finally {
    Pop-Location
}
