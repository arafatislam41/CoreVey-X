using System.Text;
using System.Text.Json;
using CoreVeyX.App.ViewModels;
using CoreVeyX.Core.Analytics;
using CoreVeyX.Core.Diagnostics;
using CoreVeyX.Core.Export;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Parsers;
using CoreVeyX.Infrastructure.Diagnostics;
using CoreVeyX.Infrastructure.Hardware;
using Xunit;

namespace CoreVeyX.Tests;

// Phase 2 review and follow-up cases. Synthetic inputs only. No device, driver or database access.
public sealed class PhaseTwoReviewTests
{
    private static StorageDriveInfo Nvme() => new()
    {
        DiskIndex = 0, DeviceId = @"\\.\PhysicalDrive0", SerialNumber = "SYNTHETIC-001",
        MediaKind = StorageMediaKind.NvmeSsd, InterfaceBus = "NVMe", CapacityBytes = 1L << 40,
        TemperatureC = 39, MediaErrors = 0, CriticalWarningFlags = 0, HealthState = HealthState.Healthy,
        SmartOverallPassed = true, SmartSource = "Smartmontools (smartctl)", IdentityState = ReadingState.Verified
    };

    [Theory]
    [InlineData("flag")]
    [InlineData("partial")]
    [InlineData("severity")]
    [InlineData("self-test")]
    public void A01_ContradictorySmartSourcesBlockBothOrders(string difference)
    {
        var good = Nvme();
        var bad = difference switch
        {
            "flag" => good with { CriticalWarningFlags = 1, HealthState = HealthState.Critical },
            "partial" => good with { TemperatureC = null, MediaErrors = 5, HealthState = HealthState.Critical },
            "severity" => good with { HealthState = HealthState.Critical },
            _ => good with { SmartOverallPassed = false, HealthState = HealthState.Critical }
        };
        if (difference == "partial") good = good with { MediaErrors = null };
        foreach (var (a, b) in new[] { (bad, good), (good, bad) })
        {
            var combined = SmartCtlDiagnosticsService.ReconcileNvme(a, b with { SmartSource = "Native NVMe" });
            Assert.Equal(ReadingState.Conflict, combined.IdentityState);
            Assert.Equal(HealthState.Critical, combined.HealthState);
            Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(combined).IsBlocked(true));
            Assert.Empty(DriveIdentityResolver.HistoryCandidates([combined]));
            Assert.Equal(new[] { a.MediaErrors, b.MediaErrors }, combined.SourceObservations.Select(o => o.MediaErrors));
            Assert.Equal(new[] { a.CriticalWarningFlags, b.CriticalWarningFlags }, combined.SourceObservations.Select(o => o.CriticalWarningFlags));
            Assert.Equal(new[] { a.SmartOverallPassed, b.SmartOverallPassed }, combined.SourceObservations.Select(o => o.SmartOverallPassed));
            Assert.Equal(new[] { a.HealthState, b.HealthState }, combined.SourceObservations.Select(o => o.HealthState));
        }
    }

    [Fact]
    public void A01_OrdinaryWindowsReliabilityCountersAreNotNvmeMediaErrors()
    {
        var windows = Nvme() with { SmartSource = "Windows Storage Reliability API", MediaErrors = 2, TemperatureC = 35 };
        var result = SmartCtlDiagnosticsService.ReconcileNvme(windows, Nvme());
        Assert.Equal(ReadingState.Verified, result.IdentityState);
        Assert.Equal(0, result.MediaErrors);
        Assert.Equal(2, result.SourceObservations[0].MediaErrors);
    }

    [Fact]
    public void A01_ThresholdConflictsAndUnrelatedSourcesCannotEraseOrTransferFaults()
    {
        var clean = Nvme();
        foreach (var suspect in new[] {
            clean with { AvailableSparePercent = 5, AvailableSpareThresholdPercent = 10 },
            clean with { WearLevelUsedPercent = 90 }, clean with { HasUnverifiedCounters = true },
            clean with { CriticalWarningFlags = 1 }, clean with { MediaErrors = 3 } })
        {
            foreach (var (a, b) in new[] { (clean, suspect), (suspect, clean) })
            {
                var merged = SmartCtlDiagnosticsService.ReconcileNvme(a, b with { SmartSource = "Native NVMe" });
                Assert.Equal(ReadingState.Conflict, merged.IdentityState);
                Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(merged).IsBlocked(true));
                Assert.Equal(b.AvailableSparePercent, merged.SourceObservations[1].AvailableSparePercent);
                Assert.Equal(b.WearLevelUsedPercent, merged.SourceObservations[1].WearLevelUsedPercent);
                Assert.Equal(b.HasUnverifiedCounters, merged.SourceObservations[1].HasUnverifiedCounters);
            }
        }
        var other = clean with { SerialNumber = "OTHER-DEVICE", HealthState = HealthState.Critical, CriticalWarningFlags = 1 };
        var conflict = SmartCtlDiagnosticsService.ReconcileNvme(clean, other);
        Assert.Equal(ReadingState.Conflict, conflict.IdentityState);
        Assert.Equal(HealthState.Unknown, conflict.HealthState);
        Assert.Equal(0, conflict.CriticalWarningFlags);
        Assert.Equal(1, conflict.SourceObservations[1].CriticalWarningFlags);
    }

    [Fact]
    public async Task A02_SnapshotCsvFiltersDynamicMetricAndUnit()
    {
        var sample = new HardwareSnapshot
        {
            Gpus = [new() { ExternalPowerLimit = new(null, "power", "test", null, DateTime.UnixEpoch,
                @"C:/Users/UnitSecret/W", "test", 40, ReadingState.Verified) }],
            StorageDrives = [Nvme() with { InterfaceBus = "USB (SCSI)", MediaKind = StorageMediaKind.Hdd,
                SmartAttributes = [new(0x84, "serial=Metric/Secret", null, null, null, 1, "1", HealthState.Critical)] }]
        };
        var file = Path.Combine(Path.GetTempPath(), $"cvx-{Guid.NewGuid():N}.csv");
        try
        {
            foreach (bool redact in new[] { false, true })
            {
                await new ReportExportService().ExportSnapshotCsvAsync(file, sample, new(), redact);
                string csv = await File.ReadAllTextAsync(file);
                Assert.Equal(!redact, csv.Contains("UnitSecret"));
                Assert.Equal(!redact, csv.Contains("Metric/Secret"));
            }
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task A02_LabelledValuesAlsoRedactBareAliasesAcrossBothRuns()
    {
        var first = new DiagnosticRunRecord { EngineName = "workstation45", Notes = "serial='X9/47 Blue'" };
        var second = new DiagnosticRunRecord { Notes = "host=workstation45", ToolDisplayName = "X9/47 Blue" };
        var file = Path.Combine(Path.GetTempPath(), $"cvx-{Guid.NewGuid():N}.json");
        try
        {
            await new ReportExportService().ExportDiagnosticRunJsonAsync(file, first, second, true);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(file));
            Assert.Equal("[REDACTED-HOST]", json.RootElement.GetProperty("Run").GetProperty("EngineName").GetString());
            Assert.Equal("[REDACTED-SERIAL]", json.RootElement.GetProperty("PreviousRun").GetProperty("ToolDisplayName").GetString());
            Assert.Equal("workstation45", first.EngineName);
            Assert.Equal("X9/47 Blue", second.ToolDisplayName);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("html")]
    public async Task A07_SnapshotLearnsHostAliasesAcrossFieldsBeforeFormatting(string format)
    {
        const string alias = "ws-alias-88";
        var sample = new HardwareSnapshot
        {
            Health = new() { Headline = @"C:\Users\Sample/mix\x.txt host=ws-alias-88 mac=11:22:33:44:55:66" },
            Cpu = new() { Name = "CPU WS-ALIAS-88" },
            Gpus = [new() { Name = "GPU ws-alias-88" }]
        };
        var inventory = new HardwareInventory { ComputerName = "WS-OTHER-99" };
        var file = Path.Combine(Path.GetTempPath(), $"cvx-{Guid.NewGuid():N}.{format}");
        var service = new ReportExportService();
        try
        {
            foreach (bool redact in new[] { true, false })
            {
                if (format == "csv") await service.ExportSnapshotCsvAsync(file, sample, inventory, redact);
                else await service.ExportHtmlReportAsync(file, sample, inventory, [], [], [], TemperatureUnit.Celsius, redact);
                var text = await File.ReadAllTextAsync(file);
                if (redact)
                {
                    Assert.DoesNotContain(alias, text, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("GPU [REDACTED-HOST]", text);
                }
                else Assert.Contains("GPU ws-alias-88", text);
            }
            Assert.Equal("GPU ws-alias-88", sample.Gpus[0].Name);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void A08_TechnicalBusNameDoesNotExemptExplicitOrLongerHostNames()
    {
        static string Clean(string text, string? host = null) => ReportPrivacyRedactor.RedactFreeText(text, host, true);
        Assert.Equal("HOST-BUS [REDACTED-SERIAL]", Clean("HOST-BUS SN-850X"));
        Assert.Equal("host=[REDACTED-HOST]", Clean("host=HOST-BUS"));
        Assert.Equal("[REDACTED-HOST]", Clean("HOST-BUS", "HOST-BUS"));
        Assert.Equal("[REDACTED-HOST]", Clean("HOST-BUS-02"));
        Assert.Equal("[REDACTED-HOST]", Clean("HOST-BUS.example"));
    }

    private const string Serial = "SN-PRIVATE-9999";
    private const string Host = "HOST-SECRET-99";
    private const string Payload = "বাংলা host=HOST-SECRET-99 serial=\"SN-QUOTED-8888\" serial=SN-SLASH/1234 " +
        @"C:/Users/ForwardSlashUser/a C:\Users\BackslashUser\b AA:BB:CC:DD:EE:FF";
    private static readonly string[] Private = [Serial, Host, "SN-QUOTED-8888", "SN-SLASH", "/1234",
        "ForwardSlashUser", "BackslashUser", "AA:BB:CC:DD:EE:FF"];

    private static HardwareSnapshot Snapshot() => new()
    {
        StorageDrives = [Nvme() with { SerialNumber = Serial, HealthSummary = Payload }],
        UnassignedSmartSamples = [Nvme() with { SerialNumber = "SN-ORPHAN-77" }],
        SensorDiagnostics = [new(Serial, Serial, Serial, default, Payload, "SN-ORPHAN-77", Serial, Serial)]
    };

    [Fact]
    public void A02_SnapshotSanitizesAllDiagnosticStringsWithoutMutatingOriginal()
    {
        var original = Snapshot();
        var safe = ReportPrivacyRedactor.RedactSnapshot(original, true);
        var text = JsonSerializer.Serialize(safe.SensorDiagnostics);
        foreach (var token in Private.Append("SN-ORPHAN-77"))
            Assert.DoesNotContain(token, text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Serial, original.SensorDiagnostics[0].CurrentValue);
        Assert.Empty(safe.UnassignedSmartSamples);
        Assert.Same(original, ReportPrivacyRedactor.RedactSnapshot(original, false));
    }

    [Theory]
    [InlineData("snapshot.csv")]
    [InlineData("snapshot.html")]
    [InlineData("diagnostics.txt")]
    [InlineData("compatibility.txt")]
    [InlineData("run.html")]
    [InlineData("run.csv")]
    [InlineData("run.json")]
    public async Task A02_AllExportsProtectIdentifiersAndPreserveOptOut(string kind)
    {
        var service = new ReportExportService();
        var file = Path.Combine(Path.GetTempPath(), $"cvx-{Guid.NewGuid():N}-{kind}");
        var snapshot = Snapshot();
        var inventory = new HardwareInventory { ComputerName = Host };
        var compatibility = new SystemCompatibilityReport(DateTime.UnixEpoch, "1", "Test", "64", "64",
            default, "test", default, default, false, false, false, false, null, null, Payload,
            [new("storage", "test", default, $"serial={Serial}", $"Check {Serial}")], []);
        var env = new EnvironmentDiagnosticStatus(false, false, false, null, false, null, "", "", SecurityPostureSummary: Payload);
        var current = new DiagnosticRunRecord
        {
            ToolDisplayName = Payload, EngineName = Host, PrimaryScoreLabel = Serial, PrimaryScoreUnit = Payload,
            PrimaryScoreValue = 2, ParametersSummary = $"serial={Serial}", HardwareSummary = Payload,
            Metrics = [new(Serial, Payload, Host, Payload, Payload)], ErrorSamples = [Payload]
        };
        var previous = current with { CompletionReason = Payload, ParametersSummary = Payload,
            PrimaryScoreUnit = @"C:\Users\PreviousOnly\stats", ErrorSamples = ["serial='Previous Secret'"] };
        try
        {
            foreach (bool redact in new[] { true, false })
            {
                Task<string> export = kind switch
                {
                    "snapshot.csv" => service.ExportSnapshotCsvAsync(file, snapshot, inventory, redact),
                    "snapshot.html" => service.ExportHtmlReportAsync(file, snapshot, inventory, [], [], [], TemperatureUnit.Celsius, redact),
                    "diagnostics.txt" => service.ExportHardwareDiagnosticsReportAsync(file, snapshot, env, redact),
                    "compatibility.txt" => service.ExportCompatibilityReportAsync(file, compatibility, redact),
                    "run.html" => service.ExportDiagnosticRunHtmlAsync(file, current, previous, redact),
                    "run.csv" => service.ExportDiagnosticRunCsvAsync(file, current, redact),
                    _ => service.ExportDiagnosticRunJsonAsync(file, current, previous, redact)
                };
                await export;
                var result = await File.ReadAllTextAsync(file);
                if (kind == "run.json")
                {
                    using var json = JsonDocument.Parse(result);
                    var old = json.RootElement.GetProperty("PreviousRun");
                    Assert.Equal(!redact, old.GetProperty("ErrorSamples")[0].GetString()!.Contains("Previous Secret"));
                    Assert.Equal(!redact, old.GetProperty("ParametersSummary").GetString()!.Contains("ForwardSlashUser"));
                }
                if (redact)
                {
                    foreach (var token in Private.Append("PreviousOnly").Append("SN-ORPHAN-77"))
                        Assert.DoesNotContain(token, result, StringComparison.OrdinalIgnoreCase);
                }
                else Assert.Contains("ForwardSlashUser", result);
            }
            Assert.Equal(Serial, current.PrimaryScoreLabel);
        }
        finally { File.Delete(file); }
    }

    private static StorageDriveInfo Parse(object data) =>
        SmartCtlJsonParser.ParseDriveInfo(JsonSerializer.Serialize(data))!;

    [Fact]
    public async Task A03_UsbTransportRetainsScsiCountersAndDriveUid()
    {
        var sample = Parse(new
        {
            device = new { protocol = "SCSI" }, scsi_model_name = "Test SAS", serial_number = Serial, rotation_rate = 7200,
            scsi_error_counter_log = new { read = new { total_uncorrected_errors = 4 } }, scsi_grown_defect_list = 3
        });
        var windows = sample with { InterfaceBus = "USB", DiskIndex = 0, DeviceId = @"\\.\PhysicalDrive0", DriveLetters = ["X:"] };
        var disk = Assert.Single(SmartCtlDiagnosticsService.MergeSmartWithWindowsDrives([sample], [windows], false));
        Assert.Equal(ReadingState.Verified, disk.IdentityState);
        Assert.Contains("USB", disk.InterfaceBus);
        Assert.True(DriveIdentityResolver.IsScsi(disk.InterfaceBus));
        Assert.Equal(DriveIdentityResolver.ComputeStableDriveUid(windows), DriveIdentityResolver.ComputeStableDriveUid(disk));
        Assert.Equal("Grown defects: ", DriveDisplayRow.FromDrive(disk, TemperatureUnit.Celsius).DefectLabel);
        Assert.Equal("SCSI uncorrected errors", DriveDisplayRow.FromDrive(disk, TemperatureUnit.Celsius).MediaCounterLabel);
        var history = DriveIdentityResolver.FromStorageDrive(disk);
        Assert.Contains(DriveIdentityResolver.BuildComparisonTable(null, history), r => r.AttributeName == "SCSI Grown Defect List");
        var policy = DriveBenchmarkSafetyPolicy.EvaluateDrive(disk);
        Assert.Contains(policy.FaultIndicators, f => f.Contains("SCSI grown defects"));
        Assert.True(policy.IsBlocked(true));
        Assert.Equal(ReadingState.Stale, Assert.Single(LibreHardwareMonitorService.MergeStorageWithLiveSensors([disk], [])).IdentityState);
        var file = Path.Combine(Path.GetTempPath(), $"cvx-{Guid.NewGuid():N}.tmp");
        var snapshot = new HardwareSnapshot { StorageDrives = [disk] };
        var exporter = new ReportExportService();
        try
        {
            foreach (bool html in new[] { true, false })
            {
                if (html) await exporter.ExportHtmlReportAsync(file, snapshot, new(), [], [], [], TemperatureUnit.Celsius);
                else await exporter.ExportSnapshotCsvAsync(file, snapshot, new());
                var result = await File.ReadAllTextAsync(file);
                Assert.Contains("SCSI Grown Defect List", result);
                Assert.Contains("SCSI read uncorrected errors", result);
            }
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("QEMU",5)]
    [InlineData("VMware",10)]
    [InlineData("Parallels",5)]
    public void A04_VirtualModelCannotBypassReportedSpareThreshold(string model, int spare)
    {
        var json = Parse(new { device = new { protocol = "NVMe" }, model_name = model, smart_status = new { passed = true },
            nvme_smart_health_information_log = new { critical_warning = 0, available_spare = spare,
                available_spare_threshold = 10, percentage_used = 1, media_errors = 0 } });
        var log = new byte[512];
        log[3] = (byte)spare;
        log[4] = 10;
        var id = new byte[4096];
        Encoding.ASCII.GetBytes(model).CopyTo(id, 24);
        var binary = NvmeSmartLogParser.BuildDriveInfo(0, NvmeSmartLogParser.ParseSmartLog(log)!,
            NvmeSmartLogParser.ParseIdentifyController(id));
        foreach (var d in new[] { json, binary })
        {
            Assert.Equal(HealthState.Critical, d.HealthState);
            Assert.Contains("spare", d.HealthSummary, StringComparison.OrdinalIgnoreCase);
            Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(d).IsHardBlockedCritical);
        }
    }

    [Fact]
    public void A04_DirectPolicyHardBlocksNvmeRiskEvenWithStaleHealthLabel()
    {
        foreach (var disk in new[] { Nvme() with { WearLevelUsedPercent = 90, HealthState = HealthState.Warning },
            Nvme() with { AvailableSparePercent = 5, AvailableSpareThresholdPercent = 10 } })
            Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(disk).IsHardBlockedCritical);
        Assert.False(DriveBenchmarkSafetyPolicy.EvaluateDrive(Nvme() with { WearLevelUsedPercent = 89 }).IsHardBlockedCritical);
    }

    [Theory]
    [InlineData("9223372036854775808")]
    [InlineData("18446744073709551616")]
    [InlineData("+9223372036854775808")]
    [InlineData("  +18446744073709551616  ")]
    public void A05_SingleOversizedScsiBucketSaturates(string count)
    {
        var d = Parse(new { device = new { protocol = "SCSI" }, scsi_model_name = "SAS",
            scsi_error_counter_log = new { write = new { total_uncorrected_errors = count } } });
        Assert.Equal(long.MaxValue, d.MediaErrors);
        Assert.True(d.HasUnverifiedCounters);
        Assert.Equal(HealthState.Critical, d.HealthState);
        Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(d).IsHardBlockedCritical);
    }

    [Fact]
    public void A09_ScsiPlusSignDoesNotAdmitMalformedCounts()
    {
        static StorageDriveInfo Read(string value) => Parse(new
        {
            device = new { protocol = "SCSI" }, scsi_model_name = "SAS",
            scsi_error_counter_log = new { read = new { total_uncorrected_errors = value } },
            scsi_grown_defect_list = value
        });
        foreach (string invalid in new[] { "+", "++9223372036854775808", "-9223372036854775809", "+ 9223372036854775808", "+9.2" })
        {
            var disk = Read(invalid);
            Assert.Null(disk.MediaErrors);
            Assert.Null(disk.ReallocatedSectors);
            Assert.True(disk.HasUnverifiedCounters);
        }
        var valid = Read("+42");
        Assert.Equal(42, valid.MediaErrors);
        Assert.False(valid.HasUnverifiedCounters);
        var overflow = Read("+9223372036854775808");
        Assert.Equal(long.MaxValue, overflow.ReallocatedSectors);
        Assert.Equal(long.MaxValue, overflow.MediaErrors);
        Assert.True(overflow.HasUnverifiedCounters);
    }

    [Theory]
    [InlineData(-5L)]
    [InlineData(99999999L)]
    public void A05_NestedNvmeHoursAreBounded(long invalid)
    {
        static StorageDriveInfo Hours(long n) => Parse(new { device = new { protocol = "NVMe" },
            nvme_smart_health_information_log = new { power_on_hours = n } });
        Assert.Null(Hours(invalid).PowerOnHours);
        Assert.Equal(0, Hours(0).PowerOnHours);
        Assert.Equal(500000, Hours(500000).PowerOnHours);
    }

    [Fact]
    public async Task A06_UnresolvedDriveTemperatureIsNeverExported()
    {
        var file = Path.Combine(Path.GetTempPath(), $"cvx-{Guid.NewGuid():N}.csv");
        try
        {
            var drives = Enum.GetValues<ReadingState>().Select(state => Nvme() with
                { IdentityState = state, Model = "Disk-" + state, TemperatureC = 99 }).ToArray();
            await new ReportExportService().ExportSnapshotCsvAsync(file, new HardwareSnapshot { StorageDrives = drives }, new());
            var rows = await File.ReadAllLinesAsync(file);
            foreach (var d in drives)
            {
                Assert.Contains(rows, row => row.Contains(d.Model) && row.Contains("Identity"));
                Assert.Equal(!d.IsIdentityUnresolved, rows.Any(row => row.Contains(d.Model) && row.Contains("Temperature")));
            }
        }
        finally { File.Delete(file); }
    }
}
