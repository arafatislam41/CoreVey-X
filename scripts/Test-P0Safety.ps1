# Run from PowerShell on Windows with the .NET 10 SDK. All output stays in the artifacts directory.
[CmdletBinding()]
param(
    [string] $ArtifactsPath = (Join-Path ([IO.Path]::GetTempPath()) 'CoreVeyX-P0-tests'),
    [switch] $NoRestore
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$artifacts = [IO.Path]::GetFullPath($ArtifactsPath)
$buildArgs = @('-c', 'Release', '--artifacts-path', $artifacts, '-m:3')
if ($NoRestore) { $buildArgs += '--no-restore' }
foreach ($project in 'installer\CoreVeyX.Setup\CoreVeyX.Setup.csproj', 'CoreVeyX.sln') {
    dotnet build (Join-Path $repo $project) @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $project" }
}

# Only reviewed fixtures. Never launch Setup, a real workload, or a device tool.
$existing = @(
    'V150CoreVeyXRebrandingAndMigrationTests.ProductIdentity_AndLocalization_MatchCoreVeyXSpecification'
    'V150CoreVeyXRebrandingAndMigrationTests.CurrentReleaseIdentity_IsConsistentAcrossAssembliesAndUpdateChannels'
    'ReleaseReadinessRegressionTests.InstallerEngine_BlocksZipSlipTraversalAndSiblingPrefixEscape'
    'ReleaseReadinessRegressionTests.InstallerEngine_RejectsPayloadMissingLicensesWithoutTouchingExistingInstall'
    'ReleaseReadinessRegressionTests.InstallerEngine_TransactionalUpgradeRollsBackAutomaticallyOnCommitFailure'
    'UniversalCompatibilityAndBrandingTests.LocalizationCatalog_EnglishAndBengaliHave100PercentKeyParityAndSupportCustomLocaleRegistration'
    'V120AdvancedSuiteTests.SafetySupervisor_BlocksUncontrolledCpuStressWhenTempSensorUnavailable_UnlessConservativeConsentGiven'
    'V120AdvancedSuiteTests.SafetySupervisor_EnforcesSafeRamAndVramOsHeadroomCaps'
    'V120AdvancedSuiteTests.SafetySupervisor_LiveEvaluation_AbortsOnThermalWheaTdrErrorAndWatchdog'
    'V122Phase3AccuracyStabilityTests.Aud017_RingSeries_JsonSettings_And_Sqlite_AreThreadSafeUnderConcurrency'
    'V122Phase4UiLocalizationAndWindowTests.Aud020_LocalizationCatalog_MaintainsCompleteEnBnParityAndSuiteKeys'
    'V122Phase5UpdaterInstallerWindowTests.Phase5C_InstallerLifecycle_CleanInstall_Upgrade_Repair_And_ManifestBoundedUninstall'
    'V122Phase5UpdaterInstallerWindowTests.V141_SkipAndRemindLaterSettings_PersistCleanlyAcrossRestart'
    'V122SafetyAndSecurityRemediationTests.Aud002_MultiGpuStrictMatching_DoesNotFallbackToCoolIntegratedGpu'
    'V122SafetyAndSecurityRemediationTests.Aud002_SafetySupervisor_BlocksStaleOrPausedTelemetryAndAbortsLiveStress'
    'V122UpdateWindowAndInstallerTests.InstallerEngine_RefusesWipingNonEmptyUnrelatedDir_AndManifestUninstallPreservesUserFiles'
    'V123NativeSystemTrayTests.SystemTraySettings_PersistAtomicallyAcrossRestartsAndClampIntervals'
    'V140DriverManagerTests.DriverInstallation_SimulatedUacCancel_RestartRequired_AndSqliteV3HistoryPersistence'
    'V140DriverManagerTests.DriverInstallationService_Exit259WithNewerInstalledDriver_ReportsBetterDriverAlreadyInstalled'
    'V140DriverManagerTests.DriverInstallationService_ResolvesStrippedInfPath_RejectsSparse7z_AndHandlesPnpUtil259'
    'V140DriverManagerTests.DriverSignatureVerifier_RejectsMissingReferencedBinary_AndRollbackDetectsStagedVsActive'
    'V140DriverManagerTests.V140Localization_DriverManagerKeysHaveFullEnglishAndBengaliParity'
    'V150CoreVeyXRebrandingAndMigrationTests.InstallerEngine_UpgradesLegacyInstall_Repairs_AndUninstallPreservesUserData'
    'V150CoreVeyXRebrandingAndMigrationTests.LegacyMigration_DriverCacheAndBackupsResolution_ReusesLegacyInPlace_AndIsolatesPortable'
    'V150CoreVeyXRebrandingAndMigrationTests.LegacyMigration_EmptyOrCorruptedSettings_RollsBackWithoutOverwriting'
    'V150CoreVeyXRebrandingAndMigrationTests.LegacyMigration_FaultInjectionRollsBackCleanlyAndAllowsRetry'
    'V150CoreVeyXRebrandingAndMigrationTests.LegacyMigration_InsufficientDiskSpace_FallsBackSafelyToLegacyDirectory'
    'V150CoreVeyXRebrandingAndMigrationTests.LegacyMigration_LockedSqliteDatabase_RollsBackSafelyAndRecoversAfterUnlock'
    'V150CoreVeyXRebrandingAndMigrationTests.LegacyMigration_MultipleUserProfilesAndMissingLegacy_StayIsolatedAndInitializeCleanly'
    'V150CoreVeyXRebrandingAndMigrationTests.LegacyMigration_PortableMode_StaysStrictlyIsolatedFromInstalledData'
    'V150CoreVeyXRebrandingAndMigrationTests.LegacyMigration_WalSqliteSettingsAndLargeCacheReuse_PreservesAllRecordsWithoutDeletingLegacy'
)
$filters = @('FullyQualifiedName~CoreVeyX.Tests.P0SafetyRegressionTests.')
$filters += $existing | ForEach-Object { "FullyQualifiedName=CoreVeyX.Tests.$_" }
$testDll = Join-Path $artifacts 'bin\CoreVeyX.Tests\release\CoreVeyX.Tests.dll'
$results = Join-Path $artifacts ('tests\' + [guid]::NewGuid().ToString('N'))
dotnet vstest $testDll "--TestCaseFilter:$($filters -join '|')" "--ResultsDirectory:$results" '--Logger:trx;LogFileName=P0.trx'
if ($LASTEXITCODE -ne 0) { throw 'Regression tests failed.' }

$log = [xml](Get-Content -LiteralPath (Join-Path $results 'P0.trx') -Raw -Encoding UTF8)
$cases = @($log.TestRun.Results.UnitTestResult)
if ($cases.Where({ $_.outcome -ne 'Passed' }).Count -gt 0) { throw 'Some selected tests did not pass.' }
foreach ($name in $existing) {
    if ("CoreVeyX.Tests.$name" -notin $cases.testName) { throw "Missing test $name" }
}
foreach ($finding in 1..8) {
    if (-not ($cases.testName -match "P0SafetyRegressionTests\..*F0$($finding)_")) { throw "No test found for F0$finding" }
}
$cases | Sort-Object testName | Select-Object testName, outcome |
    Export-Csv -LiteralPath (Join-Path $results 'P0.csv') -NoTypeInformation -Encoding UTF8
Write-Output "Verified $($cases.Count) cases. Results saved under $results."
