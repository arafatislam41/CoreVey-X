using System.Runtime.InteropServices;
using System.Text.Json;
using CoreVeyX.App.Services;
using CoreVeyX.Core.Analytics;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Parsers;
using CoreVeyX.Infrastructure.Diagnostics;
using CoreVeyX.Infrastructure.Hardware;
using Xunit;

namespace CoreVeyX.Tests;

public sealed class PhaseOneIdentityTests
{
    private static StorageDriveInfo Parse(int id, long count, int value = 100, int thresh = 0, string when = "")
    {
        var attr = new { id, name = "Synthetic", value, worst = value, thresh, when_failed = when,
            raw = new { value = count, @string = count.ToString() } };
        return SmartCtlJsonParser.ParseDriveInfo(JsonSerializer.Serialize(new
        {
            device = new { protocol = "ATA" }, model_name = "Demo HDD", rotation_rate = 7200,
            smart_status = new { passed = true }, ata_smart_attributes = new { table = new[] { attr } }
        }))!;
    }

    [Theory]
    [InlineData(9, "", false)]
    [InlineData(10, "", false)]
    [InlineData(10, "-", false)]
    [InlineData(11, "NOW", false)]
    [InlineData(11, "", true)]
    public void AtaThresholdAndFailureSignalsAgree(int value, string when, bool safe)
    {
        var disk = Parse(5, 0, value, 10, when);
        Assert.Equal(safe ? HealthState.Healthy : HealthState.Critical, Assert.Single(disk.SmartAttributes).Status);
        Assert.Equal(Assert.Single(disk.SmartAttributes).Status, disk.HealthState);
        Assert.Equal(safe, DriveBenchmarkSafetyPolicy.EvaluateDrive(disk).IsSafeToBenchmark);
        if (!safe)
        {
            Assert.DoesNotContain("SMART: Passed", disk.HealthSummary);
            Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(disk).IsHardBlockedCritical);
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(197)]
    [InlineData(198)]
    public void HighBitsCannotBecomeHealthyZero(int id)
    {
        foreach (var count in new[] { 1L << 32, (1L << 32) + 1, 98784641034L })
        {
            var disk = Parse(id, count);
            Assert.Equal(count, Assert.Single(disk.SmartAttributes).RawValue);
            Assert.Contains("unverified", disk.HealthSummary, StringComparison.OrdinalIgnoreCase);
            Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(disk).IsBlocked(requestOverride: true));
            Assert.Null(id == 5 ? disk.ReallocatedSectors : id == 197 ? disk.PendingSectors : disk.UncorrectableSectors);
        }
    }

    [Theory]
    [InlineData(10, HealthState.Warning)]
    [InlineData(11, HealthState.Critical)]
    public void PendingSectorBoundaryAgrees(long count, HealthState expected)
    {
        var d = Parse(197, count);
        Assert.Equal(expected, Assert.Single(d.SmartAttributes).Status);
        Assert.Equal(expected, d.HealthState);
        Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(d).IsHardBlockedCritical);
    }

    [Theory]
    [InlineData(1000204886016L, 1000202273280L)]
    [InlineData(256060514304L, 256052966400L)]
    public void WindowsCylinderRoundingRequiresCorroboratingSerial(long exact, long rounded)
    {
        var disk = WindowsDisk(0, "SER-REAL") with { CapacityBytes = rounded };
        var sample = Sample("SER-REAL") with { CapacityBytes = exact, SmartCtlDevicePath = "/dev/pd0" };
        Assert.Same(disk, Assert.Single(PhysicalDiskMatcher.Resolve([sample], [disk])).Disk);
        foreach (var bad in new[] { disk with { CapacityBytes = rounded + 512 },
            disk with { CapacityBytes = rounded - 8225280 }, disk with { SerialNumber = "N/A" },
            disk with { SerialNumber = "OTHER" } })
            Assert.Null(Assert.Single(PhysicalDiskMatcher.Resolve([sample], [bad])).Disk);
        Assert.Null(Assert.Single(PhysicalDiskMatcher.Resolve([sample], [disk, disk with { DiskIndex = 1 }])).Disk);
    }

    [Fact]
    public void OnlyExactAtaWordSwappedSerialMatchesAndAliasesCountAsDuplicates()
    {
        var hex = WindowsDisk(0, "44482D4431412020202020202020202020202020");
        var probe = Sample("HDD-A1");
        Assert.Same(hex, Assert.Single(PhysicalDiskMatcher.Resolve([probe], [hex])).Disk);
        Assert.Null(Assert.Single(PhysicalDiskMatcher.Resolve([Sample("HDD-A2")], [hex])).Disk);
        Assert.Null(Assert.Single(PhysicalDiskMatcher.Resolve([probe], [hex, WindowsDisk(1,"HDD-A1")])).Disk);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AbsentUsbLosesEligibilityEvenWhenOtherLiveSensorsRemain(bool empty)
    {
        var usb = WindowsDisk(2, "USB-SER-A") with { InterfaceBus = "USB", IdentityState = ReadingState.Verified,
            HealthState = HealthState.Healthy, DriveLetters = ["U:"], TemperatureC = 57 };
        var stale = Assert.Single(LibreHardwareMonitorService.MergeStorageWithLiveSensors(
            [usb], empty ? [] : [new(0, "SOME-DISK", "Twin", 28)]));
        Assert.Equal(ReadingState.Stale, stale.IdentityState);
        Assert.Empty(stale.DriveLetters);
        Assert.Null(stale.TemperatureC);
        Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(stale).IsBlocked(requestOverride: true));
        Assert.Empty(DriveIdentityResolver.HistoryCandidates([stale]));
        var fixedDisk = usb with { InterfaceBus = "SATA" };
        Assert.Same(fixedDisk, Assert.Single(LibreHardwareMonitorService.MergeStorageWithLiveSensors([fixedDisk], [])));
    }

    [Fact]
    public void VerifiedPhysicalPathRetainsUniqueWindowsSerialAndExternalBus()
    {
        var disk = WindowsDisk(1, "WIN-ONLY") with { InterfaceBus = "USB" };
        var smart = Sample("N/A") with { SmartCtlDevicePath = "/dev/pd1", InterfaceBus = "SATA" };
        var row = Assert.Single(SmartCtlDiagnosticsService.MergeSmartWithWindowsDrives([smart], [disk], false));
        Assert.Equal("WIN-ONLY", row.SerialNumber);
        Assert.Equal("USB", row.InterfaceBus);
        Assert.Same(row, Assert.Single(DriveIdentityResolver.HistoryCandidates([row])));
        var live = Assert.Single(LibreHardwareMonitorService.MergeStorageWithLiveSensors([row], [new(1,"WIN-ONLY","Twin",39)]));
        Assert.Equal(39, live.TemperatureC);
        Assert.Null(Assert.Single(PhysicalDiskMatcher.Resolve([smart], [disk, WindowsDisk(2,"WIN-ONLY")])).Disk);
        Assert.DoesNotContain(PhysicalDiskMatcher.Resolve([smart, Sample("WIN-ONLY")], [disk]), m => m.Disk != null);
    }

    [Fact]
    public void DuplicateNvmlIdentitiesCannotHideBehindPartialMatches()
    {
        var a = Card(null, 1);
        var b = Card(101, 1) with { AdapterAddress = null };
        var first = Limit(101, 1, 175) with { Uuid = null };
        var second = Limit(202, 8, 450) with { Uuid = null };
        Assert.Equal(ReadingState.Ambiguous, GpuIdentity.Resolve(a, [a], [first, second with { AdapterLuid = 101 }]).State);
        Assert.Equal(ReadingState.Ambiguous, GpuIdentity.Resolve(b, [b], [first, second with { Address = first.Address }]).State);
        Assert.Null(GpuIdentity.Resolve(Card(101,1), [Card(101,1), Card(202,1)], [first with { Address = null }]).Extra);
    }

    [Fact]
    public void PciOnlySessionKeyIsUniqueAndCannotMatchMissingDriverLuid()
    {
        var a = Card(null, 1);
        var b = Card(null, 8);
        Assert.NotNull(GpuIdentity.SessionKey(a,[a,b]));
        Assert.NotEqual(GpuIdentity.SessionKey(a,[a,b]), GpuIdentity.SessionKey(b,[a,b]));
        Assert.Null(GpuIdentity.SessionKey(a,[a,a]));
        Assert.Null(GpuIdentity.Driver(a,[a],[new("Twin","wrong",0,null)]));
        Assert.NotNull(GpuIdentity.Resolve(a,[a],[Limit(101,1,175)]).Key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(101L)]
    public void SameGpuSurvivesTransientMissingPollAndReplacementResets(long? luid)
    {
        var buffer = new LiveTelemetryRingBuffer(5);
        var a = Card(luid, 1) with { TemperatureC = 44 };
        buffer.Push(new HardwareSnapshot { Gpus = [a] });
        buffer.Push(new HardwareSnapshot());
        buffer.Push(new HardwareSnapshot { Gpus = [a with { TemperatureC = 46 }] });
        Assert.Equal(new double?[] { 44, null, 46 }, buffer.GpuTemp);
        buffer.Push(new HardwareSnapshot { Gpus = [Card(202, 8) with { TemperatureC = 70 }] });
        Assert.Equal(new double?[] { null, null, null, 70 }, buffer.GpuTemp);
    }

    [Fact]
    public void SingleUnidentifiedAdapterKeepsContinuousRoleSeriesUntilAmbiguous()
    {
        var buffer = new LiveTelemetryRingBuffer(5);
        var a = Card(null, 1) with { AdapterAddress = null };
        foreach (double temp in new[] { 50, 52, 54 })
            buffer.Push(new HardwareSnapshot { Gpus = [a with { TemperatureC = temp }] });
        Assert.Equal(new double?[] { 50, 52, 54 }, buffer.GpuTemp);
        buffer.Push(new HardwareSnapshot { Gpus = [a,a] });
        Assert.All(buffer.GpuTemp, Assert.Null);
    }

    [Fact]
    public void OpenAdapterUsesNativeAlignment()
    {
        var type = typeof(DisplayAdapterIdentity).GetNestedType("OpenAdapter", System.Reflection.BindingFlags.NonPublic)!;
        Assert.Equal(IntPtr.Size + 4, Marshal.OffsetOf(type, "Luid").ToInt32());
        Assert.Equal(IntPtr.Size == 8 ? 24 : 16, Marshal.SizeOf(type));
    }

    [Fact]
    public void Ata187WideValueIsFlaggedWithoutLosingCriticalBlock()
    {
        var drive = Parse(187, 98784641034);
        Assert.True(drive.HasUnverifiedCounters);
        Assert.Equal(98784641034, drive.MediaErrors);
        Assert.Equal(HealthState.Critical, drive.HealthState);
        Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(drive).IsHardBlockedCritical);
        Assert.False(Parse(187,uint.MaxValue).HasUnverifiedCounters);
    }

    [Fact]
    public void NvmlPciRespectsTerminatorDomainAndLegacyFallback()
    {
        var pci = new PciAddress(0xaf, 31, 7, 2);
        Assert.Equal(pci, NvmlNativeApi.ParsePciBusId("00000002:af:1F.7\0tail"u8));
        Assert.Null(NvmlNativeApi.ParsePciBusId("00000002:af:1F.7"u8));
        Assert.Null(NvmlNativeApi.ParsePciBusId("0000:01:20.0\0"u8));
        Assert.Null(NvmlNativeApi.ParsePciBusId("0000:01:00.8\0"u8));
        Assert.Null(NvmlNativeApi.ParsePciBusId("0000.01:00:0\0"u8));
        static int Legacy(nint _, byte[] data) { "0002:af:1F.7\0x"u8.CopyTo(data); return 0; }
        static int Current(nint _, byte[] data) { "00000000:01:00.0\0x"u8.CopyTo(data.AsSpan(36)); return 0; }
        Assert.Equal(pci, NvmlNativeApi.ReadPci(null, Legacy, 0));
        Assert.Equal(pci, NvmlNativeApi.ReadPci((_, _) => 3, Legacy, 0));
        Assert.Equal(new PciAddress(1,0,0), NvmlNativeApi.ReadPci(Current, Legacy, 0));
        Assert.Null(NvmlNativeApi.ReadPci((_, _) => 0, Legacy, 0));
        var a = Card(null,1);
        var b = a with { AdapterAddress = new(1,0,0,2) };
        var probe = Limit(101,1,175) with { Address = b.AdapterAddress };
        Assert.Null(GpuIdentity.Resolve(a,[a,b],[probe]).Extra);
        Assert.Same(probe, GpuIdentity.Resolve(b,[a,b],[probe]).Extra);
        Assert.NotEqual(GpuIdentity.SessionKey(a,[a,b]), GpuIdentity.SessionKey(b,[a,b]));
    }

    [Fact]
    public void NvmlLuidRequiresSuccessfulNonzeroAdapterId()
    {
        static int NoMask(nint device, out long id, out uint mask)
        {
            mask = 0;
            id = device;
            return device < 0 ? 1 : 0;
        }
        Assert.Equal(45L, NvmlNativeApi.ReadLuid(NoMask,45));
        Assert.Null(NvmlNativeApi.ReadLuid(NoMask,0));
        Assert.Null(NvmlNativeApi.ReadLuid(NoMask,-1));
        Assert.Null(NvmlNativeApi.ReadLuid(null,1));
    }

    [Fact]
    public void HistorySampleExcludesUnverifiedStorageAndSeparatesPrimaryAdapters()
    {
        var history = new HistorySampler();
        var disk = WindowsDisk(0,"A") with { TemperatureC = 39, IdentityState = ReadingState.Verified };
        var other = WindowsDisk(1,"B") with { TemperatureC = 90 };
        foreach (var state in Enum.GetValues<ReadingState>().Where(s => s != ReadingState.Verified))
        {
            var bad = other with { IdentityState = state };
            var s = new HardwareSnapshot { StorageDrives = [bad] };
            Assert.Null(history.Create(s).MaxStorageTempC);
            Assert.Equal(39, history.Create(s with { StorageDrives = [bad,disk] }).MaxStorageTempC);
        }
        var a = Card(101,1) with { TemperatureC = 44 };
        var b = Card(202,8) with { TemperatureC = 77 };
        var snapshot = new HardwareSnapshot { StorageDrives = [disk,disk], Gpus = [a,b] };
        var first = history.Create(snapshot);
        Assert.Null(first.MaxStorageTempC);
        Assert.Equal(44, first.GpuTempC);
        var switched = snapshot with { Gpus = [b,a] };
        Assert.Null(history.Create(switched).GpuTempC);
        Assert.Equal(77, history.Create(switched).GpuTempC);
        Assert.Null(history.Create(snapshot with { Gpus = [a,a] }).GpuTempC);
    }

    [Fact]
    public void ReusedPciSlotStartsNewStatisticsWithoutExposingPersistentIdentity()
    {
        var tracker = new PciSessionTracker();
        var a = Card(null, 1);
        var probe = Limit(null,1,175) with { Uuid = "PRIVATE-GPU-A" };
        string? Key(params NvmlGpuExtraInfo[] extras) => tracker.Observe(a, GpuIdentity.Resolve(a,[a],extras));
        var original = Key(probe);
        Assert.NotNull(original);
        Assert.Equal(original, Key());
        Assert.Equal(original, Key(probe with { Uuid = "private-gpu-a" }));
        var replacement = Key(probe with { Uuid = "PRIVATE-GPU-B" });
        Assert.NotEqual(original, replacement);
        Assert.Equal(replacement, Key());
        Assert.DoesNotContain("PRIVATE", replacement);
        var buffer = new LiveTelemetryRingBuffer(5);
        void Push(string? key, double temperature) => buffer.Push(new HardwareSnapshot { Gpus = [a with
        {
            TemperatureC = temperature,
            ExternalPowerLimit = new(key, "power-limit", "NVML", null, DateTime.UtcNow, "W", "test", 175, ReadingState.Verified)
        }] });
        Push(original, 44);
        Push(replacement, 65);
        Assert.Equal(new double?[] { null, 65 }, buffer.GpuTemp);
    }

    [Fact]
    public void MissingGpuCannotBridgeTwoAnonymousObservations()
    {
        var buffer = new LiveTelemetryRingBuffer(4);
        var a = Card(null,1) with { AdapterAddress = null, TemperatureC = 50 };
        buffer.Push(new HardwareSnapshot { Gpus = [a] });
        buffer.Push(new HardwareSnapshot());
        buffer.Push(new HardwareSnapshot { Gpus = [a with { TemperatureC = 54 }] });
        Assert.Equal(new double?[] { null, null, 54 }, buffer.GpuTemp);
    }

    [Fact]
    public void ProviderCapacityCheckDoesNotWidenOrdinaryTolerance()
    {
        const long bytes = 1000204886016L;
        const long chs = 1000202273280L;
        Assert.True(PhysicalDiskMatcher.CompatibleCapacity("HDD-A1", chs, "HDD-A1", bytes));
        Assert.True(PhysicalDiskMatcher.CompatibleCapacity("44482D4431412020202020202020202020202020", chs, "HDD-A1", bytes));
        Assert.True(PhysicalDiskMatcher.CompatibleCapacity("", bytes - 1048576, "", bytes));
        Assert.False(PhysicalDiskMatcher.CompatibleCapacity("A", bytes - 1048577, "A", bytes));
        Assert.False(PhysicalDiskMatcher.CompatibleCapacity("A", bytes, "A", chs));
        Assert.False(PhysicalDiskMatcher.CompatibleCapacity("A", chs, "A", bytes + 1));
        Assert.False(PhysicalDiskMatcher.CompatibleCapacity("A", chs, "B", bytes));
        Assert.False(PhysicalDiskMatcher.CompatibleCapacity("A", chs, "", bytes));
        Assert.False(PhysicalDiskMatcher.CompatibleCapacity("A", chs, "A", 2000000000000L));
    }

    [Fact]
    public void StaleRemovableCannotBeResurrectedByLaterSensorOnlyPoll()
    {
        var disk = WindowsDisk(1, "DISK-USB") with { MediaKind = StorageMediaKind.Removable,
            IdentityState = ReadingState.Verified, HealthState = HealthState.Healthy };
        var stale = Assert.Single(LibreHardwareMonitorService.MergeStorageWithLiveSensors([disk], []));
        var next = Assert.Single(LibreHardwareMonitorService.MergeStorageWithLiveSensors([stale], [new(1,"DISK-USB","Twin",25)]));
        Assert.Equal(ReadingState.Stale, next.IdentityState);
        Assert.Empty(next.DriveLetters);
        Assert.True(DriveBenchmarkSafetyPolicy.EvaluateByPhysicalDiskNumbers("test",[1],[next]).IsBlocked(true));
        Assert.Empty(DriveIdentityResolver.HistoryCandidates([next]));
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    public void NegativeAta187IsUnverifiedAndCannotPassBenchmarkPolicy(long raw)
    {
        var drive = Parse(187, raw);
        var row = Assert.Single(drive.SmartAttributes);
        Assert.Equal(raw, row.RawValue);
        Assert.True(drive.HasUnverifiedCounters);
        Assert.Null(drive.MediaErrors);
        Assert.Equal(HealthState.Warning, row.Status);
        Assert.Equal(HealthState.Warning, drive.HealthState);
        Assert.Equal(CrystalDiskHealthStatus.Caution, drive.CrystalHealthStatus);
        Assert.DoesNotContain("SMART: Passed", drive.HealthSummary);
        Assert.Contains("unverified", drive.HealthSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(drive.SmartWarnings, warning => warning.Contains("0xBB"));
        var score = HealthScoreCalculator.Evaluate(new HardwareSnapshot
        {
            Cpu = new CpuMetrics { PackageTemperatureC = 35.3 }, StorageDrives = [drive]
        });
        Assert.True(score.OverallScore is < 100);
        var gate = DriveBenchmarkSafetyPolicy.EvaluateDrive(drive);
        Assert.False(gate.IsSafeToBenchmark);
        Assert.False(gate.CanOverride);
        Assert.True(gate.IsBlocked(requestOverride: true));
    }

    [Fact]
    public void NegativeAta187DoesNotHideThresholdFailureOrInvalidateZero()
    {
        var failed = Parse(187, -1, 10, 10);
        Assert.True(failed.HasUnverifiedCounters);
        Assert.Equal(HealthState.Critical, failed.HealthState);
        Assert.Equal(HealthState.Critical, Assert.Single(failed.SmartAttributes).Status);
        Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(failed).IsHardBlockedCritical);
        var zero = Parse(187, 0);
        Assert.False(zero.HasUnverifiedCounters);
        Assert.Equal(0L, zero.MediaErrors);
        Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(zero).IsSafeToBenchmark);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(8, true)]
    public void TransientMissingPciDoesNotEraseLastAddressForSameLuid(int lastBus, bool changed)
    {
        var history = new HistorySampler();
        var chart = new LiveTelemetryRingBuffer(5);
        double? Push(GpuMetrics card)
        {
            var snapshot = new HardwareSnapshot { Gpus = [card] };
            chart.Push(snapshot);
            return history.Create(snapshot).GpuTempC;
        }
        var a = Card(101, 1);
        Assert.Equal(44, Push(a with { TemperatureC = 44 }));
        Assert.Equal(45, Push(a with { AdapterAddress = null, TemperatureC = 45 }));
        var next = Card(101, (uint)lastBus);
        var value = Push(next with { TemperatureC = 46 });
        Assert.Equal(changed ? null : (double?)46, value);
        Assert.Equal(changed ? new double?[] { null, null, 46 } : new double?[] { 44, 45, 46 }, chart.GpuTemp);
        Assert.Equal(47, Push(next with { TemperatureC = 47 }));
    }

    [Fact]
    public void PriorPciAddressIsForgottenWhenLuidChangesWhileAddressIsMissing()
    {
        var chart = new LiveTelemetryRingBuffer(5);
        var replacement = Card(202, 8);
        chart.Push(new HardwareSnapshot { Gpus = [Card(101, 1) with { TemperatureC = 44 }] });
        chart.Push(new HardwareSnapshot { Gpus = [replacement with { AdapterAddress = null, TemperatureC = 52 }] });
        chart.Push(new HardwareSnapshot { Gpus = [replacement with { TemperatureC = 53 }] });
        Assert.Equal(new double?[] { null, 52, 53 }, chart.GpuTemp);
    }

    private static StorageDriveInfo WindowsDisk(int index, string serial) => new()
    {
        DiskIndex = index, DeviceId = $@"\\.\PhysicalDrive{index}", DriveLetters = [index == 0 ? "X:" : "Y:"],
        Model = "Twin", SerialNumber = serial, MediaKind = StorageMediaKind.Hdd, CapacityBytes = 500_000_000_000
    };

    private static StorageDriveInfo Sample(string serial) => new()
    {
        DiskIndex = 0, DeviceId = @"\\.\PhysicalDrive0", SmartCtlDevicePath = "/dev/sdb",
        Model = "Twin", SerialNumber = serial, SmartOverallPassed = true, MediaKind = StorageMediaKind.Hdd,
        HealthState = HealthState.Healthy, CapacityBytes = 500_000_000_000
    };

    [Theory]
    [InlineData("N/A","HDD-A","HDD-B")]
    [InlineData("HDD-Z","HDD-A","HDD-B")]
    [InlineData("HDD-A","HDD-A","HDD-A")]
    [InlineData("UNKNOWN","UNKNOWN","UNKNOWN")]
    public void StandbyTwinMustNotBorrowSample(string sample, string a, string b)
    {
        var rows = SmartCtlDiagnosticsService.MergeSmartWithWindowsDrives(
            [Sample(sample)], [WindowsDisk(0, a), WindowsDisk(1, b)], true);
        var unattached = Assert.Single(rows, r => r.SmartCtlDevicePath == "/dev/sdb");
        Assert.Empty(unattached.DriveLetters);
        Assert.True(unattached.DiskIndex < 0);
        Assert.True(DriveBenchmarkSafetyPolicy.Evaluate("X:", rows).IsBlocked(requestOverride: true));
        Assert.False(DriveBenchmarkSafetyPolicy.EvaluateByPhysicalDiskNumbers("test", [0], rows).IsSafeToBenchmark);
    }

    [Fact]
    public void DuplicatePhysicalTargetsCannotPass()
    {
        var disk = WindowsDisk(0, "HDD-A") with { HealthState = HealthState.Healthy, SmartOverallPassed = true };
        Assert.False(DriveBenchmarkSafetyPolicy.EvaluateByPhysicalDiskNumbers("test", [0], [disk,disk]).IsSafeToBenchmark);
        Assert.False(DriveBenchmarkSafetyPolicy.Evaluate("X:", [disk,disk]).IsSafeToBenchmark);
    }

    [Fact]
    public void TemperatureAndSandForceExceptionsRemainProtocolSpecific()
    {
        var temperature = Parse(194, 34, 10, 50);
        Assert.Equal(HealthState.Healthy, Assert.Single(temperature.SmartAttributes).Status);
        Assert.NotEqual(HealthState.Critical, temperature.HealthState);
        const string json = """
            {"device":{"protocol":"ATA"},"model_name":"Synthetic SSD","rotation_rate":0,
             "smart_status":{"passed":true},"ata_smart_attributes":{"table":[
             {"id":1,"name":"Raw_Read_Error_Rate","value":0,"thresh":6,"raw":{"value":0}},
             {"id":231,"name":"SSD_Life_Left","value":98,"thresh":1,"raw":{"value":98}}]}}
            """;
        var ssd = SmartCtlJsonParser.ParseDriveInfo(json)!;
        Assert.Equal(CrystalDiskSsdVendor.SandForce, ssd.VendorSchema);
        Assert.Equal(HealthState.Healthy, ssd.SmartAttributes[0].Status);
        Assert.NotEqual(HealthState.Critical, ssd.HealthState);
    }

    [Fact]
    public void SyntheticParserIndexIsNeverEvidenceOfPhysicalMapping()
    {
        const string body = """
            {"device":{"protocol":"ATA"},"model_name":"Twin","rotation_rate":7200,
             "smart_status":{"passed":true},"user_capacity":{"bytes":500000000000}}
            """;
        var sample = SmartCtlJsonParser.ParseDriveInfo(body,0)!;
        var disk = WindowsDisk(0,"N/A");
        Assert.Null(Assert.Single(PhysicalDiskMatcher.Resolve([sample],[disk])).Disk);
    }

    [Fact]
    public void UniqueSerialFollowsReorderedDrivesButConflictsDoNot()
    {
        var a = WindowsDisk(0, "HDD-A");
        var b = WindowsDisk(1, "HDD-B");
        var probe = Sample("hdd-b");
        foreach (var disks in new[] { new[] { a, b }, new[] { b, a } })
        {
            var linked = SmartCtlDiagnosticsService.MergeSmartWithWindowsDrives([probe], disks, true);
            Assert.Equal("Y:", Assert.Single(Assert.Single(linked, d => d.IdentityState == ReadingState.Verified).DriveLetters));
            Assert.True(DriveBenchmarkSafetyPolicy.EvaluateByPhysicalDiskNumbers("test", [1], linked).IsSafeToBenchmark);
            Assert.False(DriveBenchmarkSafetyPolicy.EvaluateByPhysicalDiskNumbers("test", [1,0], linked).CanOverride);
            Assert.Equal("hdd-b", Assert.Single(DriveIdentityResolver.HistoryCandidates(linked)).SerialNumber);
        }
        foreach (var bad in new[] { probe with { SmartCtlDevicePath = "/dev/pd0" },
            probe with { CapacityBytes = 1024 }, probe with { MediaKind = StorageMediaKind.NvmeSsd } })
        {
            var result = PhysicalDiskMatcher.Resolve([bad], [a, b with { InterfaceBus = "SATA" }]);
            Assert.Equal(ReadingState.Conflict, Assert.Single(result).State);
        }
    }

    [Fact]
    public void RepeatedSampleAndReusedWindowsNumberCannotBind()
    {
        var a = WindowsDisk(0, "HDD-A");
        var sample = Sample("HDD-A");
        Assert.All(PhysicalDiskMatcher.Resolve([sample,sample], [a]), r => Assert.Null(r.Disk));
        Assert.Null(Assert.Single(PhysicalDiskMatcher.Resolve([sample], [a,a])).Disk);
        var impostor = sample with { SerialNumber = "HDD-B", SmartCtlDevicePath = "/dev/pd0" };
        Assert.All(PhysicalDiskMatcher.Resolve([sample,impostor], [a]), r => Assert.Null(r.Disk));
    }

    [Fact]
    public void ExplicitWindowsPathRequiresCorroborationAndDoesNotCreateHistoryWithoutSerial()
    {
        var disk = WindowsDisk(1, "N/A");
        var sample = Sample("N/A") with { SmartCtlDevicePath = "/dev/pd1" };
        Assert.Equal(ReadingState.Verified, Assert.Single(PhysicalDiskMatcher.Resolve([sample], [disk])).State);
        Assert.Empty(DriveIdentityResolver.HistoryCandidates([disk]));
        Assert.Null(Assert.Single(PhysicalDiskMatcher.Resolve([sample with { CapacityBytes = null }], [disk])).Disk);
        Assert.Null(Assert.Single(PhysicalDiskMatcher.Resolve([sample with { SmartCtlDevicePath = "/dev/sdb" }], [disk])).Disk);
    }

    [Fact]
    public void DuplicateSerialCannotLinkHistoryOrOverrideUnverifiedData()
    {
        var a = WindowsDisk(0, "DUP-0001");
        var b = WindowsDisk(1, "dup-0001");
        Assert.Empty(DriveIdentityResolver.HistoryCandidates([a,b]));
        var rows = SmartCtlDiagnosticsService.MergeSmartWithWindowsDrives([Sample("DUP-0001")], [a,b], true);
        var mounted = rows.Where(d => d.DiskIndex >= 0).ToArray();
        Assert.Equal(2, mounted.Length);
        Assert.NotEqual(DriveIdentityResolver.ComputeStableDriveUid(mounted[0]), DriveIdentityResolver.ComputeStableDriveUid(mounted[1]));
        Assert.Empty(DriveIdentityResolver.HistoryCandidates(rows));
        var unresolved = DriveBenchmarkSafetyPolicy.EvaluateByPhysicalDiskNumbers("test", [0], rows);
        Assert.False(unresolved.CanOverride);
        Assert.False(DriveBenchmarkSafetyPolicy.EvaluateDrive(Parse(5, 1L << 32)).CanOverride);
    }

    [Fact]
    public void MultiExtentWarningCannotHideLaterHardBlock()
    {
        var a = WindowsDisk(0, "HDD-A") with { HealthState = HealthState.Warning };
        var b = WindowsDisk(1, "HDD-B") with { HealthState = HealthState.Critical };
        Assert.False(DriveBenchmarkSafetyPolicy.EvaluateDrive(a).IsBlocked(requestOverride: true));
        var result = DriveBenchmarkSafetyPolicy.EvaluateByPhysicalDiskNumbers("test", [0,1], [a,b]);
        Assert.True(result.IsHardBlockedCritical);
        Assert.False(result.CanOverride);
    }

    [Fact]
    public void RepluggedBridgeCannotInheritCachedTelemetryOrIdentity()
    {
        var captured = DateTime.UtcNow.AddMinutes(-3);
        var disk = WindowsDisk(0, "HDD-A") with { TemperatureC = 60, HealthState = HealthState.Healthy,
            SmartTemperature = new("disk-0","temperature","test","1",captured,"C","SMART",60,ReadingState.Verified) };
        var stale = Assert.Single(LibreHardwareMonitorService.MergeStorageWithLiveSensors([disk], [new(0,"HDD-B","Twin",22)]));
        Assert.Equal(ReadingState.Stale, stale.IdentityState);
        Assert.Equal(captured, stale.SmartTemperature!.CapturedUtc);
        Assert.Null(stale.TemperatureC);
        Assert.Empty(stale.DriveLetters);
        Assert.False(DriveBenchmarkSafetyPolicy.EvaluateDrive(stale).IsSafeToBenchmark);
        Assert.Empty(DriveIdentityResolver.HistoryCandidates([stale]));
    }

    private static GpuMetrics Card(long? luid, uint bus) => new()
    {
        Vendor = "NVIDIA", Name = "Demo Twin", AdapterLuid = luid, AdapterAddress = new(bus, 0, 0)
    };
    private static NvmlGpuExtraInfo Limit(long? luid, uint bus, double watts) =>
        new("Demo Twin", watts, 3, 4, 8, 16, false, false, "nominal", luid, new(bus,0,0), $"UUID-{bus}");

    [Fact]
    public void ReversedIdenticalGpuNamesFollowLuidAndPci()
    {
        var a = Card(101,1);
        var b = Card(202,8);
        var sources = new[] { Limit(202,8,450), Limit(101,1,175) };
        Assert.Equal(175, GpuIdentity.Resolve(a,[a,b],sources).Extra!.PowerLimitWatts);
        Assert.Equal(450, GpuIdentity.Resolve(b,[a,b],sources).Extra!.PowerLimitWatts);
        Assert.Equal("driver-a", GpuIdentity.Driver(a,[a,b],[new("Twin","driver-b",0,202),new("Twin","driver-a",0,101)]));
        Assert.Null(GpuIdentity.Driver(a,[a,a],[new("Twin","driver-b",0,101)]));
        Assert.NotEqual(GpuIdentity.SessionKey(a,[a,b]), GpuIdentity.SessionKey(b,[a,b]));
        Assert.Equal(GpuIdentity.SessionKey(a,[a,b]),GpuIdentity.SessionKey(a,[b,a]));
    }

    [Fact]
    public void GpuMissingOrContradictoryEvidenceNeverFallsBackToOrdinal()
    {
        var a = Card(101,1);
        var b = Card(202,8);
        var n = Limit(101,1,175);
        Assert.Null(GpuIdentity.Resolve(a,[a,b],[n with { Address = null, AdapterLuid = null }]).Extra);
        Assert.Equal(ReadingState.Conflict,GpuIdentity.Resolve(a,[a,b],[Limit(101,7,175)]).State);
        Assert.Null(GpuIdentity.Resolve(a,[a,b],[n,n]).Extra);
        Assert.Null(GpuIdentity.Resolve(a,[a,a],[n]).Extra);
        Assert.Null(GpuIdentity.Resolve(a,[a,b],[n,Limit(202,8,450) with { Uuid = n.Uuid }]).Extra);
        Assert.Null(GpuIdentity.Resolve(a,[a,b],[Limit(202,1,450)]).Extra);
        Assert.Null(GpuIdentity.Resolve(a with { Vendor = "AMD" },[a],[n]).Extra);
        Assert.Same(n, GpuIdentity.Resolve(a with { AdapterLuid = null },[a with { AdapterLuid = null }],[n]).Extra);
    }

    [Fact]
    public void ReorderedPrimaryGpuLeavesGapInLiveSeries()
    {
        var buffer = new CoreVeyX.App.Services.LiveTelemetryRingBuffer(5);
        var a = Card(101,1) with { TemperatureC = 44 };
        var b = Card(202,8) with { TemperatureC = 71 };
        buffer.Push(new HardwareSnapshot { Gpus = [a,b] });
        buffer.Push(new HardwareSnapshot { Gpus = [b,a] });
        Assert.Null(buffer.GpuTemp[0]);
        Assert.Equal(71, buffer.GpuTemp[1]);
    }

    [Fact]
    public void UnverifiedDriveCannotPassInspectionOrGenerateMisattributedAlerts()
    {
        var disk = WindowsDisk(0, "EXAMPLE123") with { IdentityState = ReadingState.Conflict,
            TemperatureC = 88, HealthSummary = "Identity conflict", HealthState = HealthState.Healthy };
        var snapshot = new HardwareSnapshot { StorageDrives = [disk] };
        var report = PcInspectionEvaluator.Evaluate(snapshot, new HardwareInventory());
        var item = Assert.Single(report.Components, c => c.Category == "Storage Drive");
        Assert.Equal(InspectionComponentStatus.NotAvailable, item.Status);
        Assert.DoesNotContain("normal bounds", item.Recommendation);
        Assert.NotEqual(HealthState.Healthy, HealthScoreCalculator.Evaluate(snapshot).StorageState);
        var alerts = new AlertEvaluator();
        var rule = new AlertRule { Metric = AlertMetricType.StorageTemperatureC, WarningThreshold = 48, CriticalThreshold = 60 };
        Assert.Empty(alerts.Evaluate(snapshot, [rule]));
        var resolved = disk with { IdentityState = ReadingState.Verified };
        Assert.Single(alerts.Evaluate(snapshot with { StorageDrives = [resolved] }, [rule]));
        Assert.DoesNotContain(new HardwareFailureWarningEngine().Evaluate(snapshot), w => w.ComponentName.Contains(disk.Model));
    }

    [Fact]
    public void HealthTableDoesNotLabelAThresholdFailurePassed()
    {
        var drive = Parse(5, 0, 10, 10);
        Assert.True(drive.SmartOverallPassed);
        var row = CoreVeyX.App.ViewModels.DriveDisplayRow.FromDrive(drive, TemperatureUnit.Celsius);
        Assert.Equal("Critical", row.SmartStatusDisplay);
        var unknown = CoreVeyX.App.ViewModels.DriveDisplayRow.FromDrive(
            drive with { IdentityState = ReadingState.Ambiguous, DiskIndex = -1 }, TemperatureUnit.Celsius);
        Assert.Equal("Unverified", unknown.SmartStatusDisplay);
        Assert.Contains("Unassigned", unknown.ModelDisplay);
    }

    [Fact]
    public async Task ExportDistinguishesUnresolvedIdentityAndRedactsSamples()
    {
        var disk = WindowsDisk(0,"SIMULATED-SERIAL") with { IdentityState = ReadingState.Ambiguous };
        var snapshot = new HardwareSnapshot { StorageDrives = [disk], UnassignedSmartSamples = [Sample("SIMULATED-EXTRA")] };
        var path = Path.Combine(Path.GetTempPath(), $"cvx-phase1-{Guid.NewGuid():N}.csv");
        try
        {
            await new CoreVeyX.Core.Export.ReportExportService().ExportSnapshotCsvAsync(path,snapshot,new HardwareInventory());
            var csv = await File.ReadAllTextAsync(path);
            Assert.Contains("Ambiguous", csv);
            Assert.DoesNotContain("SIMULATED-", csv);
            Assert.Empty(CoreVeyX.Core.Export.ReportPrivacyRedactor.RedactSnapshot(snapshot,true).UnassignedSmartSamples);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void StableDriveSurvivesReorderingButNoLetterOrIndexCanRestoreAmbiguity()
    {
        var original = WindowsDisk(0,"DISK-MAIN");
        var relocated = WindowsDisk(1,"DISK-MAIN");
        var twin = WindowsDisk(0,"DISK-OTHER");
        Assert.Equal(DriveIdentityResolver.ComputeStableDriveUid(original),DriveIdentityResolver.ComputeStableDriveUid(relocated));
        var rows = new[] { twin, relocated }.Select(d =>
            CoreVeyX.App.ViewModels.DriveDisplayRow.FromDrive(d,TemperatureUnit.Celsius)).ToList();
        Assert.Same(rows[1],CoreVeyX.App.ViewModels.DriveDisplayRow.Reselect(rows,original));
        Assert.Null(CoreVeyX.App.ViewModels.DriveDisplayRow.Reselect([rows[0]],original));
    }
}
