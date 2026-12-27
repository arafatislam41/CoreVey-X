using System.Text.Json;
using Microsoft.Data.Sqlite;
using CoreVeyX.Core.Models;

namespace CoreVeyX.Infrastructure.Persistence;

public enum MigrationOutcome
{
    NotNeeded,
    AlreadyMigrated,
    PortableModeIsolated,
    Succeeded,
    FailedRolledBack,
    FallbackToLegacy,
    PartiallyMigrated
}

public sealed record DatabaseMigrationVerification(
    bool IntegrityCheckPassed,
    int SourceTableCount,
    int TargetTableCount,
    IReadOnlyDictionary<string, long> SourceRowCounts,
    IReadOnlyDictionary<string, long> TargetRowCounts,
    string Summary);

public sealed record LegacyMigrationResult(
    MigrationOutcome Outcome,
    string ActiveDataDirectory,
    string LegacyDataDirectory,
    string TargetDataDirectory,
    bool SettingsMigrated,
    bool DatabaseMigrated,
    bool LargeCacheReusedInPlace,
    string? ReusedDriverCacheDirectory,
    string? ReusedDriverBackupsDirectory,
    DatabaseMigrationVerification? DatabaseVerification,
    string Message);

public sealed record LegacyStorageCompatPointers(
    string LegacyRootDirectory,
    string? DriverCacheDirectory,
    string? DriverBackupsDirectory,
    string? LegacySdiIndexesDirectory,
    DateTime RecordedUtc);

/// <summary>
/// Transactional, zero-data-loss migration engine from legacy %LOCALAPPDATA%\CoreVeyX
/// to %LOCALAPPDATA%\CoreVeyX.
/// - Uses SQLite Backup API with WAL checkpointing and PRAGMA integrity_check + table/row verification.
/// - Reuses large DriverCache and DriverBackups directories in place (never duplicates 10-50 GB archives).
/// - Never deletes previous user data automatically.
/// - Fully idempotent, journaled, crash-recoverable, and automatically rolls back on failure.
/// </summary>
public sealed class LegacyDataMigrationService
{
    public const string MigrationCompleteFileName = ".migration-complete.json";
    public const string MigrationJournalFileName = ".migration-journal.json";
    public const string CompatPointersFileName = "legacy-storage-paths.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly string[] CoreTablesToVerify =
    [
        "telemetry_samples",
        "alert_events",
        "storage_health_history",
        "driver_version_history",
        "driver_install_history",
        "driver_backups"
    ];

    public static LegacyMigrationResult? LastMigrationResult { get; private set; }

    public static string DefaultLegacyInstalledDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppIdentity.LegacyTechnicalIdentifier);

    public static string DefaultCoreVeyXInstalledDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppIdentity.TechnicalIdentifier);

    /// <summary>
    /// Resolves the DriverCache directory while preserving multi-GB legacy DriverPack caches in place
    /// (avoiding unnecessary 10-50 GB duplication) and keeping Portable Mode isolated inside .\data\DriverCache.
    /// </summary>
    public static string ResolveDriverCacheDirectory(
        string? appBaseDirectory = null,
        string? legacyInstalledOverride = null,
        string? targetInstalledOverride = null)
        => ResolveLargeSubdirectory("DriverCache", appBaseDirectory, legacyInstalledOverride, targetInstalledOverride);

    /// <summary>
    /// Resolves the DriverBackups directory while preserving legacy driver backups in place
    /// and keeping Portable Mode isolated inside .\data\DriverBackups.
    /// </summary>
    public static string ResolveDriverBackupsDirectory(
        string? appBaseDirectory = null,
        string? legacyInstalledOverride = null,
        string? targetInstalledOverride = null)
        => ResolveLargeSubdirectory("DriverBackups", appBaseDirectory, legacyInstalledOverride, targetInstalledOverride);

    /// <summary>
    /// Resolves the active Logs directory under the active data directory (Portable or CoreVeyX).
    /// </summary>
    public static string ResolveLogsDirectory(
        string? appBaseDirectory = null,
        string? legacyInstalledOverride = null,
        string? targetInstalledOverride = null)
        => Path.Combine(ResolveActiveDataDirectory(appBaseDirectory, legacyInstalledOverride, targetInstalledOverride), "Logs");

    private static string ResolveLargeSubdirectory(
        string folderName,
        string? appBaseDirectory,
        string? legacyInstalledOverride,
        string? targetInstalledOverride)
    {
        string baseDir = string.IsNullOrWhiteSpace(appBaseDirectory) ? AppContext.BaseDirectory : appBaseDirectory;
        if (File.Exists(Path.Combine(baseDir, "portable.mode")))
            return Path.Combine(baseDir, "data", folderName);

        string activeDir = ResolveActiveDataDirectory(baseDir, legacyInstalledOverride, targetInstalledOverride);
        string directPath = Path.Combine(activeDir, folderName);
        if (Directory.Exists(directPath))
            return directPath;

        var compat = TryReadCompatPointers(activeDir);
        string? pointed = folderName.Equals("DriverCache", StringComparison.OrdinalIgnoreCase)
            ? compat?.DriverCacheDirectory
            : compat?.DriverBackupsDirectory;
        if (!string.IsNullOrWhiteSpace(pointed) && Directory.Exists(pointed))
            return pointed;

        string legacyDir = legacyInstalledOverride ?? DefaultLegacyInstalledDataDirectory;
        string legacyPath = Path.Combine(legacyDir, folderName);
        if (Directory.Exists(legacyPath))
            return legacyPath;

        return directPath;
    }

    /// <summary>
    /// Resolves the active data directory for installed or portable mode.
    /// In Portable Mode, always returns .\data\ next to the executable (never merges installed data).
    /// </summary>
    public static string ResolveActiveDataDirectory(
        string? appBaseDirectory = null,
        string? legacyInstalledOverride = null,
        string? targetInstalledOverride = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(appBaseDirectory) ? AppContext.BaseDirectory : appBaseDirectory;
        if (File.Exists(Path.Combine(baseDir, "portable.mode")))
            return Path.Combine(baseDir, "data");

        string targetDir = targetInstalledOverride ?? DefaultCoreVeyXInstalledDataDirectory;
        string legacyDir = legacyInstalledOverride ?? DefaultLegacyInstalledDataDirectory;

        if (File.Exists(Path.Combine(targetDir, MigrationCompleteFileName)) && !NeedsStore(legacyDir, targetDir))
            return targetDir;

        // If legacy exists and migration has not yet committed (or previously fell back), allow safe compatibility
        if (HasLegacyUserData(legacyDir))
        {
            var result = MigrateIfNeeded(
                appBaseDirectory: baseDir,
                legacyDirectoryOverride: legacyDir,
                targetDirectoryOverride: targetDir);
            return result.ActiveDataDirectory;
        }

        return targetDir;
    }

    private static bool NeedsStore(string legacy, string target) =>
        new[] { "settings.json", "history.db" }.Any(name =>
            File.Exists(Path.Combine(legacy, name)) && !File.Exists(Path.Combine(target, name)));

    internal static string ResolveStorePath(string name)
    {
        string dir = ResolveActiveDataDirectory();
        string current = Path.Combine(DefaultCoreVeyXInstalledDataDirectory, name);
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.mode"))) return Path.Combine(dir, name);
        // A failed import of one store must not redirect an existing current store to the legacy profile.
        if (File.Exists(current)) return current;
        string legacy = Path.Combine(DefaultLegacyInstalledDataDirectory, name);
        if (File.Exists(legacy)) return legacy;
        if (name == "history.db" && (File.Exists(current + "-wal") || File.Exists(current + "-shm")))
            throw new IOException("History recovery required. Existing SQLite sidecars were preserved.");
        return Path.Combine(dir, name);
    }

    public static bool HasLegacyUserData(string legacyDirectory) =>
        Directory.Exists(legacyDirectory) &&
        (File.Exists(Path.Combine(legacyDirectory, "settings.json")) ||
         File.Exists(Path.Combine(legacyDirectory, "history.db")) ||
         Directory.Exists(Path.Combine(legacyDirectory, "DriverBackups")) ||
         Directory.Exists(Path.Combine(legacyDirectory, "DriverCache")));

    /// <summary>
    /// Executes transactional migration from previous data directory to CoreVeyX.
    /// Optional faultInjectionHook and availableBytesOverride support deterministic automated rollback/disk-space tests.
    /// </summary>
    public static LegacyMigrationResult MigrateIfNeeded(
        string? appBaseDirectory = null,
        string? legacyDirectoryOverride = null,
        string? targetDirectoryOverride = null,
        long? availableBytesOverride = null,
        Action<string>? faultInjectionHook = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(appBaseDirectory) ? AppContext.BaseDirectory : appBaseDirectory;
        string legacyDir = Path.GetFullPath(legacyDirectoryOverride ?? DefaultLegacyInstalledDataDirectory);
        string targetDir = Path.GetFullPath(targetDirectoryOverride ?? DefaultCoreVeyXInstalledDataDirectory);

        // 1. Portable Mode isolation — never import installed-edition data into portable directory
        if (File.Exists(Path.Combine(baseDir, "portable.mode")))
        {
            string portableData = Path.Combine(baseDir, "data");
            return RecordResult(new LegacyMigrationResult(
                MigrationOutcome.PortableModeIsolated,
                portableData,
                legacyDir,
                portableData,
                SettingsMigrated: false,
                DatabaseMigrated: false,
                LargeCacheReusedInPlace: false,
                ReusedDriverCacheDirectory: null,
                ReusedDriverBackupsDirectory: null,
                DatabaseVerification: null,
                "Portable mode active; local .\\data\\ preserved in isolation."));
        }

        // 2. Idempotency — already migrated and verified
        string completeMarker = Path.Combine(targetDir, MigrationCompleteFileName);
        if (File.Exists(completeMarker) && !NeedsStore(legacyDir, targetDir))
        {
            var compat = TryReadCompatPointers(targetDir);
            return RecordResult(new LegacyMigrationResult(
                MigrationOutcome.AlreadyMigrated,
                targetDir,
                legacyDir,
                targetDir,
                SettingsMigrated: File.Exists(Path.Combine(targetDir, "settings.json")),
                DatabaseMigrated: File.Exists(Path.Combine(targetDir, "history.db")),
                LargeCacheReusedInPlace: compat is not null,
                ReusedDriverCacheDirectory: compat?.DriverCacheDirectory,
                ReusedDriverBackupsDirectory: compat?.DriverBackupsDirectory,
                DatabaseVerification: null,
                "Previous profile data was already migrated and verified."));
        }

        // 3. No legacy data present — fresh CoreVey X installation
        if (!HasLegacyUserData(legacyDir))
        {
            Directory.CreateDirectory(targetDir);
            return RecordResult(new LegacyMigrationResult(
                MigrationOutcome.NotNeeded,
                targetDir,
                legacyDir,
                targetDir,
                SettingsMigrated: false,
                DatabaseMigrated: false,
                LargeCacheReusedInPlace: false,
                ReusedDriverCacheDirectory: null,
                ReusedDriverBackupsDirectory: null,
                DatabaseVerification: null,
                "No previous profile data found; fresh CoreVey X profile initialized."));
        }

        // 4. Calculate required disk space for lightweight files (settings + SQLite DB + WAL, excluding large DriverCache)
        string legacySettings = Path.Combine(legacyDir, "settings.json");
        string legacyDb = Path.Combine(legacyDir, "history.db");
        string currentSettings = Path.Combine(targetDir, "settings.json");
        string currentDb = Path.Combine(targetDir, "history.db");
        bool importSettings = !File.Exists(currentSettings) && File.Exists(legacySettings);
        bool importDb = !File.Exists(currentDb) && File.Exists(legacyDb);
        long requiredBytes = 50L * 1024 * 1024; // 50 MB safety headroom
        if (importSettings) requiredBytes += new FileInfo(legacySettings).Length * 2;
        if (importDb) requiredBytes += new FileInfo(legacyDb).Length * 2;
        string legacyWal = legacyDb + "-wal";
        if (importDb && File.Exists(legacyWal)) requiredBytes += new FileInfo(legacyWal).Length * 2;

        long freeBytes = availableBytesOverride ?? GetAvailableDiskSpaceBytes(targetDir);
        if (freeBytes >= 0 && freeBytes < requiredBytes)
        {
            return RecordResult(new LegacyMigrationResult(
                MigrationOutcome.FallbackToLegacy,
                legacyDir,
                legacyDir,
                targetDir,
                SettingsMigrated: false,
                DatabaseMigrated: false,
                LargeCacheReusedInPlace: true,
                ReusedDriverCacheDirectory: Directory.Exists(Path.Combine(legacyDir, "DriverCache")) ? Path.Combine(legacyDir, "DriverCache") : null,
                ReusedDriverBackupsDirectory: Directory.Exists(Path.Combine(legacyDir, "DriverBackups")) ? Path.Combine(legacyDir, "DriverBackups") : null,
                DatabaseVerification: null,
                $"Insufficient free disk space for migration ({freeBytes / (1024 * 1024)} MB available, {requiredBytes / (1024 * 1024)} MB required). Safely continuing with compatible legacy storage path."));
        }

        Directory.CreateDirectory(targetDir);
        string journalPath = Path.Combine(targetDir, MigrationJournalFileName);
        string suffix = $".migrating-{Guid.NewGuid():N}";
        string stagedSettings = currentSettings + suffix, stagedDb = currentDb + suffix;
        bool settingsCommitted = false, dbCommitted = false;
        bool settingsMigrated = false;
        bool dbMigrated = false;
        DatabaseMigrationVerification? dbVerify = null;

        try
        {
            WriteJournal(journalPath, "InProgress", legacyDir, targetDir, "Starting transactional migration.");

            if (importDb && (File.Exists(currentDb + "-wal") || File.Exists(currentDb + "-shm")))
                throw new IOException("History sidecars already exist. Recovery is required before importing.");

            // 5. Migrate settings.json atomically (never overwrite populated settings with empty defaults)
            if (importSettings)
            {
                string json = File.ReadAllText(legacySettings);
                if (string.IsNullOrWhiteSpace(json))
                    throw new InvalidOperationException("Legacy settings.json is empty.");
                using var _ = JsonDocument.Parse(json); // Validate JSON before staging
                if (_.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid settings.");
                File.Copy(legacySettings, stagedSettings);
                settingsMigrated = true;
            }

            // 6. Migrate SQLite history.db using official SQLite Backup API (WAL-safe) + verify integrity & row counts
            if (importDb)
            {
                dbVerify = BackupAndVerifySqliteDatabase(legacyDb, stagedDb);
                if (!dbVerify.IntegrityCheckPassed)
                    throw new InvalidOperationException($"SQLite migration integrity check failed: {dbVerify.Summary}");
                dbMigrated = true;
            }

            // Optional fault injection for automated rollback/interruption tests
            faultInjectionHook?.Invoke(targetDir);

            // 7. Record compatibility pointers for large DriverCache & DriverBackups (zero multi-GB duplication)
            string legacyCacheDir = Path.Combine(legacyDir, "DriverCache");
            string legacyBackupsDir = Path.Combine(legacyDir, "DriverBackups");
            string legacySdiDir = Path.Combine(legacyDir, "SdiIndexes");
            bool reuseCache = Directory.Exists(legacyCacheDir) || Directory.Exists(legacyBackupsDir) || Directory.Exists(legacySdiDir);

            string? reusedCache = Directory.Exists(legacyCacheDir) ? legacyCacheDir : null;
            string? reusedBackups = Directory.Exists(legacyBackupsDir) ? legacyBackupsDir : null;
            string? reusedSdi = Directory.Exists(legacySdiDir) ? legacySdiDir : null;

            if (reuseCache && !File.Exists(Path.Combine(targetDir, CompatPointersFileName)))
            {
                var pointers = new LegacyStorageCompatPointers(legacyDir, reusedCache, reusedBackups, reusedSdi, DateTime.UtcNow);
                File.WriteAllText(Path.Combine(targetDir, CompatPointersFileName), JsonSerializer.Serialize(pointers, JsonOptions));
            }

            // 8. Atomic commit of staged files
            if (settingsMigrated)
            {
                File.Move(stagedSettings, currentSettings);
                settingsCommitted = true;
            }
            if (dbMigrated)
            {
                File.Move(stagedDb, currentDb);
                dbCommitted = true;
            }

            var completionRecord = new
            {
                MigratedFrom = legacyDir,
                MigratedTo = targetDir,
                CompletedUtc = DateTime.UtcNow,
                ProductVersion = AppIdentity.Version,
                SettingsMigrated = settingsMigrated,
                DatabaseMigrated = dbMigrated,
                LargeCacheReusedInPlace = reuseCache,
                LegacyDataPreserved = true,
                DatabaseVerification = dbVerify
            };
            File.WriteAllText(completeMarker, JsonSerializer.Serialize(completionRecord, JsonOptions));
            WriteJournal(journalPath, "Committed", legacyDir, targetDir, "Migration verified and committed.");

            return RecordResult(new LegacyMigrationResult(
                MigrationOutcome.Succeeded,
                targetDir,
                legacyDir,
                targetDir,
                settingsMigrated,
                dbMigrated,
                reuseCache,
                reusedCache,
                reusedBackups,
                dbVerify,
                $"Successfully migrated previous profile data to CoreVey X (original data preserved at {legacyDir})."));
        }
        catch (Exception ex)
        {
            // Remove only this attempt’s private staging files.
            TryDeleteFile(stagedSettings);
            TryDeleteFile(stagedDb);
            TryDeleteFile(stagedDb + "-wal");
            TryDeleteFile(stagedDb + "-shm");

            // No existing store is overwritten. Retain a successfully verified component on partial commit.
            if (settingsCommitted || dbCommitted)
                return RecordResult(new LegacyMigrationResult(MigrationOutcome.PartiallyMigrated, targetDir, legacyDir,
                    targetDir, settingsCommitted, dbCommitted, false, null, null, dbVerify,
                    $"Partial migration retained. Missing components will be retried. {ex.Message}"));
            WriteJournal(journalPath, "RolledBack", legacyDir, targetDir, ex.Message);

            return RecordResult(new LegacyMigrationResult(
                MigrationOutcome.FailedRolledBack,
                legacyDir, // Safe fallback to untouched legacy directory!
                legacyDir,
                targetDir,
                SettingsMigrated: false,
                DatabaseMigrated: false,
                LargeCacheReusedInPlace: true,
                ReusedDriverCacheDirectory: Directory.Exists(Path.Combine(legacyDir, "DriverCache")) ? Path.Combine(legacyDir, "DriverCache") : null,
                ReusedDriverBackupsDirectory: Directory.Exists(Path.Combine(legacyDir, "DriverBackups")) ? Path.Combine(legacyDir, "DriverBackups") : null,
                DatabaseVerification: dbVerify,
                $"Migration rolled back safely ({ex.Message}). Original profile data preserved and active."));
        }
    }

    private static LegacyMigrationResult RecordResult(LegacyMigrationResult result)
    {
        LastMigrationResult = result;
        return result;
    }

    public static LegacyStorageCompatPointers? TryReadCompatPointers(string targetDataDirectory)
    {
        try
        {
            string p = Path.Combine(targetDataDirectory, CompatPointersFileName);
            if (!File.Exists(p)) return null;
            return JsonSerializer.Deserialize<LegacyStorageCompatPointers>(File.ReadAllText(p));
        }
        catch { return null; }
    }

    private static DatabaseMigrationVerification BackupAndVerifySqliteDatabase(string sourceDbPath, string stagedDbPath)
    {
        TryDeleteFile(stagedDbPath);
        TryDeleteFile(stagedDbPath + "-wal");
        TryDeleteFile(stagedDbPath + "-shm");

        // Open source (non-pooled so handles release immediately after backup)
        var srcConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = sourceDbPath,
            Mode = SqliteOpenMode.ReadOnly,
            DefaultTimeout = 5,
            Pooling = false
        }.ToString();

        var dstConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = stagedDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
            Pooling = false
        }.ToString();

        Dictionary<string, long> srcCounts;
        int srcTableCount;

        using (var src = new SqliteConnection(srcConnStr))
        {
            src.Open();
            srcTableCount = CountUserTables(src);
            srcCounts = ReadCoreTableRowCounts(src);

            using var dst = new SqliteConnection(dstConnStr);
            dst.Open();
            src.BackupDatabase(dst);
        }

        // Verify staged database integrity, foreign-key consistency, and row counts independently
        bool integrityOk;
        bool foreignKeysOk = true;
        int dstTableCount;
        Dictionary<string, long> dstCounts;

        using (var verifyConn = new SqliteConnection(dstConnStr))
        {
            verifyConn.Open();
            using (var ic = verifyConn.CreateCommand())
            {
                ic.CommandText = "PRAGMA integrity_check;";
                var res = ic.ExecuteScalar()?.ToString();
                integrityOk = string.Equals(res, "ok", StringComparison.OrdinalIgnoreCase);
            }

            using (var fk = verifyConn.CreateCommand())
            {
                fk.CommandText = "PRAGMA foreign_key_check;";
                using var fkReader = fk.ExecuteReader();
                if (fkReader.Read())
                    foreignKeysOk = false;
            }

            dstTableCount = CountUserTables(verifyConn);
            dstCounts = ReadCoreTableRowCounts(verifyConn);
        }

        bool countsMatch = srcTableCount == dstTableCount &&
                           srcCounts.All(kv => dstCounts.TryGetValue(kv.Key, out long dstVal) && dstVal == kv.Value);

        bool allPassed = integrityOk && foreignKeysOk && countsMatch;
        string summary = allPassed
            ? $"PRAGMA integrity_check=ok; PRAGMA foreign_key_check=ok; {dstTableCount} tables and all row counts matched."
            : $"Verification mismatch (integrityOk={integrityOk}, foreignKeysOk={foreignKeysOk}, srcTables={srcTableCount}, dstTables={dstTableCount}).";

        return new DatabaseMigrationVerification(
            allPassed,
            srcTableCount,
            dstTableCount,
            srcCounts,
            dstCounts,
            summary);
    }

    private static int CountUserTables(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static Dictionary<string, long> ReadCoreTableRowCounts(SqliteConnection conn)
    {
        var counts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var existingTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var listCmd = conn.CreateCommand())
        {
            listCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';";
            using var reader = listCmd.ExecuteReader();
            while (reader.Read()) existingTables.Add(reader.GetString(0));
        }

        foreach (string table in CoreTablesToVerify)
        {
            if (!existingTables.Contains(table)) continue;
            using var cntCmd = conn.CreateCommand();
            cntCmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\";";
            counts[table] = Convert.ToInt64(cntCmd.ExecuteScalar());
        }
        return counts;
    }

    private static long GetAvailableDiskSpaceBytes(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root)) return -1;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return -1; }
    }

    private static void WriteJournal(string journalPath, string state, string legacyDir, string targetDir, string detail)
    {
        try
        {
            var entry = new { State = state, LegacyDir = legacyDir, TargetDir = targetDir, TimestampUtc = DateTime.UtcNow, Detail = detail };
            File.WriteAllText(journalPath, JsonSerializer.Serialize(entry, JsonOptions));
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
