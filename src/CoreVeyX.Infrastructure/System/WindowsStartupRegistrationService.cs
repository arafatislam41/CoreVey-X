using Microsoft.Win32;

namespace CoreVeyX.Infrastructure.System;

public interface IStartupRegistryStore
{
    string? GetValue(string subKeyPath, string valueName);
    void SetValue(string subKeyPath, string valueName, string value);
    void DeleteValue(string subKeyPath, string valueName);
}

internal sealed class HkcuStartupRegistryStore : IStartupRegistryStore
{
    public string? GetValue(string subKeyPath, string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
        return key?.GetValue(valueName) as string;
    }

    public void SetValue(string subKeyPath, string valueName, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true);
        key?.SetValue(valueName, value, RegistryValueKind.String);
    }

    public void DeleteValue(string subKeyPath, string valueName)
    {
        using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true);
        if (key?.GetValue(valueName) is not null)
            key.DeleteValue(valueName, throwOnMissingValue: false);
    }
}

/// <summary>
/// Manages opt-in per-user Windows startup registration (HKCU Run key).
/// Always launches in Standard Mode (never requests automatic UAC elevation).
/// </summary>
public sealed class WindowsStartupRegistrationService
{
    public const string DefaultRunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultValueName = "CoreVeyX";
    public static readonly string LegacyValueName = LegacyProfile.Id;

    private readonly string _runSubKeyPath;
    private readonly string _valueName;
    private readonly IStartupRegistryStore _store;

    public WindowsStartupRegistrationService(
        string runSubKeyPath = DefaultRunSubKeyPath,
        string valueName = DefaultValueName,
        IStartupRegistryStore? store = null)
    {
        _runSubKeyPath = runSubKeyPath;
        _valueName = valueName;
        _store = store ?? new HkcuStartupRegistryStore();
    }

    public static string BuildStartupCommand(string executablePath, bool startMinimizedToTray)
    {
        string cleanPath = (executablePath ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(cleanPath))
            throw new ArgumentException("Executable path cannot be empty.", nameof(executablePath));

        return startMinimizedToTray
            ? $"\"{cleanPath}\" --minimized-to-tray"
            : $"\"{cleanPath}\"";
    }

    private static bool Owned(string? command, string fileName)
    {
        if (string.IsNullOrEmpty(command) || command[0] != '"') return false;
        int end = command.IndexOf('"', 1);
        if (end < 2) return false;
        string path = command[1..end];
        return Path.IsPathFullyQualified(path) && Path.GetFileName(path).Equals(fileName, StringComparison.OrdinalIgnoreCase) &&
            (command[(end + 1)..].Trim() is "" or "--minimized-to-tray");
    }

    public bool ReconcileLegacyStartup(bool enabled, bool minimized, string executablePath, bool portable)
    {
        if (portable || !Path.GetFileName(executablePath).Equals("CoreVeyX.exe", StringComparison.OrdinalIgnoreCase)
            || !Path.IsPathFullyQualified(executablePath)) return false;
        try
        {
            if (!Owned(_store.GetValue(_runSubKeyPath, LegacyValueName), LegacyProfile.Launcher)) return false;
            var current = _store.GetValue(_runSubKeyPath, DefaultValueName);
            if (current != null && !Owned(current, "CoreVeyX.exe")) return false;
            return ApplyStartupPreference(enabled, minimized, executablePath);
        }
        catch { return false; }
    }

    public bool ApplyStartupPreference(bool enabled, bool startMinimizedToTray, string? executablePathOverride = null)
    {
        try
        {
            bool removeLegacy = !string.Equals(_valueName, LegacyValueName, StringComparison.OrdinalIgnoreCase)
                && Owned(_store.GetValue(_runSubKeyPath, LegacyValueName), LegacyProfile.Launcher);
            if (!enabled)
            {
                _store.DeleteValue(_runSubKeyPath, _valueName);
                if (removeLegacy)
                    _store.DeleteValue(_runSubKeyPath, LegacyValueName);
                return true;
            }

            string? exePath = executablePathOverride;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                string? procPath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(procPath) &&
                    (procPath.EndsWith("CoreVeyX.exe", StringComparison.OrdinalIgnoreCase) ||
                     procPath.EndsWith(LegacyProfile.Launcher, StringComparison.OrdinalIgnoreCase)))
                {
                    exePath = procPath;
                }
                else
                {
                    string primaryCandidate = Path.Combine(AppContext.BaseDirectory, "CoreVeyX.exe");
                    string legacyCandidate = Path.Combine(AppContext.BaseDirectory, LegacyProfile.Launcher);
                    exePath = File.Exists(primaryCandidate) ? primaryCandidate
                        : (File.Exists(legacyCandidate) ? legacyCandidate : procPath);
                }
            }

            if (string.IsNullOrWhiteSpace(exePath))
                return false;

            string cmd = BuildStartupCommand(exePath, startMinimizedToTray);
            _store.SetValue(_runSubKeyPath, _valueName, cmd);
            if (!string.Equals(cmd, _store.GetValue(_runSubKeyPath, _valueName), StringComparison.Ordinal))
                return false;
            // Only retire the old launch command after confirming the replacement was saved.
            if (removeLegacy)
                _store.DeleteValue(_runSubKeyPath, LegacyValueName);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public string? GetRegisteredCommand()
    {
        try
        {
            return _store.GetValue(_runSubKeyPath, _valueName);
        }
        catch
        {
            return null;
        }
    }

    public bool IsRegistered() => !string.IsNullOrWhiteSpace(GetRegisteredCommand());
}
