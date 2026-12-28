using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using CoreVeyX.Core.Analytics;
using CoreVeyX.Core.Export;
using CoreVeyX.Core.Localization;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Services;
using CoreVeyX.Core.Diagnostics;
using CoreVeyX.Core.Updates;
using CoreVeyX.Infrastructure.Persistence;
using CoreVeyX.Infrastructure.Suite;
using CoreVeyX.Infrastructure.System;
using CoreVeyX.Infrastructure.Updates;
using CoreVeyX.Setup;
using CoreVeyX.Updater;
using Xunit;

namespace CoreVeyX.Tests;

public sealed class V150CoreVeyXRebrandingAndMigrationTests
{
    [Fact]
    public void ProductIdentity_AndLocalization_MatchCoreVeyXSpecification()
    {
        Assert.Equal("CoreVey X", AppIdentity.ProductName);
        Assert.Equal("CVX", AppIdentity.ShortBrand);
        Assert.Equal("CoreVeyX", AppIdentity.TechnicalIdentifier);
        Assert.Equal("Hardware Intelligence & Diagnostics", AppIdentity.Tagline);
        Assert.Equal("1.5.1-beta", AppIdentity.Version);
        Assert.Equal("CoreVeyX.exe", AppIdentity.ExecutableName);
        Assert.Equal("CoreVeyX.Worker.exe", AppIdentity.WorkerExecutableName);
        Assert.Equal("CoreVeyX.Updater.exe", AppIdentity.UpdaterExecutableName);
        Assert.Equal("CoreVeyX.Setup.exe", AppIdentity.SetupExecutableName);
        Assert.Equal("https://github.com/arafatislam41/CoreVey-X", AppIdentity.RepositoryUrl);
        Assert.Equal("Md. Arafat Islam", AppIdentity.DeveloperName);
        Assert.Equal("iamarafatislam41@gmail.com", AppIdentity.DeveloperEmail);
        Assert.Equal("© 2026 Md. Arafat Islam", AppIdentity.Copyright);

        var en = LocalizationCatalog.GetStrings(LocalizationCatalog.EnglishCode);
        var bn = LocalizationCatalog.GetStrings(LocalizationCatalog.BengaliCode);
        Assert.Equal(en.Count, bn.Count);
        Assert.Equal("CoreVey X", en["App.Name"]);
        Assert.Equal("CoreVey X", bn["App.Name"]);
        Assert.Equal("Hardware Intelligence & Diagnostics", en["App.Tagline"]);
    }

