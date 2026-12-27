using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CoreVeyX.Core.Models;

namespace CoreVeyX.Core.Analytics;

/// <summary>
/// Resolves stable, privacy-safe physical drive identities (never relying on drive letters),
/// handles missing serials without merging ambiguous drives, detects meaningful SMART deltas,
/// and builds attribute comparison tables without interpolating missing data or inventing HDD endurance %.
/// </summary>
public static class DriveIdentityResolver
{
    public static bool IsScsi(string bus) => bus.Contains("SCSI", StringComparison.OrdinalIgnoreCase) ||
        bus.Equals("SAS", StringComparison.OrdinalIgnoreCase);

    private const string ScsiProtocolSuffix = " (SCSI)";

    public static string MergeInterfaceBus(string windows, string smart)
    {
        if (!windows.Contains("USB", StringComparison.OrdinalIgnoreCase))
            return smart == "Unknown" ? windows : smart;
        return IsScsi(smart) && !IsScsi(windows) ? windows + ScsiProtocolSuffix : windows;
    }

    public static string DefectCounterName(string bus) => IsScsi(bus) ? "SCSI Grown Defect List" : "Reallocated Sectors";

    public static string MediaCounterName(StorageMediaKind kind, string bus) =>
        kind == StorageMediaKind.NvmeSsd ? "NVMe Media & Integrity Errors"
        : IsScsi(bus) ? "SCSI uncorrected errors"
        : kind is StorageMediaKind.Hdd or StorageMediaKind.SataSsd ? "ATA 187 reported uncorrectable errors"
        : "Reported storage media errors";

    internal static long? PreviousDefects(StorageHealthSnapshotRecord? previous, StorageHealthSnapshotRecord current) =>
        previous is not null && previous.DriveUid == current.DriveUid &&
        previous.MediaKind == current.MediaKind && previous.InterfaceBus == current.InterfaceBus
            ? previous.ReallocatedSectors : null;

    internal static long? PreviousMediaErrors(StorageHealthSnapshotRecord? previous, StorageHealthSnapshotRecord current) =>
        previous is not null && previous.DriveUid == current.DriveUid &&
        previous.MediaKind == current.MediaKind && previous.InterfaceBus == current.InterfaceBus
            ? previous.MediaErrors : null;

    public static string ComputeStableDriveUid(StorageDriveInfo drive)
    {
        ArgumentNullException.ThrowIfNull(drive);

        string model = NormalizeToken(drive.Model);
        // Protocol labels are for interpreting counters. Keep the original USB transport
        // in v1 identity keys so previously recorded drive history remains reachable.
        var transport = drive.InterfaceBus;
        if (transport.Contains("USB", StringComparison.OrdinalIgnoreCase) &&
            transport.EndsWith(ScsiProtocolSuffix, StringComparison.Ordinal))
            transport = transport[..^ScsiProtocolSuffix.Length];
        string bus = NormalizeToken(transport);
        string serial = NormalizeSerial(drive.SerialNumber);

        // When a genuine hardware serial is present, hash Model + Serial + Bus so drive-letter or disk-index shifts keep continuity
        // and two identical models with distinct serials never collide.
        if (!drive.IsIdentityUnresolved && !string.IsNullOrWhiteSpace(serial))
        {
            return "drv_" + ComputeShortSha256($"v1|serial|{model}|{serial}|{bus}");
        }

        // Missing or generic serial: include capacity + device path/controller so distinct drives are never merged ambiguously.
        string cap = drive.CapacityBytes?.ToString(CultureInfo.InvariantCulture) ?? "nocap";
        string dev = NormalizeToken(!string.IsNullOrWhiteSpace(drive.DeviceId) ? drive.DeviceId : drive.SmartCtlDevicePath);
        if (drive.IsIdentityUnresolved)
            return "amb_" + ComputeShortSha256($"unverified|{model}|{bus}|{dev}|{drive.DiskIndex}|{drive.SmartCtlDevicePath}");
        return "amb_" + ComputeShortSha256($"v1|noserial|{model}|{bus}|{cap}|{dev}");
    }

