using CoreVeyX.Core.Models;

namespace CoreVeyX.Core.Drivers;

/// <summary>
/// Input for one driver node in one scan. The device and candidate keys come from the
/// caller's correlation of that node. Only Rank models SP_DRVINSTALL_PARAMS.Rank.
/// No SDI entry, stored scan result or index flag supplies an observation.
/// </summary>
public sealed record SetupApiRankObservation(
    Guid ScanId, string DeviceInstanceId, string PackageId, string InfRelativePath,
    string Version, string Provider, string Architecture, bool QuerySucceeded, uint? Rank);

/// <summary>
/// Evidence for comparison only. A rank does not establish publisher trust, Windows
/// selection, user consent or activation. The application has no live collector yet.
/// </summary>
public sealed class WindowsPnpRank
{
    private WindowsPnpRank(SetupApiRankObservation observation, uint value)
    {
        Observation = observation;
        Value = value;
    }

    public SetupApiRankObservation Observation { get; }
    public uint Value { get; }

    // https://learn.microsoft.com/windows-hardware/drivers/install/how-windows-ranks-driver-packages
    // The DWORD is 0xSSGGTHHH. Only the THHH portion is limited to 0x0000..0x3FFF.
    public uint SignatureScore => Value & 0xFF000000;
    public uint FeatureScore => Value & 0x00FF0000;
    public uint IdentifierScore => Value & 0x0000FFFF;

    /// <summary>
    /// Resolve a single unambiguous node. Missing, failed, stale or contradictory
    /// observations provide no rank. Never substitute a local match score.
    /// </summary>
    public static WindowsPnpRank? Resolve(Guid scanId, InstalledDriverDevice device, DriverIndexEntry? candidate,
        IReadOnlyList<SetupApiRankObservation?>? observations)
    {
        if (scanId == Guid.Empty || !device.IsPresent || candidate is null || observations is null ||
            string.IsNullOrWhiteSpace(device.DeviceInstanceId) || string.IsNullOrWhiteSpace(candidate.PackageId) ||
            string.IsNullOrWhiteSpace(candidate.InfRelativePath) ||
            !candidate.InfRelativePath.EndsWith(".inf", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(candidate.Version) || string.IsNullOrWhiteSpace(candidate.Architecture) ||
            !DriverCompatibilityEvaluator.HasNamedProvider(candidate.Provider))
            return null;

        SetupApiRankObservation? match = null;
        foreach (var node in observations)
        {
            if (node is null) return null;
            if (node.ScanId != scanId ||
                !string.Equals(node.DeviceInstanceId, device.DeviceInstanceId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(node.PackageId, candidate.PackageId, StringComparison.Ordinal))
                continue;

            // A reused package ID cannot disambiguate two nodes for the same device.
            if (match is not null) return null;
            match = node;
        }

        if (match is not { QuerySucceeded: true, Rank: uint rank } || (rank & 0xFFFF) > 0x3FFF ||
            !string.Equals(match.InfRelativePath, candidate.InfRelativePath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(match.Version, candidate.Version, StringComparison.Ordinal) ||
            !string.Equals(match.Architecture, candidate.Architecture, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(match.Provider?.Trim(), candidate.Provider.Trim(), StringComparison.OrdinalIgnoreCase))
            return null;

        return new WindowsPnpRank(match, rank);
    }

    /// <summary>Lower is better. Equal ranks leave the selection undecided.</summary>
    public static int? Compare(WindowsPnpRank? left, WindowsPnpRank? right)
    {
        if (left is null || right is null || left.Observation.ScanId != right.Observation.ScanId ||
            !string.Equals(left.Observation.DeviceInstanceId, right.Observation.DeviceInstanceId,
                StringComparison.OrdinalIgnoreCase))
            return null;

        if (left.Observation.PackageId == right.Observation.PackageId && left.Value != right.Value)
            return null;

        return left.Value.CompareTo(right.Value);
    }
}
