using System.Text.Json;
using CoreVeyX.Core.Drivers;
using CoreVeyX.Core.Localization;
using CoreVeyX.Core.Models;
using Xunit;

namespace CoreVeyX.Tests;

public sealed class PhaseThreeRankTests
{
    private static readonly InstalledDriverDevice Device = new()
    {
        DeviceInstanceId = @"PCI\SYNTH\1", DeviceName = "Synthetic LAN", HasDriverInstalled = true,
        DriverProvider = "Example", DriverVersion = "1.0",
        HardwareIds = [@"PCI\VEN_1234&DEV_5678&SUBSYS_12345678&REV_01", @"PCI\VEN_1234&DEV_5678"],
        CompatibleIds = [@"PCI\CC_0200"]
    };

    private static readonly DriverIndexEntry Package = new()
    {
        PackageId = "pack:1", DriverPackName = "LAN.7z", InfRelativePath = @"x64\lan.inf",
        Provider = "Example", Version = "2.0", HardwareIds = Device.HardwareIds
    };

    private static DriverEvaluationResult Match(DriverIndexEntry candidate, bool available = true) =>
        Assert.Single(new DriverMatchingService().EvaluateInventory([Device], [candidate],
            isIndexAvailable: available).Results);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void N01_ExactLocalMatchNeverExportsAWindowsRank(bool whqlClaim)
    {
        var result = Match(Package with { IsSignedWhql = whqlClaim });
        Assert.Equal(DriverMatchTier.ExactHardwareId, result.MatchTier);
        Assert.Equal(DriverStatus.RecommendedUpdate, result.Status);
        Assert.False(result.IsSelectedForInstall);
        Assert.Null(result.DownloadedPackageVerification);
        var json = JsonSerializer.SerializeToElement(result);
        Assert.False(json.TryGetProperty("WindowsRankScore", out _));
        Assert.Equal(0, json.GetProperty("LocalMatchScore").GetInt32());
    }

