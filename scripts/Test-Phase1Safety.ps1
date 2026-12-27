#Requires -Version 7.0
# Local cache only. Run the reviewed baseline followed by in-memory identity tests.
[CmdletBinding()]
param([string] $ArtifactsPath = ([IO.Directory]::CreateTempSubdirectory('CoreVeyX-Phase1-')).FullName)
$ErrorActionPreference = 'Stop'
$artifacts = [IO.Path]::GetFullPath($ArtifactsPath)
$previous = @{}
foreach ($key in 'APPDATA','LOCALAPPDATA','DOTNET_CLI_HOME','NUGET_PACKAGES','RestoreSources','NuGetAudit','DOTNET_CLI_TELEMETRY_OPTOUT','DOTNET_SKIP_FIRST_TIME_EXPERIENCE') {
    $previous[$key] = [Environment]::GetEnvironmentVariable($key)
}
try {
    $root = [IO.Directory]::CreateDirectory((Join-Path $artifacts ('profile-' + [guid]::NewGuid().ToString('N')))).FullName
    $env:APPDATA = [IO.Directory]::CreateDirectory((Join-Path $root 'roaming')).FullName
    $env:LOCALAPPDATA = [IO.Directory]::CreateDirectory((Join-Path $root 'local')).FullName
    $env:DOTNET_CLI_HOME = $root
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    if (!$env:NUGET_PACKAGES) { $env:NUGET_PACKAGES = Join-Path $HOME '.nuget/packages' }
    $env:RestoreSources = $env:NUGET_PACKAGES
    $env:NuGetAudit = 'false'
    & (Join-Path $PSScriptRoot 'Test-P2Safety.ps1') -ArtifactsPath $artifacts

    $tests = Join-Path $artifacts 'bin/CoreVeyX.Tests/release/CoreVeyX.Tests.dll'
    $results = Join-Path $artifacts ('tests/' + [guid]::NewGuid().ToString('N'))
    dotnet vstest $tests '--TestCaseFilter:FullyQualifiedName~CoreVeyX.Tests.PhaseOneIdentityTests.' "--ResultsDirectory:$results" '--Logger:trx;LogFileName=Phase1.trx'
    if ($LASTEXITCODE) { throw 'Phase 1 safety checks failed' }
    $trx = [xml](Get-Content (Join-Path $results 'Phase1.trx') -Raw -Encoding utf8)
    $cases = @($trx.TestRun.Results.UnitTestResult)
    if ($cases.Count -lt 56 -or $cases.Where({ $_.outcome -ne 'Passed' }).Count -gt 0) { throw 'Incomplete Phase 1 results' }
    $cases | Sort-Object testName | Select-Object testName,outcome,executionId | Export-Csv (Join-Path $results 'Phase1.csv') -Encoding utf8
    "Verified $($cases.Count) Phase 1 cases in $results"
} finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key,$previous[$key]) }
}
