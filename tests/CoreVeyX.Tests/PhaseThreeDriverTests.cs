using Microsoft.Data.Sqlite;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CoreVeyX.App.Services;
using CoreVeyX.App.ViewModels;
using CoreVeyX.Core.Drivers;
using CoreVeyX.Core.Localization;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Services;
using CoreVeyX.Infrastructure.Drivers;
using CoreVeyX.Infrastructure.Persistence;
using Xunit;

namespace CoreVeyX.Tests;

// A private profile, synthetic devices, temporary SQLite and recording transports only.
public abstract class SyntheticDriverFixture : IDisposable
{
    protected readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("cvx-driver-");
    protected string Cache => Path.Combine(_root.FullName, "cache");
    protected string Index => Directory.CreateDirectory(Path.Combine(Cache, "indexes", "SDI")).FullName;
    protected string Catalog => Path.Combine(Cache, "SDI_Update.torrent");
    protected string Import => Directory.CreateDirectory(Path.Combine(_root.FullName, "import")).FullName;
    protected readonly Transport _transport = new();
    protected readonly Peers _peers = new();
    protected readonly HttpClient _http;
    protected readonly SdiDriverIndexProvider _provider;
    protected static readonly InstalledDriverDevice Device = new()
    {
        DeviceInstanceId = "synthetic", DeviceName = "Example LAN", DriverProvider = "Vendor",
        DriverVersion = "1.0", HasDriverInstalled = true, HardwareIds = [@"PCI\VEN_10EC&DEV_8168"]
    };
    protected static readonly DriverIndexEntry Package = new()
    {
        Provider = "Vendor", Version = "2.0", InfRelativePath = "net.inf", HardwareIds = Device.HardwareIds,
        DriverPackName = "DP_LAN_26111.7z", RequiresPeerToPeerTransfer = true, PackageId = "sample"
    };

    protected static byte[] Fixture(int size = 2048) => Encoding.ASCII.GetBytes(
        "d8:announce24:https://sdi-tool.org/ann4:infod5:filesl" +
        $"d6:lengthi{size}e4:pathl5:Index3:SDI16:DP_LAN_26111.binee" +
        "d6:lengthi1048576e4:pathl7:drivers15:DP_LAN_26111.7zee" +
        "d6:lengthi500000e4:pathl17:SDI_x64_R2611.exeee4:name3:SDIee");

    protected sealed class Inventory : IDriverInventoryService
    {
        public Task<IReadOnlyList<InstalledDriverDevice>> EnumerateDevicesAsync(bool includeHiddenDevices = false,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<InstalledDriverDevice>>([Device]);
    }

