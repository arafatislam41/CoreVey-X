using Microsoft.Data.Sqlite;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
using CoreVeyX.Infrastructure.Updates;
using CoreVeyX.Updater;
using Xunit;

namespace CoreVeyX.Tests;

public sealed class P1RegressionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("CoreVeyX-P1-");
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

    private static readonly InstalledDriverDevice Nic = new()
    {
        DeviceInstanceId = "NIC-1", DeviceName = "LAN", DriverProvider = "Example", DriverVersion = "2.0",
        HardwareIds = [@"PCI\VEN_1234&DEV_5678"], InfFileName = "oem18.inf", HasDriverInstalled = true
    };
    private static readonly DriverIndexEntry Package = new()
    {
        Provider = "Example", Version = "2.0", HardwareIds = Nic.HardwareIds, PackageId = "nic",
        InfRelativePath = "net.inf", DriverPackName = "DP_Net.7z", CatalogFileName = "net.cat"
    };
    private sealed class Inventory : IDriverInventoryService
    {
        public InstalledDriverDevice Device = Nic;
        public Task<IReadOnlyList<InstalledDriverDevice>> EnumerateDevicesAsync(bool includeHiddenDevices = false,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<InstalledDriverDevice>>([Device]);
    }
    private sealed class Trust(bool catalog) : IDriverSignatureVerifier
    {
        public DriverSignatureVerificationResult VerifyStagedPackage(string stagedDirectory, string infRelativePath)
            => new(true, catalog, true, "Test", "Test only");
    }

    [Theory]
    [InlineData("oem19.inf", "Example", 0, false)]
    [InlineData("oem18.inf", "Other", 0, false)]
    [InlineData("oem18.inf", "Example", 10, false)]
    [InlineData("OEM18.INF", "example", 0, true)]
    public async Task F09_F52_OnlyHealthyExactActivationPassesInstallAndRestore(string inf, string provider, int problem, bool ok)
    {
        var inventory = new Inventory();
        var dir = Dir("package");
        File.WriteAllText(Path.Combine(dir, "net.inf"), "[Version]\r\n");
        var hash = DriverBackupService.ComputeDirectorySha256(dir, out long size);
        var history = new SqliteDriverHistoryService(Path.Combine(_root.FullName, "audit.db"), () => null);
        var svc = new DriverInstallationService(inventory, new Trust(true), new DriverBackupService(), history,
            elevatedPnpUtilRunner: (_, _) => Task.FromResult((0, "simulated stage")),
            applyDevice: (_, _, _) =>
            {
                inventory.Device = Nic with { InfFileName = inf, DriverProvider = provider, ProblemCode = problem };
                return Task.FromResult((0, "simulated apply"));
            }, simulatedPublishedInf: _ => "oem18.inf");
        var installed = await svc.InstallDriverAsync(new(new() { Device = Nic, AvailablePackage = Package }, dir, false, false, true, false));
        Assert.Equal(ok ? DriverInstallOutcomeState.Active : problem > 0 ? DriverInstallOutcomeState.Failed : DriverInstallOutcomeState.Staged, installed.Outcome);
        inventory.Device = Nic;
        var restored = await svc.RestoreBackupAsync(new()
        {
            DeviceInstanceId = Nic.DeviceInstanceId, Provider = Package.Provider, Version = Package.Version,
            InfFileName = "net.inf", BackupDirectory = dir, ManifestSha256 = hash, SizeBytes = size
        }, true);
        Assert.Equal(ok ? DriverInstallOutcomeState.Active : DriverInstallOutcomeState.Staged, restored.Outcome);
        Assert.Equal(2, (await history.GetInstallHistoryAsync(10)).Count);
    }

    private sealed class BatchResults(IDriverHistoryService history) : IDriverInstallationService
    {
        public Task<DriverInstallHistoryRecord> InstallDriverAsync(DriverInstallRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<DriverInstallHistoryRecord> InstallBatchAsync(IReadOnlyList<DriverInstallRequest> requests,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var outcome in Enum.GetValues<DriverInstallOutcomeState>())
            {
                var record = new DriverInstallHistoryRecord { DeviceInstanceId = Nic.DeviceInstanceId, Outcome = outcome };
                await history.RecordInstallHistoryAsync(record, cancellationToken);
                yield return record;
            }
        }
    }

    [Fact]
    public async Task F10_OnlyActiveOrInstalledCanDisplaySuccess()
    {
        using var client = new HttpClient(new RejectNetwork());
        var index = new SdiDriverIndexProvider(Dir("cache"), httpClient: client, bundledIndexDirectory: Dir("bundle"));
        var history = new SqliteDriverHistoryService(Path.Combine(_root.FullName, "queue.db"), () => null);
        var vm = new DriverManagerViewModel(new Inventory(), index, new(), null!, null!, new BatchResults(history), null!,
            history, new LocalizationService());
        var outcomes = Enum.GetValues<DriverInstallOutcomeState>();
        foreach (var state in outcomes)
            vm.ReadyToInstallItems.Add(new DriverDownloadQueueRow(new() { Device = Nic, AvailablePackage = Package },
                state.ToString(), "net", 10, false) { StagedInfPath = Path.Combine(_root.FullName, "test.inf") });
        var batch = vm.ReadyToInstallItems.Select(row => (Row: row, Inf: row.StagedInfPath)).ToArray();
        await vm.InstallVerifiedDriversAsync(batch, true);
        Assert.Contains("2 updated, 1 staged only, 1 restart required, 5 unchanged, 4 failed", vm.StatusNotice);
        Assert.Equal(outcomes, vm.InstallHistory.Select(h => h.Outcome).OrderBy(o => o).ToArray());
        foreach (var (state, item) in outcomes.Zip(batch))
    {
            var row = item.Row;
            bool success = state is DriverInstallOutcomeState.Active or DriverInstallOutcomeState.Installed;
            Assert.Equal(success, row.State == DriverQueueItemState.Installed);
            Assert.Equal(success, DriverDisplayFormatting.FormatInstallOutcomeLabel(state) == "Installed successfully");
            Assert.Equal(state == DriverInstallOutcomeState.Staged, row.StateDisplay == "Staged only");
        }
    }

    [Fact]
    public async Task F11_PendingRestartRequiresLaterBootAndMatchingHealthyDevice()
    {
        DateTime now = DateTime.UtcNow, boot = now.AddDays(-1);
        var history = new SqliteDriverHistoryService(Path.Combine(_root.FullName, "history.db"), () => boot);
        var pending = new DriverInstallHistoryRecord
        {
            TimestampUtc = now.AddHours(-1), DeviceInstanceId = Nic.DeviceInstanceId, TargetVersion = Nic.DriverVersion,
            PublishedInf = Nic.InfFileName, TargetProvider = Nic.DriverProvider, Outcome = DriverInstallOutcomeState.RestartPending,
            RestartRequired = true
        };
        await history.RecordInstallHistoryAsync(pending);
        await history.RecordInstallHistoryAsync(pending with { PublishedInf = null });
        Assert.Equal(0, await history.ReconcilePendingRestartsAsync([Nic]));
        boot = now;
        foreach (var device in new[] { Nic with { InfFileName = "oem2.inf" }, Nic with { IsStatusOk = false },
            Nic with { IsPresent = false }, Nic with { IsRestartRequired = true }, Nic with { IsDisabled = true } })
            Assert.Equal(0, await history.ReconcilePendingRestartsAsync([device]));
        Assert.Equal(0, await history.ReconcilePendingRestartsAsync([Nic, Nic]));
        Assert.Equal(1, await history.ReconcilePendingRestartsAsync([Nic]));
        Assert.Single(await history.GetInstallHistoryAsync(5), h => h.RestartRequired);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public void F12_DisconnectedInstancesDoNotRequireWmiDetail(int count)
    {
        string[] ids = [Nic.DeviceInstanceId, .. Enumerable.Range(0, count).Select(i => "offline" + i)];
        HashSet<string> present = [Nic.DeviceInstanceId];
        Assert.Single(WindowsDriverInventoryService.JoinInventory(ids, present, [Nic], false));
        var all = WindowsDriverInventoryService.JoinInventory(ids, present, [Nic], true);
        Assert.Equal(ids.Order(), all.Select(d => d.DeviceInstanceId).Order());
        Assert.Equal(count, all.Count(d => !d.IsPresent && !d.IsStatusOk));
        var missingDetails = WindowsDriverInventoryService.JoinInventory(ids, present, [], true);
        Assert.Equal(0, new DriverMatchingService().EvaluateInventory(missingDetails, []).Summary.MissingDriversCount);
    }

    [Fact]
    public void F13_UnknownAndUnmatchedNeverCountAsCurrent()
    {
        var other = Nic with { DeviceInstanceId = "NIC-2", HardwareIds = ["other"] };
        var matcher = new DriverMatchingService();
        for (int count = 0; count <= 2; count++)
        {
            var entries = new[] { Package, Package with { HardwareIds = other.HardwareIds } }.Take(count).ToArray();
            var (_, summary) = matcher.EvaluateInventory([Nic, other], entries, isIndexAvailable: true);
            Assert.Equal(count, summary.CoveredDevicesCount);
            Assert.Equal(count, summary.UpToDateCount);
            Assert.Equal(2 - count, summary.NoEligibleMatchCount);
            Assert.Equal(2 - count, summary.UnknownUpdateStatusCount);
        }
        Assert.Equal(0, matcher.EvaluateInventory([Nic], [Package], isIndexAvailable: true, isScanIncomplete: true).Summary.UpToDateCount);
        Assert.Equal(0, matcher.EvaluateInventory([Nic], [Package], isIndexAvailable: false).Summary.UpToDateCount);
    }

    [Fact]
    public async Task F14_IndexClaimsAndMissingCatalogCannotEstablishTrust()
    {
        Assert.Contains("pending", DriverDisplayFormatting.FormatIndexReportedSignature(Package with { IsSignedWhql = true }));
        var dir = Dir("untrusted");
        File.WriteAllText(Path.Combine(dir, "net.inf"), "[Version]");
        var svc = new DriverInstallationService(new Inventory(), new Trust(false), new DriverBackupService(),
            new SqliteDriverHistoryService(Path.Combine(_root.FullName, "history.db")),
            elevatedPnpUtilRunner: (_, _) => throw new InvalidOperationException("Must not stage"));
        var result = await svc.InstallDriverAsync(new(new() { Device = Nic, AvailablePackage = Package }, dir, false, false, true, false));
        Assert.Equal(DriverInstallOutcomeState.SignatureVerificationFailed, result.Outcome);
    }

    [Theory]
    [InlineData("AMD PSP", "")]
    [InlineData("Microsoft Basic Display Adapter", "Display")]
    [InlineData("Keyboard controls", "HIDClass")]
    [InlineData("AMD GPIO", "System")]
    [InlineData("SMBus", "")]
    public void F15_PlatformReplacementsRequireReview(string name, string deviceClass)
    {
        var device = Nic with { DeviceName = name, DeviceClass = deviceClass };
        var result = new DriverMatchingService().EvaluateInventory([device], [Package with { Version = "3.0" }], isIndexAvailable: true);
        Assert.False(result.Results[0].IsEligibleForBulkSelect);
        Assert.Equal(1, result.Summary.ManualReviewCount);
    }

    private sealed class RejectNetwork : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            throw new HttpRequestException("Unexpected connection");
        }
    }

    [Fact]
    public async Task F16_F33_ColdAndWarmOfflineScansUseOnlyCompleteValidatedIndexes()
    {
        var http = new RejectNetwork();
        using var client = new HttpClient(http);
        string cache = Dir("cache"), bundle = Dir("bundle"), local = Dir(@"cache\indexes\SDI");
        int torrents = 0;
        var provider = new SdiDriverIndexProvider(cacheRoot: cache, httpClient: client, bundledIndexDirectory: bundle,
            torrentServiceFactory: () => { torrents++; throw new InvalidOperationException(); });
        Assert.False((await provider.GetMetadataAsync()).IsAvailable);
        Assert.Empty(await provider.LoadEntriesAsync());
        var vm = new DriverManagerViewModel(new Inventory(), provider, new(), null!, null!, null!, null!,
            new SqliteDriverHistoryService(Path.Combine(_root.FullName, "offline.db"), () => null), new LocalizationService());
        await vm.ScanDriversAsync();
        Assert.True(vm.HealthSummary.HasCompletedScan, vm.StatusNotice);
        Assert.True(vm.ShowFirstRunInitPanel);
        var bytes = V140DriverManagerTests.BuildSyntheticSdwV205Lzma86Binary(@"Realtek\10x64\", "rt68.inf", "Realtek",
            "rt68.cat", "Realtek LAN", "NTamd64", @"PCI\VEN_10EC&DEV_8168", "PCI", 2026, 8, 1, 1168, 31, 0, 0);
        void Index(string dir, int rev, int count)
        {
            for (int i = 0; i < count; i++) File.WriteAllBytes(Path.Combine(dir, $"DP_Model{i}_100.bin"), bytes);
            var manifest = SdiDriverIndexProvider.GenerateManifestForDirectory(dir, null, dir == bundle) with { RevisionLabel = $"SDI_x64_R{rev}" };
            File.WriteAllText(Path.Combine(dir, "index_manifest.json"), JsonSerializer.Serialize(manifest));
        }
        Index(bundle, 2611, 2);
        Index(local, 2612, 1);
        Assert.Contains("2611", (await provider.GetMetadataAsync()).IndexVersion);
        Index(local, 2600, 2);
        Assert.Contains("2611", (await provider.GetMetadataAsync()).IndexVersion);
        Index(local, 2612, 2);
        Assert.Contains("2612", (await provider.GetMetadataAsync()).IndexVersion);
        bytes[^1] ^= 1;
        File.WriteAllBytes(Path.Combine(local, "DP_Model0_100.bin"), bytes);
        Assert.Contains("2611", (await provider.GetMetadataAsync()).IndexVersion);
        Assert.NotEmpty(await provider.LoadEntriesAsync());
        await vm.ScanDriversAsync();
        Assert.True(vm.HealthSummary.HasCompletedScan, vm.StatusNotice);
        Assert.False(vm.ShowFirstRunInitPanel);
        Assert.Equal(0, http.Requests);
        Assert.Equal(0, torrents);
    }

    [Fact]
    public void F17_ProgressDeadlineIgnoresPausedTimeButNotAPartialStall()
    {
        static TimeSpan At(int sec) => TimeSpan.FromSeconds(sec);
        Assert.True(new TransferProgressDeadline(At(10)).Expired(0, false, At(10)));
        var deadline = new TransferProgressDeadline(At(10));
        Assert.False(deadline.Expired(4096, false, At(8)));
        Assert.False(deadline.Expired(4096, true, At(12)));
        Assert.False(deadline.Expired(4096, false, At(100)));
        Assert.False(deadline.Expired(4096, false, At(105)));
        Assert.True(deadline.Expired(4096, false, At(106)));
        Assert.Throws<OperationCanceledException>(() => deadline.Expired(4096, true, At(107), new CancellationToken(true)));
    }

    [Fact]
    public void F19_StorageJoinRequiresUniquePhysicalIdentity()
    {
        var first = new StorageDriveInfo { DiskIndex = 2, SerialNumber = "ABC", Model = "Same" };
        var second = first with { DiskIndex = 4, SerialNumber = "DEF" };
        var a = new LibreHardwareMonitorService.StorageSample(2, "abc", "Same", 32);
        var b = new LibreHardwareMonitorService.StorageSample(4, "DEF", "Same", 45);
        var result = LibreHardwareMonitorService.MergeStorageWithLiveSensors([first, second], [b, new(1, "USB", "Same", 91), a]);
        Assert.Equal(32, result[0].TemperatureC);
        Assert.Equal(45, result[1].TemperatureC);
        foreach (var invalid in new[] { first with { SerialNumber = "" }, first with { DiskIndex = 4 }, first with { SerialNumber = "DEF" } })
            Assert.Null(LibreHardwareMonitorService.MergeStorageWithLiveSensors([invalid], [a, b])[0].TemperatureC);
        Assert.Null(LibreHardwareMonitorService.MergeStorageWithLiveSensors([first], [a, a])[0].TemperatureC);
    }

    [Fact]
    public void F20_AtaErrorsAreAttributedOnlyToTheReportingDisk()
    {
        var drive = new StorageDriveInfo { DiskIndex = 1, Model = "DataHDD", SerialNumber = "D1", InterfaceBus = "SATA",
            MediaKind = StorageMediaKind.Hdd, MediaErrors = 9 };
        var system = drive with { DiskIndex = 0, Model = "SystemSSD", SerialNumber = "D0", InterfaceBus = "NVMe",
            MediaKind = StorageMediaKind.NvmeSsd, MediaErrors = 0 };
        var warnings = new HardwareFailureWarningEngine().Evaluate(new() { StorageDrives = [system, drive] });
        var warning = Assert.Single(warnings, w => w.WhatHappened.Contains("ATA 187"));
        Assert.Contains("DataHDD", warning.ComponentName);
        Assert.DoesNotContain(warnings, w => w.WhatHappened.Contains("NVMe"));
        var table = DriveIdentityResolver.BuildComparisonTable(DriveIdentityResolver.FromStorageDrive(system),
            DriveIdentityResolver.FromStorageDrive(drive));
        var counter = Assert.Single(table, row => row.AttributeName.StartsWith("ATA 187"));
        Assert.Equal("N/A", counter.PreviousValue);
        Assert.Equal("9", counter.CurrentValue);
        Assert.Contains(DriveDisplayRow.FromDrive(drive, default).BuildSpecificationRows(),
            row => row.Property == counter.AttributeName && row.Value == "9");
    }

    [Theory]
    [InlineData(null, HealthState.Unknown)]
    [InlineData(50d, HealthState.Healthy)]
    [InlineData(96d, HealthState.Critical)]
    public async Task F21_LoadWithoutTemperatureIsNotThermalEvidence(double? temp, HealthState expected)
    {
        var snapshot = new HardwareSnapshot()
        {
            Cpu = new() { TotalLoadPercent = 10, PackageTemperatureC = temp },
            Gpus = [new() { CoreLoadPercent = 12, TemperatureC = temp }]
        };
        var detector = new Infrastructure.Suite.ThermalThrottlingDetectorService();
        detector.EvaluateSnapshot(snapshot);
        var view = new App.ViewModels.Suite.ThermalThrottlingViewModel(detector, null!, null!, null!);
        await view.OnActivatedAsync();
        Assert.Equal(expected, view.OverallHealthState);
        Assert.Equal(temp == null ? "Unknown" : temp > 90 ? "HOT" : "Normal", view.CpuThrottleBadge);
        Assert.Equal(expected == HealthState.Healthy, detector.LatestStatus.StatusSummary.StartsWith("Normal"));
        var health = HealthScoreCalculator.Evaluate(snapshot);
        Assert.Equal(expected, health.CpuState);
        Assert.Equal(expected, health.GpuState);
        if (temp == null)
        {
            var incomplete = HealthScoreCalculator.Evaluate(snapshot with { Gpus = [new() { TemperatureC = 40 }] });
            Assert.Equal(HealthState.Unknown, incomplete.OverallState);
            Assert.Null(incomplete.OverallScore);
        }
    }

    [Fact]
    public void F24_HybridAndArcPowerAvoidOverlappingDomains()
    {
        foreach (string model in new[] { "AMD Radeon(TM) 780M Graphics", "AMD Radeon™ 780M", "AMD Radeon 780M" })
            Assert.True(LibreHardwareMonitorService.ResolveIntegratedRole(model));
        Assert.False(LibreHardwareMonitorService.ResolveIntegratedRole("Intel(R) Arc(TM) A770 Graphics"));
        Assert.True(LibreHardwareMonitorService.ResolveIntegratedRole("Intel Arc", "IntelIntegratedGpu"));
        Assert.Null(LibreHardwareMonitorService.ResolveIntegratedRole("Intel Arc"));
        var discrete = new GpuMetrics { PowerWatts = 65, AdapterLuid = 9 };
        var igpu = new GpuMetrics { IsIntegrated = true, PowerWatts = 8, AdapterLuid = 10 };
        static PowerMetrics Power(params GpuMetrics[] gpus) => LibreHardwareMonitorService.BuildPowerMetrics(
            new CpuMetrics { PackagePowerWatts = 30 }, gpus, null, null, new(), new(), [], [], new(), "Simulation");
        Assert.Equal(95, Power(igpu, discrete).MeasuredComponentSumWatts);
        Assert.Equal(30, Power(igpu, discrete, discrete).MeasuredComponentSumWatts);
        Assert.Equal(30, Power(discrete with { PowerDomainUnresolved = true }).MeasuredComponentSumWatts);
    }

    private static SqliteConnection OpenFixtureDb(string folder, int? seed = null)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, "history.db"),
            Pooling = false, Mode = seed.HasValue ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly }.ToString());
        db.Open();
        if (seed.HasValue)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE sentinel(n INTEGER); INSERT INTO sentinel VALUES ($n)";
            cmd.Parameters.AddWithValue("$n", seed.Value);
            cmd.ExecuteNonQuery();
        }
        return db;
    }

    [Fact]
    public void F26_MixedProfilesKeepCurrentStoresAndImportMissingStoresIncludingWal()
    {
        for (int flags = 0; flags < 16; flags++)
        {
            var legacy = Dir("legacy" + flags);
            var current = Dir("current" + flags);
            string json = Path.Combine(current, "settings.json"), old = Path.Combine(legacy, "settings.json");
            File.WriteAllText(Path.Combine(current, LegacyDataMigrationService.MigrationCompleteFileName), "{}");
            if ((flags & 1) != 0) File.WriteAllText(old, "{\"Language\":\"old\"}");
            if ((flags & 2) != 0) File.WriteAllText(json, "{\"Language\":\"new\"}");
            using var oldDb = (flags & 4) != 0 ? OpenFixtureDb(legacy, 1) : null;
            using var newDb = (flags & 8) != 0 ? OpenFixtureDb(current, 2) : null;
            LegacyDataMigrationService.ResolveActiveDataDirectory(_root.FullName, legacy, current);
            if ((flags & 3) != 0) Assert.Contains((flags & 2) != 0 ? "new" : "old", File.ReadAllText(json));
            else Assert.False(File.Exists(json));
            if ((flags & 12) != 0)
            {
                using var read = OpenFixtureDb(current);
                using var cmd = read.CreateCommand();
                cmd.CommandText = "SELECT n FROM sentinel";
                Assert.Equal(newDb != null ? 2L : 1L, cmd.ExecuteScalar());
            }
            else Assert.False(File.Exists(Path.Combine(current, "history.db")));
            if (oldDb != null) Assert.True(new FileInfo(Path.Combine(legacy, "history.db-wal")).Length > 0);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void F27_PortableSwapAndRollbackPreserveUserDataAndUpdateManagedIndexes(bool success)
    {
        var target = Dir("portable");
        var stage = Dir("stage");
        static void Seed(string root, string name)
        {
            File.WriteAllText(Path.Combine(root, "portable.mode"), name);
            string index = Directory.CreateDirectory(Path.Combine(root, @"Data\SdiIndexes")).FullName;
            foreach (string file in new[] { "settings.json", "history.db", "history.db-wal", "notes.txt" })
                File.WriteAllText(Path.Combine(root, "data", file), name);
            var bin = Path.Combine(index, name + ".bin");
            File.WriteAllText(bin, name);
            var hashes = new Dictionary<string, string> { [name + ".bin"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(bin))) };
            File.WriteAllText(Path.Combine(index, "index_manifest.json"), JsonSerializer.Serialize(new { IndexFileCount = 1, FileChecksums = hashes }));
        }
        Seed(target, "old");
        Seed(stage, "next");
        File.WriteAllText(Path.Combine(target, LegacyProfile.Launcher), "old");
        File.WriteAllText(Path.Combine(target, @"Data\SdiIndexes\notes.txt"), "private");
        File.WriteAllText(Path.Combine(stage, @"Data\SdiIndexes\notes.txt"), "incoming");
        File.WriteAllText(Path.Combine(stage, "CoreVeyX.exe"), success ? "new" : "");
        var result = PortableUpdateApplier.ApplyStagedPortableUpdate(target, stage, Dir("backup"));
        Assert.Equal(success, result.Succeeded);
        Assert.Equal(!success, result.RolledBack);
        foreach (string file in new[] { "portable.mode", @"data\settings.json", @"data\history.db", @"data\history.db-wal", @"data\notes.txt" })
            Assert.Equal("old", File.ReadAllText(Path.Combine(target, file)));
        Assert.Equal("private", File.ReadAllText(Path.Combine(target, @"Data\SdiIndexes\notes.txt")));
        Assert.Equal(success, File.Exists(Path.Combine(target, @"Data\SdiIndexes\next.bin")));
        Assert.Equal(!success, File.Exists(Path.Combine(target, @"Data\SdiIndexes\old.bin")));
        Assert.Equal(!success, File.Exists(Path.Combine(target, LegacyProfile.Launcher)));
    }

    private sealed class ReleaseFeed(string envelope, string version = "1.5.0-beta",
        UpdateAssetDescriptor? asset = null, byte[]? payload = null) : HttpMessageHandler
    {
        public int PackageRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (asset != null && request.RequestUri!.AbsoluteUri == asset.DownloadUrl)
            {
                PackageRequests++;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    { Content = new ByteArrayContent(payload!) });
            }
            string name = $"update-manifest-{version}.sig.json";
            string releases = JsonSerializer.Serialize(new[] { new
            {
                tag_name = $"v{version}", draft = false, prerelease = true,
                assets = new[] { new { name, browser_download_url = UpdateSecurityPolicy.OfficialDownloadUrlPrefix + $"v{version}/" + name } }
            }});
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith(name) ? envelope : releases) });
        }
    }

    [Fact]
    public async Task F28_F29_TransitionFeedNeedsPinnedKeyForBothModesAndAllPriorBetas()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        static UpdateAssetDescriptor Asset(string file, string kind) => new()
        {
            FileName = file, PackageKind = kind, DownloadUrl = UpdateSecurityPolicy.OfficialDownloadUrlPrefix + "v1.5.0-beta/" + file,
            Sha256 = new string('b', 64), SizeBytes = 132_000_000
        };
        var manifest = new UpdateManifest
        {
            ProductName = LegacyProfile.DisplayName, Version = "1.5.0-beta", Channel = UpdateChannel.Beta,
            InstallerAsset = Asset(LegacyProfile.Id + "-Setup-1.5.0-beta-win-x64.exe", "installer"),
            PortableAsset = Asset(LegacyProfile.Id + "-1.5.0-beta-win-x64-portable.zip", "portable")
        };
        var envelope = JsonSerializer.Serialize(UpdateManifestVerifier.CreateSignedEnvelope(manifest, key, "fixture"));
        foreach (string version in new[] { "1.2.2-beta", "1.3.0-beta", "1.4.0-beta", "1.4.1-beta" })
        foreach (bool portable in new[] { true, false })
        foreach (bool pinned in new[] { false, true })
        {
            var pins = new Dictionary<string, string>();
            if (pinned) pins.Add("fixture", Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
            var policy = new UpdateSecurityPolicy { TrustedManifestPublicKeysSpkiBase64 = pins };
            using var service = new GitHubReleaseUpdateService(new TestSignatures(), null!, null!, policy, new ReleaseFeed(envelope),
                version, Dir("app"), Dir("data"), portable);
            var check = await service.CheckForUpdatesAsync(UpdateChannel.Beta);
            Assert.Equal(pinned, check.IsManifestCryptographicallyVerified);
            if (pinned) Assert.Equal(portable ? manifest.PortableAsset : manifest.InstallerAsset, check.SelectedAsset);
            else Assert.Null(check.SelectedAsset);
        }
    }

    private sealed class TestSignatures : IAuthenticodeVerifier
    {
        public string? Failure;
        public string? NoTimestamp;
        public AuthenticodeVerificationResult VerifyExecutableSignature(string filePath, string? publisher = null, string? thumbprint = null)
        {
            string file = Path.GetFileName(filePath);
            return new(file != Failure, file != Failure, "CN=Test", null, file != NoTimestamp, "Synthetic verification");
        }
        public CodeSigningStatusInfo InspectApplicationSigningStatus(string executablePath) =>
            new(CodeSigningState.PendingDeveloperCertificate, "Test", "Fixture only");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F28_F29_PortableVerificationRequiresACompleteSignedFamily(bool legacy)
    {
        string prefix = legacy ? LegacyProfile.Id : "CoreVeyX";
        var sign = new TestSignatures();
        using var updater = new GitHubReleaseUpdateService(sign, null!, null!, customHttpHandler: new RejectNetwork(),
            applicationDirectoryOverride: Dir("app"), dataDirectoryOverride: Dir("profile"));
        var folder = Dir("zip");
        var archive = Path.Combine(_root.FullName, "update.zip");
        bool Verify()
        {
            var content = File.ReadAllBytes(archive);
            return updater.VerifyStagedPackage(archive, new UpdateAssetDescriptor
            {
                FileName = "update.zip", PackageKind = "portable", SizeBytes = content.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(content))
            }, true).IsValid;
        }
        string[] files = [prefix + ".exe", prefix + ".Worker.exe", prefix + ".Updater.exe"];
        foreach (string file in files.Take(2)) File.WriteAllText(Path.Combine(folder, file), "fixture");
        System.IO.Compression.ZipFile.CreateFromDirectory(folder, archive);
        Assert.False(Verify());
        File.Delete(archive);
        File.WriteAllText(Path.Combine(folder, files[2]), "fixture");
        System.IO.Compression.ZipFile.CreateFromDirectory(folder, archive);
        Assert.True(Verify());
        foreach (var file in files)
        {
            sign.Failure = file;
            Assert.False(Verify());
            sign.Failure = null;
            sign.NoTimestamp = file;
            Assert.False(Verify());
            sign.NoTimestamp = null;
        }
    }

    [Fact]
    public async Task F32_UnpinnedPublicBetaCannotAutoDownloadEvenWithBothPreferencesEnabled()
    {
        await CheckAutomaticDownload("unpinned", "1.5.1-beta", "1.5.2-beta", false, 0, UpdateStatusKind.VerificationFailed);
    }

    [Theory]
    [InlineData("enabled", false, 1, UpdateStatusKind.ReadyToInstall)]
    [InlineData("enabled", true, 1, UpdateStatusKind.ReadyToInstall)]
    [InlineData("disabled", false, 0, UpdateStatusKind.UpdateAvailable)]
    [InlineData("skipped", true, 0, UpdateStatusKind.UpdateAvailable)]
    [InlineData("snoozed", false, 0, UpdateStatusKind.UpdateAvailable)]
    [InlineData("corrupt", false, 1, UpdateStatusKind.VerificationFailed)]
    [InlineData("untrusted", true, 1, UpdateStatusKind.VerificationFailed)]
    public Task F32_AutomaticDownloadRequiresOptInAndStopsBeforeInstallation(
        string scenario, bool portable, int requests, UpdateStatusKind expected) =>
        CheckAutomaticDownload(scenario, "1.5.2-beta", "1.5.3-beta", portable, requests, expected);

    private async Task CheckAutomaticDownload(string scenario, string installed, string next,
        bool portable, int requests, UpdateStatusKind expected)
    {
        // Only inert files, an ephemeral manifest key, a synthetic publisher and an in-memory feed.
        byte[] bytes = Encoding.UTF8.GetBytes("inert fixture");
        if (portable)
        {
            var folder = Dir("payload");
            foreach (string name in new[] { "CoreVeyX.exe", "CoreVeyX.Worker.exe", "CoreVeyX.Updater.exe" })
                File.WriteAllBytes(Path.Combine(folder, name), bytes);
            string path = Path.Combine(_root.FullName, "fixture.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(folder, path);
            bytes = File.ReadAllBytes(path);
        }
        var file = portable ? $"CoreVeyX-{next}-win-x64-portable.zip" : $"CoreVeyX-Setup-{next}-win-x64.exe";
        var asset = new UpdateAssetDescriptor
        {
            FileName = file, PackageKind = portable ? "portable" : "installer", SizeBytes = bytes.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
            DownloadUrl = UpdateSecurityPolicy.OfficialDownloadUrlPrefix + $"v{next}/{file}"
        };
        var manifest = new UpdateManifest
        {
            Version = next, Channel = UpdateChannel.Beta, InstallerAsset = portable ? null : asset,
            PortableAsset = portable ? asset : null
        };
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pins = new Dictionary<string, string>();
        if (scenario != "unpinned") pins["fixture"] = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var policy = new UpdateSecurityPolicy { TrustedManifestPublicKeysSpkiBase64 = pins };
        var envelope = JsonSerializer.Serialize(UpdateManifestVerifier.CreateSignedEnvelope(manifest, key, "fixture"));
        if (scenario == "corrupt") bytes[0] ^= 1;
        using var feed = new ReleaseFeed(envelope, next, asset, bytes);
        var settings = new JsonSettingsService(Path.Combine(Dir("config"), "settings.json"));
        var prefs = await settings.LoadAsync();
        prefs.AutomaticUpdateChecksEnabled = true;
        prefs.UpdateCheckFrequency = UpdateCheckFrequency.OnStartup;
        prefs.AutomaticDownloadEnabled = scenario != "disabled";
        prefs.UpdateChannel = UpdateChannel.Beta;
        if (scenario == "skipped") prefs.SkippedUpdateVersion = next;
        if (scenario == "snoozed") prefs.UpdateReminderSnoozedUntilUtc = DateTime.UtcNow.AddDays(1);
        await settings.SaveAsync(prefs);
        var signatures = new TestSignatures();
        if (scenario == "untrusted") signatures.Failure = "CoreVeyX.Worker.exe";
        bool launched = false;
        using var updater = new GitHubReleaseUpdateService(signatures, null!, settings, policy, feed, installed,
            Dir("app"), Dir("profile"), portable, processStarter: (_, _) => launched = true);
        using var vm = new SoftwareUpdateViewModel(updater, settings, new LocalizationService());
        await vm.InitializeStartupAsync();
        Assert.Equal(requests, feed.PackageRequests);
        Assert.Equal(expected, vm.StatusKind);
        Assert.Equal(expected == UpdateStatusKind.ReadyToInstall, vm.CanInstall);
        if (vm.CanInstall) Assert.Equal(bytes, File.ReadAllBytes(updater.StagedPackagePath!));
        else Assert.Null(updater.StagedPackagePath);
        Assert.False(launched);
    }

    [Fact]
    public async Task F32_FreshProfileMakesNoRequestsAndExplicitChoiceSurvivesRestart()
    {
        var handler = new RejectNetwork();
        string path = Path.Combine(Dir("config"), "settings.json");
        var settings = new JsonSettingsService(path);
        using var updater = new GitHubReleaseUpdateService(new TestSignatures(), null!, settings, customHttpHandler: handler,
            applicationDirectoryOverride: Dir("app"), dataDirectoryOverride: Dir("profile"));
        var prefs = await settings.LoadAsync();
        Assert.False(prefs.AutomaticUpdateChecksEnabled);
        var vm = new SoftwareUpdateViewModel(updater, settings, new LocalizationService());
        await vm.InitializeStartupAsync();
        Assert.Equal(0, handler.Requests);
        foreach (bool allowed in new[] { false, true, false })
        {
            prefs.AutomaticUpdateChecksEnabled = allowed;
            await settings.SaveAsync(prefs);
            var restarted = new JsonSettingsService(path);
            prefs = await restarted.LoadAsync();
            int before = handler.Requests;
            await new SoftwareUpdateViewModel(updater, restarted, new LocalizationService()).InitializeStartupAsync();
            Assert.Equal(allowed, handler.Requests > before);
            Assert.Equal(allowed, updater.ShouldPerformAutomaticStartupCheck(null, prefs.UpdateCheckFrequency,
                prefs.AutomaticUpdateChecksEnabled, DateTime.UtcNow));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F34_BufferIsSessionOnlyUnlessExplicitlyRestored(bool cleanExit)
    {
        var recorder = new BlackBoxRecorderService();
        recorder.RecordSnapshot(new HardwareSnapshot());
        Assert.Equal(1, recorder.FrameCount);
        if (cleanExit) recorder.Clear();
        var next = new BlackBoxRecorderService();
        Assert.NotEqual(recorder.SessionId, next.SessionId);
        Assert.Equal(0, next.FrameCount);
        Assert.Contains("Current session only", next.StorageDescription);
    }

    [Fact]
    public void F39_F40_AudioPairsAndManualReviewsPreserveIncidentEvidence()
    {
        var events = new List<CrashIncidentRecord> { new() { Id = "incident-17", ProviderName = "WHEA" } };
        var captured = DateTime.UtcNow.AddHours(-1);
        var session = new InspectionSession(new(), new(), [], events, InspectionMode.DetailedReadOnlyAndInteractive, new(), captured);
        events.Clear();
        string id = session.Review(new(), new()).InspectionId;
        foreach (var speakers in Enum.GetValues<InspectionComponentStatus>())
        foreach (var mic in Enum.GetValues<InspectionComponentStatus>())
        {
            var report = session.Review(new() { AudioOutput = speakers, Microphone = mic, MicrophoneNotes = "Mic note" }, new());
            Assert.Equal(id, report.InspectionId);
            Assert.Equal(captured, report.GeneratedUtc);
            Assert.Equal("incident-17", Assert.Single(report.IncidentIds));
            Assert.Equal(speakers, Assert.Single(report.Components, c => c.ComponentName == "Audio Output").Status);
            var input = Assert.Single(report.Components, c => c.ComponentName == "Microphone");
            Assert.Equal(mic, input.Status);
            Assert.Equal("Mic note", input.Summary);
            Assert.Equal(report.Components.Count(c => c.Status is InspectionComponentStatus.Pass or InspectionComponentStatus.Warning
                or InspectionComponentStatus.Critical or InspectionComponentStatus.Attention), report.ChecksCompleted);
        }
        var audio = new InspectionSession(new(), new(), [], [], InspectionMode.DetailedReadOnlyAndInteractive, new(), captured);
        var warning = audio.Review(new() { AudioOutput = InspectionComponentStatus.Pass, Microphone = InspectionComponentStatus.Warning }, new());
        Assert.Equal(InspectionComponentStatus.Warning, warning.OverallStatus);
    }

    [Fact]
    public void F42_AbsentTemperatureGraphicsOrSkippedChecksCannotPass()
    {
        var result = new InspectionSession(new(), new(), [], [], InspectionMode.QuickReadOnly, new(), DateTime.UtcNow)
            .Review(new(), new());
        foreach (var category in new[] { "Processor (CPU)", "Graphics (GPU)" })
            Assert.Equal(InspectionComponentStatus.NotAvailable, Assert.Single(result.Components, c => c.Category == category).Status);
        Assert.Equal(InspectionComponentStatus.Incomplete, result.OverallStatus);
        Assert.True(result.ChecksRequiringManualConfirmation > 0);
    }

    [Fact]
    public async Task F43_PreviewAndAllExportsMaskNestedAndManualTextAfterPrivacyChanges()
    {
        const string secret = @"HOST-SECRET SN-SECRET 192.0.2.8 fe80::abcd%17 A1:B2:C3:D4:E5:F6 C:\Users\secretuser\private file.txt";
        var session = new InspectionSession(new() { StorageDrives = [new() { SerialNumber = "SN-SECRET" }] },
            new() { ComputerName = "HOST-SECRET", BiosVersion = secret }, [new() { Evidence = secret, RecommendedAction = secret }],
            [], InspectionMode.DetailedReadOnlyAndInteractive, new(), DateTime.UtcNow);
        var manual = new ManualHardwareCheckState { DisplayNotes = "Visible note " + secret, MicrophoneNotes = secret };
        var plain = session.Review(manual, new() { HideSerialNumbers = false, HideComputerName = false,
            HideNetworkAddresses = false, HideUsernamesAndPaths = false });
        Assert.Contains(secret, plain.Components.First(c => c.ComponentName == "Microphone").Summary);
        var masked = session.Review(manual, new());
        Assert.Equal(plain.InspectionId, masked.InspectionId);
        var texts = new List<string> { JsonSerializer.Serialize(masked) };
        var folder = Dir("exports");
        texts.Add(await File.ReadAllTextAsync(await InspectionPdfReportWriter.ExportJsonAsync(Path.Combine(folder, "report.json"), masked)));
        texts.Add(await File.ReadAllTextAsync(await InspectionPdfReportWriter.ExportCsvAsync(Path.Combine(folder, "report.csv"), masked)));
        texts.Add(await File.ReadAllTextAsync(await InspectionPdfReportWriter.ExportHtmlAsync(Path.Combine(folder, "report.html"), masked)));
        texts.Add(Encoding.ASCII.GetString(InspectionPdfReportWriter.BuildA4PdfBytes(masked)));
        foreach (var text in texts)
        {
            Assert.Contains("Visible note", text);
            foreach (var token in new[] { "HOST-SECRET", "SN-SECRET", "192.0.2.8", "fe80", "abcd%17", "A1:B2", "secretuser", "private file" })
                Assert.DoesNotContain(token, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task F44_BengaliWithoutRendererPreservesPriorPdfAndProvidesLongUnicodeHtml()
    {
        var path = Path.Combine(Dir("exports"), "report.pdf");
        File.WriteAllText(path, "existing");
        string notes = string.Concat(Enumerable.Repeat("পরীক্ষা সম্পন্ন হয়েছে। ", 500));
        var report = new InspectionSession(new(), new(), [], [], InspectionMode.QuickReadOnly, new(), DateTime.UtcNow)
            .Review(new() { KeyboardNotes = notes }, new());
        Assert.Throws<InvalidOperationException>(() => InspectionPdfReportWriter.BuildA4PdfBytes(report));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UnicodeInspectionPdfExporter.ExportA4PdfAsync(path, report, "bn", renderer: () => null));
        Assert.Contains("HTML", failure.Message);
        Assert.Equal("existing", File.ReadAllText(path));
        var html = await InspectionPdfReportWriter.ExportHtmlAsync(path + ".html", report, languageCode: "bn");
        var content = System.Net.WebUtility.HtmlDecode(File.ReadAllText(html));
        Assert.Contains(notes, content);
        Assert.Contains("সামগ্রিক ফলাফল", content);
    }
}
