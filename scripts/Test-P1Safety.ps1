# Run from PowerShell on Windows with the .NET 10 SDK. All output stays in the artifacts directory.
[CmdletBinding()]
param(
    [string] $ArtifactsPath = (Join-Path ([IO.Path]::GetTempPath()) 'CoreVeyX-P1-tests'),
    [switch] $NoRestore
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$artifacts = [IO.Path]::GetFullPath($ArtifactsPath)
& (Join-Path $PSScriptRoot 'Test-P0Safety.ps1') -ArtifactsPath $artifacts -NoRestore:$NoRestore
foreach ($name in 'package-v150-coreveyx.ps1','sign-release.ps1') {
    $errors = $null
    [void][Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $name), [ref]$null, [ref]$errors)
    if ($errors) { throw "PowerShell syntax error in $name" }
}

# The CI run never invokes publishing, a signer or the installed app.
$existing = @(
    'V120AdvancedSuiteTests.ThermalThrottlingDetector_NeverMisclassifiesIdleDownclockingAsThermalThrottling'
    'V130StorageHistoryAndWarningTests.DriveIdentity_StableAcrossDriveLetterChanges_DistinguishesIdenticalModels_AndSeparatesMissingSerials'
    'V130StorageHistoryAndWarningTests.ComparisonTable_NeverFabricatesHddEndurance_AndHandlesCounterResetsAndMissingFields'
    'V130StorageHistoryAndWarningTests.EarlyWarningEngine_DetectsIncreasingBadSectors_ClassifiesCrcAsCable_AndDoesNotReAlarmHistoricalUnchangedErrors'
    'HealthAndAlertsTests.HealthScoreCalculator_ReturnsUnknownWhenZeroSensorsExist'
    'HealthAndAlertsTests.HealthScoreCalculator_PenalizesOverheatingAndFailingDrive'
    'V113AuditAndUiTests.HealthScoreCalculator_DoesNotFabricateScoreWhenHardwareEvidenceIsInsufficient'
    'V140DriverManagerTests.NumericVersionComparison_AndMissingVsDisabledClassification'
    'V140DriverManagerTests.HardwareIdRanking_OemGuard_ArchitectureMismatch_AndHighRiskExclusion'
    'V140DriverManagerTests.ConfirmedDowngrade_RequiresLocalHistory_AndOfflineIndexNeverClaimsAllClear'
    'V140DriverManagerTests.FalsePositiveMissingDriver_HealthyBluetoothSppBusNode_NotFlaggedMissing'
    'V140DriverManagerTests.SdiBinaryIndexReader_FullNativeSdwV205Lzma86Decode_Matching_AndSecurityGuards'
    'V140DriverManagerTests.SdiDriverIndexProvider_DecodesNativeLocalBin_AndPreservesDatabaseOnFailedRefresh'
    'V140DriverManagerTests.SdiBinaryIndexReader_Version0x206_StreamingFilter_AndOlderDateGuard'
    'V140DriverManagerTests.SdiDriverIndexProvider_LoadsBundledOfflineDatabase_AndSkipsRedundantP2pWhenUpToDate'
    'V140DriverManagerTests.DriverDisplayFormatting_HumanLabels_IecUnits_AndThreeStageSignature'
    'V140DriverManagerTests.DriverMatchingService_SeparatesRecommendedOptionalAndManualReview_AndExcludesReviewFromBulkSelect'
    'V140DriverManagerTests.SqliteDriverHistoryService_ReconcilePendingRestarts_TransitionsToInstalledWhenActiveVersionMatches'
    'V140DriverManagerTests.SdiDriverIndexProvider_CanonicalBundledPath_UsesDataSdiIndexes_WithZeroNetworkOrP2pOnFreshCache'
    'V140DriverManagerTests.SdiDriverIndexProvider_IncompleteOrOlderCache_DoesNotOverrideCompleteBundledDatabase'
    'V140DriverManagerTests.SdiDriverIndexProvider_DailyUpdateCheck_ThrottlesWithin24Hours_AndAvoidsRedundantDownload'
    'V150CoreVeyXRebrandingAndMigrationTests.PortableUpdateApplier_SupportsCoreVeyXExecutableAndPreservesPortableData'
    'V150CoreVeyXRebrandingAndMigrationTests.UpdateManifestVerifier_AcceptsCoreVeyXAndLegacyTransitionProduct_RejectsForgedProduct'
    'V150CoreVeyXRebrandingAndMigrationTests.UpdateDiscovery_PreviousVersionsOnBetaChannel_DiscoverCoreVeyXV150Beta_WithCorrectAssetSize'
    'V150CoreVeyXRebrandingAndMigrationTests.UpdateDiscovery_LatestCoreVeyXV150Beta_ReportsUpToDate'
    'V130ComprehensiveAuditTests.BlackBoxRecorder_RestoresCheckpointsAfterInterruptedSession'
    'V130ComprehensiveAuditTests.PcInspection_IncludesPlatformSecurity_AndExportsAllFourFormats'
    'V130ComprehensiveAuditTests.PcInspection_BengaliHtmlExport_PreservesComplexScriptAndPrivacyRedaction'
    'V130PcInspectionAndPdfTests.PcInspection_DesktopWithoutBattery_AndCriticalStorageBlocksHealthyVerdict'
    'V130PcInspectionAndPdfTests.PcInspection_LaptopWithDegradedBattery_GeneratesValidA4PdfAndRedactedExports'
)
$filters = @('FullyQualifiedName~CoreVeyX.Tests.P1RegressionTests.')
$filters += $existing | ForEach-Object { "FullyQualifiedName=CoreVeyX.Tests.$_" }
$testDll = Join-Path $artifacts 'bin\CoreVeyX.Tests\release\CoreVeyX.Tests.dll'
$results = Join-Path $artifacts ('tests\' + [guid]::NewGuid().ToString('N'))
dotnet vstest $testDll "--TestCaseFilter:$($filters -join '|')" "--ResultsDirectory:$results" '--Logger:trx;LogFileName=P1.trx'
if ($LASTEXITCODE -ne 0) { throw 'Regression tests failed.' }

$log = [xml](Get-Content -LiteralPath (Join-Path $results 'P1.trx') -Raw -Encoding UTF8)
$cases = @($log.TestRun.Results.UnitTestResult)
if ($cases.Where({ $_.outcome -ne 'Passed' }).Count -gt 0) { throw 'Some selected tests did not pass.' }
foreach ($name in $existing) {
    if (-not ($cases.testName -like "CoreVeyX.Tests.$name*")) { throw "Missing test $name" }
}
foreach ($finding in "09",10,11,12,13,14,15,16,17,19,20,21,24,26,27,28,29,32,33,34,39,40,42,43,44,52) {
    if (-not ($cases.testName -match "P1RegressionTests\..*F$($finding)_")) { throw "No test found for F$finding" }
}
$cases | Sort-Object testName | Select-Object testName, outcome |
    Export-Csv -LiteralPath (Join-Path $results 'P1.csv') -NoTypeInformation -Encoding UTF8
Write-Output "Verified $($cases.Count) cases. Results saved under $results."
