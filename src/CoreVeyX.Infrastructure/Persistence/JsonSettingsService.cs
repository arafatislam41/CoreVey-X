using System.Text.Json;
using System.Text.Json.Serialization;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Services;

namespace CoreVeyX.Infrastructure.Persistence;

public sealed class JsonSettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public AppSettings Current { get; private set; } = new();
    public string SettingsFilePath { get; }
    public event EventHandler<AppSettings>? SettingsChanged;

    public JsonSettingsService(string? customSettingsPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customSettingsPath))
        {
            SettingsFilePath = customSettingsPath;
            return;
        }

        // Portable edition uses .\data\; installed edition uses %LOCALAPPDATA%\CoreVeyX after migration
        SettingsFilePath = LegacyDataMigrationService.ResolveStorePath("settings.json");
    }

    public bool HasPersistedStartupPreference { get; private set; }
    private bool _unreadable;
    private bool _preserveDamagedFile;
    private string BackupPath => SettingsFilePath + ".bak";

    private async Task<AppSettings> ReadAsync(string path, CancellationToken ct)
    {
        var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.EnumerateObject().Any())
            throw new JsonException("Empty settings document.");
        var value = doc.RootElement.Deserialize<AppSettings>(JsonOptions)!;
        // Older or partial documents may have usable preferences but no record of network consent.
        if (!doc.RootElement.TryGetProperty(nameof(AppSettings.AutomaticUpdateChecksEnabled), out _))
            value.NetworkReviewRequired = true;
        HasPersistedStartupPreference = path == SettingsFilePath &&
            doc.RootElement.EnumerateObject().Count(p => p.Name.Equals(nameof(AppSettings.StartWithWindows), StringComparison.OrdinalIgnoreCase)) == 1 &&
            doc.RootElement.TryGetProperty(nameof(AppSettings.StartWithWindows), out var pref) &&
            pref.ValueKind is JsonValueKind.True or JsonValueKind.False;
        Normalize(value);
        return value;
    }

    private static void Normalize(AppSettings value)
    {
        if (value.NetworkReviewRequired)
        {
            value.AutomaticUpdateChecksEnabled = false;
            value.AutomaticDownloadEnabled = false;
        }
        value.ExpandedNavigationGroups ??= ["hardware", "storage"];
        value.ExpandedSections ??= new(StringComparer.OrdinalIgnoreCase);
        value.SelectedModuleTabs ??= new(StringComparer.OrdinalIgnoreCase);
        value.PollingIntervalMs = Math.Clamp(value.PollingIntervalMs, 1000, 10000);
        value.BackgroundRefreshIntervalMs = Math.Clamp(value.BackgroundRefreshIntervalMs, 2000, 60000);
        value.SmartRefreshIntervalSeconds = Math.Clamp(value.SmartRefreshIntervalSeconds, 60, 3600);
        value.HistoryRetentionDays = Math.Clamp(value.HistoryRetentionDays, 1, 365);
        if (value.AlertRules is null || value.AlertRules.Count == 0)
            value.AlertRules = AppSettings.CreateDefaultAlertRules();
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _saveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                HasPersistedStartupPreference = false;
                Current = await ReadAsync(SettingsFilePath, cancellationToken).ConfigureAwait(false);
                _unreadable = _preserveDamagedFile = false;
                return Current;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                bool missing = ex is FileNotFoundException or DirectoryNotFoundException;
                _unreadable = !missing && ex is not JsonException;
                _preserveDamagedFile = ex is JsonException;
                try { Current = await ReadAsync(BackupPath, cancellationToken).ConfigureAwait(false); }
                catch (Exception backupError) when (backupError is JsonException or IOException or UnauthorizedAccessException)
                {
                    Current = new AppSettings();
                    if (missing && backupError is FileNotFoundException or DirectoryNotFoundException)
                    {
                        await WriteLockedAsync(Current, cancellationToken, createOnly: true).ConfigureAwait(false);
                        return Current;
                    }
                }
                Current.NetworkReviewRequired = true;
                Normalize(Current);
                Current.RedactSensitiveIdentifiersInExports = true;
                Current.MaskSerialNumbersInUi = true;
                return Current;
            }
        }
        finally { _saveLock.Release(); }
    }

    private readonly SemaphoreSlim _saveLock = new(1, 1);

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        await _saveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_unreadable) throw new IOException("Settings could not be read. Reopen the file before saving.");
            Normalize(settings);
            await WriteLockedAsync(settings, cancellationToken, createOnly: false).ConfigureAwait(false);
            Current = settings;
        }
        finally { _saveLock.Release(); }

        SettingsChanged?.Invoke(this, settings);
    }

    private async Task WriteLockedAsync(AppSettings settings, CancellationToken cancellationToken, bool createOnly)
    {
        string? tempPath = null;
        try
        {
            var dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            // Unique temp file per atomic save prevents concurrent .tmp collisions (AUD-017)
            tempPath = $"{SettingsFilePath}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (createOnly || !File.Exists(SettingsFilePath))
                File.Move(tempPath, SettingsFilePath);
            else
            {
                // Capture the exact displaced file, even if an autosave runs immediately after recovery.
                string backup = _preserveDamagedFile
                    ? $"{SettingsFilePath}.corrupt-{Guid.NewGuid():N}" : BackupPath;
                File.Replace(tempPath, SettingsFilePath, backup);
            }
            _preserveDamagedFile = false;
            tempPath = null;
        }
        finally
        {
            if (tempPath is not null)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
    }
}
