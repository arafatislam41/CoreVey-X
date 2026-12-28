using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using Microsoft.Win32;

namespace CoreVeyX.Setup;

public enum SetupActionMode
{
    CleanInstall,
    Upgrade,
    Repair,
    Uninstall
}

public sealed record ExistingInstallInfo(bool IsInstalled, string? InstalledPath, string? InstalledVersion);

public static class InstallerEngine
{
    public const string AppName = "CoreVey X";
    public const string AppVersion = "1.5.2-beta";
    public const string InstallManifestFileName = ".coreveyx-install-manifest.json";
    public static readonly string LegacyInstallManifestFileName = "." + LegacyProfile.Id.ToLowerInvariant() + "-install-manifest.json";
    public const string Publisher = "Md. Arafat Islam";
    public const string DeveloperEmail = "iamarafatislam41@gmail.com";
    public const string DeveloperCountry = "Bangladesh";
    public const string DeveloperUniversity = "United International University (UIU)";
    public const string DeveloperAcademicDepartment = "Computer Science and Engineering (CSE)";
    public const string DeveloperAcademicStatus = "Student";
    public const string DeveloperDescription = "Developed by Md. Arafat Islam, a Computer Science and Engineering student at United International University, Bangladesh.";
    public const string ProductCategory = "Hardware Intelligence & Diagnostics";
    public const string Copyright = "© 2026 Md. Arafat Islam";
    public const string UninstallRegKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\CoreVeyX";
    public static readonly string LegacyUninstallRegKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + LegacyProfile.Id;
    private const string PayloadResourceName = "CoreVeyX.Payload.zip";

