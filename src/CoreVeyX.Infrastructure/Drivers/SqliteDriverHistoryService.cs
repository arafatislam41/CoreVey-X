using Microsoft.Data.Sqlite;
using System.Management;
using CoreVeyX.Infrastructure.Persistence;
using CoreVeyX.Core.Drivers;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Services;

namespace CoreVeyX.Infrastructure.Drivers;

/// <summary>
/// Persists driver version history, installation results, backups, and ignored versions
/// in the existing local SQLite database (migrating schema cleanly to v3 while preserving all v1/v2 data).
/// </summary>
public sealed class SqliteDriverHistoryService : IDriverHistoryService
{
    private readonly string _connectionString;
    private bool _initialized;
    private readonly SemaphoreSlim _initGate = new(1, 1);

    private readonly Func<DateTime?> _boot;
    private static DateTime? ReadBootTime()
    {
        try
        {
            using var query = new ManagementObjectSearcher("SELECT LastBootUpTime FROM Win32_OperatingSystem");
            using var rows = query.Get();
            foreach (ManagementObject row in rows)
                if (row["LastBootUpTime"] is string raw) return ManagementDateTimeConverter.ToDateTime(raw).ToUniversalTime();
        }
        catch (Exception) { /* Missing boot evidence leaves pending records intact. */ }
        return null;
    }

    public SqliteDriverHistoryService(string? databasePath = null, Func<DateTime?>? boot = null)
    {
        _boot = boot ?? ReadBootTime;
        string dbPath = databasePath ?? ResolveDefaultDbPath();
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    private static string ResolveDefaultDbPath() =>
        LegacyDataMigrationService.ResolveStorePath("history.db");

    private async Task<SqliteConnection> OpenInitializedAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        if (!_initialized)
        {
            await _initGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!_initialized)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
                        PRAGMA journal_mode=WAL;
                        CREATE TABLE IF NOT EXISTS schema_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                        CREATE TABLE IF NOT EXISTS driver_version_history (
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            device_instance_id TEXT NOT NULL,
                            device_name TEXT NOT NULL,
                            provider TEXT NOT NULL,
                            version TEXT NOT NULL,
                            driver_date_utc TEXT,
                            inf_file_name TEXT NOT NULL,
                            observed_utc TEXT NOT NULL,
                            source TEXT NOT NULL
                        );
                        CREATE INDEX IF NOT EXISTS idx_drv_ver_dev ON driver_version_history(device_instance_id, observed_utc);
                        CREATE TABLE IF NOT EXISTS driver_install_history (
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            timestamp_utc TEXT NOT NULL,
                            device_instance_id TEXT NOT NULL,
                            device_name TEXT NOT NULL,
                            action TEXT NOT NULL,
                            previous_version TEXT,
                            target_version TEXT,
                            outcome TEXT NOT NULL,
                            backup_created INTEGER NOT NULL,
                            restore_point_created INTEGER NOT NULL,
                            restart_required INTEGER NOT NULL,
                            details TEXT NOT NULL
                        );
                        CREATE TABLE IF NOT EXISTS driver_activation_evidence (
                            history_id INTEGER PRIMARY KEY REFERENCES driver_install_history(id) ON DELETE CASCADE,
                            provider TEXT, published_inf TEXT, boot_utc TEXT
                        );
                        CREATE TABLE IF NOT EXISTS driver_backups (
                            backup_id TEXT PRIMARY KEY,
                            created_utc TEXT NOT NULL,
                            device_instance_id TEXT NOT NULL,
                            device_name TEXT NOT NULL,
                            provider TEXT NOT NULL,
                            version TEXT NOT NULL,
                            inf_file_name TEXT NOT NULL,
                            backup_directory TEXT NOT NULL,
                            manifest_sha256 TEXT NOT NULL,
                            size_bytes INTEGER NOT NULL,
                            is_restorable INTEGER NOT NULL,
                            notes TEXT NOT NULL
                        );
                        CREATE TABLE IF NOT EXISTS driver_ignored_versions (
                            ignore_key TEXT PRIMARY KEY,
                            created_utc TEXT NOT NULL
                        );
                        INSERT OR REPLACE INTO schema_meta(key, value) VALUES('driver_schema_version', '3');
                        """;
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    _initialized = true;
                }
            }
            finally { _initGate.Release(); }
        }
        return conn;
    }

    public async Task RecordDeviceVersionsAsync(IReadOnlyList<InstalledDriverDevice> devices, string source, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        string now = DateTime.UtcNow.ToString("O");

        foreach (var d in devices)
        {
            if (!d.HasDriverInstalled || string.IsNullOrWhiteSpace(d.DriverVersion)) continue;

            // Avoid duplicate consecutive identical version rows for the same device
            using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT version FROM driver_version_history WHERE device_instance_id = $id ORDER BY id DESC LIMIT 1";
            check.Parameters.AddWithValue("$id", d.DeviceInstanceId);
            var lastVer = (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))?.ToString();
            if (string.Equals(lastVer, d.DriverVersion, StringComparison.OrdinalIgnoreCase))
                continue;

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO driver_version_history(device_instance_id, device_name, provider, version, driver_date_utc, inf_file_name, observed_utc, source)
                VALUES($id, $name, $prov, $ver, $dt, $inf, $obs, $src)
                """;
            ins.Parameters.AddWithValue("$id", d.DeviceInstanceId);
            ins.Parameters.AddWithValue("$name", d.DeviceName);
            ins.Parameters.AddWithValue("$prov", d.DriverProvider ?? string.Empty);
            ins.Parameters.AddWithValue("$ver", d.DriverVersion);
            ins.Parameters.AddWithValue("$dt", d.DriverDateUtc?.ToString("O") ?? (object)DBNull.Value);
            ins.Parameters.AddWithValue("$inf", d.InfFileName ?? string.Empty);
            ins.Parameters.AddWithValue("$obs", now);
            ins.Parameters.AddWithValue("$src", source);
            await ins.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DriverVersionHistoryRecord>> GetVersionHistoryAsync(string deviceInstanceId, CancellationToken cancellationToken = default)
    {
        var list = new List<DriverVersionHistoryRecord>();
        await using var conn = await OpenInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, device_instance_id, device_name, provider, version, driver_date_utc, inf_file_name, observed_utc, source FROM driver_version_history WHERE device_instance_id = $id ORDER BY id ASC";
        cmd.Parameters.AddWithValue("$id", deviceInstanceId);

        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            DateTime? drvDate = r.IsDBNull(5) ? null : DateTime.Parse(r.GetString(5)).ToUniversalTime();
            list.Add(new DriverVersionHistoryRecord(
                r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                drvDate, r.GetString(6), DateTime.Parse(r.GetString(7)).ToUniversalTime(), r.GetString(8)));
        }
        return list;
    }

