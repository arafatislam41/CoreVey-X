using Microsoft.Data.Sqlite;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CoreVeyX.App.Controls;
using CoreVeyX.Core.Localization;
using CoreVeyX.Infrastructure.System;
using CoreVeyX.App.Services;
using CoreVeyX.App.ViewModels;
using CoreVeyX.Core.Analytics;
using CoreVeyX.Core.Drivers;
using CoreVeyX.Core.Export;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Services;
using CoreVeyX.Core.Updates;
using CoreVeyX.Infrastructure.Drivers;
using CoreVeyX.Infrastructure.Hardware;
using CoreVeyX.Infrastructure.Persistence;
using Xunit;

namespace CoreVeyX.Tests;

[Collection("WPF language and theme")]
public sealed class P2RegressionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("CoreVeyX-P2-");
    private string Dir(string name) => _root.CreateSubdirectory(name).FullName;
    public void Dispose()
    {
        foreach (var file in _root.EnumerateFiles("*.db"))
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = file.FullName, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared
            }.ToString());
            SqliteConnection.ClearPool(connection);
        }
        _root.Delete(true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F18_RestartRechecksPiecesAndNeverRestoresApproval(bool verified)
    {
        var pkg = new DriverIndexEntry { Provider = "Example", Version = "4", InfRelativePath = "net.inf",
            DriverPackName = "DP_Net.7z", RequiresPeerToPeerTransfer = true, FullDriverPackBytes = 256 };
        var driver = new DriverEvaluationResult { Device = new() { DeviceInstanceId = "device" },
            Status = DriverStatus.UpdateAvailable, AvailablePackage = pkg };
        var key = DriverPackDeduplicator.BuildPackageIdentityKey("R1", pkg.DriverPackName, 256);
        var saved = new PersistedDriverQueueItem(key, pkg.DriverPackName, "LAN", "device", "net.inf", "4",
            256, 128, DriverQueueItemState.Downloading, "stale path", DateTime.UtcNow)
            { SourceIdentity = DriverDownloadQueuePersistence.SourceIdentity(pkg, "catalog") };
        string path = Path.Combine(_root.FullName, "queue.json");
        DriverDownloadQueuePersistence.SaveQueueAtomic(path, [saved]);
        var item = Assert.Single(DriverDownloadQueuePersistence.Recover(path, [driver], "R1", "catalog", _ => verified));
        Assert.Same(driver, item.Driver);
        Assert.Equal(DriverQueueItemState.Paused, item.Item.LastState);
        Assert.Equal(verified ? 256 : 0, item.Item.DownloadedBytes);
        Assert.False(Assert.Single(DriverDownloadQueuePersistence.Recover(path, [driver], "R1", "catalog",
            _ => throw new IOException())).Cached);
        Assert.Empty(DriverDownloadQueuePersistence.Recover(path, [driver], "R2", "catalog", _ => true));
        Assert.Empty(DriverDownloadQueuePersistence.Recover(path, [driver], "R1", "other", _ => true));
        Assert.Empty(DriverDownloadQueuePersistence.Recover(path, [driver, driver], "R1", "catalog", _ => true));
        Assert.Empty(DriverDownloadQueuePersistence.Recover(path, [driver with { AvailablePackage = pkg with { Version = "5" } }],
            "R1", "catalog", _ => true));
        string packPath = Path.Combine(_root.FullName, pkg.DriverPackName);
        File.WriteAllBytes(packPath, new byte[256]);
        File.WriteAllText(packPath + ".verified.json", "{}");
        var plan = DriverPackDeduplicator.BuildBatchPlan([driver], "R1", _root.FullName, 4096, new HashSet<string> { key });
        Assert.Equal(256, plan.TotalUniqueDownloadBytes);
    }

    private sealed class SimulatedInventory(InstalledDriverDevice device) : IDriverInventoryService
    {
        public Task<IReadOnlyList<InstalledDriverDevice>> EnumerateDevicesAsync(bool includeHiddenDevices = false,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<InstalledDriverDevice>>([device]);
    }

    private sealed class RejectNetwork : System.Net.Http.HttpMessageHandler
    {
        public int Calls;
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request,
            CancellationToken cancellationToken) => throw new InvalidOperationException($"Unexpected request {++Calls}");
    }

    [Fact]
    public async Task F18_ActivationAndRescanOfferOnlyPausedDownloadsWithoutNetworkOrInstall()
    {
        var cache = Dir("offline");
        var indexes = Directory.CreateDirectory(Path.Combine(cache, "indexes", "SDI"));
        var device = new InstalledDriverDevice { DeviceInstanceId = "nic-1", DeviceName = "Example LAN",
            DriverVersion = "1.0", DriverProvider = "Vendor", HasDriverInstalled = true, HardwareIds = [@"PCI\VEN_10EC&DEV_8168"] };
        var entry = new DriverIndexEntry { Provider = "Vendor", Version = "2.0", InfRelativePath = "net.inf",
            DriverPackName = "DP_Net.7z", PackageId = "lan", FullDriverPackBytes = 256,
            HardwareIds = device.HardwareIds, DownloadUrl = "https://example.invalid/DP_Net.7z" };
        await File.WriteAllTextAsync(Path.Combine(indexes.FullName, "test.json"), System.Text.Json.JsonSerializer.Serialize(new[] { entry }));
        var reject = new RejectNetwork();
        using var client = new System.Net.Http.HttpClient(reject);
        var provider = new SdiDriverIndexProvider(cache, httpClient: client, bundledIndexDirectory: Dir("bundled"));
        var metadata = await provider.GetMetadataAsync();
        Assert.True(metadata.IsAvailable);
        var history = new SqliteDriverHistoryService(Path.Combine(_root.FullName, "drivers.db"), () => null);
        var localizer = new LocalizationService();
        var vm = new DriverManagerViewModel(new SimulatedInventory(device), provider, new(), new DriverDownloadService(client), null!, null!, null!, history, localizer);
        var key = DriverPackDeduplicator.BuildPackageIdentityKey(metadata.IndexVersion, entry.DriverPackName, 256);
        var saved = new PersistedDriverQueueItem(key, entry.DriverPackName, "LAN", device.DeviceInstanceId, "net.inf", "2.0",
            256, 128, DriverQueueItemState.Downloading, null, DateTime.UtcNow)
            { SourceIdentity = DriverDownloadQueuePersistence.SourceIdentity(entry, null) };
        string path = Path.Combine(cache, "driver_queue_state.json");
        DriverDownloadQueuePersistence.SaveQueueAtomic(path, [saved]);
        await vm.OnActivatedAsync();
        var first = Assert.Single(vm.RecoveredSelection());
        Assert.False(first.IsSelectedForInstall);
        Assert.Null(Assert.Single(vm.DownloadQueue).StagedInfPath);
        Assert.Empty(vm.ReadyToInstallItems);
        await vm.ScanDriversAsync();
        Assert.NotSame(first, Assert.Single(vm.RecoveredSelection()));
        Assert.Equal(DriverQueueItemState.Paused, Assert.Single(vm.DownloadQueue).State);
        Assert.False(vm.IsTransferActive);
        vm.DiscardRecoveredQueueCommand.Execute(null);
        Assert.Empty(DriverDownloadQueuePersistence.LoadQueue(path));
        Assert.Equal(0, reject.Calls);
    }

    [Theory]
    [InlineData(0L, HealthState.Healthy)]
    [InlineData(1L, HealthState.Warning)]
    [InlineData(10L, HealthState.Warning)]
    [InlineData(11L, HealthState.Critical)]
    [InlineData(63L, HealthState.Critical)]
    [InlineData(0xFFFF_FFFFL, HealthState.Critical)]
    [InlineData(0x1_0000_0000L, HealthState.Critical)]
    [InlineData(0x1_0000_0001L, HealthState.Critical)]
    [InlineData(0x1_0000_000AL, HealthState.Critical)]
    [InlineData(98_784_641_034L, HealthState.Critical)]
    public void Ata187_RowAndDriveUseSameEvidenceWithoutDroppingHighBits(long raw, HealthState expected)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            device = new { protocol = "ATA", name = "fixture" },
            model_name = "Synthetic SATA HDD",
            rotation_rate = 5400,
            smart_status = new { passed = true },
            ata_smart_attributes = new
            {
                table = new[] { new { id = 187, name = "Reported_Uncorrect", value = 100,
                    worst = 100, thresh = 0, raw = new { value = raw, @string = raw.ToString() } } }
            }
        });
        var drive = CoreVeyX.Core.Parsers.SmartCtlJsonParser.ParseDriveInfo(json)!;
        var attribute = Assert.Single(drive.SmartAttributes, a => a.Id == 187);
        Assert.Equal(raw, attribute.RawValue);
        Assert.Equal(expected, attribute.Status);
        Assert.Equal(expected, drive.HealthState);
        Assert.Equal(raw, drive.MediaErrors);
        Assert.Equal(raw, DriveIdentityResolver.FromStorageDrive(drive).MediaErrors);
        var gate = DriveBenchmarkSafetyPolicy.EvaluateDrive(drive);
        Assert.Equal(raw == 0, gate.IsSafeToBenchmark);
        if (raw > 0)
        {
            Assert.Contains(drive.SmartWarnings, w => w.StartsWith(expected.ToString(), StringComparison.OrdinalIgnoreCase));
        }
        Assert.Equal(expected == HealthState.Critical, gate.IsHardBlockedCritical);
    }

    [Theory]
    [InlineData(0L, HealthState.Healthy)]
    [InlineData(1L, HealthState.Critical)]
    [InlineData(0x1_0000_0000L, HealthState.Critical)]
    public void NvmeMediaErrors_PreserveCriticalThresholdAndFullValue(long raw, HealthState expected)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            device = new { protocol = "NVMe", name = "fixture" },
            model_name = "Synthetic NVMe",
            smart_status = new { passed = true },
            nvme_smart_health_information_log = new { critical_warning = 0, media_errors = raw }
        });
        var drive = CoreVeyX.Core.Parsers.SmartCtlJsonParser.ParseDriveInfo(json)!;
        var attribute = Assert.Single(drive.SmartAttributes, a => a.Id == 0x0F);
        Assert.Equal(raw, attribute.RawValue);
        Assert.Equal(expected, attribute.Status);
        Assert.Equal(expected, drive.HealthState);
        Assert.Equal(raw, DriveIdentityResolver.FromStorageDrive(drive).MediaErrors);
        Assert.DoesNotContain("0xBB", drive.HealthSummary);
        Assert.DoesNotContain(drive.SmartWarnings, w => w.Contains("0xBB"));
        Assert.Equal(raw > 0, drive.SmartWarnings.Any(w => w.StartsWith("CRITICAL", StringComparison.Ordinal)));
        var gate = DriveBenchmarkSafetyPolicy.EvaluateDrive(drive);
        Assert.Equal(raw == 0, gate.IsSafeToBenchmark);
        Assert.Equal(raw > 0, gate.IsHardBlockedCritical);
    }

    [Fact]
    public void SmartThresholdFailure_ReplacesPassedSummaryAndStillBlocksBenchmark()
    {
        const string json = """
            {"device":{"protocol":"ATA"},"model_name":"Synthetic HDD","rotation_rate":7200,
             "smart_status":{"passed":true},"ata_smart_attributes":{"table":[
             {"id":5,"name":"Reallocated_Sector_Ct","value":8,"worst":8,"thresh":10,
              "when_failed":"NOW","raw":{"value":0,"string":"0"}}]}}
            """;
        var drive = CoreVeyX.Core.Parsers.SmartCtlJsonParser.ParseDriveInfo(json)!;
        Assert.True(drive.SmartOverallPassed);
        Assert.Equal(HealthState.Critical, drive.HealthState);
        Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(drive).IsHardBlockedCritical);
        Assert.DoesNotContain("SMART: Passed", drive.HealthSummary);
        Assert.Contains("0x05", drive.HealthSummary);
        Assert.Contains("threshold", drive.HealthSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0L, HealthState.Healthy)]
    [InlineData(5L, HealthState.Critical)]
    [InlineData(11L, HealthState.Critical)]
    public void ScsiErrors_UseTheirOwnSourceAndMatchRowSeverity(long raw, HealthState expected)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            device = new { protocol = "SCSI" }, scsi_model_name = "Synthetic SAS", rotation_rate = 7200,
            smart_status = new { passed = true },
            scsi_error_counter_log = new { read = new { total_uncorrected_errors = raw } }
        });
        var drive = CoreVeyX.Core.Parsers.SmartCtlJsonParser.ParseDriveInfo(json)!;
        Assert.Equal(raw, drive.MediaErrors);
        Assert.Equal(expected, Assert.Single(drive.SmartAttributes, a => a.Id == 0x80).Status);
        Assert.Equal(expected, drive.HealthState);
        Assert.DoesNotContain("0xBB", drive.HealthSummary);
        Assert.DoesNotContain(drive.SmartWarnings, w => w.Contains("0xBB"));
        if (raw > 0)
        {
            Assert.Contains("SCSI", drive.HealthSummary);
            Assert.Contains(drive.SmartWarnings, w => w.Contains("SCSI") && w.StartsWith("CRITICAL", StringComparison.Ordinal));
        }
        var gate = DriveBenchmarkSafetyPolicy.EvaluateDrive(drive);
        Assert.Equal(raw == 0, gate.IsSafeToBenchmark);
        Assert.Equal(raw > 0, gate.IsHardBlockedCritical);
    }

    private sealed class InterruptedIndex(bool cancel) : IDriverIndexProvider
    {
        public int Calls { get; private set; }
        public string ProviderName => "in-memory";
        public IProgress<DriverDownloadProgress>? Progress { get; private set; }
        public Task<DriverIndexMetadata> RefreshIndexAsync(bool allowPeerToPeerOptIn = false,
            IProgress<DriverDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            Progress = progress;
            return cancel
                ? Task.FromCanceled<DriverIndexMetadata>(new CancellationToken(canceled: true))
                : Task.FromException<DriverIndexMetadata>(new IOException("synthetic private detail"));
        }
        public Task<DriverIndexMetadata> GetMetadataAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DriverIndexEntry>> LoadEntriesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriverIndexMetadata> ImportLocalDriverPacksAsync(string path, CancellationToken ct = default) => RefreshIndexAsync(cancellationToken: ct);
    }

    [Theory]
    [InlineData("en", false)]
    [InlineData("en", true)]
    [InlineData("bn", false)]
    [InlineData("bn", true)]
    public void F49_RefreshInterruptionReportsOutcomeAndRejectsLateProgress(string locale, bool cancel) =>
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            var language = new LocalizationService();
            language.ApplyLanguage(locale);
            var provider = new InterruptedIndex(cancel);
            var vm = new DriverManagerViewModel(null!, provider, new(), null!, null!, null!, null!, null!, language);
            var previous = vm.IndexMetadata;
            var expected = cancel ? DriverQueueItemState.Cancelled : DriverQueueItemState.Failed;
            var key = cancel ? "Drivers.IndexCancelled" : "Drivers.IndexRefreshFailed";
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                var task = vm.RefreshIndexCommand.ExecuteAsync(null);
                Assert.True(task.IsCompletedSuccessfully, task.Exception?.Message);
                Assert.Equal(attempt, provider.Calls);
                provider.Progress!.Report(new("index", 1, 2, 1, null, "late progress"));
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                    () => { }, System.Windows.Threading.DispatcherPriority.Background);
                Assert.Equal(expected, vm.ActiveOperationState);
                Assert.Same(previous, vm.IndexMetadata);
                Assert.False(vm.IsTransferActive);
                Assert.False(vm.IsTransferIndeterminate);
                Assert.True(vm.CanStartBatchOperation);
                Assert.Null(vm.ActiveTrayDownloadSummary);
                Assert.Equal(language.Get(key), vm.StatusNotice);
                Assert.NotEqual(key, vm.StatusNotice);
                Assert.DoesNotContain("synthetic private", vm.StatusNotice);
                Assert.NotEqual("late progress", vm.DownloadStatusText);
            }
        });


    [Fact]
    public async Task F49_RefreshWithOfflineCacheFinishesAndKeepsInventoryAvailable()
    {
        var cache = Dir("offline-refresh");
        var folder = Directory.CreateDirectory(Path.Combine(cache, "indexes", "SDI"));
        var device = new InstalledDriverDevice { DeviceInstanceId = "fixture", DeviceName = "Synthetic LAN",
            DriverProvider = "Vendor", DriverVersion = "1.0", HasDriverInstalled = true, HardwareIds = [@"PCI\VEN_10EC&DEV_8168"] };
        var entry = new DriverIndexEntry { Provider = "Vendor", Version = "2.0", InfRelativePath = "net.inf",
            DriverPackName = "DP_Net.7z", PackageId = "lan", HardwareIds = device.HardwareIds };
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "test.json"), System.Text.Json.JsonSerializer.Serialize(new[] { entry }));
        var reject = new RejectNetwork();
        using var client = new System.Net.Http.HttpClient(reject);
        var provider = new SdiDriverIndexProvider(cache, httpClient: client, bundledIndexDirectory: Dir("offline-bundle"));
        var history = new SqliteDriverHistoryService(Path.Combine(_root.FullName, "refresh.db"), () => null);
        var language = new LocalizationService();
        var vm = new DriverManagerViewModel(new SimulatedInventory(device), provider, new(), new DriverDownloadService(client),
            null!, null!, null!, history, language) { AllowPeerToPeerOptIn = false };
        await vm.RefreshIndexCommand.ExecuteAsync(null);
        Assert.Equal(1, reject.Calls);
        Assert.True(vm.IndexMetadata.IsAvailable);
        Assert.True(vm.HealthSummary.HasCompletedScan);
        Assert.Equal(DriverQueueItemState.Completed, vm.ActiveOperationState);
        Assert.False(vm.IsTransferActive);
        Assert.True(vm.CanStartBatchOperation);
        Assert.Contains(language.Get("Drivers.IndexResult"), vm.StatusNotice);
        Assert.Empty(vm.ReadyToInstallItems);
    }


    [Fact]
    public void F49_SelectedDriverDetailsFollowLanguageWithoutReselecting() =>
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            using var client = new System.Net.Http.HttpClient(new RejectNetwork());
            var provider = new SdiDriverIndexProvider(Dir("cache"), httpClient: client, bundledIndexDirectory: Dir("bundle"));
            var language = new LocalizationService();
            language.ApplyLanguage("en");
            var selection = new DriverEvaluationResult
            {
                Device = new() { DeviceName = "Synthetic network adapter", IsSigned = false },
                AvailablePackage = new() { Version = "2.0", DriverPackName = "DP_Test.7z" }
            };
            var vm = new DriverManagerViewModel(null!, provider, new(), null!, null!, null!, null!, null!, language)
                { SelectedDriver = selection, IsTechnicalDetailsExpanded = true };
            var view = new CoreVeyX.App.Views.DriverManagerView { DataContext = vm };
            foreach (var code in new[] { "en", "bn", "en" })
            {
                language.ApplyLanguage(code);
                view.Measure(new Size(1600, 1800));
                view.Arrange(new Rect(0, 0, 1600, 1800));
                view.UpdateLayout();
                view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                var details = VisualChildren<TextBlock>(view).SelectMany(block => block.Inlines.OfType<Run>())
                    .Where(run => BindingOperations.IsDataBound(run, Run.TextProperty))
                    .ToDictionary(run => BindingOperations.GetBinding(run, Run.TextProperty)!.Path.Path, run => run.Text);
                Assert.Same(selection, vm.SelectedDriver);
                Assert.Equal(language.Get("Drivers.Unsigned"), details["SelectedDriver.InstalledSignatureDisplay"]);
                Assert.Equal(language.Get("Drivers.CatalogMissing"), details["SelectedDriver.IndexSignatureDisplay"]);
                Assert.Equal(language.Get("Drivers.VerifyPending"), details["SelectedDriver.PackageVerificationDisplay"]);
                Assert.Equal(language.Get("Drivers.Tier." + selection.MatchTier), details["SelectedDriver.MatchTierDisplay"]);
            }
            view.DataContext = null;
        });


    [Theory]
    [InlineData("en", false)]
    [InlineData("bn", false)]
    [InlineData("en", true)]
    [InlineData("bn", true)]
    public async Task F49_ImportErrorsLeaveIndexAvailableForRetry(string locale, bool cancel)
    {
        var language = new LocalizationService();
        language.ApplyLanguage(locale);
        var provider = new InterruptedIndex(cancel);
        var vm = new DriverManagerViewModel(null!, provider, new(), null!, null!, null!, null!, null!, language);
        var previous = vm.IndexMetadata;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            await vm.ImportLocalDriverPacksAsync("synthetic");
            Assert.Equal(attempt, provider.Calls);
            Assert.Same(previous, vm.IndexMetadata);
            Assert.True(vm.CanStartBatchOperation);
            Assert.Equal(cancel ? DriverQueueItemState.Cancelled : DriverQueueItemState.Failed, vm.ActiveOperationState);
            Assert.Equal(language.Get(cancel ? "Drivers.ImportCancelled" : "Drivers.ImportFailed"), vm.StatusNotice);
            Assert.DoesNotContain("synthetic private", vm.StatusNotice);
        }
    }

    [Fact]
    public void F49_ParentDriverExplanationSwitchesWithSelectedItem() =>
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            var language = new LocalizationService();
            language.ApplyLanguage("en");
            using var client = new System.Net.Http.HttpClient(new RejectNetwork());
            var provider = new SdiDriverIndexProvider(Dir("cache"), httpClient: client, bundledIndexDirectory: Dir("bundle"));
            var selection = Assert.Single(new DriverMatchingService().EvaluateInventory(
                [new InstalledDriverDevice { DeviceInstanceId = "child", DeviceName = "Example", HasDriverInstalled = false,
                    IsPresent = true, IsStatusOk = true, ProblemCode = 0 }], []).Results);
            var vm = new DriverManagerViewModel(null!, provider, new(), null!, null!, null!, null!, null!, language)
                { SelectedDriver = selection, IsTechnicalDetailsExpanded = true };
            var view = new CoreVeyX.App.Views.DriverManagerView { DataContext = vm };
            foreach (var code in new[] { "en", "bn", "en" })
            {
                language.ApplyLanguage(code);
                view.Measure(new Size(1600, 1800));
                view.Arrange(new Rect(0, 0, 1600, 1800));
                view.UpdateLayout();
                view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                var expected = language.Get("Drivers.Reason.Parent");
                Assert.Contains(code == "bn" ? "মূল ডিভাইসের" : "Windows parent", expected);
                Assert.Contains(VisualChildren<TextBlock>(view), b => b.Text == expected);
                Assert.Same(selection, vm.SelectedDriver);
                Assert.Contains("Windows parent", selection.RecommendationReason);
            }
            view.DataContext = null;
        });

    [Theory]
    [InlineData(CrystalDiskHealthStatus.Good, HealthState.Healthy)]
    [InlineData(CrystalDiskHealthStatus.Caution, HealthState.Warning)]
    [InlineData(CrystalDiskHealthStatus.Bad, HealthState.Critical)]
    [InlineData(CrystalDiskHealthStatus.Unknown, HealthState.Unknown)]
    public void CrystalBadgeUsesItsOwnScaleAndKeepsOverallBlock(CrystalDiskHealthStatus status, HealthState expected)
    {
        var drive = new StorageDriveInfo { CrystalHealthStatus = status, HealthState = HealthState.Critical };
        var row = DriveDisplayRow.FromDrive(drive, TemperatureUnit.Celsius);
        Assert.Equal(expected, row.CrystalBadgeState);
        Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(row.Raw).IsHardBlockedCritical);
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(63L)]
    [InlineData(4294967296L)]
    [InlineData(98784641034L)]
    public void Ata187_CounterLabelStaysDistinctFromNvme(long raw)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            device = new { protocol = "ATA" }, model_name = "Synthetic HDD", rotation_rate = 7200,
            ata_smart_attributes = new { table = new[] { new { id = 187, raw = new { value = raw } } } }
        });
        var drive = CoreVeyX.Core.Parsers.SmartCtlJsonParser.ParseDriveInfo(json)!;
        Assert.Contains("0xBB", drive.HealthSummary);
        Assert.Contains(drive.SmartWarnings, text => text.Contains("0xBB"));
        Assert.DoesNotContain("media integrity", drive.HealthSummary);
        if (raw > uint.MaxValue) Assert.Contains("vendor encoding unverified", drive.HealthSummary);
        Assert.False(DriveBenchmarkSafetyPolicy.EvaluateDrive(drive).IsSafeToBenchmark);
    }


    private sealed class BadgeFixture(DriveDisplayRow row)
    {
        public DriveDisplayRow[] Drives { get; } = [row];
        public DriveDisplayRow SelectedDrive { get; set; } = row;
    }

    [Fact]
    public void CrystalBadgeAndOverallWarningRenderIndependentlyOnBothStoragePages() =>
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            new LocalizationService().ApplyLanguage("en");
            var drive = new StorageDriveInfo { Model = "Synthetic", CrystalHealthStatus = CrystalDiskHealthStatus.Good,
                CrystalHealthLabel = "Good", HealthState = HealthState.Critical, HealthSummary = "Critical fixture" };
            foreach (var view in new UserControl[] { new CoreVeyX.App.Views.HddSmartView(), new CoreVeyX.App.Views.SsdNvmeView() })
            {
                view.DataContext = new BadgeFixture(DriveDisplayRow.FromDrive(drive, TemperatureUnit.Celsius));
                view.Measure(new Size(1600, 1800));
                view.Arrange(new Rect(0, 0, 1600, 1800));
                view.UpdateLayout();
                view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                var labels = VisualChildren<TextBlock>(view).ToList();
                var badge = Assert.Single(labels, b => b.Text == "CDI Good");
                var summary = Assert.Single(labels, b => b.Text == "Critical fixture");
                Assert.Equal("SelectedDrive.CrystalBadgeState", BindingOperations.GetBinding(badge, TextBlock.ForegroundProperty)!.Path.Path);
                Assert.Equal("SelectedDrive.Raw.HealthState", BindingOperations.GetBinding(summary, TextBlock.ForegroundProperty)!.Path.Path);
                Assert.NotEqual(((SolidColorBrush)badge.Foreground).Color, ((SolidColorBrush)summary.Foreground).Color);
                view.DataContext = null;
            }
        });


    [Fact]
    public void F22_DdrRateAndMeasuredClockHaveDifferentUnits()
    {
        var dimm = new MemoryModuleInfo("DIMM", "Vendor", "Part", 1024, 3600, 3200, "DDR4", "DIMM");
        var ram = new RamMetrics { Modules = [dimm] };
        Assert.Equal("3200 MT/s (configured)", dimm.FirmwareRateDisplay());
        Assert.Equal("N/A", ClockText.Memory(ram));
        Assert.Equal("1600 MHz", ClockText.Memory(ram with { MemoryClockMhz = 1600 }));
        Assert.Equal("N/A", (dimm with { MemoryType = "Unknown" }).FirmwareRateDisplay());
    }

    [Fact]
    public void F23_MaximumNeverPopulatesNominalCpuClock()
    {
        var cpu = new CpuMetrics { MaxClockMhz = 5100 };
        Assert.StartsWith("Base N/A", ClockText.Cpu(cpu));
        Assert.Equal("Base 3400 MHz · Firmware maximum (WMI) 5100 MHz", ClockText.Cpu(cpu with { BaseClockMhz = 3400 }));
    }

    [Theory]
    [InlineData(10, 0.02, 1.2)]
    [InlineData(20, 0.03, 2.4)]
    public void F25_WallOnlyCoveredIntervalsAndCurrentTariff(double tariff, double cost, double hourly)
    {
        var meter = new PowerEnergyIntegrator();
        EnergyIntegrationSnapshot Sample(int second, double? wall, double rate = 10) =>
            meter.RecordSample(DateTime.UnixEpoch.AddSeconds(second), 40, 80, wall, null, null, rate);
        Sample(0, 120);
        Assert.Equal(1, Sample(30, 120).SessionWallWh);
        Assert.Null(Sample(60, null).EstimatedHourlyCost);
        Assert.True(Sample(90, null).WallSession);
        Assert.Equal(1, Sample(120, 120, tariff).SessionWallWh);
        var final = Sample(150, 120, tariff);
        Assert.Equal(TimeSpan.FromSeconds(60), final.ActiveDuration);
        Assert.Equal(2, final.ActiveSessionWh);
        Assert.Equal(cost, final.EstimatedSessionCost);
        Assert.Equal(hourly, final.EstimatedHourlyCost);
    }

    [Fact]
    public void F35_EmptyDeniedMalformedAndPositiveEventCoverageRemainDistinct()
    {
        static string Event(string provider, int id) =>
            $"<Event><System><Provider Name='{provider}'/><EventID>{id}</EventID><TimeCreated SystemTime='{DateTime.UtcNow:O}'/></System></Event>";
        var recorder = new BlackBoxRecorderService();
        var empty = WindowsCrashEventCorrelator.ScanChannels(recorder, _ => []);
        Assert.True(empty.Complete);
        Assert.Empty(empty.Incidents);
        var denied = WindowsCrashEventCorrelator.ScanChannels(recorder, channel => channel == "System"
            ? throw new UnauthorizedAccessException() : [Event("Application Error", 1000)]);
        Assert.False(denied.Complete);
        Assert.Contains("access denied", denied.Coverage);
        Assert.Equal(1000, Assert.Single(denied.Incidents).EventId);
        var mixed = WindowsCrashEventCorrelator.ScanChannels(recorder, channel => channel == "System"
            ? [Event("Display", 4101), Event("Microsoft-Windows-WHEA-Logger", 17)] : ["<invalid>"]);
        Assert.False(mixed.Complete);
        Assert.Equal(new[] { 17, 4101 }, mixed.Incidents.Select(i => i.EventId).Order());
    }

    private static StorageHealthSnapshotRecord Snapshot(string uid, int days = 0) =>
        new() { DriveUid = uid, DisplayModel = uid, TemperatureC = 35, CapturedUtc = DateTime.UtcNow.AddDays(-days) };

    [Fact]
    public async Task F36_FailedInsertRetriesWithoutAdvancingBaseline()
    {
        int attempts = 0;
        var writer = new StorageHistoryWriter((_, _) => ++attempts == 1 ? throw new IOException() : Task.CompletedTask,
            (_, _) => Task.CompletedTask);
        var row = Snapshot("d");
        var settings = new AppSettings { EnableHistoryLogging = true };
        await writer.RecordAsync([row], settings, row.CapturedUtc, default);
        Assert.Empty(writer.Saved);
        Assert.Contains("Retry pending", writer.Status);
        await writer.RecordAsync([row], settings, row.CapturedUtc.AddSeconds(1), default);
        Assert.Equal(1, attempts);
        await writer.RecordAsync([row], settings, row.CapturedUtc.AddSeconds(2), default);
        await writer.RecordAsync([row], settings, row.CapturedUtc.AddSeconds(3), default);
        Assert.Equal(2, attempts);
        Assert.Same(row, writer.Saved["d"]);
        Assert.DoesNotContain("failed", writer.Status);
    }

    [Fact]
    public async Task F37_ScheduledRetentionKeepsRecentRowsAndRespectsDisabledLogging()
    {
        using var db = new SqliteHistoryRepository(Path.Combine(_root.FullName, "history.db"));
        await db.InitializeAsync();
        await db.InsertStorageHealthSnapshotAsync(Snapshot("d", 40));
        await db.InsertStorageHealthSnapshotAsync(Snapshot("d", 1));
        var now = DateTime.UtcNow;
        var writer = new StorageHistoryWriter(db.InsertStorageHealthSnapshotAsync, db.PruneStorageHealthHistoryAsync);
        var settings = new AppSettings { HistoryRetentionDays = 30, EnableHistoryLogging = false };
        await writer.RecordAsync([], settings, now, default);
        Assert.Equal(2, (await db.GetStorageHealthHistoryAsync("d", now.AddDays(-60), now)).Count);
        settings.EnableHistoryLogging = true;
        await writer.RecordAsync([], settings, now, default);
        var row = Assert.Single(await db.GetStorageHealthHistoryAsync("d", now.AddDays(-60), now));
        Assert.True(row.CapturedUtc > now.AddDays(-2));
    }

    public class History : DispatchProxy
    {
        public readonly TaskCompletionSource<IReadOnlyList<StorageHealthSnapshotRecord>> Slow =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IHistoryRepository.GetStorageHealthHistoryAsync)
                ? (string)args![0]! == "A" ? Slow.Task : Task.FromResult<IReadOnlyList<StorageHealthSnapshotRecord>>([Snapshot("B")])
                : throw new NotSupportedException();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F38_SlowHistoryCannotOverwriteNewSelection(bool failure)
    {
        static TrackedStorageDriveSummary Drive(string uid) => new(uid, uid, "SATA", StorageMediaKind.Hdd,
            DateTime.UtcNow, DateTime.UtcNow, 1, HealthState.Healthy);
        var fake = DispatchProxy.Create<IHistoryRepository, History>();
        var vm = new StorageHealthHistoryViewModel(fake, null!, new LocalizationService()) { SelectedDrive = Drive("A") };
        var first = vm.LatestSelectionLoad;
        vm.SelectedDrive = Drive("B");
        await vm.LatestSelectionLoad;
        var pending = ((History)fake).Slow;
        if (failure) pending.SetException(new IOException()); else pending.SetResult([Snapshot("A")]);
        await first;
        Assert.StartsWith("B ", vm.SummaryText);
        Assert.Equal("B", Assert.Single(vm.Snapshots).DriveUid);
        vm.SelectedDrive = null;
        Assert.Empty(vm.TemperatureHistorySeries);
    }

    [Fact]
    public void F41_DetailedModeRequiresAllInteractiveEvidence()
    {
        var session = new InspectionSession(new(), new(), [], [], InspectionMode.QuickReadOnly, new(), DateTime.UtcNow);
        var quick = session.Review(new(), new());
        var detailed = session.Review(new(), new(), InspectionMode.DetailedReadOnlyAndInteractive);
        Assert.Equal(quick.InspectionId, detailed.InspectionId);
        Assert.DoesNotContain(quick.Components, c => c.ComponentName == "Interactive evidence");
        Assert.Equal(InspectionComponentStatus.Incomplete,
            Assert.Single(detailed.Components, c => c.ComponentName == "Interactive evidence").Status);
        const InspectionComponentStatus pass = InspectionComponentStatus.Pass;
        var done = session.Review(new() { DisplayPixels = pass, Keyboard = pass, Mouse = pass, AudioOutput = pass,
            Microphone = pass, Webcam = pass, UsbPorts = pass }, new(), InspectionMode.DetailedReadOnlyAndInteractive);
        Assert.Equal(pass, Assert.Single(done.Components, c => c.ComponentName == "Interactive evidence").Status);
    }

    [Fact]
    public void F45_RedactionCoversEveryFreeTextFieldByDefault()
    {
        const string secret = @"C:\Users\ExamplePrivate\crash.dmp";
        var incident = new CrashIncidentRecord { Id = secret, EventId = 1000, Summary = secret, ProviderName = secret,
            ChannelName = secret, ConfirmedEvidence = secret, RecommendedSteps = secret, PossibleContributingFactors = secret,
            BugCheckCode = secret, IncidentKind = secret, MinidumpMetadata = secret, PreIncidentFrames = [new() { ActiveWorkload = secret }] };
        var safe = IncidentExport.Serialize(incident);
        Assert.Contains("1000", safe);
        Assert.DoesNotContain("ExamplePrivate", safe);
        Assert.DoesNotContain("crash.dmp", safe);
        Assert.Contains("ExamplePrivate", IncidentExport.Serialize(incident, false));
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [Fact]
    public void F46_MetricModesProduceDistinctOwnedIcons()
    {
        var sample = new HardwareSnapshot { Cpu = new() { PackageTemperatureC = 81, TotalLoadPercent = 100 } };
        var temp = SystemTrayTooltipFormatter.ResolveTrayIconBadge(sample, TrayIconDisplayMode.CpuTemperature);
        var load = SystemTrayTooltipFormatter.ResolveTrayIconBadge(sample, TrayIconDisplayMode.CpuUtilization);
        Assert.Null(SystemTrayTooltipFormatter.ResolveTrayIconBadge(sample, TrayIconDisplayMode.AppLogo).Text);
        Assert.Equal("81", temp.Text);
        Assert.True(temp.IsWarning);
        Assert.Equal("100", load.Text);
        Assert.True(load.IsCritical);
        foreach (int size in new[] { 16, 20, 24, 28, 32 })
        {
            Assert.NotEqual(TrayMetricIcon.Pixels(temp.Text!, 1, size), TrayMetricIcon.Pixels(load.Text!, 2, size));
            var first = TrayMetricIcon.Create(temp.Text!, 1, size);
            var second = TrayMetricIcon.Create(load.Text!, 2, size);
            try
            {
                Assert.NotEqual(IntPtr.Zero, first);
                Assert.NotEqual(IntPtr.Zero, second);
                Assert.NotEqual(first, second);
            }
            finally
            {
                bool a = DestroyIcon(first), b = DestroyIcon(second);
                Assert.True(a && b);
            }
        }
    }

    [Fact]
    public void F46_ExplorerRestartReusesCurrentMetricAndFailedReplaceKeepsOldIcon()
    {
        var released = new List<IntPtr>();
        var adds = new List<IntPtr>();
        bool rejectModify = false;
        var tray = new NativeSystemTrayService(new LocalizationService(), (op, icon) =>
        {
            if (op == 0) adds.Add(icon);
            return op != 1 || !rejectModify;
        }, icon => { released.Add(icon); return DestroyIcon(icon); });
        var sample = new HardwareSnapshot { Cpu = new() { PackageTemperatureC = 64, TotalLoadPercent = 32 } };
        using (tray)
        {
            tray.UpdateMetric(sample, TrayIconDisplayMode.CpuTemperature, TemperatureUnit.Celsius);
            Assert.True(tray.HandleExplorerRestart());
            Assert.NotEqual(IntPtr.Zero, adds[0]);
            rejectModify = true;
            tray.UpdateMetric(sample, TrayIconDisplayMode.CpuUtilization, TemperatureUnit.Celsius);
            Assert.True(tray.HandleExplorerRestart());
            Assert.Equal(adds[0], adds[1]);
            Assert.NotEqual(adds[0], Assert.Single(released));
            rejectModify = false;
            tray.UpdateMetric(sample, TrayIconDisplayMode.CpuUtilization, TemperatureUnit.Celsius);
            Assert.True(tray.HandleExplorerRestart());
            Assert.NotEqual(adds[0], adds[2]);
            Assert.Equal(adds[0], released[1]);
        }
        tray.Dispose();
        Assert.Equal(3, released.Count);
        Assert.Equal(adds[2], released[2]);
    }

    [Theory]
    [InlineData(1024, 768)]
    [InlineData(1280, 720)]
    [InlineData(1366, 768)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    [InlineData(3840, 2160)]
    public void F47_FitsWorkAreaAfterTaskbarAndScaling(int width, int height)
    {
        foreach (var scale in new[] { 1, 1.25, 1.5, 1.75, 2 })
        {
            var monitor = new MonitorWorkArea(0, 0, width / scale, (height - 48) / scale, true);
            foreach (double left in new[] { 0, -8000, double.NaN })
            {
                var actual = WindowBoundsValidator.ResolvePlacement(new() { NormalLeft = left, NormalTop = 20 }, [monitor], 320, 240);
                Assert.InRange(actual.Width, 320, monitor.Width);
                Assert.InRange(actual.Height, 240, monitor.Height);
                Assert.InRange(actual.Left, 0, monitor.Right - actual.Width);
                Assert.InRange(actual.Top, 0, monitor.Bottom - actual.Height);
            }
        }
    }

    private static void OnSta(Action check)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { check(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        failure?.Throw();
    }

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public void F48_DangerButtonTextContrastOnRenderedSurfaces(string theme) => OnSta(() =>
    {
        static ResourceDictionary Resources(string file) => (ResourceDictionary)Application.LoadComponent(
            new Uri($"/CoreVeyX;component/Themes/{file}.xaml", UriKind.Relative));
        static double Luminance(Color color)
        {
            static double Linear(double channel) => channel <= .04045 ? channel / 12.92 : Math.Pow((channel + .055) / 1.055, 2.4);
            return .2126 * Linear(color.R / 255d) + .7152 * Linear(color.G / 255d) + .0722 * Linear(color.B / 255d);
        }
        var tokens = Resources("ThemeTokens." + theme);
        var styles = Resources("Controls");
        foreach (string key in new[] { "AppBackgroundColor", "CardBackgroundColor", "CardElevatedColor", "CardHoverColor", "SidebarBackgroundColor" })
        {
            var button = new Button { Content = "Delete", Style = (Style)styles["DangerButton"] };
            var panel = new Border { Background = new SolidColorBrush((Color)tokens[key]), Child = button };
            panel.Resources.MergedDictionaries.Add(tokens);
            panel.Measure(new Size(150, 40));
            panel.Arrange(new Rect(0, 0, 150, 40));
            panel.UpdateLayout();
            var bitmap = new RenderTargetBitmap(150, 40, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(panel);
            var pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(10, 20, 1, 1), pixel, 4, 0);
            Assert.Equal(255, pixel[3]);
            var background = Luminance(Color.FromRgb(pixel[2], pixel[1], pixel[0]));
            var foreground = Luminance(((SolidColorBrush)button.Foreground).Color);
            double ratio = (Math.Max(background, foreground) + .05) / (Math.Min(background, foreground) + .05);
            Assert.True(ratio >= 4.5, $"{theme} {key} contrast {ratio}");
        }
    });

    [Fact]
    public void F49_DriverManagerRendersReadOnlyCacheAndDetailsAfterRefresh() =>
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            var network = new RejectNetwork();
            using var client = new System.Net.Http.HttpClient(network);
            var provider = new SdiDriverIndexProvider(Dir("cache"), httpClient: client, bundledIndexDirectory: Dir("bundle"));
            var language = new LocalizationService();
            var vm = new DriverManagerViewModel(null!, provider, new(), null!, null!, null!, null!, null!, language)
            {
                IsTechnicalDetailsExpanded = true,
                IsTransferActive = true,
                IsTransferDetailsExpanded = true,
                SelectedDriver = new DriverEvaluationResult
                {
                    Device = new() { DeviceName = "Example", Manufacturer = "Example", DriverVersion = "1.0" },
                    AvailablePackage = new() { Version = "2.0", DriverPackName = "DP_Test.7z", FullDriverPackBytes = 2048 }
                }
            };
            var view = new CoreVeyX.App.Views.DriverManagerView { DataContext = vm };
            void Layout()
            {
                view.Measure(new Size(1600, 1800));
                view.Arrange(new Rect(0, 0, 1600, 1800));
                view.UpdateLayout();
                view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            }
            Layout();
            var cache = Assert.IsType<Expander>(view.FindName("CacheDetails"));
            Assert.False(cache.IsExpanded);
            cache.IsExpanded = true;
            Layout();
            var report = new DriverCacheAuditReport(1, 1024, 2, 2048, 3, 3072, 4, 4096, 7168, [], []);
            vm.CacheAudit = report;
            Layout();
            var runs = VisualChildren<TextBlock>(view).SelectMany(block => block.Inlines.OfType<Run>())
                .Select(run => (Run: run, Binding: BindingOperations.GetBinding(run, Run.TextProperty)))
                .Where(item => item.Binding is not null).ToList();
            var values = runs.ToDictionary(item => item.Binding!.Path.Path, item => item.Run.Text);
            Assert.Equal(report.VerifiedDisplay, values["CacheAudit.VerifiedDisplay"]);
            Assert.Equal(report.IncompleteDisplay, values["CacheAudit.IncompleteDisplay"]);
            Assert.Equal(report.DuplicateDisplay, values["CacheAudit.DuplicateDisplay"]);
            Assert.Equal(report.TemporaryDisplay, values["CacheAudit.TemporaryDisplay"]);
            Assert.Equal(report.ReclaimableDisplay, values["CacheAudit.ReclaimableDisplay"]);
            Assert.Contains("DP_Test.7z", values["SelectedDownloadSizeText"]);
            Assert.Equal(vm.DefaultCacheDirectory, values["DefaultCacheDirectory"]);
            Assert.All(runs, item => Assert.Equal(BindingMode.OneWay, item.Binding!.Mode));
            Assert.Equal(0, network.Calls);
            view.DataContext = null;
        });

    [Fact]
    public void F49_CategorySelectorShowsOnlyTheLocalizedLabelAndKeepsItsKey() =>
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            var language = new LocalizationService();
            using var client = new System.Net.Http.HttpClient(new RejectNetwork());
            var provider = new SdiDriverIndexProvider(Dir("cache"), httpClient: client, bundledIndexDirectory: Dir("bundle"));
            var vm = new DriverManagerViewModel(null!, provider, new(), null!, null!, null!, null!, null!, language);
            var view = new CoreVeyX.App.Views.DriverManagerView { DataContext = vm };
            view.Measure(new Size(1600, 1500));
            view.Arrange(new Rect(0, 0, 1600, 1500));
            var selector = Assert.Single(VisualChildren<ComboBox>(view));
            selector.Style = (Style)Application.Current.FindResource(typeof(ComboBox));
            void Check(string expected)
            {
                view.Measure(new Size(1600, 1500));
                view.Arrange(new Rect(0, 0, 1600, 1500));
                view.UpdateLayout();
                view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                var display = (ContentPresenter)selector.Template.FindName("ContentSite", selector);
                Assert.Equal(expected, Assert.Single(VisualChildren<TextBlock>(display)).Text);
            }
            Check("All Categories");
            selector.SetCurrentValue(ComboBox.SelectedValueProperty, "Network");
            Check("Network");
            Assert.Equal("Network", vm.SelectedCategoryFilter);
            language.ApplyLanguage("bn");
            try
            {
                Check(language.Get("Drivers.Category.Network"));
                Assert.Equal("Network", selector.SelectedValue);
                Assert.Equal("Network", vm.SelectedCategoryFilter);
            }
            finally { language.ApplyLanguage("en"); view.DataContext = null; }
        });

    private static IEnumerable<T> VisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T item) yield return item;
            foreach (var descendant in VisualChildren<T>(child)) yield return descendant;
        }
    }

    [Fact]
    public void F49_BilingualDriverPromptSnapshots()
    {
        using var resource = typeof(P2RegressionTests).Assembly.GetManifestResourceStream("DriverPrompts.json")!;
        var snapshots = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string[]>>(resource)!;
        foreach (var (key, expected) in snapshots)
        {
            Assert.Equal(expected[0], LocalizationCatalog.Get(key, "en"));
            Assert.Equal(expected[1], LocalizationCatalog.Get(key, "bn"));
        }
        foreach (var key in LocalizationCatalog.GetStrings("en").Keys.Where(key =>
                     key.StartsWith("Drivers.Consent.") || key.StartsWith("Drivers.Error.") || key.StartsWith("Drivers.Plan.")))
            Assert.True(snapshots.ContainsKey(key), key);
    }

    [Fact]
    public void F49_DecisionsErrorsAndRuntimeStatesHaveBengaliTextAndMatchingPlaceholders()
    {
        var en = LocalizationCatalog.GetStrings("en");
        var bn = LocalizationCatalog.GetStrings("bn");
        foreach (var key in en.Keys.Where(k => k.StartsWith("Drivers.") || k.StartsWith("Shell.")))
        {
            Assert.True(bn.ContainsKey(key), key);
            if (key.StartsWith("Drivers.Consent.") || key.StartsWith("Drivers.Error.") || key.StartsWith("Drivers.Plan."))
                Assert.Matches(@"[\u0980-\u09ff]", bn[key]);
            var args = Enumerable.Range(0, 8).Select(i => (object)$"DEVICE-{i}").ToArray();
            var first = string.Format(en[key], args);
            var second = string.Format(bn[key], args);
            foreach (string id in args) Assert.Equal(first.Contains(id), second.Contains(id));
        }
        foreach (DriverStatus status in Enum.GetValues<DriverStatus>())
        {
            var driver = new DriverEvaluationResult { Status = status, DisplayLanguage = "bn" };
            Assert.Matches(@"[\u0980-\u09ff]", driver.StatusDisplay);
            Assert.Matches(@"[\u0980-\u09ff]", driver.ActionDisplay);
        }
        var row = new DriverDownloadQueueRow(new() { DisplayLanguage = "bn" }, "key", "pack", 10, false);
        foreach (DriverQueueItemState state in Enum.GetValues<DriverQueueItemState>())
        {
            row.State = state;
            Assert.Matches(@"[\u0980-\u09ff]", row.StateDisplay);
        }
        foreach (DriverInstallOutcomeState outcome in Enum.GetValues<DriverInstallOutcomeState>())
            Assert.Matches(@"[\u0980-\u09ff]", new DriverInstallHistoryRecord { Outcome = outcome, DisplayLanguage = "bn" }.OutcomeDisplay);
        Assert.Contains("ইনস্টল হবে না", bn["Drivers.Consent.Download"]);
        Assert.Contains("No drivers will be installed", en["Drivers.Consent.Download"]);
    }

    [Fact]
    public void F50_PeakThroughputKeepsItsOwnLatencyAndPercentiles()
    {
        var peak = new BenchmarkPhaseResult("read", "Sequential", 1024, 8, 1, 900, 800, 7, 6, 12, "DiskSpd");
        var other = peak with { ThroughputMbPerSec = 100, Iops = 90, AverageLatencyMs = 1, P50LatencyMs = .8, P99LatencyMs = 2 };
        var result = CrystalDiskMarkMethodology.AggregatePasses([other, peak])!;
        Assert.Equal(peak.ThroughputMbPerSec, result.ThroughputMbPerSec);
        Assert.Equal(peak.Iops, result.Iops);
        Assert.Equal(peak.AverageLatencyMs, result.AverageLatencyMs);
        Assert.Equal(peak.P50LatencyMs, result.P50LatencyMs);
        Assert.Equal(peak.P99LatencyMs, result.P99LatencyMs);
        Assert.Equal(1, result.MinimumAverageLatencyMs);
        Assert.Equal(4, result.MedianAverageLatencyMs);
        Assert.Equal(500, result.MedianThroughput);
        Assert.Equal(new[] { other, peak }, result.MeasuredPasses);
        Assert.Contains("#2", result.PassDetails());
    }

    [Fact]
    public void F51_MinimizedPollingReducesWorkAndBoundsAlarmDelay()
    {
        static int Poll(bool minimized, bool alerts, bool active = false) =>
            TrayClosePolicyEvaluator.ResolveEffectivePollingIntervalMs(1000, 60000, false, active, minimized, alerts);
        Assert.Equal(60, 60000 / Poll(false, false));
        Assert.Equal(1, 60000 / Poll(true, false));
        var times = Enumerable.Range(0, 13).Select(i => i * Poll(true, true)).ToArray();
        int firstAlarm = times.First(ms => (ms >= 5001 ? 99 : 40) > 90);
        Assert.InRange(firstAlarm - 5001, 0, 5000);
        Assert.Equal(1000, Poll(true, true, true));
        Assert.Equal(2000, TrayClosePolicyEvaluator.ResolveEffectivePollingIntervalMs(10000, 60000, true, true));
    }

    [Theory]
    [InlineData("{\"StartWithWindows\":true}", true)]
    [InlineData("{\"StartWithWindows\":false}", true)]
    [InlineData("{\"HistoryRetentionDays\":7}", false)]
    [InlineData("{\"StartWithWindows\":true,\"StartWithWindows\":false}", false)]
    [InlineData("{broken", false)]
    public async Task F53_OnlyAnExplicitReadableStartupPreferenceAllowsMigration(string json, bool explicitChoice)
    {
        string file = Path.Combine(_root.FullName, "settings.json");
        await File.WriteAllTextAsync(file, json);
        await File.WriteAllTextAsync(file + ".bak", "{\"StartWithWindows\":true}");
        var service = new JsonSettingsService(file);
        await service.LoadAsync();
        Assert.Equal(explicitChoice, service.HasPersistedStartupPreference);
        Assert.Equal(json, await File.ReadAllTextAsync(file));
    }

    private sealed class RunValues : IStartupRegistryStore
    {
        public readonly Dictionary<string, string> Values = [];
        public string? GetValue(string path, string name) => Values.GetValueOrDefault(name);
        public void SetValue(string path, string name, string value) => Values[name] = value;
        public void DeleteValue(string path, string name) => Values.Remove(name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void F53_RemoveOnlyRecognizedLegacyStartupEvenWhenExeIsGone(bool enabled)
    {
        var store = new RunValues();
        var service = new WindowsStartupRegistrationService(store: store);
        string legacy = LegacyProfile.Id, current = "CoreVeyX";
        var exe = Path.Combine(_root.FullName, "CoreVeyX.exe");
        store.Values[legacy] = WindowsStartupRegistrationService.BuildStartupCommand(Path.Combine(_root.FullName, LegacyProfile.Launcher), false);
        store.Values[current] = "unrelated";
        Assert.False(service.ReconcileLegacyStartup(enabled, true, exe, false));
        Assert.Equal("unrelated", store.Values[current]);
        store.Values[current] = WindowsStartupRegistrationService.BuildStartupCommand(exe, false);
        Assert.False(service.ReconcileLegacyStartup(enabled, true, exe, true));
        Assert.True(service.ReconcileLegacyStartup(enabled, true, exe, false));
        Assert.False(store.Values.ContainsKey(legacy));
        Assert.Equal(enabled, store.Values.ContainsKey(current));
        if (enabled) Assert.Equal($"\"{exe}\" --minimized-to-tray", store.Values[current]);
        Assert.False(service.ReconcileLegacyStartup(enabled, true, exe, false));
        store.Values[legacy] = "unrelated";
        Assert.False(service.ReconcileLegacyStartup(enabled, true, exe, false));
        Assert.Equal("unrelated", store.Values[legacy]);
    }

    [Fact]
    public void F55_ChartTotalsRemainMonotonicAcrossPageChanges() => OnSta(() =>
    {
        var start = LiveChartControl.TotalRenderedFrames;
        var dashboard = new LiveChartControl();
        dashboard.RecordFrame();
        dashboard.RecordFrame();
        long noChartPage = LiveChartControl.TotalRenderedFrames;
        var next = new LiveChartControl();
        Assert.NotEqual(dashboard.ChartId, next.ChartId);
        Assert.True(noChartPage >= start + 2);
        Assert.True(LiveChartControl.TotalRenderedFrames >= noChartPage);
        next.RecordFrame();
        Assert.True(LiveChartControl.TotalRenderedFrames > noChartPage);
    });
}