    protected sealed class Transport : HttpMessageHandler
    {
        public byte[]? Reply { get; set; }
        public Action? OnRequest { get; set; }
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add($"{request.Method} {request.RequestUri}");
            OnRequest?.Invoke();
            token.ThrowIfCancellationRequested();
            if (Reply is null) throw new HttpRequestException("offline synthetic private detail");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Reply) });
        }
    }

    protected sealed class Peers : ISdiTorrentDownloadService
    {
        public int Calls { get; private set; }
        public byte[]? Payload { get; set; }
        public bool Cancel { get; set; }
        public bool ExpectPackage { get; set; }
        public Action<IProgress<SdiTorrentTransferProgress>?>? BeforeReply { get; set; }
        public Func<string, bool>? LastSelection { get; private set; }
        public Task PauseActiveTransferAsync() => Task.CompletedTask;
        public Task ResumeActiveTransferAsync() => Task.CompletedTask;
        public SdiTorrentSelectivePlan PlanSelectiveDownload(byte[] bytes, Func<string, bool> filter)
            => throw new InvalidOperationException("Unexpected peer planning");
        public Task<SdiTorrentDownloadResult> DownloadSelectedFilesAsync(byte[] torrentBytes, string destinationDirectory,
            Func<string, bool> fileSelector, SdiTorrentDownloadOptions options, IProgress<SdiTorrentTransferProgress>? progress,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastSelection = fileSelector;
            Assert.True(options.UserExplicitlyConsentedP2p);
            Assert.Equal(!ExpectPackage, fileSelector("Index/SDI/DP_LAN_26111.bin"));
            Assert.Equal(ExpectPackage, fileSelector("drivers/DP_LAN_26111.7z"));
            BeforeReply?.Invoke(progress);
            if (Payload is null)
                return Task.FromResult(new SdiTorrentDownloadResult(false, Cancel, "sample", [], 0, 0, 0, TimeSpan.Zero, "aborted"));
            string index = Path.Combine(destinationDirectory, "DP_LAN_26111.bin");
            File.WriteAllBytes(index, Payload);
            return Task.FromResult(new SdiTorrentDownloadResult(true, false, "sample", [index], Payload.Length,
                0, 0, TimeSpan.Zero, "synthetic"));
        }
    }

    protected SyntheticDriverFixture()
    {
        _http = new HttpClient(_transport);
        _provider = new SdiDriverIndexProvider(Cache, httpClient: _http, torrentServiceFactory: () => _peers,
            bundledIndexDirectory: Path.Combine(_root.FullName, "bundle"));
    }

    protected DriverManagerViewModel Manager(IDriverDownloadService? download = null, IDriverSignatureVerifier? verifier = null)
        => new(new Inventory(), _provider, new(), download ?? new DriverDownloadService(_http),
            null!, null!, null!, new SqliteDriverHistoryService(Path.Combine(_root.FullName, "history.db"), () => null),
            new LocalizationService(), verifier);

    public void Dispose()
    {
        _http.Dispose();
        foreach (var file in _root.EnumerateFiles("*.db"))
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = file.FullName, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared
            }.ToString());
            SqliteConnection.ClearPool(connection);
        }
        _root.Delete(recursive: true);
    }
}

public sealed class PhaseThreeDriverTests : SyntheticDriverFixture
{