    public static StorageHealthSnapshotRecord FromStorageDrive(StorageDriveInfo drive, DateTime? capturedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(drive);
        bool isHdd = drive.MediaKind == StorageMediaKind.Hdd;

        long? crcErrors = TryExtractSmartRaw(drive.SmartAttributes, 199); // ATA 0xC7 UltraDMA CRC Error Count
        int? nvmeCritWarn = TryExtractNvmeCriticalFlags(drive.SmartAttributes);

        return new StorageHealthSnapshotRecord
        {
            DriveUid = ComputeStableDriveUid(drive),
            DisplayModel = string.IsNullOrWhiteSpace(drive.Model) ? "Unknown Drive" : drive.Model.Trim(),
            InterfaceBus = string.IsNullOrWhiteSpace(drive.InterfaceBus) ? "Unknown" : drive.InterfaceBus.Trim(),
            MediaKind = drive.MediaKind,
            CapturedUtc = capturedUtc ?? DateTime.UtcNow,
            HealthState = drive.HealthState,
            TemperatureC = drive.TemperatureC,
            PowerOnHours = drive.PowerOnHours,
            PowerCycleCount = drive.PowerCycleCount,
            // Never fabricate HDD endurance percentages
            WearLevelUsedPercent = isHdd ? null : drive.WearLevelUsedPercent,
            HealthRemainingPercent = isHdd ? null : drive.HealthRemainingPercent,
            TotalBytesWritten = drive.TotalBytesWritten,
            TotalBytesRead = drive.TotalBytesRead,
            ReallocatedSectors = drive.ReallocatedSectors,
            PendingSectors = drive.PendingSectors,
            UncorrectableSectors = drive.UncorrectableSectors,
            InterfaceCrcErrors = crcErrors,
            UnsafeShutdowns = drive.UnsafeShutdowns,
            MediaErrors = drive.MediaErrors,
            AvailableSparePercent = isHdd ? null : drive.AvailableSparePercent,
            AvailableSpareThresholdPercent = isHdd ? null : drive.AvailableSpareThresholdPercent,
            NvmeCriticalWarningFlags = nvmeCritWarn,
            StartStopCount = drive.StartStopCount,
            LoadUnloadCycleCount = drive.LoadUnloadCycleCount,
            SmartSource = drive.SmartSource ?? string.Empty
        };
    }

    /// <summary>
    /// Change-based &amp; periodic deduplication to minimize SQLite writes without losing degradation evidence.
    /// </summary>
    public static bool ShouldRecordSnapshot(
        StorageHealthSnapshotRecord? previous,
        StorageHealthSnapshotRecord current,
        TimeSpan periodicHeartbeatInterval)
    {
        if (previous is null) return true;
        if (!string.Equals(previous.DriveUid, current.DriveUid, StringComparison.Ordinal)) return true;
        if (previous.MediaKind != current.MediaKind || previous.InterfaceBus != current.InterfaceBus) return true;
        if ((current.CapturedUtc - previous.CapturedUtc) >= periodicHeartbeatInterval) return true;

        // Always record immediately on any health/error/endurance/shutdown/power-cycle change or >= 3C temperature shift
        if (previous.HealthState != current.HealthState) return true;
        if (previous.ReallocatedSectors != current.ReallocatedSectors) return true;
        if (previous.PendingSectors != current.PendingSectors) return true;
        if (previous.UncorrectableSectors != current.UncorrectableSectors) return true;
        if (previous.InterfaceCrcErrors != current.InterfaceCrcErrors) return true;
        if (previous.MediaErrors != current.MediaErrors) return true;
        if (previous.UnsafeShutdowns != current.UnsafeShutdowns) return true;
        if (previous.NvmeCriticalWarningFlags != current.NvmeCriticalWarningFlags) return true;
        if (previous.WearLevelUsedPercent != current.WearLevelUsedPercent) return true;
        if (previous.HealthRemainingPercent != current.HealthRemainingPercent) return true;
        if (previous.AvailableSparePercent != current.AvailableSparePercent) return true;
        if (previous.PowerCycleCount != current.PowerCycleCount) return true;
        if (previous.PowerOnHours != current.PowerOnHours) return true;
        if (previous.TemperatureC.HasValue != current.TemperatureC.HasValue) return true;
        if (previous.TemperatureC.HasValue && current.TemperatureC.HasValue &&
            Math.Abs(current.TemperatureC.Value - previous.TemperatureC.Value) >= 3.0)
            return true;

        return false;
    }

