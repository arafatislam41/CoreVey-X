namespace CoreVeyX.Core.Models;

/// <summary>PCI address scoped to the current inventory. Windows BDF-only observations use segment zero.</summary>
public readonly record struct PciAddress(uint Bus, uint Device, uint Function)
{
    public uint Domain { get; init; }
    public PciAddress(uint bus, uint device, uint function, uint domain) : this(bus, device, function) => Domain = domain;

    public bool IsValid => Bus <= 255 && Device <= 31 && Function <= 7;
}

/// <summary>One provider's original values before storage reconciliation.</summary>
public sealed record StorageObservation(string Source, double? TemperatureC, long? MediaErrors, ReadingState State)
{
    public int? CriticalWarningFlags { get; init; }
    public HealthState HealthState { get; init; } = HealthState.Unknown;
    public bool? SmartOverallPassed { get; init; }
    public double? AvailableSparePercent { get; init; }
    public double? AvailableSpareThresholdPercent { get; init; }
    public double? WearLevelUsedPercent { get; init; }
    public bool HasUnverifiedCounters { get; init; }
}

public enum ReadingState
{
    Unspecified, Verified, Ambiguous, Conflict, Stale, Standby, AccessDenied, Unsupported, Unavailable
}

/// <summary>Local correlation for a single provider observation. No raw serial or persistent GPU ID.</summary>
public sealed record DeviceReading(string? DeviceKey, string Metric, string Source, string? Version,
    DateTime CapturedUtc, string Unit, string Method, double? RawValue, ReadingState State);
