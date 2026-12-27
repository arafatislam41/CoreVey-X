using CoreVeyX.Core.Models;

namespace CoreVeyX.Core.Drivers;

public static class DriverActivation
{
    public static bool Matches(IReadOnlyList<InstalledDriverDevice> devices, string instance,
        string? provider, string? version, string? publishedInf)
    {
        if (new[] { instance, provider, version, publishedInf }.Any(x =>
            string.IsNullOrWhiteSpace(x) || x.Trim().Equals("Unknown", StringComparison.OrdinalIgnoreCase)) ||
            !publishedInf!.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)) return false;
        var targets = devices.Where(d => string.Equals(d.DeviceInstanceId, instance, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return targets.Length == 1 && targets[0] is { IsPresent: true, IsStatusOk: true, HasDriverInstalled: true,
            IsDisabled: false, IsRestartRequired: false, ProblemCode: 0 } device &&
            string.Equals(device.DriverVersion?.Trim(), version?.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(device.DriverProvider?.Trim(), provider?.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(device.InfFileName, publishedInf, StringComparison.OrdinalIgnoreCase);
    }

    public static DriverQueueItemState QueueState(DriverInstallOutcomeState outcome) => outcome switch
    {
        DriverInstallOutcomeState.Active or DriverInstallOutcomeState.Installed => DriverQueueItemState.Installed,
        DriverInstallOutcomeState.Staged => DriverQueueItemState.Staged,
        DriverInstallOutcomeState.AlreadyCurrent => DriverQueueItemState.AlreadyCurrent,
        DriverInstallOutcomeState.RestartPending => DriverQueueItemState.RestartRequired,
        DriverInstallOutcomeState.CancelledByUser => DriverQueueItemState.Cancelled,
        DriverInstallOutcomeState.Skipped or DriverInstallOutcomeState.BetterDriverAlreadyInstalled
            or DriverInstallOutcomeState.NoMatchingDevice => DriverQueueItemState.Skipped,
        _ => DriverQueueItemState.Failed
    };
}