    public static IReadOnlyList<StorageAttributeComparisonRow> BuildComparisonTable(
        StorageHealthSnapshotRecord? previous,
        StorageHealthSnapshotRecord current)
    {
        ArgumentNullException.ThrowIfNull(current);
        var rows = new List<StorageAttributeComparisonRow>();
        string ts = current.CapturedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        void AddLong(string name, long? prev, long? cur, bool higherIsBad, bool isCable = false)
        {
            string pStr = prev.HasValue ? prev.Value.ToString("N0", CultureInfo.InvariantCulture) : "N/A";
            string cStr = cur.HasValue ? cur.Value.ToString("N0", CultureInfo.InvariantCulture) : "N/A";
            if (!cur.HasValue)
            {
                rows.Add(new(name, pStr, "N/A", "N/A", EarlyWarningSeverity.Unavailable, ts));
                return;
            }
            if (!prev.HasValue)
            {
                var st = higherIsBad && cur.Value > 0
                    ? (isCable ? EarlyWarningSeverity.Attention : EarlyWarningSeverity.Warning)
                    : EarlyWarningSeverity.Normal;
                rows.Add(new(name, "N/A", cStr, "Baseline", st, ts));
                return;
            }
            long delta = cur.Value - prev.Value;
            string dStr = delta == 0 ? "0" : (delta > 0 ? $"+{delta:N0}" : $"{delta:N0}");
            var status = EarlyWarningSeverity.Normal;
            if (higherIsBad && delta > 0)
                status = isCable ? EarlyWarningSeverity.Warning : EarlyWarningSeverity.Critical;
            else if (higherIsBad && delta < 0)
                status = EarlyWarningSeverity.Information; // Counter reset / drive change
            else if (higherIsBad && cur.Value > 0)
                status = EarlyWarningSeverity.Attention; // Historical unchanged nonzero
            rows.Add(new(name, pStr, cStr, dStr, status, ts));
        }

        void AddDouble(string name, double? prev, double? cur, string unit, bool lowerIsBad = false, bool higherIsBad = false)
        {
            string pStr = prev.HasValue ? $"{prev.Value:F1} {unit}".Trim() : "N/A";
            string cStr = cur.HasValue ? $"{cur.Value:F1} {unit}".Trim() : "N/A";
            if (!cur.HasValue)
            {
                rows.Add(new(name, pStr, "N/A", "N/A", EarlyWarningSeverity.Unavailable, ts));
                return;
            }
            if (!prev.HasValue)
            {
                rows.Add(new(name, "N/A", cStr, "Baseline", EarlyWarningSeverity.Normal, ts));
                return;
            }
            double delta = cur.Value - prev.Value;
            string dStr = Math.Abs(delta) < 0.05 ? "0" : $"{delta:+0.0;-0.0} {unit}".Trim();
            var status = EarlyWarningSeverity.Normal;
            if (lowerIsBad && delta <= -2.0) status = EarlyWarningSeverity.Warning;
            if (higherIsBad && cur.Value >= 60.0) status = EarlyWarningSeverity.Warning;
            rows.Add(new(name, pStr, cStr, dStr, status, ts));
        }

        rows.Add(new(
            "Overall SMART Status",
            previous?.HealthState.ToString() ?? "N/A",
            current.HealthState.ToString(),
            previous is null ? "Baseline" : (previous.HealthState == current.HealthState ? "Unchanged" : "Changed"),
            current.HealthState switch
            {
                HealthState.Critical => EarlyWarningSeverity.Critical,
                HealthState.Warning => EarlyWarningSeverity.Warning,
                HealthState.Healthy => EarlyWarningSeverity.Normal,
                _ => EarlyWarningSeverity.Unavailable
            },
            ts));

        AddDouble("Temperature", previous?.TemperatureC, current.TemperatureC, "°C", higherIsBad: true);
        AddLong("Power-On Hours", previous?.PowerOnHours, current.PowerOnHours, higherIsBad: false);
        AddLong("Power Cycles", previous?.PowerCycleCount, current.PowerCycleCount, higherIsBad: false);

        if (current.MediaKind != StorageMediaKind.Hdd)
        {
            AddDouble("SSD Endurance Remaining", previous?.HealthRemainingPercent, current.HealthRemainingPercent, "%", lowerIsBad: true);
            AddDouble("SSD Percentage Used", previous?.WearLevelUsedPercent, current.WearLevelUsedPercent, "%");
            AddDouble("NVMe Available Spare", previous?.AvailableSparePercent, current.AvailableSparePercent, "%", lowerIsBad: true);
        }

        AddLong(DefectCounterName(current.InterfaceBus), PreviousDefects(previous, current),
            current.ReallocatedSectors, higherIsBad: true);
        AddLong("Current Pending Sectors", previous?.PendingSectors, current.PendingSectors, higherIsBad: true);
        AddLong("Offline Uncorrectable", previous?.UncorrectableSectors, current.UncorrectableSectors, higherIsBad: true);
        AddLong(MediaCounterName(current.MediaKind, current.InterfaceBus),
            PreviousMediaErrors(previous, current), current.MediaErrors, higherIsBad: true);
        AddLong("Interface CRC Errors (Cable)", previous?.InterfaceCrcErrors, current.InterfaceCrcErrors, higherIsBad: true, isCable: true);
        AddLong("Unsafe Shutdowns", previous?.UnsafeShutdowns, current.UnsafeShutdowns, higherIsBad: true, isCable: true);

        return rows;
    }