    [Fact]
    public void CurrentReleaseIdentity_IsConsistentAcrossAssembliesAndUpdateChannels()
    {
        Assert.Equal(AppIdentity.Version, InstallerEngine.AppVersion);
        var current = SemanticVersion.Parse(AppIdentity.Version);
        Assert.True(current.CompareTo(SemanticVersion.Parse("1.5.0-beta-test.1")) > 0);
        Assert.True(current.CompareTo(SemanticVersion.Parse("1.5.0-beta")) > 0);
        foreach (var assembly in new[] { typeof(AppIdentity).Assembly, typeof(GitHubReleaseUpdateService).Assembly,
            typeof(CoreVeyX.App.ViewModels.DriverManagerViewModel).Assembly, typeof(PortableUpdateApplier).Assembly })
        {
            var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(assembly.Location);
            Assert.Equal(AppIdentity.Version, version.ProductVersion?.Split('+')[0]);
        }
        Assert.Equal("CoreVeyX.Core", typeof(AppIdentity).Assembly.GetName().Name);
        Assert.Equal("CoreVeyX.Infrastructure", typeof(GitHubReleaseUpdateService).Assembly.GetName().Name);
        Assert.Equal("CoreVeyX", typeof(CoreVeyX.App.ViewModels.DriverManagerViewModel).Assembly.GetName().Name);
        Assert.Equal("CoreVeyX.Updater", typeof(CoreVeyX.Updater.PortableUpdateApplier).Assembly.GetName().Name);
        Assert.Equal(AppIdentity.RepositoryUrl + "/releases", AppIdentity.ReleasesUrl);
        Assert.Equal(AppIdentity.ReleasesUrl + "/download/", UpdateSecurityPolicy.OfficialDownloadUrlPrefix);
        Assert.Equal(AppIdentity.ReleasesApiUrl, new UpdateSecurityPolicy().ReleasesApiUrl);
        Assert.Equal("https://api.github.com/repos/arafatislam41/CoreVey-X/releases", AppIdentity.ReleasesApiUrl);
        Assert.NotEqual(AppIdentity.TechnicalIdentifier, LegacyProfile.Id);
        Assert.NotEqual(AppIdentity.ExecutableName, LegacyProfile.Launcher);
        foreach (var language in new[] { LocalizationCatalog.EnglishCode, LocalizationCatalog.BengaliCode })
        {
            var strings = LocalizationCatalog.GetStrings(language);
            Assert.Contains("github.com/arafatislam41/CoreVey-X", strings["Update.NetworkDisclosure"]);
            Assert.DoesNotContain(strings.Values, value => value.Contains(LegacyProfile.Family, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void BrandAssets_AllSvgsPngsIcosAndPreviewSheet_ExistAndAreNonEmpty()
    {
        string? repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);
        string brandDir = Path.Combine(repoRoot!, "assets", "branding");

        string[] requiredFiles =
        [
            "CoreVeyX-Logo.svg",
            "CoreVeyX-Wordmark.svg",
            "CoreVeyX-Symbol.svg",
            "CoreVeyX-Dark.svg",
            "CoreVeyX-Light.svg",
            "CoreVeyX-Monochrome.svg",
            "CoreVeyX-Icon.ico",
            "CoreVeyX-Tray.ico",
            "CoreVeyX-Installer.ico",
            "CoreVeyX-Uninstaller.ico",
            "CoreVeyX-Brand-Preview-Sheet.png",
            Path.Combine("concepts", "Concept-A-CVX-Monogram.svg"),
            Path.Combine("concepts", "Concept-B-Microprocessor-X.svg"),
            Path.Combine("concepts", "Concept-C-Precision-Sensor-X.svg")
        ];

        foreach (string rel in requiredFiles)
        {
            string full = Path.Combine(brandDir, rel);
            Assert.True(File.Exists(full), $"Missing brand asset: {rel}");
            Assert.True(new FileInfo(full).Length > 100, $"Empty brand asset: {rel}");
        }

        int[] pngSizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256, 512, 1024];
        foreach (int sz in pngSizes)
        {
            string png = Path.Combine(brandDir, "png", $"CoreVeyX-Symbol-{sz}.png");
            Assert.True(File.Exists(png), $"Missing PNG export: {sz}x{sz}");
            Assert.True(new FileInfo(png).Length > 100);
        }
    }

    [Fact]
    public void LegacyMigration_WalSqliteSettingsAndLargeCacheReuse_PreservesAllRecordsWithoutDeletingLegacy()
    {
        string root = CreateTempDir();
        try
        {
            string appBase = Path.Combine(root, "app");
            string legacyDir = Path.Combine(root, LegacyProfile.Id);
            string targetDir = Path.Combine(root, "CoreVeyX");
            Directory.CreateDirectory(appBase);
            Directory.CreateDirectory(legacyDir);

            // Seed legacy settings.json
            var settingsJson = """{"LanguageCode":"bn","ThemeMode":"Light","PollingIntervalMs":2000}""";
            File.WriteAllText(Path.Combine(legacyDir, "settings.json"), settingsJson);

            // Seed live WAL-mode SQLite database with multiple tables & rows
            string legacyDb = Path.Combine(legacyDir, "history.db");
            SeedSampleSqliteWalDatabase(legacyDb, telemetryRows: 7, alertRows: 3, backupRows: 2);

            // Seed large DriverCache & DriverBackups (must be reused in place, never duplicated!)
            string legacyCache = Path.Combine(legacyDir, "DriverCache");
            string legacyBackups = Path.Combine(legacyDir, "DriverBackups");
            Directory.CreateDirectory(legacyCache);
            Directory.CreateDirectory(legacyBackups);
            File.WriteAllText(Path.Combine(legacyCache, "DP_Chipset_26111.7z"), "verified-archive-sentinel");
            File.WriteAllText(Path.Combine(legacyBackups, "oem27_manifest.json"), "{\"inf\":\"oem27.inf\"}");

            // Act: Run transactional migration
            var result = LegacyDataMigrationService.MigrateIfNeeded(
                appBaseDirectory: appBase,
                legacyDirectoryOverride: legacyDir,
                targetDirectoryOverride: targetDir);

            Assert.Equal(MigrationOutcome.Succeeded, result.Outcome);
            Assert.Equal(targetDir, result.ActiveDataDirectory);
            Assert.True(result.SettingsMigrated);
            Assert.True(result.DatabaseMigrated);
            Assert.True(result.LargeCacheReusedInPlace);
            Assert.Equal(legacyCache, result.ReusedDriverCacheDirectory);
            Assert.Equal(legacyBackups, result.ReusedDriverBackupsDirectory);
            Assert.NotNull(result.DatabaseVerification);
            Assert.True(result.DatabaseVerification!.IntegrityCheckPassed);
            Assert.Equal(7, result.DatabaseVerification.TargetRowCounts["telemetry_samples"]);
            Assert.Equal(3, result.DatabaseVerification.TargetRowCounts["alert_events"]);
            Assert.Equal(2, result.DatabaseVerification.TargetRowCounts["driver_backups"]);

            // Verify settings preserved
            string migratedSettings = File.ReadAllText(Path.Combine(targetDir, "settings.json"));
            Assert.Contains("\"LanguageCode\":\"bn\"", migratedSettings);

            // Verify DriverCache was NOT duplicated into targetDir
            Assert.False(Directory.Exists(Path.Combine(targetDir, "DriverCache")));
            Assert.True(File.Exists(Path.Combine(targetDir, LegacyDataMigrationService.CompatPointersFileName)));

            // Verify legacy data was NEVER deleted
            Assert.True(File.Exists(Path.Combine(legacyDir, "settings.json")));
            Assert.True(File.Exists(legacyDb));
            Assert.True(File.Exists(Path.Combine(legacyCache, "DP_Chipset_26111.7z")));

            // Verify idempotency on second run
            var second = LegacyDataMigrationService.MigrateIfNeeded(
                appBaseDirectory: appBase,
                legacyDirectoryOverride: legacyDir,
                targetDirectoryOverride: targetDir);
            Assert.Equal(MigrationOutcome.AlreadyMigrated, second.Outcome);
        }
        finally { TryDeleteDir(root); }
    }

    [Fact]
    public void LegacyMigration_FaultInjectionRollsBackCleanlyAndAllowsRetry()
    {
        string root = CreateTempDir();
        try
        {
            string appBase = Path.Combine(root, "app");
            string legacyDir = Path.Combine(root, LegacyProfile.Id);
            string targetDir = Path.Combine(root, "CoreVeyX");
            Directory.CreateDirectory(appBase);
            Directory.CreateDirectory(legacyDir);
            File.WriteAllText(Path.Combine(legacyDir, "settings.json"), """{"PollingIntervalMs":1500}""");
            SeedSampleSqliteWalDatabase(Path.Combine(legacyDir, "history.db"), 4, 1, 1);

            // Inject crash mid-migration
            var failed = LegacyDataMigrationService.MigrateIfNeeded(
                appBaseDirectory: appBase,
                legacyDirectoryOverride: legacyDir,
                targetDirectoryOverride: targetDir,
                faultInjectionHook: _ => throw new IOException("Simulated power loss during migration"));

            Assert.Equal(MigrationOutcome.FailedRolledBack, failed.Outcome);
            Assert.Equal(legacyDir, failed.ActiveDataDirectory); // Safe fallback to untouched legacy data
            Assert.False(File.Exists(Path.Combine(targetDir, LegacyDataMigrationService.MigrationCompleteFileName)));
            Assert.False(File.Exists(Path.Combine(targetDir, "history.db.migrating")));

            // Retry after recovery succeeds cleanly
            var retry = LegacyDataMigrationService.MigrateIfNeeded(
                appBaseDirectory: appBase,
                legacyDirectoryOverride: legacyDir,
                targetDirectoryOverride: targetDir);
            Assert.Equal(MigrationOutcome.Succeeded, retry.Outcome);
            Assert.Equal(targetDir, retry.ActiveDataDirectory);
        }
        finally { TryDeleteDir(root); }
    }

    [Fact]
    public void LegacyMigration_InsufficientDiskSpace_FallsBackSafelyToLegacyDirectory()
    {
        string root = CreateTempDir();
        try
        {
            string appBase = Path.Combine(root, "app");
            string legacyDir = Path.Combine(root, LegacyProfile.Id);
            string targetDir = Path.Combine(root, "CoreVeyX");
            Directory.CreateDirectory(appBase);
            Directory.CreateDirectory(legacyDir);
            File.WriteAllText(Path.Combine(legacyDir, "settings.json"), """{"PollingIntervalMs":1500}""");

            var res = LegacyDataMigrationService.MigrateIfNeeded(
                appBaseDirectory: appBase,
                legacyDirectoryOverride: legacyDir,
                targetDirectoryOverride: targetDir,
                availableBytesOverride: 4096); // Only 4 KB free

            Assert.Equal(MigrationOutcome.FallbackToLegacy, res.Outcome);
            Assert.Equal(legacyDir, res.ActiveDataDirectory);
        }
        finally { TryDeleteDir(root); }
    }

    [Fact]
    public void LegacyMigration_PortableMode_StaysStrictlyIsolatedFromInstalledData()
    {
        string root = CreateTempDir();
        try
        {
            string appBase = Path.Combine(root, "portable_app");
            string legacyDir = Path.Combine(root, LegacyProfile.Id);
            string targetDir = Path.Combine(root, "CoreVeyX");
            Directory.CreateDirectory(appBase);
            Directory.CreateDirectory(legacyDir);
            File.WriteAllText(Path.Combine(appBase, "portable.mode"), "Portable");
            File.WriteAllText(Path.Combine(legacyDir, "settings.json"), """{"LanguageCode":"bn"}""");

            var res = LegacyDataMigrationService.MigrateIfNeeded(
                appBaseDirectory: appBase,
                legacyDirectoryOverride: legacyDir,
                targetDirectoryOverride: targetDir);

            Assert.Equal(MigrationOutcome.PortableModeIsolated, res.Outcome);
            Assert.Equal(Path.Combine(appBase, "data"), res.ActiveDataDirectory);
            Assert.False(Directory.Exists(targetDir));
        }
        finally { TryDeleteDir(root); }
    }

    [Fact]
    public void StartupRegistration_MigratesLegacyStartupEntryToCoreVeyXWithoutDuplicates()
    {
        var fakeStore = new InMemoryStartupStore();
        fakeStore.SetValue(WindowsStartupRegistrationService.DefaultRunSubKeyPath, LegacyProfile.Id, "\"C:\\Old\\" + LegacyProfile.Launcher + "\"");

        var svc = new WindowsStartupRegistrationService(store: fakeStore);
        bool ok = svc.ApplyStartupPreference(enabled: true, startMinimizedToTray: true, executablePathOverride: @"C:\Apps\CoreVeyX\CoreVeyX.exe");

        Assert.True(ok);
        Assert.Null(fakeStore.GetValue(WindowsStartupRegistrationService.DefaultRunSubKeyPath, LegacyProfile.Id));
        Assert.Equal("\"C:\\Apps\\CoreVeyX\\CoreVeyX.exe\" --minimized-to-tray",
            fakeStore.GetValue(WindowsStartupRegistrationService.DefaultRunSubKeyPath, "CoreVeyX"));
    }

    [Fact]
    public void PortableUpdateApplier_SupportsCoreVeyXExecutableAndPreservesPortableData()
    {
        string root = CreateTempDir();
        try
        {
            string target = Path.Combine(root, "portable");
            string staged = Path.Combine(root, "staged");
            string backup = Path.Combine(root, "backup");
            Directory.CreateDirectory(Path.Combine(target, "data"));
            Directory.CreateDirectory(staged);

            File.WriteAllText(Path.Combine(target, "portable.mode"), "Portable");
            File.WriteAllText(Path.Combine(target, LegacyProfile.Launcher), "legacy-v141");
            File.WriteAllText(Path.Combine(target, "data", "settings.json"), """{"ThemeMode":"Dark"}""");
            File.WriteAllText(Path.Combine(staged, "CoreVeyX.exe"), "coreveyx-v150");

            var swap = PortableUpdateApplier.ApplyStagedPortableUpdate(target, staged, backup);
            Assert.True(swap.Succeeded, swap.Message);
            Assert.True(File.Exists(Path.Combine(target, "CoreVeyX.exe")));
            Assert.True(File.Exists(Path.Combine(target, "portable.mode")));
            Assert.Equal("""{"ThemeMode":"Dark"}""", File.ReadAllText(Path.Combine(target, "data", "settings.json")));
        }
        finally { TryDeleteDir(root); }
    }

    [Fact]
    public void WorkerDiscovery_ResolvesCoreVeyXWorkerExecutable()
    {
        string? workerPath = SafetySupervisorService.ResolveWorkerExecutablePath();
        Assert.NotNull(workerPath);
        Assert.True(File.Exists(workerPath));
        Assert.EndsWith("CoreVeyX.Worker.exe", workerPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LegacyMigration_DriverCacheAndBackupsResolution_ReusesLegacyInPlace_AndIsolatesPortable()
    {
        string root = CreateTempDir();
        try
        {
            string appBase = Path.Combine(root, "installed_app");
            string portableBase = Path.Combine(root, "portable_app");
            string legacyDir = Path.Combine(root, LegacyProfile.Id);
            string targetDir = Path.Combine(root, "CoreVeyX");
            Directory.CreateDirectory(appBase);
            Directory.CreateDirectory(portableBase);
            Directory.CreateDirectory(Path.Combine(legacyDir, "DriverCache"));
            Directory.CreateDirectory(Path.Combine(legacyDir, "DriverBackups"));
            File.WriteAllText(Path.Combine(portableBase, "portable.mode"), "Portable");
            File.WriteAllText(Path.Combine(legacyDir, "settings.json"), """{"ThemeMode":"Dark"}""");

            // Migrated installed edition reuses legacy DriverCache & DriverBackups without duplicating GBs
            string resolvedCache = LegacyDataMigrationService.ResolveDriverCacheDirectory(appBase, legacyDir, targetDir);
            string resolvedBackups = LegacyDataMigrationService.ResolveDriverBackupsDirectory(appBase, legacyDir, targetDir);
            string resolvedLogs = LegacyDataMigrationService.ResolveLogsDirectory(appBase, legacyDir, targetDir);

            Assert.Equal(Path.Combine(legacyDir, "DriverCache"), resolvedCache);
            Assert.Equal(Path.Combine(legacyDir, "DriverBackups"), resolvedBackups);
            Assert.Equal(Path.Combine(targetDir, "Logs"), resolvedLogs);
            Assert.False(Directory.Exists(Path.Combine(targetDir, "DriverCache")));

            // Portable edition stays strictly isolated inside .\data\
            Assert.Equal(Path.Combine(portableBase, "data", "DriverCache"),
                LegacyDataMigrationService.ResolveDriverCacheDirectory(portableBase, legacyDir, targetDir));
            Assert.Equal(Path.Combine(portableBase, "data", "DriverBackups"),
                LegacyDataMigrationService.ResolveDriverBackupsDirectory(portableBase, legacyDir, targetDir));
            Assert.Equal(Path.Combine(portableBase, "data", "Logs"),
                LegacyDataMigrationService.ResolveLogsDirectory(portableBase, legacyDir, targetDir));
        }
        finally { TryDeleteDir(root); }
    }

    [Fact]
    public void LegacyMigration_LockedSqliteDatabase_RollsBackSafelyAndRecoversAfterUnlock()
    {
        string root = CreateTempDir();
        try
        {
            string appBase = Path.Combine(root, "app");
            string legacyDir = Path.Combine(root, LegacyProfile.Id);
            string targetDir = Path.Combine(root, "CoreVeyX");
            Directory.CreateDirectory(appBase);
            Directory.CreateDirectory(legacyDir);
            File.WriteAllText(Path.Combine(legacyDir, "settings.json"), """{"PollingIntervalMs":1000}""");
            string legacyDb = Path.Combine(legacyDir, "history.db");
            SeedSampleSqliteWalDatabase(legacyDb, 3, 1, 1);

            // Hold an exclusive OS file lock on legacy history.db
            using (var exclusiveLock = new FileStream(legacyDb, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var blocked = LegacyDataMigrationService.MigrateIfNeeded(appBase, legacyDir, targetDir);
                Assert.Equal(MigrationOutcome.FailedRolledBack, blocked.Outcome);
                Assert.Equal(legacyDir, blocked.ActiveDataDirectory);
                Assert.False(File.Exists(Path.Combine(targetDir, LegacyDataMigrationService.MigrationCompleteFileName)));
            }

            // Once unlocked, retry succeeds cleanly with all records intact
            var retry = LegacyDataMigrationService.MigrateIfNeeded(appBase, legacyDir, targetDir);
            Assert.Equal(MigrationOutcome.Succeeded, retry.Outcome);
            Assert.Equal(targetDir, retry.ActiveDataDirectory);
            Assert.Equal(3, retry.DatabaseVerification!.TargetRowCounts["telemetry_samples"]);
        }
        finally { TryDeleteDir(root); }
    }

    [Fact]
    public void LegacyMigration_EmptyOrCorruptedSettings_RollsBackWithoutOverwriting()
    {
        string root = CreateTempDir();
        try
        {
            string appBase = Path.Combine(root, "app");
            string legacyDir = Path.Combine(root, LegacyProfile.Id);
            string targetDir = Path.Combine(root, "CoreVeyX");
            Directory.CreateDirectory(appBase);
            Directory.CreateDirectory(legacyDir);
            File.WriteAllText(Path.Combine(legacyDir, "settings.json"), "   "); // empty/whitespace

            var res = LegacyDataMigrationService.MigrateIfNeeded(appBase, legacyDir, targetDir);
            Assert.Equal(MigrationOutcome.FailedRolledBack, res.Outcome);
            Assert.Equal(legacyDir, res.ActiveDataDirectory);
            Assert.False(File.Exists(Path.Combine(targetDir, "settings.json")));
        }
        finally { TryDeleteDir(root); }
    }

    [Fact]
    public void LegacyMigration_MultipleUserProfilesAndMissingLegacy_StayIsolatedAndInitializeCleanly()
    {
        string root = CreateTempDir();
        try
        {
            string appBase = Path.Combine(root, "app");
            string userALegacy = Path.Combine(root, "Users", "UserA", LegacyProfile.Id);
            string userATarget = Path.Combine(root, "Users", "UserA", "CoreVeyX");
            string userBLegacy = Path.Combine(root, "Users", "UserB", LegacyProfile.Id);
            string userBTarget = Path.Combine(root, "Users", "UserB", "CoreVeyX");
            Directory.CreateDirectory(appBase);
            Directory.CreateDirectory(userALegacy);
            File.WriteAllText(Path.Combine(userALegacy, "settings.json"), """{"LanguageCode":"bn"}""");

            // Migrate UserA
            var resA = LegacyDataMigrationService.MigrateIfNeeded(appBase, userALegacy, userATarget);
            Assert.Equal(MigrationOutcome.Succeeded, resA.Outcome);
            Assert.False(Directory.Exists(userBTarget)); // UserB completely untouched

            // UserB has no legacy data -> clean fresh CoreVey X profile
            var resB = LegacyDataMigrationService.MigrateIfNeeded(appBase, userBLegacy, userBTarget);
            Assert.Equal(MigrationOutcome.NotNeeded, resB.Outcome);
            Assert.Equal(userBTarget, resB.ActiveDataDirectory);
            Assert.False(File.Exists(Path.Combine(userBTarget, "settings.json")));
        }
        finally { TryDeleteDir(root); }
    }

    [Fact]
    public void SetupCompletionController_LaunchesCoreVeyXExe_OnlyOnExplicitFinishClick()
    {
        string root = CreateTempDir();
        try
        {
            string installDir = Path.Combine(root, "CoreVeyX");
            Directory.CreateDirectory(installDir);
            File.WriteAllText(Path.Combine(installDir, "CoreVeyX.exe"), "COREVEYX_EXE");

            var launchedPaths = new List<string>();
            var controller = new SetupCompletionController(
                SetupActionMode.Upgrade,
                isSilentMode: false,
                launchAppDelegate: p => { launchedPaths.Add(p); return true; });

            controller.MarkStarted();
            controller.MarkCompletedSuccess(installDir);
            Assert.Empty(launchedPaths); // Reaching 100% NEVER auto-launches!

            var outcome = controller.HandleFinishClicked();
            Assert.True(outcome.LaunchedApplication);
            Assert.Contains("CoreVey X", outcome.StatusMessage);
            Assert.Single(launchedPaths);
            Assert.EndsWith("CoreVeyX.exe", launchedPaths[0], StringComparison.OrdinalIgnoreCase);

            // Second Finish click suppressed cleanly
            var duplicate = controller.HandleFinishClicked();
            Assert.False(duplicate.LaunchedApplication);
            Assert.Single(launchedPaths);
        }
        finally { TryDeleteDir(root); }
    }

    [Fact]
    public async Task InstallerEngine_UpgradesLegacyInstall_Repairs_AndUninstallPreservesUserData()
    {
        string root = CreateTempDir();
        try
        {
            string installDir = Path.Combine(root, "AppInstall");
            string userDataSentinel = Path.Combine(root, "UserData", "settings.json");
            Directory.CreateDirectory(installDir);
            Directory.CreateDirectory(Path.GetDirectoryName(userDataSentinel)!);
            File.WriteAllText(userDataSentinel, """{"Preserved":true}""");
            File.WriteAllText(Path.Combine(installDir, LegacyProfile.Launcher), "LEGACY_V141");

            using var zipStream = BuildMinimalCoreVeyXPayloadZip("COREVEYX_V150_BIN");
            InstallerEngine.DeployArchiveTransactional(zipStream, installDir, verb: "Upgrading");

            Assert.True(File.Exists(Path.Combine(installDir, "CoreVeyX.exe")));
            Assert.True(File.Exists(Path.Combine(installDir, InstallerEngine.InstallManifestFileName)));
            Assert.Equal("COREVEYX_V150_BIN", File.ReadAllText(Path.Combine(installDir, "CoreVeyX.exe")));

            // Repair restores a missing executable cleanly
            File.Delete(Path.Combine(installDir, "CoreVeyX.exe"));
            using var repairZip = BuildMinimalCoreVeyXPayloadZip("COREVEYX_V150_REPAIRED");
            InstallerEngine.DeployArchiveTransactional(repairZip, installDir, verb: "Repairing");
            Assert.Equal("COREVEYX_V150_REPAIRED", File.ReadAllText(Path.Combine(installDir, "CoreVeyX.exe")));

            // Uninstall with removeUserData=false removes app files while preserving user data
            await InstallerEngine.UninstallAsync(installDir, removeUserData: false, unregisterKey: false);
            Assert.False(File.Exists(Path.Combine(installDir, "CoreVeyX.exe")));
            Assert.Equal("""{"Preserved":true}""", File.ReadAllText(userDataSentinel));
        }
        finally { TryDeleteDir(root); }
    }

    [Fact]
    public void UpdateManifestVerifier_AcceptsCoreVeyXAndLegacyTransitionProduct_RejectsForgedProduct()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string spkiBase64 = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var policy = new UpdateSecurityPolicy
        {
            TrustedManifestPublicKeysSpkiBase64 = new Dictionary<string, string> { ["test-key-v1"] = spkiBase64 }
        };

        var asset = new UpdateAssetDescriptor
        {
            FileName = "CoreVeyX-Setup-1.5.0-beta-win-x64.exe",
            DownloadUrl = "https://github.com/arafatislam41/CoreVey-X/releases/download/v1.5.0-beta/CoreVeyX-Setup-1.5.0-beta-win-x64.exe",
            SizeBytes = 100_000_000,
            Sha256 = new string('a', 64),
            PackageKind = "installer",
            Architecture = "win-x64"
        };

        // 1. Official CoreVey X manifest -> valid
        var cvxManifest = new UpdateManifest
        {
            ProductName = "CoreVey X",
            Version = "1.5.0-beta",
            Channel = UpdateChannel.Beta,
            InstallerAsset = asset
        };
        var cvxEnv = UpdateManifestVerifier.CreateSignedEnvelope(cvxManifest, key, "test-key-v1");
        var cvxRes = UpdateManifestVerifier.VerifySignedEnvelope(cvxEnv, new SemanticVersion(1, 4, 1, "beta"), UpdateChannel.Beta, policy);
        Assert.True(cvxRes.IsValid, cvxRes.Reason);

        // 2. Legacy transition CoreVey X manifest -> valid for backward compatibility
        var legacyManifest = cvxManifest with { ProductName = LegacyProfile.DisplayName };
        var legacyEnv = UpdateManifestVerifier.CreateSignedEnvelope(legacyManifest, key, "test-key-v1");
        var legacyRes = UpdateManifestVerifier.VerifySignedEnvelope(legacyEnv, new SemanticVersion(1, 4, 1, "beta"), UpdateChannel.Beta, policy);
        Assert.True(legacyRes.IsValid, legacyRes.Reason);

        // 3. Forged / unrelated product name -> rejected
        var forgedManifest = cvxManifest with { ProductName = "UnrelatedMalwareUtility" };
        var forgedEnv = UpdateManifestVerifier.CreateSignedEnvelope(forgedManifest, key, "test-key-v1");
        var forgedRes = UpdateManifestVerifier.VerifySignedEnvelope(forgedEnv, new SemanticVersion(1, 4, 1, "beta"), UpdateChannel.Beta, policy);
        Assert.False(forgedRes.IsValid);
        Assert.Contains("product mismatch", forgedRes.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("1.2.2-beta", false)]
    [InlineData("1.3.0-beta", false)]
    [InlineData("1.4.0-beta", false)]
    [InlineData("1.4.1-beta", false)]
    [InlineData("1.4.1-beta", true)]
    public async Task UpdateDiscovery_PreviousVersionsOnBetaChannel_DiscoverCoreVeyXV150Beta_WithCorrectAssetSize(
        string installedVer,
        bool isPortable)
    {
        string mockReleasesJson = $$"""
        [
          {
            "tag_name": "v1.5.0-beta",
            "name": "CoreVey X v1.5.0-beta — First CoreVey X Release",
            "body": "Profile migration included.",
            "html_url": "https://github.com/arafatislam41/CoreVey-X/releases/tag/v1.5.0-beta",
            "draft": false,
            "prerelease": true,
            "assets": [
              { "name": "CoreVeyX-Setup-1.5.0-beta-win-x64.exe", "browser_download_url": "https://github.com/arafatislam41/CoreVey-X/releases/download/v1.5.0-beta/CoreVeyX-Setup-1.5.0-beta-win-x64.exe", "size": 106500000 },
              { "name": "{{LegacyProfile.Id}}-Setup-1.5.0-beta-win-x64.exe", "browser_download_url": "https://github.com/arafatislam41/CoreVey-X/releases/download/v1.5.0-beta/{{LegacyProfile.Id}}-Setup-1.5.0-beta-win-x64.exe", "size": 106500000 },
              { "name": "CoreVeyX-1.5.0-beta-win-x64-portable.zip", "browser_download_url": "https://github.com/arafatislam41/CoreVey-X/releases/download/v1.5.0-beta/CoreVeyX-1.5.0-beta-win-x64-portable.zip", "size": 106100000 },
              { "name": "{{LegacyProfile.Id}}-1.5.0-beta-win-x64-portable.zip", "browser_download_url": "https://github.com/arafatislam41/CoreVey-X/releases/download/v1.5.0-beta/{{LegacyProfile.Id}}-1.5.0-beta-win-x64-portable.zip", "size": 106100000 }
            ]
          },
          {
            "tag_name": "v1.4.1-beta",
            "name": "Previous v1.4.1-beta",
            "body": "Previous release",
            "html_url": "https://github.com/arafatislam41/CoreVey-X/releases/tag/v1.4.1-beta",
            "draft": false,
            "prerelease": true,
            "assets": []
          }
        ]
        """;

        string tempDir = CreateTempDir();
        try
        {
            using var handler = new StaticJsonHttpHandler(mockReleasesJson);
            using var svc = new GitHubReleaseUpdateService(
                new StubAuthenticodeVerifier(),
                new StubSafetySupervisor(),
                new StubSettingsService(),
                customHttpHandler: handler,
                installedVersionOverride: installedVer,
                applicationDirectoryOverride: tempDir,
                dataDirectoryOverride: tempDir,
                portableModeOverride: isPortable);

            // Beta channel discovers v1.5.0-beta cleanly with exact manual download & package size
            var betaResult = await svc.CheckForUpdatesAsync(UpdateChannel.Beta);
            Assert.Equal("1.5.0-beta", betaResult.AvailableVersion);
            Assert.True(betaResult.IsUnsignedManualDownloadRequired);
            Assert.Equal(isPortable ? 106100000L : 106500000L, betaResult.PackageSizeBytes);
            Assert.Equal("https://github.com/arafatislam41/CoreVey-X/releases/tag/v1.5.0-beta", betaResult.ReleaseUrl);

            // Stable channel MUST NOT silently convert to Beta
            var stableResult = await svc.CheckForUpdatesAsync(UpdateChannel.Stable);
            Assert.Equal(UpdateStatusKind.UpToDate, stableResult.Status);
            Assert.Null(stableResult.AvailableVersion);
            Assert.Contains("v1.5.0-beta", stableResult.NewerBetaVersionNotice);
        }
        finally { TryDeleteDir(tempDir); }
    }

    [Fact]
    public async Task UpdateDiscovery_LatestCoreVeyXV150Beta_ReportsUpToDate()
    {
        const string mockReleasesJson = """
        [
          {
            "tag_name": "v1.5.0-beta",
            "name": "CoreVey X v1.5.0-beta",
            "body": "Current release",
            "html_url": "https://github.com/arafatislam41/CoreVey-X/releases/tag/v1.5.0-beta",
            "draft": false,
            "prerelease": true,
            "assets": []
          }
        ]
        """;

        string tempDir = CreateTempDir();
        try
        {
            using var handler = new StaticJsonHttpHandler(mockReleasesJson);
            using var svc = new GitHubReleaseUpdateService(
                new StubAuthenticodeVerifier(),
                new StubSafetySupervisor(),
                new StubSettingsService(),
                customHttpHandler: handler,
                installedVersionOverride: "1.5.0-beta",
                applicationDirectoryOverride: tempDir,
                dataDirectoryOverride: tempDir,
                portableModeOverride: false);

            var res = await svc.CheckForUpdatesAsync(UpdateChannel.Beta);
            Assert.Equal(UpdateStatusKind.UpToDate, res.Status);
            Assert.Null(res.AvailableVersion);
            Assert.Contains("CoreVey X v1.5.0-beta is up to date", res.StatusMessage);
        }
        finally { TryDeleteDir(tempDir); }
    }

    [Fact]
    public void TrayTooltipAndIdentityVersion_UseCoreVeyXAndNeverDoubleBeta()
    {
        string waitingTip = SystemTrayTooltipFormatter.FormatLiveTooltip(null);
        Assert.StartsWith("CoreVey X", waitingTip);
        Assert.DoesNotContain(LegacyProfile.Family, waitingTip);

        var snap = new HardwareSnapshot
        {
            Cpu = new CpuMetrics { Name = "Test CPU", PackageTemperatureC = 45, TotalLoadPercent = 12 },
            Ram = new RamMetrics { TotalPhysicalGb = 32, UsedPhysicalGb = 10 }
        };
        string liveTip = SystemTrayTooltipFormatter.FormatLiveTooltip(snap);
        string pausedTip = SystemTrayTooltipFormatter.FormatLiveTooltip(snap, isMonitoringPaused: true);
        string activeTip = SystemTrayTooltipFormatter.FormatLiveTooltip(snap, isWorkloadActive: true);

        Assert.StartsWith("CoreVey X\n", liveTip);
        Assert.StartsWith("CoreVey X [Paused]\n", pausedTip);
        Assert.StartsWith("CoreVey X [Active Test]\n", activeTip);
        Assert.DoesNotContain("-beta-beta", $"v{AppIdentity.Version}");
    }

    private static MemoryStream BuildMinimalCoreVeyXPayloadZip(string exeContent)
    {
        var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string content)
            {
                var entry = archive.CreateEntry(name);
                using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
                w.Write(content);
            }
            Add("CoreVeyX.exe", exeContent);
            Add("CoreVeyX.Worker.exe", "WORKER");
            Add("CoreVeyX.Updater.exe", "UPDATER");
            Add("tools/smartmontools/smartctl.exe", "SMARTCTL");
            Add("LICENSE", "MIT");
            Add("THIRD_PARTY_LICENSES.txt", "ATTRIBUTIONS");
        }
        ms.Position = 0;
        return ms;
    }

    private sealed class StaticJsonHttpHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }

    private sealed class StubAuthenticodeVerifier : IAuthenticodeVerifier
    {
        public AuthenticodeVerificationResult VerifyExecutableSignature(string filePath, string? expectedPublisherSubject = null, string? expectedPublisherThumbprint = null) =>
            new(false, false, null, null, false, "Unsigned test stub");
        public CodeSigningStatusInfo InspectApplicationSigningStatus(string executablePath) =>
            new(CodeSigningState.PendingDeveloperCertificate, "Pending Developer Certificate", "Unsigned");
    }

    private sealed class StubSafetySupervisor : ISafetySupervisor
    {
        public DiagnosticToolKind? ActiveIntensiveTool => null;
        public bool IsAnyIntensiveToolRunning => false;
        public SafetyPolicyConfig CurrentPolicy { get; private set; } = new();
        public void UpdatePolicy(SafetyPolicyConfig policy) => CurrentPolicy = policy;
        public void RequestEmergencyStop(string reason = "Stopped") { }
        public SafetyPreCheckResult EvaluatePreCheck(DiagnosticToolKind tool, HardwareSnapshot? latestSnapshot, int requestedDurationSeconds, int requestedIntensityPercent = 100, long requestedRamMb = 0, long requestedVramMb = 0, GpuAdapterDescriptor? selectedGpu = null) => new() { IsAllowed = true };
        public Task<DiagnosticRunRecord> ExecuteSupervisedAsync(DiagnosticToolKind tool, DiagnosticWorkerCommand command, Func<HardwareSnapshot?> snapshotProvider, IProgress<DiagnosticProgressUpdate>? progress = null, GpuAdapterDescriptor? selectedGpu = null, int requestedDurationSeconds = 60, int requestedIntensityPercent = 100, long requestedRamMb = 0, long requestedVramMb = 0, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DiagnosticRunRecord { ToolKind = tool, FinalState = DiagnosticRunState.Cancelled });
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; private set; } = new();
        public string SettingsFilePath => Path.Combine(Path.GetTempPath(), "cvx-stub-settings.json");
        public event EventHandler<AppSettings>? SettingsChanged;
        public Task<AppSettings> LoadAsync(CancellationToken ct = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken ct = default)
        {
            Current = settings;
            SettingsChanged?.Invoke(this, settings);
            return Task.CompletedTask;
        }
    }

    private static void SeedSampleSqliteWalDatabase(string dbPath, int telemetryRows, int alertRows, int backupRows)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE telemetry_samples (id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp_utc TEXT NOT NULL, cpu_load REAL);
            CREATE TABLE alert_events (id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp_utc TEXT NOT NULL, message TEXT NOT NULL);
            CREATE TABLE driver_backups (backup_id TEXT PRIMARY KEY, inf_file_name TEXT NOT NULL);
            """;
        cmd.ExecuteNonQuery();

        for (int i = 0; i < telemetryRows; i++)
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT INTO telemetry_samples (timestamp_utc, cpu_load) VALUES ($t, $c);";
            ins.Parameters.AddWithValue("$t", DateTime.UtcNow.AddMinutes(-i).ToString("O"));
            ins.Parameters.AddWithValue("$c", 15.5 + i);
            ins.ExecuteNonQuery();
        }
        for (int i = 0; i < alertRows; i++)
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT INTO alert_events (timestamp_utc, message) VALUES ($t, $m);";
            ins.Parameters.AddWithValue("$t", DateTime.UtcNow.AddMinutes(-i).ToString("O"));
            ins.Parameters.AddWithValue("$m", $"Alert #{i + 1}");
            ins.ExecuteNonQuery();
        }
        for (int i = 0; i < backupRows; i++)
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT INTO driver_backups (backup_id, inf_file_name) VALUES ($id, $inf);";
            ins.Parameters.AddWithValue("$id", $"bak-{i + 1}");
            ins.Parameters.AddWithValue("$inf", $"oem{20 + i}.inf");
            ins.ExecuteNonQuery();
        }
    }

    private static string CreateTempDir()
    {
        string d = Path.Combine(Path.GetTempPath(), $"cvx_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(d);
        return d;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CoreVeyX.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private sealed class InMemoryStartupStore : IStartupRegistryStore
    {
        private readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);
        public string? GetValue(string subKeyPath, string valueName) => _map.TryGetValue($"{subKeyPath}|{valueName}", out var v) ? v : null;
        public void SetValue(string subKeyPath, string valueName, string value) => _map[$"{subKeyPath}|{valueName}"] = value;
        public void DeleteValue(string subKeyPath, string valueName) => _map.Remove($"{subKeyPath}|{valueName}");
    }
}
