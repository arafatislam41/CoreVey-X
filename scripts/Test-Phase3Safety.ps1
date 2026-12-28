#Requires -Version 7.0
# Local cache only. Run the reviewed baseline followed by synthetic driver tests with recording HTTP and peer fakes.
[CmdletBinding()]
param([string] $ArtifactsPath = ([IO.Directory]::CreateTempSubdirectory('CoreVeyX-Phase3-')).FullName)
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
    & (Join-Path $PSScriptRoot 'Test-Phase2Safety.ps1') -ArtifactsPath $artifacts

    $tests = Join-Path $artifacts 'bin/CoreVeyX.Tests/release/CoreVeyX.Tests.dll'
    $results = Join-Path $artifacts ('tests/' + [guid]::NewGuid().ToString('N'))
    dotnet vstest $tests '--TestCaseFilter:FullyQualifiedName~CoreVeyX.Tests.PhaseThreeDriverTests.' "--ResultsDirectory:$results" '--Logger:trx;LogFileName=Phase3.trx'
    if ($LASTEXITCODE) { throw 'Phase 3 safety checks failed' }
    $trx = [xml](Get-Content (Join-Path $results 'Phase3.trx') -Raw -Encoding utf8)
    $cases = @($trx.TestRun.Results.UnitTestResult)
    if (!$cases.Count -or $cases.Where({ $_.outcome -ne 'Passed' }).Count -or
        ($cases.testName | Sort-Object -Unique).Count -ne $cases.Count) { throw 'Missing, duplicate or non-passing driver cases' }
    $required = @{ D01=3; D02=1; D03=1; D04=1; D05=3; D06=5; D07=1; D08=1; D09=1; D10=2; D11=1; D12=2; D13=3 }
    foreach ($id in $required.Keys) {
        if ($cases.Where({ $_.testName -like "CoreVeyX.Tests.PhaseThreeDriverTests.$($id)_*" }).Count -lt $required[$id]) {
            throw "Incomplete Phase 3 cases for $id"
        }
    }
    $cases | Sort-Object testName | Select-Object testName,outcome,executionId | Export-Csv (Join-Path $results 'Phase3.csv') -Encoding utf8
    "Verified $($cases.Count) Phase 3 cases in $results"

    dotnet vstest $tests '--TestCaseFilter:FullyQualifiedName~CoreVeyX.Tests.PhaseThreeReviewTests.' "--ResultsDirectory:$results" '--Logger:trx;LogFileName=Phase3Review.trx'
    if ($LASTEXITCODE) { throw 'Phase 3 review safety checks failed' }
    $trx = [xml](Get-Content (Join-Path $results 'Phase3Review.trx') -Raw -Encoding utf8)
    $cases = @($trx.TestRun.Results.UnitTestResult)
    if (!$cases.Count -or $cases.Where({ $_.outcome -ne 'Passed' }).Count -or
        ($cases.testName | Sort-Object -Unique).Count -ne $cases.Count) { throw 'Missing, duplicate or non-passing driver cases' }
    $required = @{ R01=3; R02=2; R03=10; R04=3; R05=1; R06=6; R07=6; R08=7; R09=5; R10=2; R11=1 }
    foreach ($id in $required.Keys) {
        if ($cases.Where({ $_.testName -like "CoreVeyX.Tests.PhaseThreeReviewTests.$($id)_*" }).Count -lt $required[$id]) {
            throw "Incomplete Phase 3 review cases for $id"
        }
    }
    $cases | Sort-Object testName | Select-Object testName,outcome,executionId | Export-Csv (Join-Path $results 'Phase3Review.csv') -Encoding utf8
    "Verified $($cases.Count) Phase 3 review cases in $results"

    # Pure C# only. The fixtures supply synthetic driver nodes, never a Windows device handle.
    dotnet vstest $tests '--TestCaseFilter:FullyQualifiedName~CoreVeyX.Tests.PhaseThreeRankTests.' "--ResultsDirectory:$results" '--Logger:trx;LogFileName=Phase3Rank.trx'
    if ($LASTEXITCODE) { throw 'Phase 3 rank checks failed' }
    $trx = [xml](Get-Content (Join-Path $results 'Phase3Rank.trx') -Raw -Encoding utf8)
    $cases = @($trx.TestRun.Results.UnitTestResult)
    if ($cases.Where({ $_.outcome -ne 'Passed' }).Count -or
        ($cases.testName | Sort-Object -Unique).Count -ne $cases.Count) { throw 'Duplicate or non-passing rank cases' }
    $required = @{ N01=4; N02=2; N03=6; N04=5; N05=1; N06=2 }
    foreach ($id in $required.Keys) {
        if ($cases.Where({ $_.testName -like "CoreVeyX.Tests.PhaseThreeRankTests.$($id)_*" }).Count -lt $required[$id]) {
            throw "Incomplete Phase 3 rank cases for $id"
        }
    }
    $cases | Sort-Object testName | Select-Object testName,outcome,executionId | Export-Csv (Join-Path $results 'Phase3Rank.csv') -Encoding utf8
    "Verified $($cases.Count) Phase 3 rank cases in $results"
} finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key,$previous[$key]) }
}
