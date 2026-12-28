#Requires -Version 7.0
# Local cache only. Run the reviewed baseline followed by synthetic storage, power, history and temporary export tests.
[CmdletBinding()]
param([string] $ArtifactsPath = ([IO.Directory]::CreateTempSubdirectory('CoreVeyX-Phase2-')).FullName)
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
    & (Join-Path $PSScriptRoot 'Test-Phase1Safety.ps1') -ArtifactsPath $artifacts

    $tests = Join-Path $artifacts 'bin/CoreVeyX.Tests/release/CoreVeyX.Tests.dll'
    $results = Join-Path $artifacts ('tests/' + [guid]::NewGuid().ToString('N'))
    dotnet vstest $tests '--TestCaseFilter:FullyQualifiedName~CoreVeyX.Tests.PhaseTwoIntegrationTests.' "--ResultsDirectory:$results" '--Logger:trx;LogFileName=Phase2.trx'
    if ($LASTEXITCODE) { throw 'Phase 2 safety checks failed' }
    $trx = [xml](Get-Content (Join-Path $results 'Phase2.trx') -Raw -Encoding utf8)
    $cases = @($trx.TestRun.Results.UnitTestResult)
    $expected = 1..24 | ForEach-Object { 'S{0:D2}' -f $_ }
    $actual = foreach ($test in $cases) {
        if ($test.testName -match '^CoreVeyX\.Tests\.PhaseTwoIntegrationTests\.(S\d\d)_') { $Matches[1] }
        else { throw "Unexpected Phase 2 case $($test.testName)" }
    }
    if (!$actual -or (Compare-Object $expected $actual)) { throw 'Expected one result per matrix case S01-S24' }
    if ($cases.Count -ne 24 -or $cases.Where({ $_.outcome -ne 'Passed' }).Count -gt 0) { throw 'Incomplete Phase 2 results' }
    $cases | Sort-Object testName | Select-Object testName,outcome,executionId | Export-Csv (Join-Path $results 'Phase2.csv') -Encoding utf8
    "Verified $($cases.Count) Phase 2 cases in $results"

    dotnet vstest $tests '--TestCaseFilter:FullyQualifiedName~CoreVeyX.Tests.PhaseTwoReviewTests.' "--ResultsDirectory:$results" '--Logger:trx;LogFileName=Review.trx'
    if ($LASTEXITCODE) { throw 'Phase 2 review regressions failed' }
    $review = [xml](Get-Content (Join-Path $results 'Review.trx') -Raw -Encoding utf8)
    $checks = @($review.TestRun.Results.UnitTestResult)
    if ($checks.Where({ $_.outcome -ne 'Passed' }).Count -or ($checks.testName | Sort-Object -Unique).Count -ne $checks.Count) {
        throw 'Non-passing or duplicate Phase 2 review cases'
    }
    $minimum = @{ A01=6; A02=10; A03=1; A04=4; A05=6; A06=1; A07=2; A08=1; A09=1 }
    foreach ($id in $minimum.Keys) {
        if ($checks.Where({ $_.testName -like "CoreVeyX.Tests.PhaseTwoReviewTests.$($id)_*" }).Count -lt $minimum[$id]) {
            throw "Missing Phase 2 review checks for $id"
        }
    }
    $checks | Sort-Object testName | Select-Object testName,outcome,executionId | Export-Csv (Join-Path $results 'Review.csv') -Encoding utf8
    "Verified $($checks.Count) Phase 2 review cases in $results"

    # Check the human-readable handoff as CSV, including fields that contain commas.
    $matrix = Import-Csv (Join-Path $PSScriptRoot '../docs/development/phase-2/MATRIX.csv') -Encoding utf8
    if (Compare-Object $cases.testName $matrix.testName -CaseSensitive) { throw 'Phase 2 handoff differs from the tested cases' }
    $titles = @{
        'P2-S20' = 'PowerEnergyIntegrator gap clamping, clock jumps, domain loss and tariff changes'
        'P2-S22' = 'Live chart & HistorySampler gap behavior under multi-GPU, conflict and storage staleness'
        'P2-S23' = 'Privacy redaction across CSV, HTML, Diagnostics TXT and Compatibility TXT'
    }
    foreach ($id in $titles.Keys) {
        $row = @($matrix | Where-Object CaseId -eq $id)
        if ($row.Count -ne 1 -or $row[0].Title -cne $titles[$id] -or $row[0].pending -notmatch '^(Verify|Validate|Inspect) ') {
            throw "Truncated title or shifted validation note in $id"
        }
    }
    'Verified Phase 2 matrix references and quoted fields'
} finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key,$previous[$key]) }
}
