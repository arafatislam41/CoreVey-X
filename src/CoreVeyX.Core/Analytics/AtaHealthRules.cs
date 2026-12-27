using CoreVeyX.Core.Models;

namespace CoreVeyX.Core.Analytics;

internal static class AtaHealthRules
{
    internal static bool AtThreshold(SmartAttribute row, CrystalDiskSsdVendor vendor) =>
        row.Id != 0xC2 &&
        !(vendor == CrystalDiskSsdVendor.SandForce && row.Id == 1 && row.CurrentValue == 0 && row.RawValue is null or 0) &&
        row.Threshold is > 0 && row.CurrentValue.HasValue && row.CurrentValue.Value <= row.Threshold.Value;

    internal static bool HasFailure(string? marker) =>
        !string.IsNullOrWhiteSpace(marker) && marker.Trim() != "-";

    // Invalid counts stay in the raw attribute only. Wide positive ATA 187
    // values have a separate critical policy that preserves the full value.
    internal static bool Unverified(int id, long? raw) => id switch
    {
        5 or 197 or 198 => raw is > uint.MaxValue or < 0,
        187 => raw is < 0,
        _ => false
    };

    internal static HealthState SectorSeverity(int id, long? raw) =>
        Unverified(id, raw) ? HealthState.Warning :
        raw is not > 0 ? HealthState.Healthy :
        raw > 10 || id == 198 ? HealthState.Critical : HealthState.Warning;
}