    public static string DefaultInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "CoreVeyX");

    public static string LegacyDefaultInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", LegacyProfile.Id);

    public static string StartMenuShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "CoreVey X.lnk");

    public static string DesktopShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "CoreVey X.lnk");

    public static string LegacyStartMenuShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), LegacyProfile.Shortcut);

    public static string LegacyDesktopShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), LegacyProfile.Shortcut);

    public static ExistingInstallInfo DetectExistingInstallation(string? candidateDir = null)
    {
        var regPath = GetInstalledLocationFromRegistry();
        var regVer = GetInstalledVersionFromRegistry();

        var dirsToCheck = new List<string>();
        if (!string.IsNullOrWhiteSpace(candidateDir)) dirsToCheck.Add(candidateDir);
        if (!string.IsNullOrWhiteSpace(regPath)) dirsToCheck.Add(regPath);
        dirsToCheck.Add(DefaultInstallDir);
        dirsToCheck.Add(LegacyDefaultInstallDir);

        foreach (var checkDir in dirsToCheck.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string? exePath = new[]
            {
                Path.Combine(checkDir, "CoreVeyX.exe"),
                Path.Combine(checkDir, LegacyProfile.Launcher)
            }.FirstOrDefault(File.Exists);

            if (exePath is not null)
            {
                string? fileVer = regVer;
                try
                {
                    var fvi = FileVersionInfo.GetVersionInfo(exePath);
                    if (!string.IsNullOrWhiteSpace(fvi.ProductVersion))
                        fileVer = fvi.ProductVersion.Split('+')[0];
                    else if (!string.IsNullOrWhiteSpace(fvi.FileVersion))
                        fileVer = fvi.FileVersion;
                }
                catch { }

                return new ExistingInstallInfo(true, checkDir, fileVer ?? "Unknown");
            }
        }

        return new ExistingInstallInfo(false, null, null);
    }

    public static async Task InstallOrRepairAsync(
        string installDir,
        SetupActionMode mode,
        bool createStartMenuShortcut,
        bool createDesktopShortcut,
        bool registerUninstallKey,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(installDir))
            throw new ArgumentException("Installation directory cannot be empty.");

        string fullInstallDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
        ValidateSafeTargetDirectory(fullInstallDir, isUninstall: false);

        ReadOwnership(fullInstallDir, required: false);
        string verb = mode switch
        {
            SetupActionMode.Upgrade => "Upgrading",
            SetupActionMode.Repair => "Repairing",
            _ => "Installing"
        };

        progress?.Report((3, "Stopping any running application instances in target directory..."));
        StopRunningAppInstances(fullInstallDir);

        progress?.Report((6, $"Staging payload safely ({verb})..."));

        // Stage and verify the archive before replacing only manifest-owned files.
        await Task.Run(() =>
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResourceName)
                ?? throw new InvalidOperationException("Embedded installation payload not found. Rebuild installer with packaged payload.");

            DeployArchiveTransactional(
                stream,
                fullInstallDir,
                verb,
                Environment.ProcessPath,
                progress,
                beforeCommitHook: null,
                ct,
                maintenanceSource: Environment.ProcessPath);
        }, ct);

        var appExePath = File.Exists(Path.Combine(fullInstallDir, "CoreVeyX.exe"))
            ? Path.Combine(fullInstallDir, "CoreVeyX.exe")
            : Path.Combine(fullInstallDir, LegacyProfile.Launcher);

        var uninstallerPath = Path.Combine(fullInstallDir, "Uninstall-CoreVeyX.exe");

        // Create CoreVey X Start Menu & Desktop shortcuts and cleanly replace previous shortcuts
        progress?.Report((92, "Updating shortcuts..."));
        const string shortcutDesc = "CoreVey X — Hardware Intelligence & Diagnostics (by Md. Arafat Islam)";
        if (createStartMenuShortcut)
        {
            TryCreateShortcut(StartMenuShortcutPath, appExePath, fullInstallDir, shortcutDesc);
            RemoveOwnedShortcut(LegacyStartMenuShortcutPath, fullInstallDir);
        }
        if (createDesktopShortcut)
        {
            TryCreateShortcut(DesktopShortcutPath, appExePath, fullInstallDir, shortcutDesc);
            RemoveOwnedShortcut(LegacyDesktopShortcutPath, fullInstallDir);
        }

        // Register ONE entry in Windows Add/Remove Programs (HKCU — per-user, zero admin required)
        if (registerUninstallKey)
        {
            progress?.Report((96, "Registering entry in Windows Apps & Features..."));
            long totalKb = CalculateDirectorySizeKb(fullInstallDir);
            using var key = Registry.CurrentUser.CreateSubKey(UninstallRegKeyPath);
            key.SetValue("DisplayName", AppName);
            key.SetValue("DisplayVersion", AppVersion);
            key.SetValue("Publisher", Publisher);
            key.SetValue("Contact", DeveloperEmail);
            key.SetValue("Comments", $"{ProductCategory} — {DeveloperDescription}");
            key.SetValue("DisplayIcon", $"{appExePath},0");
            key.SetValue("InstallLocation", fullInstallDir);
            key.SetValue("UninstallString", $"\"{uninstallerPath}\" --uninstall");
            key.SetValue("QuietUninstallString", $"\"{uninstallerPath}\" --uninstall --silent");
            key.SetValue("ModifyPath", $"\"{uninstallerPath}\" --repair");
            key.SetValue("EstimatedSize", (int)Math.Clamp(totalKb, 1, int.MaxValue), RegistryValueKind.DWord);
            key.SetValue("NoModify", 0, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 0, RegistryValueKind.DWord);

            // Prevent duplicate Windows Apps & Features entries when upgrading from earlier versions
            RemoveRegistration(LegacyUninstallRegKeyPath, fullInstallDir);
        }

        string doneMsg = mode switch
        {
            SetupActionMode.Upgrade => $"CoreVey X upgraded to v{AppVersion} cleanly (settings & history preserved).",
            SetupActionMode.Repair => $"CoreVey X v{AppVersion} repaired successfully (settings & history preserved).",
            _ => $"CoreVey X v{AppVersion} installed successfully."
        };
        progress?.Report((100, doneMsg));
    }

    /// <summary>
    /// Extracts a ZIP payload into an isolated staging directory with canonical Zip-Slip defense,
    /// verifies critical executables and license notices before touching the existing install,
    /// backs up any prior installation, and automatically rolls back if commit fails.
    /// </summary>
    public static void DeployArchiveTransactional(
        Stream zipStream,
        string installDir,
        string verb = "Installing",
        string? selfExePath = null,
        IProgress<(double Percent, string Status)>? progress = null,
        Action<string>? beforeCommitHook = null,
        CancellationToken ct = default,
        string? maintenanceSource = null)
    {
        if (string.IsNullOrWhiteSpace(installDir))
            throw new ArgumentException("Installation directory cannot be empty.", nameof(installDir));

        string fullInstallDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
        ValidateSafeTargetDirectory(fullInstallDir, isUninstall: false);
        string parentDir = Path.GetDirectoryName(fullInstallDir)!;

        var previous = ReadOwnership(fullInstallDir, required: false);
        // Protect user data: refuse to overwrite or wipe a non-empty folder that does not belong to CoreVey X.
        if (Directory.Exists(fullInstallDir) &&
            Directory.EnumerateFileSystemEntries(fullInstallDir).Any() &&
            !IsRecognizedInstallDirectory(fullInstallDir))
        {
            throw new InvalidOperationException(
                $"Refusing to install into non-empty folder '{fullInstallDir}' because it contains existing unrelated files. " +
                $"Choose an empty folder or a dedicated subfolder such as '{Path.Combine(fullInstallDir, "CoreVeyX")}'.");
        }

        Directory.CreateDirectory(parentDir);

        string stagingDir = Path.Combine(parentDir, $".cvx_stage_{Guid.NewGuid():N}");
        string backupDir = Path.Combine(parentDir, $".cvx_backup_{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(stagingDir);

            // 1. Extract into isolated staging directory with strict canonical Zip-Slip check
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true))
            {
                ExtractArchiveSafely(archive, stagingDir, verb, progress, ct);
            }

            // 2. Verify required binaries and license notices inside staging BEFORE touching installDir
            progress?.Report((78, "Verifying staged binaries, Smartmontools & license notices..."));
            VerifyRequiredFiles(stagingDir);

            // Ensure portable.mode is never present in standard installed edition
            var stagedPortableMarker = Path.Combine(stagingDir, "portable.mode");
            if (File.Exists(stagedPortableMarker))
                File.Delete(stagedPortableMarker);

            const string maintenance = "Uninstall-CoreVeyX.exe";
            string? self = string.IsNullOrEmpty(selfExePath) ? null : Path.GetFullPath(selfExePath);
            if (maintenanceSource is not null && !PathComparer.Equals(self, Path.Combine(fullInstallDir, maintenance)))
                File.Copy(maintenanceSource, Path.Combine(stagingDir, maintenance));

            WriteInstallManifest(stagingDir, previous.Contains(maintenance));
            progress?.Report((82, "Committing application files and preserving user files..."));
            CommitOwnedFiles(fullInstallDir, stagingDir, backupDir, self, beforeCommitHook, ct);
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    // Never infer file ownership from the mere presence of an executable.
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    private static void CheckTarget(string root)
    {
        RejectLinks(root);
        if (File.Exists(Path.Combine(root, "portable.mode")) ||
            File.Exists(Path.Combine(root, "data", "settings.json")) ||
            File.Exists(Path.Combine(root, "data", "history.db")))
            throw new InvalidOperationException("This folder contains portable data. Use the portable updater or select a separate empty installation folder.");
    }

    private static void RejectLinks(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException($"Setup cannot modify a linked path: {current}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static string CheckedFile(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            relative.Split('\\', '/').Any(part => string.IsNullOrWhiteSpace(part) ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.EndsWith('.') || part.EndsWith(' ')))
            throw new InvalidDataException("Invalid installation manifest path.");

        string path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            Directory.Exists(path))
            throw new InvalidDataException($"Invalid installation file: {relative}");
        RejectLinks(path);
        return path;
    }

    private static HashSet<string> ReadOwnership(string root, bool required)
    {
        CheckTarget(root);
        var owned = new HashSet<string>(PathComparer);
        string current = CheckedFile(root, InstallManifestFileName);
        string legacy = CheckedFile(root, LegacyInstallManifestFileName);
        if (File.Exists(current) && File.Exists(legacy))
            throw new InvalidDataException("Conflicting installation manifests. Preserve both folders and verify the installation before continuing.");
        bool old = !File.Exists(current);
        string path = old ? legacy : current;
        if (!File.Exists(path))
        {
            if (required) throw new InvalidOperationException("No installation manifest found. No files have been removed.");
            return owned;
        }

        InstallManifestRecord? record;
        try { record = JsonSerializer.Deserialize<InstallManifestRecord>(File.ReadAllText(path)); }
        catch (JsonException ex) { throw new InvalidDataException("Unreadable installation manifest. No files have been removed.", ex); }
        if (record?.Files is not { Count: > 0 } || string.IsNullOrWhiteSpace(record.Version) ||
            record.AppName != (old ? LegacyProfile.DisplayName : AppName))
            throw new InvalidDataException("Installation manifest is empty or for another product.");

        foreach (string entry in record.Files)
        {
            string file = CheckedFile(root, entry);
            string relative = Path.GetRelativePath(root, file);
            if (!owned.Add(relative) || PathComparer.Equals(relative, "portable.mode") ||
                PathComparer.Equals(relative, InstallManifestFileName) || PathComparer.Equals(relative, LegacyInstallManifestFileName) ||
                (relative.StartsWith(@"data\", StringComparison.OrdinalIgnoreCase) &&
                 !relative.StartsWith(@"data\SdiIndexes\", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Invalid or protected manifest entry: {relative}");
        }
        if (!owned.Contains("CoreVeyX.exe") && !owned.Contains(LegacyProfile.Launcher))
            throw new InvalidDataException("Manifest lacks an application entry point.");
        owned.Add(Path.GetFileName(path));
        return owned;
    }

    private static void CommitOwnedFiles(string root, string staging, string backup, string? self,
        Action<string>? beforeCommit, CancellationToken ct)
    {
        var previous = ReadOwnership(root, required: false);
        var incoming = ReadOwnership(staging, required: true);
        // The manifest also lists the maintenance executable, which may already be running.
        var changed = incoming.Where(rel => File.Exists(Path.Combine(staging, rel))).ToList();
        foreach (string relative in changed)
        {
            string destination = CheckedFile(root, relative);
            if (File.Exists(destination) && !previous.Contains(relative))
                throw new IOException($"Cannot replace an unowned file: {relative}. Choose a separate empty folder.");
        }
        var saved = new List<string>();
        var written = new List<string>();
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(backup);
        try
        {
            foreach (string relative in previous)
            {
                ct.ThrowIfCancellationRequested();
                string existing = CheckedFile(root, relative);
                if (!File.Exists(existing) || PathComparer.Equals(existing, self)) continue;
                if (incoming.Contains(relative) && !File.Exists(Path.Combine(staging, relative))) continue;
                string copy = Path.Combine(backup, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Move(existing, copy);
                saved.Add(relative);
            }

            beforeCommit?.Invoke(staging);
            ct.ThrowIfCancellationRequested();
            CheckTarget(root);
            foreach (string relative in changed.OrderBy(r => PathComparer.Equals(r, InstallManifestFileName)))
            {
                ct.ThrowIfCancellationRequested();
                string destination = CheckedFile(root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(CheckedFile(staging, relative), destination);
                written.Add(relative);
            }
        }
        catch (Exception failure)
        {
            var errors = new List<Exception>();
            foreach (string relative in written.AsEnumerable().Reverse())
            {
                try { File.Delete(CheckedFile(root, relative)); }
                catch (Exception ex) { errors.Add(ex); }
            }
            foreach (string relative in saved)
            {
                try { File.Move(Path.Combine(backup, relative), CheckedFile(root, relative)); }
                catch (Exception ex) { errors.Add(ex); }
            }
            if (errors.Count != 0)
                throw new AggregateException($"Incomplete rollback. Recovery files retained at {backup}.", [failure, .. errors]);
            TryDeleteDirectory(backup);
            throw;
        }
        TryDeleteDirectory(backup);
    }

    public static void ExtractArchiveSafely(
        ZipArchive archive,
        string targetDir,
        string verb = "Extracting",
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        string canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDir));
        string canonicalRootWithSep = canonicalRoot + Path.DirectorySeparatorChar;
        int total = Math.Max(1, archive.Entries.Count);
        int done = 0;

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            if (Path.IsPathRooted(entry.FullName))
                throw new InvalidDataException($"Blocked unsafe rooted archive entry: {entry.FullName}");

            string destPath = Path.GetFullPath(Path.Combine(canonicalRoot, entry.FullName));
            bool isRootDirEntry = string.IsNullOrEmpty(entry.Name) &&
                                  destPath.Equals(canonicalRoot, StringComparison.OrdinalIgnoreCase);

            if (!isRootDirEntry && !destPath.StartsWith(canonicalRootWithSep, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Blocked unsafe Zip-Slip archive entry: {entry.FullName}");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destPath);
            }
            else
            {
                var parent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrWhiteSpace(parent))
                    Directory.CreateDirectory(parent);
                entry.ExtractToFile(destPath, overwrite: true);
            }

            done++;
            if (done % 5 == 0 || done == total)
            {
                double pct = 10.0 + ((double)done / total) * 66.0;
                progress?.Report((pct, $"{verb} application files ({done}/{total})..."));
            }
        }
    }

    public static void VerifyRequiredFiles(string directory)
    {
        bool hasPrimaryExe = File.Exists(Path.Combine(directory, "CoreVeyX.exe")) && new FileInfo(Path.Combine(directory, "CoreVeyX.exe")).Length > 0;
        bool hasLegacyExe = File.Exists(Path.Combine(directory, LegacyProfile.Launcher)) && new FileInfo(Path.Combine(directory, LegacyProfile.Launcher)).Length > 0;
        if (!hasPrimaryExe && !hasLegacyExe)
            throw new IOException("Payload verification failed: required executable 'CoreVeyX.exe' is missing or empty.");

        var required = new[]
        {
            (Path.Combine("tools", "smartmontools", "smartctl.exe"), @"tools\smartmontools\smartctl.exe"),
            ("LICENSE", "LICENSE"),
            ("THIRD_PARTY_LICENSES.txt", "THIRD_PARTY_LICENSES.txt")
        };

        foreach (var (relPath, displayName) in required)
        {
            var full = Path.Combine(directory, relPath);
            if (!File.Exists(full) || new FileInfo(full).Length == 0)
                throw new IOException($"Payload verification failed: required file '{displayName}' is missing or empty.");
        }
    }

    public static void ValidateSafeTargetDirectory(string fullInstallDir, bool isUninstall)
    {
        if (string.IsNullOrWhiteSpace(Path.GetDirectoryName(fullInstallDir)))
            throw new ArgumentException(isUninstall ? "Refusing to uninstall from a drive root." : "Installation directory cannot be a drive root.");

        var blockedRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        };

        foreach (string root in blockedRoots)
        {
            if (!string.IsNullOrWhiteSpace(root) &&
                fullInstallDir.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Refusing to {(isUninstall ? "uninstall from" : "install directly into")} protected system/user root '{fullInstallDir}'.");
            }
        }
    }

    public static bool IsRecognizedInstallDirectory(string dir) =>
        File.Exists(Path.Combine(dir, InstallManifestFileName)) ||
        File.Exists(Path.Combine(dir, LegacyInstallManifestFileName)) ||
        File.Exists(Path.Combine(dir, "CoreVeyX.exe")) ||
        File.Exists(Path.Combine(dir, "Uninstall-CoreVeyX.exe")) ||
        File.Exists(Path.Combine(dir, LegacyProfile.Launcher)) ||
        File.Exists(Path.Combine(dir, LegacyProfile.Uninstaller));

    private static void WriteInstallManifest(string stagingDir, bool retainMaintenance)
    {
        var files = Directory.EnumerateFiles(stagingDir, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        })
        .Select(f => Path.GetRelativePath(stagingDir, f))
        .Concat(retainMaintenance ? new[] { "Uninstall-CoreVeyX.exe" } : Array.Empty<string>())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
        .ToList();

        var payload = new InstallManifestRecord(AppName, AppVersion, DateTime.UtcNow, files);
        File.WriteAllText(
            Path.Combine(stagingDir, InstallManifestFileName),
            JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed record InstallManifestRecord(string AppName, string Version, DateTime InstalledAtUtc, List<string> Files);

    public static async Task UninstallAsync(
        string installDir,
        bool removeUserData,
        bool unregisterKey,
        IProgress<(double Percent, string Status)>? progress = null,
        Action<string>? unregisterInstallation = null)
    {
        if (string.IsNullOrWhiteSpace(installDir))
            throw new ArgumentException("Installation directory cannot be empty.", nameof(installDir));

        string fullInstallDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
        ValidateSafeTargetDirectory(fullInstallDir, isUninstall: true);

        if (Directory.Exists(fullInstallDir) && !IsRecognizedInstallDirectory(fullInstallDir))
        {
            throw new InvalidOperationException(
                $"Refusing to uninstall from '{fullInstallDir}' because no CoreVey X or previous installation marker or executable was found.");
        }

        var owned = ReadOwnership(fullInstallDir, required: true);
        progress?.Report((15, "Stopping any running CoreVey X instances in target directory..."));
        StopRunningAppInstances(fullInstallDir);

        if (unregisterKey)
        {
            progress?.Report((35, "Removing this installation's shortcuts and registration..."));
            (unregisterInstallation ?? UnregisterInstallation)(fullInstallDir);
        }

        if (removeUserData)
        {
            progress?.Report((65, "Removing local telemetry history & settings..."));
            var userDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CoreVeyX");
            TryDeleteDirectory(userDataDir);
        }

        progress?.Report((80, "Removing installed application files..."));
        bool selfInsideInstallDir = false;
        var selfExe = Environment.ProcessPath;
        string fullInstallPrefix = fullInstallDir + Path.DirectorySeparatorChar;
        if (!string.IsNullOrWhiteSpace(selfExe) && Directory.Exists(fullInstallDir))
        {
            selfInsideInstallDir = Path.GetFullPath(selfExe)
                .StartsWith(fullInstallPrefix, StringComparison.OrdinalIgnoreCase);
        }

        await Task.Run(() =>
        {
            if (!Directory.Exists(fullInstallDir)) return;

            string fullSelfNorm = string.IsNullOrWhiteSpace(selfExe) ? string.Empty : Path.GetFullPath(selfExe);
            var directories = new HashSet<string>(PathComparer);
            foreach (string relative in owned.OrderBy(r => PathComparer.Equals(r, InstallManifestFileName) ||
                                                           PathComparer.Equals(r, LegacyInstallManifestFileName)))
            {
                string file = CheckedFile(fullInstallDir, relative);
                if (PathComparer.Equals(file, fullSelfNorm)) continue;
                if (!File.Exists(file)) continue;
                File.Delete(file);
                for (string? dir = Path.GetDirectoryName(file); dir != null && !PathComparer.Equals(dir, fullInstallDir); dir = Path.GetDirectoryName(dir))
                    directories.Add(dir);
            }
            foreach (string dir in directories.OrderByDescending(d => d.Length)) TryDeleteDirectoryIfEmpty(dir);

            if (!selfInsideInstallDir)
            {
                TryDeleteDirectoryIfEmpty(fullInstallDir);
            }
            else if (!string.IsNullOrWhiteSpace(selfExe) && File.Exists(selfExe) && owned.Contains(Path.GetRelativePath(fullInstallDir, fullSelfNorm)))
            {
                // Avoid unqualified cmd.exe /C string interpolation: spawn a temporary copy of this Setup binary
                // using ProcessStartInfo.ArgumentList to safely remove only the leftover uninstaller exe and empty folder.
                try
                {
                    string tempCleaner = Path.Combine(Path.GetTempPath(), $"cvx_clean_{Guid.NewGuid():N}.exe");
                    File.Copy(selfExe, tempCleaner, overwrite: true);
                    var psi = new ProcessStartInfo
                    {
                        FileName = tempCleaner,
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    psi.ArgumentList.Add("--cleanup-self");
                    psi.ArgumentList.Add(Environment.ProcessId.ToString());
                    psi.ArgumentList.Add(fullSelfNorm);
                    psi.ArgumentList.Add(fullInstallDir);
                    Process.Start(psi);
                }
                catch { }
            }
        });

        progress?.Report((100, "CoreVey X has been cleanly uninstalled."));
    }

    public static string? GetInstalledLocationFromRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegKeyPath)
                         ?? Registry.CurrentUser.OpenSubKey(LegacyUninstallRegKeyPath);
            return key?.GetValue("InstallLocation") as string;
        }
        catch { return null; }
    }

    public static string? GetInstalledVersionFromRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegKeyPath)
                         ?? Registry.CurrentUser.OpenSubKey(LegacyUninstallRegKeyPath);
            return key?.GetValue("DisplayVersion") as string;
        }
        catch { return null; }
    }

    public static void RunDeferredSelfCleanup(int parentPid, string uninstallerExePath, string installDir)
    {
        try
        {
            if (parentPid > 0)
            {
                try
                {
                    using var p = Process.GetProcessById(parentPid);
                    if (!p.HasExited) p.WaitForExit(10000);
                }
                catch { }
            }
            Thread.Sleep(350);
            CheckTarget(installDir);
            if ((PathComparer.Equals(uninstallerExePath, Path.Combine(installDir, "Uninstall-CoreVeyX.exe")) ||
                 PathComparer.Equals(uninstallerExePath, Path.Combine(installDir, LegacyProfile.Uninstaller))) &&
                File.Exists(uninstallerExePath) &&
                (File.GetAttributes(uninstallerExePath) & FileAttributes.ReparsePoint) == 0)
            {
                TryDeleteFile(uninstallerExePath);
            }
            if (!string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir))
            {
                TryDeleteDirectoryIfEmpty(installDir);
            }
        }
        catch { }
    }

    public static void WaitForProcessExitSafe(int pid, int timeoutMs = 15000)
    {
        if (pid <= 0) return;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.HasExited) p.WaitForExit(timeoutMs);
        }
        catch { }
    }

    private static void UnregisterInstallation(string root)
    {
        RemoveOwnedShortcut(StartMenuShortcutPath, root);
        RemoveOwnedShortcut(DesktopShortcutPath, root);
        RemoveOwnedShortcut(LegacyStartMenuShortcutPath, root);
        RemoveOwnedShortcut(LegacyDesktopShortcutPath, root);
        RemoveRegistration(UninstallRegKeyPath, root);
        RemoveRegistration(LegacyUninstallRegKeyPath, root);
    }

    private static void RemoveRegistration(string keyName, string root)
    {
        using var key = Registry.CurrentUser.OpenSubKey(keyName);
        if (key?.GetValue("InstallLocation") is string path && PathComparer.Equals(path, root))
            Registry.CurrentUser.DeleteSubKeyTree(keyName, throwOnMissingSubKey: false);
    }

    private static string ReadShortcutTarget(string link)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        return shell.CreateShortcut(link).TargetPath;
    }

    private static bool ShortcutPointsHere(string link, string root, Func<string, string>? readTarget = null)
    {
        if (!File.Exists(link)) return false;
        try
        {
            RejectLinks(link);
            string target = (readTarget ?? ReadShortcutTarget)(link);
            return PathComparer.Equals(target, Path.Combine(root, "CoreVeyX.exe")) ||
                   PathComparer.Equals(target, Path.Combine(root, LegacyProfile.Launcher));
        }
        catch { return false; }
    }

    internal static void RemoveOwnedShortcut(string path, string root, Func<string, string>? readTarget = null)
    {
        if (ShortcutPointsHere(path, root, readTarget)) TryDeleteFile(path);
    }

    private static void TryDeleteDirectoryIfEmpty(string dir)
    {
        try
        {
            if (Directory.Exists(dir) &&
                (File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0 &&
                !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir, recursive: false);
            }
        }
        catch { }
    }

    private static void StopRunningAppInstances(string targetInstallDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetInstallDirectory))
            return;

        string normalizedTargetRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetInstallDirectory))
            + Path.DirectorySeparatorChar;

        foreach (string procName in new[] { "CoreVeyX", "CoreVeyX.Worker", "CoreVeyX.Updater", LegacyProfile.Id, LegacyProfile.Id + ".Worker", LegacyProfile.Id + ".Updater" })
        {
            foreach (var proc in Process.GetProcessesByName(procName))
            {
                try
                {
                    if (proc.HasExited || proc.Id == Environment.ProcessId)
                        continue;

                    // Strictly scope termination to executables running FROM targetInstallDirectory so
                    // Setup never kills unrelated Portable Edition instances or parallel test workers!
                    string? exePath = proc.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(exePath))
                        continue;

                    string fullExe = Path.GetFullPath(exePath);
                    if (!fullExe.StartsWith(normalizedTargetRoot, StringComparison.OrdinalIgnoreCase))
                        continue;

                    proc.CloseMainWindow();
                    if (!proc.WaitForExit(1500))
                        proc.Kill();
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
    }

    private static void TryCreateShortcut(string lnkPath, string targetExe, string workDir, string description)
    {
        try
        {
            if (File.Exists(lnkPath) && !ShortcutPointsHere(lnkPath, workDir)) return;
            var dir = Path.GetDirectoryName(lnkPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null) return;
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            shortcut.TargetPath = targetExe;
            shortcut.WorkingDirectory = workDir;
            shortcut.Description = description;
            shortcut.IconLocation = $"{targetExe},0";
            shortcut.Save();
        }
        catch { }
    }

    private static long CalculateDirectorySizeKb(string dir)
    {
        try
        {
            return ReadOwnership(dir, required: true)
                .Select(relative => new FileInfo(CheckedFile(dir, relative)))
                .Where(file => file.Exists).Sum(file => file.Length) / 1024L;
        }
        catch { return 65536; }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
