using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CoreVeyX.App.Services;
using CoreVeyX.App.ViewModels;
using CoreVeyX.Core.Drivers;
using CoreVeyX.Core.Localization;
using CoreVeyX.Core.Models;
using CoreVeyX.Infrastructure.Drivers;
using Xunit;

namespace CoreVeyX.Tests;

public sealed partial class PhaseThreeReviewTests : SyntheticDriverFixture
{
    private static byte[] Binary() => V140DriverManagerTests.BuildSyntheticSdwBinary(
        SdiBinaryIndexReader.SupportedVersion206, "LAN", "net.inf", "Vendor", "net.cat", "Example LAN",
        "NTamd64", Device.HardwareIds[0], @"PCI\VEN_10EC", 2026, 3, 10, 7, 3, 1, 2);

    private void SeedManifest()
    {
        var data = Binary();
        var bytes = Fixture(data.Length);
        File.WriteAllBytes(Path.Combine(Index, "DP_LAN_26111.bin"), data);
        File.WriteAllBytes(Path.Combine(Index, "SDI_Update.torrent"), bytes);
        File.WriteAllBytes(Catalog, bytes);
        SdiDriverIndexProvider.GenerateManifestForDirectory(Index, bytes, false);
    }

    [Fact]
    public async Task R01_OnlyDisclosedPathsCanBeSelected()
    {
        var extra = "d6:lengthi1234e4:pathl5:Index3:SDI9:extra.binee";
        _transport.Reply = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(Fixture()).Replace("d6:lengthi1048576", extra + "d6:lengthi1048576"));
        var offer = (await _provider.RefreshIndexAsync()).DownloadOffer!;
        Assert.Equal(1, offer.IndexFileCount);
        Assert.Equal(2048, offer.PayloadBytes);
        await _provider.DownloadCheckedIndexAsync(offer, true);
        var select = _peers.LastSelection!;
        Assert.True(select("Index/SDI/DP_LAN_26111.bin"));
        Assert.True(select(@"Index\SDI\DP_LAN_26111.bin"));
        foreach (string hidden in new[] { "Index/SDI/extra.bin", "Index/SDI/DP_OTHER.bin", "../Index/SDI/DP_LAN_26111.bin",
            "other/DP_LAN_26111.bin", "/Index/SDI/DP_LAN_26111.bin", "Index//SDI/DP_LAN_26111.bin", "DP_LAN_26111.bin" })
            Assert.False(select(hidden), hidden);
    }

    [Theory]
    [InlineData("2:..")]
    [InlineData("3:C:/")]
    public async Task R01_InvalidCatalogPathsNeverReachPeerPlanning(string component)
    {
        _transport.Reply = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(Fixture()).Replace("5:Index", component + "5:Index"));
        Assert.Null((await _provider.RefreshIndexAsync()).DownloadOffer);
        Assert.False(File.Exists(Catalog));
        Assert.False(_provider.IsTorrentEngineInitialized);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R02_OverlayAndMixedImportsMustNotClaimHiddenEntries(bool mixed)
    {
        if (mixed) File.WriteAllBytes(Path.Combine(Import, "DP_LAN_26111.bin"), Binary());
        else SeedManifest();
        File.WriteAllText(Path.Combine(Import, "extra.json"), JsonSerializer.Serialize(new[] { Package }));
        var result = await _provider.ImportLocalDriverPacksAsync(Import);
        Assert.True(result.OperationRejected);
        Assert.False(File.Exists(Path.Combine(Index, "extra.json")));
        Assert.Equal(mixed ? 0 : 1, (await _provider.LoadEntriesAsync()).Count);
        Assert.Empty(_transport.Requests);
    }

    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("synthetic-driver");
    private static string Digest => Convert.ToHexString(SHA256.HashData(Payload));

    [Theory]
    [InlineData("http://127.0.0.1:18080/pkg.7z", false)]
    [InlineData("https://vendor.invalid/pkg.7z", false)]
    [InlineData("https://vendor.invalid/pkg.7z", true)]
    [InlineData("https://sdi-tool.org/pkg.7z", false)]
    [InlineData("https://sdi-tool.org.vendor.invalid/pkg.7z", true)]
    [InlineData("https://user:password@sdi-tool.org/pkg.7z", true)]
    public async Task R03_UnapprovedOriginsOrMissingHashCannotSendRequests(string url, bool withDigest)
    {
        _transport.Reply = Payload;
        var entry = Package with { RequiresPeerToPeerTransfer = false, DownloadUrl = url, ExpectedSha256 = withDigest ? Digest : null };
        var result = await new DriverDownloadService(_http).DownloadOrStagePackageAsync(entry, Cache, true, false);
        Assert.Empty(_transport.Requests);
        Assert.False(result.Success);
        Assert.False(File.Exists(Path.Combine(Cache, "pkg.7z")));
    }

    [Theory]
    [InlineData("downgrade")]
    [InlineData("tracker")]
    public async Task R04_RejectedCatalogNeverOverwritesPreviousBytes(string change)
    {
        SeedManifest();
        var prior = File.ReadAllBytes(Catalog);
        var text = Encoding.ASCII.GetString(prior);
        _transport.Reply = Encoding.ASCII.GetBytes(change == "tracker"
            ? text.Replace("/ann", "/new") : text.Replace("R2611", "R2600"));
        Assert.Null((await _provider.RefreshIndexAsync()).DownloadOffer);
        Assert.Equal(prior, File.ReadAllBytes(Catalog));
        Assert.Equal(prior, File.ReadAllBytes(Path.Combine(Index, "SDI_Update.torrent")));
        Assert.False(_provider.IsTorrentEngineInitialized);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R03_ApprovedOriginStillRequiresMatchingBytes(bool valid)
    {
        Directory.CreateDirectory(Cache);
        string file = Path.Combine(Cache, "pkg.7z");
        byte[] saved = [7, 3, 9];
        File.WriteAllBytes(file, saved);
        _transport.Reply = Payload;
        var entry = Package with { RequiresPeerToPeerTransfer = false, DownloadUrl = "https://fixture.invalid/pkg.7z",
            ExpectedSha256 = valid ? Digest : new string('0', 64) };
        var service = new DriverDownloadService(_http, ["fixture.invalid"]);
        Assert.False((await service.DownloadOrStagePackageAsync(entry, Cache, false, false)).Success);
        Assert.Empty(_transport.Requests);
        var transfer = await service.DownloadOrStagePackageAsync(entry, Cache, true, false);
        Assert.Equal(valid, transfer.Success);
        Assert.Single(_transport.Requests);
        Assert.Equal(valid ? Payload : saved, File.ReadAllBytes(file));
        Assert.False(File.Exists(file + ".part"));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("bn")]
    public void R03_DisclosureCoversPackageSourceAndActualTransport(string language)
    {
        var localization = new LocalizationService();
        localization.ApplyLanguage(language);
        var vm = new DriverManagerViewModel(null!, _provider, new(), new DriverDownloadService(_http),
            null!, null!, null!, null!, localization);
        var direct = Package with { SourceName = "Synthetic vendor", DownloadUrl = "https://fixture.invalid/path/pkg.7z",
            RequiresPeerToPeerTransfer = false, ExpectedSha256 = Digest };
        var prompt = vm.DescribePackageSource(direct);
        foreach (var part in new[] { direct.DownloadUrl, direct.SourceName, direct.DriverPackName, Digest })
            Assert.Contains(part, prompt);
        if (language == "bn") Assert.Matches(@"[\u0980-\u09ff]", prompt);
        var peer = vm.DescribePackageSource(direct with { RequiresPeerToPeerTransfer = true });
        Assert.Contains(language == "bn" ? "পি২পি" : "P2P", peer);
        Assert.DoesNotContain(direct.DownloadUrl, peer);
        Assert.Empty(_transport.Requests);
    }

    [Fact]
    public async Task R04_CachedOfferWithNoActiveIndexRejectsChangedTracker()
    {
        _transport.Reply = Fixture();
        var check = await _provider.RefreshIndexAsync();
        Assert.NotNull(check.DownloadOffer);
        _transport.Reply = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(Fixture()).Replace("/ann", "/xyz"));
        Assert.Null((await _provider.RefreshIndexAsync()).DownloadOffer);
        Assert.Equal(Fixture(), File.ReadAllBytes(Catalog));
        Assert.False(_provider.IsTorrentEngineInitialized);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("bn")]
    public void R06_UnknownProviderIsNotAttributedToMicrosoft(string language)
    {
        var row = new DriverEvaluationResult { DisplayLanguage = language, Device = Device with { DriverProvider = null } };
        Assert.Equal(LocalizationCatalog.Get("Drivers.ProviderUnknown", language), row.InstalledProviderDisplay);
        Assert.DoesNotContain("Microsoft", row.InstalledProviderDisplay);
        Assert.Equal("Vendor", (row with { Device = Device }).InstalledProviderDisplay);
        Assert.Equal("Microsoft", (row with { Device = Device with { DriverProvider = "Microsoft" } }).InstalledProviderDisplay);
    }

    [Fact]
    public void R06_IneligibleArchitectureAndProviderCaseCannotCreateOemConflict()
    {
        var device = Device with { DriverProvider = null, HardwareIds = [@"PCI\VEN_10EC&DEV_8168&SUBSYS_22220000"] };
        var first = Package with { HardwareIds = device.HardwareIds };
        var packages = new[] { first, first with { Provider = " VENDOR ", Version = "4.0" },
            first with { Provider = "Someone else", Architecture = "arm64", Version = "5.0" } };
        var row = Assert.Single(new DriverMatchingService().EvaluateInventory([device], packages, isIndexAvailable: true).Results);
        Assert.Equal(DriverStatus.RecommendedUpdate, row.Status);
        Assert.Equal("4.0", row.AvailablePackage!.Version);
    }

    [Fact]
    public void R11_DowngradeUsesTrimmedProviderIdentityAndHighestComparableVersion()
    {
        var device = Device with { HasDriverInstalled = true, DriverProvider = "  Vendor\t", DriverVersion = "2.0" };
        DriverVersionHistoryRecord Previous(string provider, string version) =>
            new(1, device.DeviceInstanceId, device.DeviceName, provider, version, null, "oem1.inf", DateTime.UnixEpoch, "LocalScan");
        var foreign = Previous("Vendor B ", "9.0");
        var newer = Previous(" vendor ", "4.0");
        var history = new[] { Previous("Vendor", "3.0"), foreign, newer };
        Assert.Equal("4.0", DriverCompatibilityEvaluator.DetectConfirmedDowngrade(device, history));
        Assert.Equal("4.0", DriverCompatibilityEvaluator.DetectConfirmedDowngrade(device, history.Reverse().ToArray()));
        Assert.Null(DriverCompatibilityEvaluator.DetectConfirmedDowngrade(device, [foreign, Previous("Vendor", "2.0")]));
        Assert.Null(DriverCompatibilityEvaluator.DetectConfirmedDowngrade(device with { HasDriverInstalled = false }, history));
    }

    [Fact]
    public async Task R07_CancelWhileAwaitingPayloadNeverShowsCompleted()
    {
        var vm = Manager();
        _transport.Reply = Payload;
        _transport.OnRequest = () => vm.CancelActiveOperationCommand.Execute(null);
        var direct = Package with { RequiresPeerToPeerTransfer = false,
            DownloadUrl = "https://sdi-tool.org/fixture/pkg.7z", ExpectedSha256 = Digest };
        var row = new DriverEvaluationResult { Device = Device, AvailablePackage = direct, Status = DriverStatus.UpdateAvailable };
        await vm.StartBatchDownloadAsync([row], false, true);
        Assert.Single(_transport.Requests);
        Assert.Equal(DriverQueueItemState.Cancelled, vm.ActiveOperationState);
        Assert.Equal(DriverQueueItemState.Cancelled, Assert.Single(vm.DownloadQueue).State);
        Assert.Empty(vm.ReadyToInstallItems);
        Assert.True(vm.CanStartBatchOperation);
    }

    [Fact]
    public void R05_ActiveAndNotStartedAreDistinct()
    {
        string Label(string key, string language) => LocalizationCatalog.Get("Drivers.Outcome." + key, language);
        foreach (var language in new[] { "en", "bn" })
            Assert.NotEqual(Label("NotStarted", language), Label("Active", language));
        Assert.Equal("Active", Label("Active", "en"));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Microsoft", true)]
    [InlineData("Unknown", false)]
    public void R06_CompetingOemsNeedReviewWhenInstalledIdentityCannotResolveThem(string? provider, bool inbox)
    {
        string hwid = @"PCI\VEN_10EC&DEV_8168&SUBSYS_22220000&REV_01";
        var device = Device with { DriverProvider = provider, IsInboxMicrosoftDriver = inbox, HardwareIds = [hwid] };
        var x = Package with { PackageId = "X", HardwareIds = [hwid], Provider = "Vendor X" };
        var y = x with { PackageId = "Y", Provider = "Vendor Y", Version = "8.0" };
        foreach (var entries in new[] { new[] { x, y }, new[] { y, x } })
        {
            var result = new DriverMatchingService().EvaluateInventory([device], entries, isIndexAvailable: true);
            var row = Assert.Single(result.Results);
            Assert.Equal(DriverStatus.ReviewRequired, row.Status);
            Assert.False(row.IsEligibleForBulkSelect);
            Assert.Equal(0, result.Summary.RecommendedUpdatesCount);
            Assert.Contains("OEM", row.RecommendationReason);
            row.DisplayLanguage = "bn";
            Assert.Matches(@"[\u0980-\u09ff]", row.RecommendationDisplay);
        }
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("valid")]
    [InlineData("absent")]
    public async Task R07_CacheLabelRequiresPieceEvidence(string mode)
    {
        var data = new byte[16384];
        new byte[] { 0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c }.CopyTo(data, 0);
        string folder = Directory.CreateDirectory(Path.Combine(Cache, "drivers")).FullName;
        if (mode != "absent")
        {
            using var bytes = new MemoryStream();
            bytes.Write("d4:infod5:filesld6:lengthi16384e4:pathl7:Drivers16:DP_Test_26111.7zeee4:name3:SDI12:piece lengthi16384e6:pieces20:"u8);
            bytes.Write(SHA1.HashData(data));
            bytes.Write("ee"u8);
            File.WriteAllBytes(Catalog, bytes.ToArray());
        }
        if (mode == "corrupt") data[40] = 1;
        File.WriteAllBytes(Path.Combine(folder, "DP_Test_26111.7z"), data);
        var vm = Manager();
        await vm.OnActivatedAsync();
        Assert.Equal(mode == "valid" ? 1 : 0, vm.CacheAudit.VerifiedPackageCount);
        if (mode == "corrupt") Assert.Equal(1, vm.CacheAudit.IncompleteDownloadCount);
        if (mode == "absent") Assert.Equal(1, vm.CacheAudit.UnverifiedPackageCount);
        Assert.Empty(_transport.Requests);
    }

    [Fact]
    public async Task R07_PeerCancellationWithoutCallerTokenStopsBatch()
    {
        Directory.CreateDirectory(Cache);
        File.WriteAllBytes(Catalog, Fixture());
        _peers.ExpectPackage = true;
        _peers.Cancel = true;
        var vm = Manager();
        var eval = new DriverEvaluationResult { Device = Device, AvailablePackage = Package, Status = DriverStatus.UpdateAvailable };
        await vm.StartBatchDownloadAsync([eval], true, true);
        Assert.Equal(1, _peers.Calls);
        Assert.Equal(DriverQueueItemState.Cancelled, vm.ActiveOperationState);
        Assert.Equal(DriverQueueItemState.Cancelled, Assert.Single(vm.DownloadQueue).State);
        Assert.Empty(vm.ReadyToInstallItems);
        Assert.True(vm.CanStartBatchOperation);
        Assert.Empty(_transport.Requests);
    }

    [Fact]
    public async Task R07_RefusedPackageLeavesBatchFailed()
    {
        var vm = Manager();
        var eval = new DriverEvaluationResult { Device = Device, AvailablePackage = Package, Status = DriverStatus.UpdateAvailable };
        await vm.StartBatchDownloadAsync([eval], true, false);
        Assert.Equal(DriverQueueItemState.Failed, Assert.Single(vm.DownloadQueue).State);
        Assert.Equal(DriverQueueItemState.Failed, vm.ActiveOperationState);
        Assert.Empty(vm.ReadyToInstallItems);
        Assert.True(vm.CanStartBatchOperation);
        Assert.Empty(_transport.Requests);
    }
}
