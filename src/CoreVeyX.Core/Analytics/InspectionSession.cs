using CoreVeyX.Core.Models;

namespace CoreVeyX.Core.Analytics;

// Evidence stays fixed while a user completes checks, reviews the preview or changes masking.
public sealed class InspectionSession(HardwareSnapshot snapshot, HardwareInventory inventory,
    IReadOnlyList<HardwareEarlyWarning> warnings, IReadOnlyList<CrashIncidentRecord> incidents,
    InspectionMode mode, SystemPlatformSecurityInfo security, DateTime capturedUtc, IncidentScan? scan = null)
{
    private readonly string _id = Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
    private readonly HardwareEarlyWarning[] _warnings = warnings.ToArray();
    private readonly CrashIncidentRecord[] _incidents = incidents.ToArray();

    public PcInspectionReport Review(ManualHardwareCheckState checks, InspectionPrivacyOptions privacy, InspectionMode? selectedMode = null) =>
        PcInspectionEvaluator.Evaluate(snapshot, inventory, _warnings, _incidents, checks, selectedMode ?? mode, privacy,
            capturedUtc, security, scan) with { InspectionId = _id };
}