    [Theory]
    [InlineData(false, DriverStatus.Unknown)]
    [InlineData(true, DriverStatus.NoEligibleMatch)]
    public void N01_MissingLocalMatchNeverExportsSentinels(bool available, DriverStatus status)
    {
        var result = Match(Package with { Architecture = "arm64" }, available);
        Assert.Equal(status, result.Status);
        Assert.Equal(DriverMatchTier.None, result.MatchTier);
        Assert.Null(result.AvailablePackage);
        var json = JsonSerializer.SerializeToElement(result);
        Assert.False(json.TryGetProperty("WindowsRankScore", out _));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("LocalMatchScore").ValueKind);
    }

    private static readonly Guid Scan = Guid.Parse("88bfe88f-d741-4824-8325-cba0761e9105");
    private static readonly SetupApiRankObservation Observation = new(
        Scan, Device.DeviceInstanceId, Package.PackageId, Package.InfRelativePath, Package.Version,
        Package.Provider, Package.Architecture, QuerySucceeded: true, Rank: 0);

    [Fact]
    public void N02_LocalHeuristicsAndOldJsonCannotSupplyNativeEvidence()
    {
        var legacy = JsonSerializer.Deserialize<DriverEvaluationResult>(
            """{"WindowsRankScore":0,"Device":{"DeviceName":"Old device"},"Status":2}""")!;
        Assert.Equal("Old device", legacy.Device.DeviceName);
        Assert.Equal(DriverStatus.RecommendedUpdate, legacy.Status);
        Assert.Null(legacy.LocalMatchScore);

        var generic = Match(Package with { HardwareIds = [], CompatibleIds = Device.CompatibleIds });
        var basic = Match(Package with { HardwareIds = [Device.HardwareIds[1]] });
        Assert.Equal(0x2000, generic.LocalMatchScore);
        Assert.Equal(0x0021, basic.LocalMatchScore);
        foreach (var row in new[] { legacy, generic, basic, Match(Package) })
        {
            Assert.Null(WindowsPnpRank.Resolve(Scan, row.Device, row.AvailablePackage, null));
            Assert.Null(WindowsPnpRank.Resolve(Scan, row.Device, row.AvailablePackage, []));
        }
    }

    [Fact]
    public void N02_IndexJsonCannotInjectAWindowsObservation()
    {
        var json = JsonSerializer.SerializeToNode(Package)!;
        json["WindowsRankScore"] = 0;
        json["Rank"] = 0;
        json["QuerySucceeded"] = true;
        json["WindowsPnpRank"] = JsonSerializer.SerializeToNode(Observation);
        var row = Match(json.Deserialize<DriverIndexEntry>()!);
        Assert.Equal(0, row.LocalMatchScore);
        Assert.Equal(JsonSerializer.Serialize(Match(Package)), JsonSerializer.Serialize(row));
        Assert.Null(WindowsPnpRank.Resolve(Scan, row.Device, row.AvailablePackage, []));
    }

    [Theory]
    [InlineData(0x00000000u, 0u, 0u, 0x0000u)]
    [InlineData(0x00000FFFu, 0u, 0u, 0x0FFFu)]
    [InlineData(0x00001000u, 0u, 0u, 0x1000u)]
    [InlineData(0x00FF2001u, 0u, 0x00FF0000u, 0x2001u)]
    [InlineData(0x80123000u, 0x80000000u, 0x00120000u, 0x3000u)]
    [InlineData(0xFFFF3FFFu, 0xFF000000u, 0x00FF0000u, 0x3FFFu)]
    public void N03_ExplicitRankRetainsAllDwordFields(uint raw, uint signature, uint feature, uint identifier)
    {
        var node = Observation with
        {
            Rank = raw, DeviceInstanceId = Device.DeviceInstanceId.ToLowerInvariant(),
            InfRelativePath = @"X64\LAN.INF", Provider = " EXAMPLE ", Architecture = "X64"
        };
        var rank = Assert.IsType<WindowsPnpRank>(WindowsPnpRank.Resolve(Scan, Device, Package,
            [Observation with { PackageId = "other" }, node]));
        Assert.Same(node, rank.Observation);
        Assert.Equal(raw, rank.Value);
        Assert.Equal(signature, rank.SignatureScore);
        Assert.Equal(feature, rank.FeatureScore);
        Assert.Equal(identifier, rank.IdentifierScore);
        Assert.Equal(raw, rank.SignatureScore + rank.FeatureScore + rank.IdentifierScore);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0x00004000u)]
    [InlineData(0xAAFFF000u)]
    [InlineData(uint.MaxValue)]
    public void N04_MissingOrInvalidIdentifierIsNotMaskedIntoAValidRank(uint? raw)
    {
        Assert.Null(WindowsPnpRank.Resolve(Scan, Device, Package, [Observation with { Rank = raw }]));
    }

    [Fact]
    public void N04_FailedStaleAmbiguousOrMismatchedNodeHasNoRank()
    {
        foreach (var invalid in new[]
        {
            Observation with { QuerySucceeded = false },
            Observation with { ScanId = Guid.NewGuid() },
            Observation with { DeviceInstanceId = @"PCI\SYNTH\2" },
            Observation with { PackageId = "pack:2" },
            Observation with { InfRelativePath = @"other\lan.inf" },
            Observation with { Version = "2.1" },
            Observation with { Provider = "Other" },
            Observation with { Architecture = "arm64" }
        })
            Assert.Null(WindowsPnpRank.Resolve(Scan, Device, Package, [invalid]));

        Assert.Null(WindowsPnpRank.Resolve(Scan, Device, null, [Observation]));
        Assert.Null(WindowsPnpRank.Resolve(Scan, Device, Package, [null, Observation]));
        Assert.Null(WindowsPnpRank.Resolve(Scan, Device with { IsPresent = false }, Package, [Observation]));
        Assert.Null(WindowsPnpRank.Resolve(Guid.Empty, Device, Package, [Observation with { ScanId = Guid.Empty }]));
        Assert.Null(WindowsPnpRank.Resolve(Scan, Device, Package with { PackageId = "" },
            [Observation with { PackageId = "" }]));
        Assert.Null(WindowsPnpRank.Resolve(Scan, Device, Package with { Provider = "Unknown" },
            [Observation with { Provider = "Unknown" }]));
        var conflict = Observation with { Rank = 1 };
        Assert.Null(WindowsPnpRank.Resolve(Scan, Device, Package, [Observation, conflict]));
        Assert.Null(WindowsPnpRank.Resolve(Scan, Device, Package, [conflict, Observation]));
    }

    [Fact]
    public void N05_CompareUsesUnsignedRankOnlyWithinOneDeviceScan()
    {
        static WindowsPnpRank Resolve(SetupApiRankObservation node) =>
            Assert.IsType<WindowsPnpRank>(WindowsPnpRank.Resolve(node.ScanId,
                Device with { DeviceInstanceId = node.DeviceInstanceId },
                Package with { PackageId = node.PackageId }, [node]));

        var left = Resolve(Observation with { Rank = 0x00FF3000 });
        var other = Observation with { PackageId = "pack:2" };
        var right = Resolve(other with { Rank = 0x80000000 });
        Assert.True(WindowsPnpRank.Compare(left, right) < 0);
        Assert.True(WindowsPnpRank.Compare(right, left) > 0);
        Assert.Equal(0, WindowsPnpRank.Compare(left, Resolve(other with { Rank = left.Value })));
        Assert.Null(WindowsPnpRank.Compare(left, null));
        Assert.Null(WindowsPnpRank.Compare(null, right));
        Assert.Null(WindowsPnpRank.Compare(left, Resolve(Observation)));
        Assert.Null(WindowsPnpRank.Compare(left, Resolve(other with { ScanId = Guid.NewGuid() })));
        Assert.Null(WindowsPnpRank.Compare(left, Resolve(other with { DeviceInstanceId = "other" })));
    }

    [Fact]
    public void N06_MatchTypeIsLabeledAsLocalInBothLanguages()
    {
        Assert.Contains("Local", LocalizationCatalog.Get("Drivers.Label.MatchType", "en"));
        Assert.Contains("স্থানীয়", LocalizationCatalog.Get("Drivers.Label.MatchType", "bn"));
    }

    [Fact]
    public void N06_ZeroRankCannotOverrideManualReviewOrProveTrust()
    {
        var device = Device with { DriverProvider = "Unknown" };
        var competitor = Package with { Provider = "Other", PackageId = "other", Version = "1.5" };
        foreach (var index in new[] { new[] { Package, competitor }, new[] { competitor, Package } })
        {
            var (results, summary) = new DriverMatchingService().EvaluateInventory([device], index, isIndexAvailable: true);
            var row = Assert.Single(results);
            var before = JsonSerializer.Serialize(row);
            var rank = WindowsPnpRank.Resolve(Scan, row.Device, row.AvailablePackage, [Observation]);
            Assert.Equal(0u, Assert.IsType<WindowsPnpRank>(rank).Value);
            Assert.Equal(before, JsonSerializer.Serialize(row));
            Assert.Equal(DriverStatus.ReviewRequired, row.Status);
            Assert.False(row.IsEligibleForBulkSelect);
            Assert.False(row.IsSelectedForInstall);
            Assert.Null(row.DownloadedPackageVerification);
            Assert.Equal(1, summary.ManualReviewCount);
            Assert.Equal(0, summary.UpdatesAvailableCount);
        }
    }
}
