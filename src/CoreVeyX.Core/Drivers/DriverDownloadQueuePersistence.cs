using System.Text.Json;
using CoreVeyX.Core.Models;

namespace CoreVeyX.Core.Drivers;

public sealed record PersistedDriverQueueItem(
    string PackageIdentityKey,
    string DriverPackName,
    string DeviceName,
    string DeviceInstanceId,
    string InfRelativePath,
    string TargetVersion,
    long TotalSizeBytes,
    long DownloadedBytes,
    DriverQueueItemState LastState,
    string? LastErrorMessage,
    DateTime SavedUtc)
{
    public string? SourceIdentity { get; init; }
}

public sealed record PersistedDriverQueueState(
    int SchemaVersion,
    DateTime SavedUtc,
    IReadOnlyList<PersistedDriverQueueItem> Items);

/// <summary>
/// Atomic JSON persistence for the Driver Manager download/extraction queue so paused,
/// interrupted, or queued items survive application restarts cleanly without corruption.
/// </summary>
public static class DriverDownloadQueuePersistence
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    public static void SaveQueueAtomic(string filePath, IEnumerable<PersistedDriverQueueItem> items)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var activeItems = items
            .Where(i => i.LastState is DriverQueueItemState.Queued
                     or DriverQueueItemState.Paused
                     or DriverQueueItemState.Downloading
                     or DriverQueueItemState.Connecting
                     or DriverQueueItemState.WaitingForPeers
                     or DriverQueueItemState.Verifying
                     or DriverQueueItemState.Extracting
                     or DriverQueueItemState.ReadyToInstall
                     or DriverQueueItemState.Failed)
            .ToList();

        var state = new PersistedDriverQueueState(CurrentSchemaVersion, DateTime.UtcNow, activeItems);
        string json = JsonSerializer.Serialize(state, JsonOpts);
        string tempPath = filePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, filePath, overwrite: true);
    }

    public static IReadOnlyList<PersistedDriverQueueItem> LoadQueue(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return [];

        try
        {
            string json = File.ReadAllText(filePath);
            var state = JsonSerializer.Deserialize<PersistedDriverQueueState>(json, JsonOpts);
            if (state?.SchemaVersion != CurrentSchemaVersion || state.Items is null || state.Items.Count == 0)
                return [];

            // Any item that was actively downloading/extracting when the app closed/crashed resumes as Paused/Recoverable
            var restored = new List<PersistedDriverQueueItem>(state.Items.Count);
            foreach (var item in state.Items)
            {
                var normalizedState = item.LastState is DriverQueueItemState.Downloading
                    or DriverQueueItemState.Connecting
                    or DriverQueueItemState.WaitingForPeers
                    or DriverQueueItemState.Verifying
                    or DriverQueueItemState.Extracting
                    ? DriverQueueItemState.Paused
                    : item.LastState;
                restored.Add(item with { LastState = normalizedState });
            }
            return restored;
        }
        catch
        {
            return [];
        }
    }

    public static string SourceIdentity(DriverIndexEntry entry, string? infoHash) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { entry.Provider, entry.PackageId, entry.RequiresPeerToPeerTransfer,
                Source = entry.RequiresPeerToPeerTransfer ? infoHash : entry.DownloadUrl, entry.ExpectedSha256 }))));

    public static bool Matches(PersistedDriverQueueItem item, DriverEvaluationResult current,
        string revision, string? infoHash)
    {
        if (item.LastState is not (DriverQueueItemState.Paused or DriverQueueItemState.Failed
            or DriverQueueItemState.ReadyToInstall or DriverQueueItemState.Queued) ||
            current.AvailablePackage is not { } pkg || !current.Device.IsPresent || current.Device.IsDisabled ||
            current.IsIgnoredVersion || current.Status is not (DriverStatus.RecommendedUpdate or DriverStatus.UpdateAvailable
                or DriverStatus.OptionalUpdate or DriverStatus.MissingDriver or DriverStatus.ReviewRequired or DriverStatus.Downgraded) ||
            string.IsNullOrWhiteSpace(item.DeviceInstanceId) || string.IsNullOrWhiteSpace(revision) ||
            string.IsNullOrWhiteSpace(pkg.InfRelativePath) || string.IsNullOrWhiteSpace(pkg.Version) ||
            (pkg.RequiresPeerToPeerTransfer && string.IsNullOrWhiteSpace(infoHash))) return false;
        var size = pkg.FullDriverPackBytes > 0 ? pkg.FullDriverPackBytes : Math.Max(0, pkg.RequiredDownloadBytes);
        string pack = Path.GetFileName(string.IsNullOrEmpty(pkg.DriverPackName) ? pkg.PackageId : pkg.DriverPackName);
        return (item.SourceIdentity is null || item.SourceIdentity == SourceIdentity(pkg, infoHash)) &&
            string.Equals(item.DeviceInstanceId, current.Device.DeviceInstanceId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item.InfRelativePath, pkg.InfRelativePath, StringComparison.OrdinalIgnoreCase) &&
            item.TargetVersion == pkg.Version && item.TotalSizeBytes == size &&
            string.Equals(item.DriverPackName, pack, StringComparison.OrdinalIgnoreCase) &&
            item.PackageIdentityKey == DriverPackDeduplicator.BuildPackageIdentityKey(revision, pack, size);
    }

    public static IEnumerable<(PersistedDriverQueueItem Item, DriverEvaluationResult Driver, bool Cached)> Recover(
        string statePath, IReadOnlyList<DriverEvaluationResult> snapshot, string revision, string? infoHash,
        Func<DriverIndexEntry, bool> verifyLocalArchive)
    {
        var cache = new Dictionary<string, bool>();
        foreach (var item in LoadQueue(statePath).DistinctBy(x => x.DeviceInstanceId, StringComparer.OrdinalIgnoreCase))
        {
            var matches = snapshot.Where(d => Matches(item, d, revision, infoHash)).Take(2).ToArray();
            if (matches.Length != 1) continue;
            if (!cache.TryGetValue(item.PackageIdentityKey, out var complete))
            {
                try { complete = verifyLocalArchive(matches[0].AvailablePackage!); }
                catch (Exception) { complete = false; }
                cache[item.PackageIdentityKey] = complete;
            }
            yield return (item with { LastState = DriverQueueItemState.Paused, DownloadedBytes = complete ? item.TotalSizeBytes : 0 }, matches[0], complete);
        }
    }

    public static void ClearQueueFile(string filePath)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
                File.Delete(filePath);
        }
        catch { }
    }
}