    private static long? TryExtractSmartRaw(IReadOnlyList<SmartAttribute>? attrs, int id)
    {
        if (attrs is null) return null;
        return attrs.FirstOrDefault(x => x.Id == id)?.RawValue;
    }

    private static int? TryExtractNvmeCriticalFlags(IReadOnlyList<SmartAttribute>? attrs)
    {
        if (attrs is null) return null;
        var raw = attrs.FirstOrDefault(x => x.Name.Contains("Critical Warning", StringComparison.OrdinalIgnoreCase))?.RawValue;
        return raw.HasValue ? (int)raw.Value : null;
    }

    // Use the whole inventory before deciding whether an identity can link across polls.
    // Preserve existing IDs for unique devices. Never rewrite historical rows on ambiguity.
    public static IEnumerable<StorageDriveInfo> HistoryCandidates(IReadOnlyList<StorageDriveInfo> drives)
    {
        foreach (var group in drives.GroupBy(x => NormalizeSerial(x.SerialNumber), StringComparer.Ordinal))
        {
            if (group.Key.Length == 0 || group.Count() != 1) continue;
            var disk = group.First();
            if (!disk.IsIdentityUnresolved && disk.DiskIndex >= 0 &&
                drives.Count(d => d.DiskIndex == disk.DiskIndex) == 1)
                yield return disk;
        }
    }

    public static string SerialKey(string? serial)
    {
        string s = serial?.Trim().ToUpperInvariant() ?? "";
        if (s is "" or "N/A" or "UNKNOWN" or "NONE" or "DEFAULT STRING" or "TO BE FILLED BY O.E.M." ||
            s.All(c => c is '0' or '_' or '.' or '-' or ' ') || s.All(c => c == 'F'))
            return "";
        return s;
    }

    private static string NormalizeSerial(string? serial)
    {
        string s = SerialKey(serial);
        return s.Trim('_').Length < 4 ? string.Empty : s;
    }

    private static string NormalizeToken(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "unknown" : value.Trim().ToUpperInvariant();

    private static string ComputeShortSha256(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }
}
