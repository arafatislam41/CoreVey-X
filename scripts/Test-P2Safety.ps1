#Requires -Version 7.0
# Run with PowerShell 7 (pwsh). Windows PowerShell 5.1 lacks the JSON and UTF-8 options used here.
# Run from PowerShell on Windows with the .NET 10 SDK. All output stays in the artifacts directory.
[CmdletBinding()]
param(
    [string] $ArtifactsPath = (Join-Path ([IO.Path]::GetTempPath()) 'CoreVeyX-P2-tests'),
    [switch] $NoRestore
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$artifacts = [IO.Path]::GetFullPath($ArtifactsPath)
& (Join-Path $PSScriptRoot 'Test-P1Safety.ps1') -ArtifactsPath $artifacts -NoRestore:$NoRestore
foreach ($name in 'package-v150-coreveyx.ps1','DistributionInventory.ps1','Test-DistributionInventory.ps1') {
    $errors = $null
    [void][Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $name), [ref]$null, [ref]$errors)
    if ($errors) { throw "PowerShell syntax error in $name" }
}

# The CI run never invokes publishing, a signer or the installed app.
$existing = @(
    'V140DriverManagerTests.SdiTorrentPieceVerifier_AndDriverCacheManager_VerifyInteriorPiecesAndPreserveBackups'
    'V140DriverManagerTests.SdiTorrentPieceVerifier_Crc32NeverQualifiesAsCompleteTorrentSha1_AndBoundaryPiecesVerifyWithNeighbors'
    'V140DriverManagerTests.DriverDownloadQueuePersistence_SavesAndRestoresInterruptedItemsAsPaused'
    'CrystalDiskUpstreamIntegrationTests.CrystalDiskMarkMethodology_BuildsExactUpstreamProfilesArgsAndAggregatesPeakScoreMinLatency'
)
$filters = @('FullyQualifiedName~CoreVeyX.Tests.P2RegressionTests.',
             'FullyQualifiedName~CoreVeyX.Tests.CleanInterfaceTests.')
$filters += $existing | ForEach-Object { "FullyQualifiedName=CoreVeyX.Tests.$_" }
$testDll = Join-Path $artifacts 'bin\CoreVeyX.Tests\release\CoreVeyX.Tests.dll'
$results = Join-Path $artifacts ('tests\' + [guid]::NewGuid().ToString('N'))
dotnet vstest $testDll "--TestCaseFilter:$($filters -join '|')" "--ResultsDirectory:$results" '--Logger:trx;LogFileName=P2.trx'
if ($LASTEXITCODE -ne 0) { throw 'Regression tests failed.' }

$log = [xml](Get-Content -LiteralPath (Join-Path $results 'P2.trx') -Raw -Encoding UTF8)
$cases = @($log.TestRun.Results.UnitTestResult)
if ($cases.Where({ $_.outcome -ne 'Passed' }).Count -gt 0) { throw 'Some selected tests did not pass.' }
if (-not ($cases.testName -like 'CoreVeyX.Tests.CleanInterfaceTests.*')) { throw 'Missing interface tests' }
foreach ($name in $existing) {
    if (-not ($cases.testName -like "CoreVeyX.Tests.$name*")) { throw "Missing test $name" }
}
$cases += @(& (Join-Path $PSScriptRoot 'Test-DistributionInventory.ps1') -Results $results)
foreach ($finding in 18,22,23,25,30,31,35,36,37,38,41,45,46,47,48,49,50,51,53,55) {
    if (-not ($cases.testName -match "(P2RegressionTests|DistributionInventory)\..*F$($finding)_")) { throw "No test found for F$finding" }
}
$cases | Sort-Object testName | Select-Object testName, outcome |
    Export-Csv -LiteralPath (Join-Path $results 'P2.csv') -NoTypeInformation -Encoding UTF8
Write-Output "Verified $($cases.Count) cases. Results saved under $results."
