using CoreVeyX.Core.Analytics;
using CoreVeyX.Core.Models;

namespace CoreVeyX.App.Services;

// The coordinator serializes calls. Failed writes cannot advance the durable comparison baseline.
internal sealed class StorageHistoryWriter(
    Func<StorageHealthSnapshotRecord, CancellationToken, Task> insert,
    Func<int, CancellationToken, Task> prune)
{
    private readonly Dictionary<string, StorageHealthSnapshotRecord> _saved = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTime Next, int Attempts)> _retries = new(StringComparer.Ordinal);
    private DateTime _nextPrune;
    private bool _pruneFailed;
    public IReadOnlyDictionary<string, StorageHealthSnapshotRecord> Saved => _saved;
    public string Status { get; private set; } = "Waiting for storage history";

    public async Task RecordAsync(IEnumerable<StorageHealthSnapshotRecord> records, AppSettings settings, DateTime now, CancellationToken ct)
    {
        if (!settings.EnableHistoryLogging)
        {
            Status = "Storage history logging is disabled.";
            return;
        }
        if (now >= _nextPrune)
        {
            try
            {
                await prune(settings.HistoryRetentionDays, ct).ConfigureAwait(false);
                _nextPrune = now.AddHours(6);
                _pruneFailed = false;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _nextPrune = now.AddMinutes(5);
                _pruneFailed = true;
            }
        }
        foreach (var rec in records)
        {
            ct.ThrowIfCancellationRequested();
            _saved.TryGetValue(rec.DriveUid, out var previous);
            if (_retries.TryGetValue(rec.DriveUid, out var retry))
            {
                if (now < retry.Next) continue;
            }
            else if (!DriveIdentityResolver.ShouldRecordSnapshot(previous, rec, TimeSpan.FromHours(6))) continue;

            try
            {
                await insert(rec, ct).ConfigureAwait(false);
                _saved[rec.DriveUid] = rec;
                _retries.Remove(rec.DriveUid);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                int attempt = Math.Min(retry.Attempts + 1, 9);
                _retries[rec.DriveUid] = (now.AddSeconds(Math.Min(300, 1 << attempt)), attempt);
            }
        }
        Status = (_retries.Count == 0 ? "Storage history logging enabled."
            : $"Storage history write failed for {_retries.Count} drive(s). Retry pending.")
            + (_pruneFailed ? " Retention cleanup will retry." : "");
    }
}