    public async Task RecordInstallHistoryAsync(DriverInstallHistoryRecord record, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        var boot = record.BootUtc ?? (record.RestartRequired ? _boot() : null);
        using var transaction = conn.BeginTransaction();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO driver_install_history(timestamp_utc, device_instance_id, device_name, action, previous_version, target_version, outcome, backup_created, restore_point_created, restart_required, details)
            VALUES($ts, $id, $name, $act, $prev, $tgt, $out, $bkp, $rp, $rst, $det);
            INSERT INTO driver_activation_evidence(history_id,provider,published_inf,boot_utc)
            VALUES(last_insert_rowid(),$provider,$inf,$boot);
            """;
        cmd.Parameters.AddWithValue("$ts", record.TimestampUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$id", record.DeviceInstanceId);
        cmd.Parameters.AddWithValue("$name", record.DeviceName);
        cmd.Parameters.AddWithValue("$act", record.Action);
        cmd.Parameters.AddWithValue("$prev", record.PreviousVersion ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$tgt", record.TargetVersion ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$out", record.Outcome.ToString());
        cmd.Parameters.AddWithValue("$bkp", record.BackupCreated ? 1 : 0);
        cmd.Parameters.AddWithValue("$rp", record.RestorePointCreated ? 1 : 0);
        cmd.Parameters.AddWithValue("$rst", record.RestartRequired ? 1 : 0);
        cmd.Parameters.AddWithValue("$det", record.Details);
        cmd.Parameters.AddWithValue("$provider", record.TargetProvider ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$inf", record.PublishedInf ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$boot", boot?.ToUniversalTime().ToString("O") ?? (object)DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        transaction.Commit();
    }

    public async Task<IReadOnlyList<DriverInstallHistoryRecord>> GetInstallHistoryAsync(int limit = 200, CancellationToken cancellationToken = default)
    {
        var list = new List<DriverInstallHistoryRecord>();
        await using var conn = await OpenInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, timestamp_utc, device_instance_id, device_name, action, previous_version, target_version, outcome, backup_created, restore_point_created, restart_required, details, provider, published_inf, boot_utc FROM driver_install_history LEFT JOIN driver_activation_evidence ON history_id=id ORDER BY id DESC LIMIT $lim";
        cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 1000));

        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            Enum.TryParse<DriverInstallOutcomeState>(r.GetString(7), out var outcome);
            list.Add(new DriverInstallHistoryRecord
            {
                Id = r.GetInt64(0),
                TimestampUtc = DateTime.Parse(r.GetString(1)).ToUniversalTime(),
                DeviceInstanceId = r.GetString(2),
                DeviceName = r.GetString(3),
                Action = r.GetString(4),
                PreviousVersion = r.IsDBNull(5) ? null : r.GetString(5),
                TargetVersion = r.IsDBNull(6) ? null : r.GetString(6),
                Outcome = outcome,
                BackupCreated = r.GetInt32(8) != 0,
                RestorePointCreated = r.GetInt32(9) != 0,
                RestartRequired = r.GetInt32(10) != 0,
                Details = r.GetString(11),
                TargetProvider = r.IsDBNull(12) ? null : r.GetString(12),
                PublishedInf = r.IsDBNull(13) ? null : r.GetString(13),
                BootUtc = r.IsDBNull(14) ? null : DateTime.Parse(r.GetString(14)).ToUniversalTime()
            });
        }
        return list;
    }

    public async Task SaveBackupRecordAsync(DriverBackupRecord backup, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO driver_backups(backup_id, created_utc, device_instance_id, device_name, provider, version, inf_file_name, backup_directory, manifest_sha256, size_bytes, is_restorable, notes)
            VALUES($bid, $ts, $did, $name, $prov, $ver, $inf, $dir, $sha, $sz, $rest, $notes)
            """;
        cmd.Parameters.AddWithValue("$bid", backup.BackupId);
        cmd.Parameters.AddWithValue("$ts", backup.CreatedUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$did", backup.DeviceInstanceId);
        cmd.Parameters.AddWithValue("$name", backup.DeviceName);
        cmd.Parameters.AddWithValue("$prov", backup.Provider);
        cmd.Parameters.AddWithValue("$ver", backup.Version);
        cmd.Parameters.AddWithValue("$inf", backup.InfFileName);
        cmd.Parameters.AddWithValue("$dir", backup.BackupDirectory);
        cmd.Parameters.AddWithValue("$sha", backup.ManifestSha256);
        cmd.Parameters.AddWithValue("$sz", backup.SizeBytes);
        cmd.Parameters.AddWithValue("$rest", backup.IsRestorable ? 1 : 0);
        cmd.Parameters.AddWithValue("$notes", backup.Notes);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DriverBackupRecord>> GetBackupRecordsAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<DriverBackupRecord>();
        await using var conn = await OpenInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT backup_id, created_utc, device_instance_id, device_name, provider, version, inf_file_name, backup_directory, manifest_sha256, size_bytes, is_restorable, notes FROM driver_backups ORDER BY created_utc DESC";

        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new DriverBackupRecord
            {
                BackupId = r.GetString(0),
                CreatedUtc = DateTime.Parse(r.GetString(1)).ToUniversalTime(),
                DeviceInstanceId = r.GetString(2),
                DeviceName = r.GetString(3),
                Provider = r.GetString(4),
                Version = r.GetString(5),
                InfFileName = r.GetString(6),
                BackupDirectory = r.GetString(7),
                ManifestSha256 = r.GetString(8),
                SizeBytes = r.GetInt64(9),
                IsRestorable = r.GetInt32(10) != 0,
                Notes = r.GetString(11)
            });
        }
        return list;
    }

    public async Task DeleteBackupRecordAsync(string backupId, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM driver_backups WHERE backup_id = $bid";
        cmd.Parameters.AddWithValue("$bid", backupId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task IgnoreVersionAsync(string deviceInstanceId, string version, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO driver_ignored_versions(ignore_key, created_utc) VALUES($k, $ts)";
        cmd.Parameters.AddWithValue("$k", $"{deviceInstanceId}::{version}");
        cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<HashSet<string>> GetIgnoredKeysAsync(CancellationToken cancellationToken = default)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var conn = await OpenInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ignore_key FROM driver_ignored_versions";
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            set.Add(r.GetString(0));
        return set;
    }

    public async Task<int> ReconcilePendingRestartsAsync(IReadOnlyList<InstalledDriverDevice> liveDevices, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(liveDevices);
        if (liveDevices.Count == 0) return 0;

        await using var conn = await OpenInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var sel = conn.CreateCommand();
        sel.CommandText = """
            SELECT id, device_instance_id, target_version, details, provider, published_inf, boot_utc, timestamp_utc
            FROM driver_install_history JOIN driver_activation_evidence ON history_id=id
            WHERE outcome='RestartPending' AND boot_utc IS NOT NULL
            """;
        var verified = new List<(long Id, string Details)>();
        await using (var reader = await sel.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            DateTime? currentBoot = null;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                currentBoot ??= _boot();
                if (currentBoot is null) return 0;
                if (reader.IsDBNull(2) || reader.IsDBNull(4) || reader.IsDBNull(5) ||
                    !DateTime.TryParse(reader.GetString(6), out var oldBoot) ||
                    !DateTime.TryParse(reader.GetString(7), out var operation) ||
                    currentBoot <= oldBoot.ToUniversalTime() || currentBoot <= operation.ToUniversalTime() ||
                    !DriverActivation.Matches(liveDevices, reader.GetString(1), reader.GetString(4),
                        reader.GetString(2), reader.GetString(5))) continue;
                verified.Add((reader.GetInt64(0), $"{reader.GetString(3)} | Post-reboot verified active: {reader.GetString(4)}, {reader.GetString(5)}, v{reader.GetString(2)} at {DateTime.UtcNow:O}."));
            }
        }
        int reconciled = 0;
        foreach (var row in verified)
        {
            using var upd = conn.CreateCommand();
            upd.CommandText = "UPDATE driver_install_history SET outcome='Installed', restart_required=0, details=$details WHERE id=$id AND outcome='RestartPending'";
            upd.Parameters.AddWithValue("$details", row.Details);
            upd.Parameters.AddWithValue("$id", row.Id);
            reconciled += await upd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        return reconciled;
    }
}
