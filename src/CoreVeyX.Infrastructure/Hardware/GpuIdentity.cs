using CoreVeyX.Core.Models;

namespace CoreVeyX.Infrastructure.Hardware;

// A PCI slot can be reused. Keep provider IDs inside the monitor and expose
// only a session-local revision when a verified occupant changes.
internal sealed class PciSessionTracker
{
    private readonly Dictionary<PciAddress, (long? Luid, string? Uuid, int Revision)> _slots = new();

    internal string? Observe(GpuMetrics gpu, GpuIdentity.Result match)
    {
        if (match.Key == null || gpu.AdapterAddress is not { } pci) return match.Key;
        _slots.TryGetValue(pci, out var previous);
        var luid = gpu.AdapterLuid is not (null or 0) ? gpu.AdapterLuid : match.Extra?.AdapterLuid;
        if (luid == 0) luid = null;
        var uuid = match.Extra?.Uuid?.Trim();
        if (string.IsNullOrEmpty(uuid)) uuid = null;
        bool changed = (luid != null && previous.Luid != null && luid != previous.Luid) ||
            (uuid != null && previous.Uuid != null && !string.Equals(uuid, previous.Uuid, StringComparison.OrdinalIgnoreCase));
        int revision = changed ? previous.Revision + 1 : previous.Revision;
        _slots[pci] = changed ? (luid, uuid, revision) : (luid ?? previous.Luid, uuid ?? previous.Uuid, revision);
        return revision == 0 ? match.Key : $"{match.Key}/{revision}";
    }
}

internal static class GpuIdentity
{
    internal sealed record Result(NvmlGpuExtraInfo? Extra, ReadingState State, string? Key);

    internal static string? SessionKey(GpuMetrics gpu, IReadOnlyList<GpuMetrics> devices) =>
        gpu.SessionKey(devices);

    private static bool SharesEvidence(GpuMetrics gpu, NvmlGpuExtraInfo extra) =>
        gpu.Vendor.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase) &&
        ((gpu.AdapterLuid is not (null or 0) && gpu.AdapterLuid == extra.AdapterLuid) ||
         (gpu.AdapterAddress is { IsValid: true } pci && pci == extra.Address));

    internal static Result Resolve(GpuMetrics gpu, IReadOnlyList<GpuMetrics> devices,
        IReadOnlyList<NvmlGpuExtraInfo> extras)
    {
        var key = SessionKey(gpu, devices);
        if (!gpu.Vendor.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase))
            return new(null, ReadingState.Unsupported, key);
        if (extras.Count == 0) return new(null, ReadingState.Unavailable, key);
        var candidates = extras.Where(e => SharesEvidence(gpu, e)).Take(2).ToArray();
        if (candidates.Length != 1 || key == null)
            return new(null, ReadingState.Ambiguous, key);
        var match = candidates[0];
        if ((gpu.AdapterLuid is not (null or 0) && match.AdapterLuid is not (null or 0) && gpu.AdapterLuid != match.AdapterLuid)
            || (gpu.AdapterAddress is not null && match.Address is not null && gpu.AdapterAddress != match.Address))
            return new(null, ReadingState.Conflict, key);

        if (devices.Count(g => SharesEvidence(g, match)) != 1 ||
            (match.AdapterLuid is not (null or 0) && extras.Count(e => e.AdapterLuid == match.AdapterLuid) != 1) ||
            (match.Address is { } address && (!address.IsValid || extras.Count(e => e.Address == address) != 1)) ||
            (!string.IsNullOrWhiteSpace(match.Uuid) &&
             extras.Count(e => string.Equals(e.Uuid?.Trim(), match.Uuid.Trim(), StringComparison.OrdinalIgnoreCase)) != 1))
            return new(null, ReadingState.Ambiguous, key);

        return new(match, ReadingState.Verified, key);
    }

    internal static string? Driver(GpuMetrics gpu, IReadOnlyList<GpuMetrics> devices, IReadOnlyList<WmiAdapter> inventory)
    {
        if (gpu.AdapterLuid is null or 0 || SessionKey(gpu, devices) == null) return null;
        var matches = inventory.Where(d => d.Luid == gpu.AdapterLuid).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Driver : null;
    }
}