    [Theory]
    [InlineData("deny")]
    [InlineData("approve")]
    [InlineData("cancel")]
    [InlineData("change")]
    [InlineData("replaced")]
    public async Task D06_IndexPermissionIsSingleUseAndBoundToTheWholeCatalog(string action)
    {
        _transport.Reply = Fixture();
        string local = Path.Combine(Index, "offline.json");
        var original = JsonSerializer.Serialize(new[] { Package });
        File.WriteAllText(local, original);
        var offer = (await _provider.RefreshIndexAsync()).DownloadOffer!;
        Assert.NotNull(offer);
        Assert.Equal(2048, offer.PayloadBytes);
        Assert.Equal(1, offer.IndexFileCount);
        Assert.False(_provider.IsTorrentEngineInitialized);
        switch (action)
        {
            case "deny":
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _provider.DownloadCheckedIndexAsync(offer, false));
                break;
            case "cancel":
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _provider.DownloadCheckedIndexAsync(offer,
                    true, cancellationToken: new CancellationToken(true)));
                break;
            case "change":
                // Only change the announce URL outside the bencoded info section.
                File.WriteAllText(Catalog, Encoding.ASCII.GetString(Fixture()).Replace("/ann", "/xyz"));
                await Assert.ThrowsAsync<InvalidDataException>(() => _provider.DownloadCheckedIndexAsync(offer, true));
                break;
            case "replaced":
                _transport.Reply = Fixture(4096);
                Assert.NotNull((await _provider.RefreshIndexAsync()).DownloadOffer);
                break;
            default:
                var result = await _provider.DownloadCheckedIndexAsync(offer, true);
                Assert.True(result.OperationRejected);
                Assert.True(result.IsAvailable);
                break;
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _provider.DownloadCheckedIndexAsync(offer, true));
        Assert.Equal(action == "replaced" ? 2 : 1, _transport.Requests.Count);
        Assert.Equal(action == "approve" ? 1 : 0, _peers.Calls);
        Assert.Equal(original, File.ReadAllText(local));
    }

    [Fact]
    public async Task D07_ViewModelRejectsStaleOfferAndAllowsFreshRetry()
    {
        _transport.Reply = Fixture();
        var vm = Manager();
        await vm.RefreshIndexCommand.ExecuteAsync(null);
        var offer = vm.PendingIndexOffer!;
        Assert.True(vm.HasPendingIndexOffer);
        Assert.True(vm.ShowFirstRunInitPanel);
        Assert.Contains("2", vm.PendingDatabaseSizeDisplay);
        await vm.ConfirmIndexDownloadAsync(offer, false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _provider.DownloadCheckedIndexAsync(offer, true));
        await vm.ConfirmIndexDownloadAsync(offer, true);
        Assert.False(vm.HasPendingIndexOffer);
        Assert.Equal(0, _peers.Calls);
        await vm.RefreshIndexCommand.ExecuteAsync(null);
        await vm.ConfirmIndexDownloadAsync(vm.PendingIndexOffer!, true);
        Assert.Equal(1, _peers.Calls);
        Assert.Equal(2, _transport.Requests.Count);
        Assert.Equal(DriverQueueItemState.Failed, vm.ActiveOperationState);
        Assert.True(vm.CanStartBatchOperation);
        Assert.Empty(vm.ReadyToInstallItems);
    }

    [Fact]
    public async Task D08_LockedSecondFileRollsBackFirstAndRetryPublishesBoth()
    {
        var old = JsonSerializer.Serialize(new[] { Package });
        var next = JsonSerializer.Serialize(new[] { Package with { Version = "3.0" } });
        foreach (var name in new[] { "a.json", "b.json" })
        {
            File.WriteAllText(Path.Combine(Index, name), old);
            File.WriteAllText(Path.Combine(Import, name), next);
        }
        string first = Path.Combine(Index, "a.json");
        string second = Path.Combine(Index, "b.json");
        using (File.Open(second, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var refused = await _provider.ImportLocalDriverPacksAsync(Import);
            Assert.True(refused.OperationRejected);
            Assert.Equal(old, File.ReadAllText(first));
        }
        Assert.Equal(old, File.ReadAllText(second));
        Assert.False((await _provider.ImportLocalDriverPacksAsync(Import)).OperationRejected);
        Assert.Equal(next, File.ReadAllText(first));
        Assert.Equal(next, File.ReadAllText(second));
        Assert.Empty(_transport.Requests);
    }

    [Fact]
    public async Task D09_CancelledImportPreservesPriorDatabaseAndPermitsRetry()
    {
        string original = JsonSerializer.Serialize(new[] { Package });
        string file = Path.Combine(Index, "old.json");
        File.WriteAllText(file, original);
        File.WriteAllText(Path.Combine(Import, "old.json"), JsonSerializer.Serialize(new[] { Package with { Version = "4.0" } }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _provider.ImportLocalDriverPacksAsync(Import, new CancellationToken(true)));
        Assert.Equal(original, File.ReadAllText(file));
        var retry = await _provider.ImportLocalDriverPacksAsync(Import);
        Assert.True(retry.IsAvailable);
        Assert.Equal("4.0", Assert.Single(await _provider.LoadEntriesAsync()).Version);
        Assert.False(_provider.IsTorrentEngineInitialized);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void D10_SameSubsystemPrefersInstalledProviderOverUnrelatedNewerOffer(bool reverse)
    {
        string id = @"PCI\VEN_10EC&DEV_8168&SUBSYS_00000001&REV_01";
        var nic = Device with { HardwareIds = [id] };
        var local = Package with { HardwareIds = [id], IsOemSpecific = true };
        var other = local with { PackageId = "foreign", Provider = "Other OEM", Version = "9.0" };
        var wrongArch = local with { PackageId = "ARM", Architecture = "arm64", Version = "10.0" };
        var matcher = new DriverMatchingService();
        DriverEvaluationResult Evaluate(params DriverIndexEntry[] packages) =>
            Assert.Single(matcher.EvaluateInventory([nic], packages, isIndexAvailable: true).Results);
        var chosen = reverse ? Evaluate(other, wrongArch, local) : Evaluate(local, wrongArch, other);
        Assert.Equal(local.PackageId, chosen.AvailablePackage?.PackageId);
        Assert.False(Evaluate(other).IsEligibleForBulkSelect);
        Assert.Null(Evaluate(wrongArch).AvailablePackage);
        Assert.Null(chosen.DownloadedPackageVerification);
    }

    [Fact]
    public void D11_StagedRestartAndWrongInfCannotEstablishActivation()
    {
        var nic = Device with { InfFileName = "oem86.inf" };
        bool Matches(params InstalledDriverDevice[] devices) =>
            DriverActivation.Matches(devices, nic.DeviceInstanceId, "Vendor", "1.0", "oem86.inf");
        Assert.True(Matches(nic));
        Assert.False(Matches(nic, nic));
        Assert.False(Matches(nic with { InfFileName = "oem88.inf" }));
        Assert.False(Matches(nic with { IsRestartRequired = true }));
        Assert.False(Matches(nic with { DriverProvider = "Foreign" }));
        Assert.Equal(DriverQueueItemState.Staged, DriverActivation.QueueState(DriverInstallOutcomeState.Staged));
        Assert.Equal(DriverQueueItemState.RestartRequired, DriverActivation.QueueState(DriverInstallOutcomeState.RestartPending));
        Assert.Equal(DriverQueueItemState.Installed, DriverActivation.QueueState(DriverInstallOutcomeState.Active));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("bn")]
    public void D12_ConsentPromptsNameTheEndpointAndSelectedPayload(string language)
    {
        string Prompt(string key, params object[] args) =>
            string.Format(LocalizationCatalog.Get("Drivers.Ui." + key, language), args);
        var check = Prompt("ConfirmOnline", SdiTorrentCatalogParser.OfficialUpdateTorrentUrl);
        var transfer = Prompt("ConfirmIndex", "REV-42", 37, "61 MiB");
        Assert.Contains(SdiTorrentCatalogParser.OfficialUpdateTorrentUrl, check);
        foreach (var part in new[] { "REV-42", "37", "61 MiB" }) Assert.Contains(part, transfer);
        Assert.Contains(language == "bn" ? "পি২পি" : "P2P", transfer);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("damaged")]
    [InlineData("valid")]
    public async Task D13_VerifiesPayloadBeforeSwappingTheLocalIndex(string state)
    {
        string previous = JsonSerializer.Serialize(new[] { Package });
        string local = Path.Combine(Index, "old.json");
        File.WriteAllText(local, previous);
        var payload = V140DriverManagerTests.BuildSyntheticSdwBinary(
            SdiBinaryIndexReader.SupportedVersion206, "LAN", "net.inf", "Vendor", "net.cat", "Example LAN",
            "NTamd64", Device.HardwareIds[0], @"PCI\VEN_10EC", 2026, 3, 10, 7, 3, 1, 2);
        _transport.Reply = Fixture(payload.Length);
        var offer = (await _provider.RefreshIndexAsync()).DownloadOffer!;
        if (state == "cancelled")
        {
            _peers.Cancel = true;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _provider.DownloadCheckedIndexAsync(offer, true));
            Assert.Equal(previous, File.ReadAllText(local));
        }
        else
        {
            if (state == "damaged") Array.Clear(payload, 21, payload.Length - 21);
            _peers.Payload = payload;
            var result = await _provider.DownloadCheckedIndexAsync(offer, true);
            Assert.Equal(state == "damaged", result.OperationRejected);
            if (state == "damaged") Assert.Equal(previous, File.ReadAllText(local));
            else
            {
                Assert.Equal("7.3.1.2", Assert.Single(await _provider.LoadEntriesAsync()).Version);
                Assert.Equal(previous, File.ReadAllText(Path.Combine(Cache, "indexes", "SDI.prev", "old.json")));
            }
        }
        Assert.Single(_transport.Requests);
        Assert.Equal(1, _peers.Calls);
    }


    [Theory]
    [InlineData("absent")]
    [InlineData("malformed")]
    [InlineData("local")]
    public async Task D01_OfflineScanNeverContactsEitherTransport(string source)
    {
        if (source != "absent")
            File.WriteAllText(Path.Combine(Index, "local.json"), source == "local" ? JsonSerializer.Serialize(new[] { Package }) : "{");
        var vm = Manager();
        vm.AllowPeerToPeerOptIn = true;
        await vm.ScanDriversAsync();
        Assert.True(vm.HealthSummary.HasCompletedScan);
        Assert.Equal(source == "local", vm.HealthSummary.IsIndexAvailable);
        Assert.Equal(0, vm.HealthSummary.UpToDateCount);
        Assert.Empty(_transport.Requests);
        Assert.False(_provider.IsTorrentEngineInitialized);
        Assert.Empty(vm.ReadyToInstallItems);
    }

    [Fact]
    public async Task D02_CheckDoesNotInheritAnEarlierPeerOptIn()
    {
        _transport.Reply = Fixture();
        var vm = Manager();
        vm.AllowPeerToPeerOptIn = true;
        await vm.RefreshIndexCommand.ExecuteAsync(null);
        Assert.Equal("GET " + SdiTorrentCatalogParser.OfficialUpdateTorrentUrl, Assert.Single(_transport.Requests));
        Assert.Equal(0, _peers.Calls);
        Assert.False(_provider.IsTorrentEngineInitialized);
        Assert.Empty(vm.ReadyToInstallItems);
    }

    [Fact]
    public async Task D03_OfflineCopyCannotMasqueradeAsFreshCatalog()
    {
        Directory.CreateDirectory(Cache);
        File.WriteAllBytes(Catalog, Fixture());
        var result = await _provider.CheckForIndexUpdateAsync();
        Assert.Null(result.RemoteCatalog);
        Assert.False(result.UpdateAvailable);
        Assert.DoesNotContain("private detail", result.StatusMessage);
        Assert.Equal(Fixture(), File.ReadAllBytes(Catalog));
        Assert.False(_provider.IsTorrentEngineInitialized);
    }

    [Fact]
    public async Task D04_PackApprovalDoesNotAuthorizeCatalogLookup()
    {
        var result = await _provider.DownloadAndExtractDriverPackAsync(Package, true, _root.FullName);
        Assert.False(result.Succeeded);
        Assert.Empty(_transport.Requests);
        Assert.False(_provider.IsTorrentEngineInitialized);
    }

    [Theory]
    [InlineData("invalid-json")]
    [InlineData("invalid-bin")]
    [InlineData("duplicate-name")]
    public async Task D05_BadImportPreservesPriorFilesAndAllowsRetry(string fault)
    {
        string original = JsonSerializer.Serialize(new[] { Package });
        string changed = JsonSerializer.Serialize(new[] { Package with { Version = "3.0" } });
        string file = Path.Combine(Index, "local.json");
        File.WriteAllText(file, original);
        string entry = Path.Combine(Import, "local.json");
        File.WriteAllText(entry, fault == "invalid-json" ? "{bad" : changed);
        string? other = fault switch
        {
            "invalid-bin" => Path.Combine(Import, "DP_Sample.bin"),
            "duplicate-name" => Path.Combine(Directory.CreateDirectory(Path.Combine(Import, "sub")).FullName, "local.json"),
            _ => null
        };
        if (other is not null) File.WriteAllText(other, fault == "invalid-bin" ? "not SDW" : changed);
        await _provider.ImportLocalDriverPacksAsync(Import);
        Assert.Equal(original, File.ReadAllText(file));
        if (other is not null) File.Delete(other);
        File.WriteAllText(entry, changed);
        await _provider.ImportLocalDriverPacksAsync(Import);
        Assert.Equal("3.0", Assert.Single(await _provider.LoadEntriesAsync()).Version);
        Assert.Empty(_transport.Requests);
        Assert.False(_provider.IsTorrentEngineInitialized);
    }
}
