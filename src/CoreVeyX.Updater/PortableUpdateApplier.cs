using System.Diagnostics;
using System.Text.Json;
using CoreVeyX.Core.Updates;

namespace CoreVeyX.Updater;

public sealed record PortableSwapResult(
    bool Succeeded,
    bool RolledBack,
    string Message);

/// <summary>
/// Performs transactional Portable Mode updates:
/// - Preserves portable.mode and profile data while replacing shipped Data/SdiIndexes files.
/// - Backs up previous application files into a recoverable directory before replacing
/// - Automatically restores the previous working version if any file operation or verification fails
/// - Never converts Portable Mode into an installed application
/// </summary>
public static class PortableUpdateApplier
{
    public static PortableSwapResult ApplyStagedPortableUpdate(
        string targetDirectory,
        string stagedDirectory,
        string backupDirectory,
        string? journalPath = null,
        Action<string>? beforeCommitHook = null)
    {
        if (!UpdatePackageSecurityValidator.IsSafePathWithoutReparsePoints(targetDirectory, out string tErr))
            return new PortableSwapResult(false, false, tErr);
        if (!UpdatePackageSecurityValidator.IsSafePathWithoutReparsePoints(stagedDirectory, out string sErr))
            return new PortableSwapResult(false, false, sErr);
        if (!UpdatePackageSecurityValidator.IsSafePathWithoutReparsePoints(backupDirectory, out string bErr))
            return new PortableSwapResult(false, false, bErr);

        string fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        string fullStaged = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagedDirectory));
        string fullBackup = Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupDirectory));

        if (!Directory.Exists(fullTarget))
            return new PortableSwapResult(false, false, "Target portable directory does not exist.");
        if (!File.Exists(Path.Combine(fullStaged, "CoreVeyX.exe")) &&
            !File.Exists(Path.Combine(fullStaged, LegacyProfile.Launcher)))
            return new PortableSwapResult(false, false, "Staged update is missing CoreVeyX.exe.");

        Directory.CreateDirectory(fullBackup);
        var addedFiles = new List<string>();
        var backedUpFiles = new List<string>();

        try
        {
            bool primary = File.Exists(Path.Combine(fullStaged, "CoreVeyX.exe"));
            var incoming = Directory.EnumerateFiles(fullStaged, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint
            }).Select(f => Path.GetRelativePath(fullStaged, f))
              .Where(rel => !IsPreservedPortablePath(rel) && !(primary && IsLegacyBinary(rel)))
              .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var obsolete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (primary && File.Exists(Path.Combine(fullTarget, LegacyProfile.Launcher)))
                foreach (var path in Directory.EnumerateFiles(fullTarget, LegacyProfile.Id + "*"))
                    if (IsLegacyBinary(Path.GetFileName(path))) obsolete.Add(Path.GetFileName(path));

            // A prior index manifest proves ownership only for files still matching its hashes.
            const string indexManifest = @"Data\SdiIndexes\index_manifest.json";
            const string indexRoot = @"Data\SdiIndexes\";
            const string torrent = indexRoot + "SDI_Update.torrent";
            if (incoming.Contains(indexManifest))
            {
                var next = ReadIndexes(fullStaged, requireValid: true).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!next.All(incoming.Contains)) throw new InvalidDataException("Staged index files are incomplete.");
                var previous = ReadIndexes(fullTarget, requireValid: false).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var old in previous)
                    if (!incoming.Contains(old)) obsolete.Add(old);
                foreach (var name in next)
                    if (File.Exists(Path.Combine(fullTarget, name)) && !previous.Contains(name))
                        throw new IOException("Existing index was customized or cannot be verified. The portable copy was preserved.");
                next.Add(indexManifest);
                next.Add(torrent);
                incoming.RemoveWhere(rel => rel.StartsWith(indexRoot, StringComparison.OrdinalIgnoreCase) && !next.Contains(rel));
            }
            else if (incoming.Any(rel => rel.StartsWith(indexRoot, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Missing offline index manifest.");

            foreach (string rel in obsolete.Concat(incoming))
            {
                string dest = Path.Combine(fullTarget, rel);
                if (!UpdatePackageSecurityValidator.IsSafePathWithoutReparsePoints(dest, out var reason))
                    throw new IOException(reason);
                if (!File.Exists(dest)) continue;
                string backup = Path.Combine(fullBackup, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(dest, backup);
                backedUpFiles.Add(rel);
            }

            beforeCommitHook?.Invoke(fullTarget);
            foreach (string rel in obsolete) File.Delete(Path.Combine(fullTarget, rel));
            foreach (string rel in incoming)
            {
                string dest = Path.Combine(fullTarget, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (!File.Exists(dest)) addedFiles.Add(dest);
                File.Copy(Path.Combine(fullStaged, rel), dest, overwrite: true);
            }

            // 3. Guarantee portable.mode marker remains intact (never convert Portable -> Installed).
            string portableMarker = Path.Combine(fullTarget, "portable.mode");
            if (!File.Exists(portableMarker))
            {
                addedFiles.Add(portableMarker);
                File.WriteAllText(portableMarker, "Portable Mode enabled");
            }

            // 4. Verify post-swap integrity for the detected launcher family.
            string newExe = File.Exists(Path.Combine(fullTarget, "CoreVeyX.exe"))
                ? Path.Combine(fullTarget, "CoreVeyX.exe")
                : Path.Combine(fullTarget, LegacyProfile.Launcher);
            if (!File.Exists(newExe) || new FileInfo(newExe).Length == 0)
                throw new IOException("Post-update verification failed: CoreVeyX.exe is missing or empty.");

            UpdateJournalStatus(journalPath, "Completed");
            return new PortableSwapResult(true, false, "Portable update applied and verified successfully.");
        }
        catch (Exception ex)
        {
            // Automatic rollback: remove newly introduced files and restore every backed-up file.
            bool restoredAll = true;
            foreach (string added in addedFiles)
            {
                try { if (File.Exists(added)) File.Delete(added); } catch { restoredAll = false; }
            }
            foreach (string rel in backedUpFiles)
            {
                try
                {
                    string src = Path.Combine(fullBackup, rel);
                    string dst = Path.Combine(fullTarget, rel);
                    string? parent = Path.GetDirectoryName(dst);
                    if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
                    if (File.Exists(src))
                        File.Copy(src, dst, overwrite: true);
                }
                catch
                {
                    restoredAll = false;
                }
            }

            UpdateJournalStatus(journalPath, restoredAll ? "RolledBack" : "RecoveryRequired");
            return new PortableSwapResult(
                Succeeded: false,
                RolledBack: restoredAll,
                Message: $"Portable update failed ({ex.Message}) and previous version was {(restoredAll ? "restored" : "partially restored")}.");
        }
    }

    private static bool IsLegacyBinary(string path) =>
        new[] { LegacyProfile.Id, LegacyProfile.Id + ".Worker", LegacyProfile.Id + ".Updater" }.Any(stem =>
            new[] { ".exe", ".dll", ".deps.json", ".runtimeconfig.json" }.Any(ext =>
                path.Equals(stem + ext, StringComparison.OrdinalIgnoreCase)));

    private static List<string> ReadIndexes(string root, bool requireValid)
    {
        const string dir = @"Data\SdiIndexes";
        var entries = new List<string>();
        var manifest = Path.Combine(root, dir, "index_manifest.json");
        if (!File.Exists(manifest) && !requireValid) return entries;
        if (!UpdatePackageSecurityValidator.IsSafePathWithoutReparsePoints(manifest, out var error))
            throw new IOException(error);
        using var json = JsonDocument.Parse(File.ReadAllText(manifest));
        if (requireValid && json.RootElement.TryGetProperty("TorrentSha256", out var digest) && !string.IsNullOrWhiteSpace(digest.GetString()))
        {
            var torrent = Path.Combine(root, dir, "SDI_Update.torrent");
            if (!UpdatePackageSecurityValidator.IsSafePathWithoutReparsePoints(torrent, out error) ||
                !Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(torrent)))
                    .Equals(digest.GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Offline catalog checksum mismatch.");
        }
        var checksums = json.RootElement.GetProperty("FileChecksums");
        foreach (var entry in checksums.EnumerateObject())
        {
            if (Path.GetFileName(entry.Name) != entry.Name || !entry.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid index file name.");
            var rel = Path.Combine(dir, entry.Name);
            var path = Path.Combine(root, rel);
            if (!UpdatePackageSecurityValidator.IsSafePathWithoutReparsePoints(path, out error)) throw new IOException(error);
            if (File.Exists(path) && Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(path))).Equals(entry.Value.GetString(), StringComparison.OrdinalIgnoreCase))
                entries.Add(rel);
            else if (requireValid) throw new InvalidDataException("Incomplete or damaged offline index.");
        }
        if (requireValid && (entries.Count == 0 || entries.Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count ||
            json.RootElement.GetProperty("IndexFileCount").GetInt32() != entries.Count))
            throw new InvalidDataException("Offline index count mismatch.");
        return entries;
    }

    private static bool IsPreservedPortablePath(string relativePath)
    {
        if (relativePath.Equals("portable.mode", StringComparison.OrdinalIgnoreCase))
            return true;
        if (relativePath.StartsWith(@"Data\SdiIndexes\", StringComparison.OrdinalIgnoreCase))
            return false;
        if (relativePath.Equals("data", StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("data" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("data/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private static void UpdateJournalStatus(string? journalPath, string newStatus)
    {
        if (string.IsNullOrWhiteSpace(journalPath) || !File.Exists(journalPath))
            return;
        try
        {
            var journal = JsonSerializer.Deserialize<PendingUpdateJournal>(File.ReadAllText(journalPath));
            if (journal is null) return;
            var updated = journal with { Status = newStatus };
            File.WriteAllText(journalPath, JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public static void WaitForProcessExitSafe(int pid, int timeoutMs = 15000)
    {
        if (pid <= 0) return;
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
                proc.WaitForExit(timeoutMs);
        }
        catch { }
    }
}
