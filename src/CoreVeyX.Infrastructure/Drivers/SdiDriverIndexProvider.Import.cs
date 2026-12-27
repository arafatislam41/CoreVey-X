using CoreVeyX.Core.Drivers;
using CoreVeyX.Core.Models;

namespace CoreVeyX.Infrastructure.Drivers;

public sealed partial class SdiDriverIndexProvider
{
    private readonly SemaphoreSlim _importGate = new(1, 1);

    public async Task<DriverIndexMetadata> ImportLocalDriverPacksAsync(string folderPath, CancellationToken cancellationToken = default)
    {
        await _importGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ImportLocalAsync(folderPath, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally { _importGate.Release(); }
    }

    private async Task<DriverIndexMetadata> ImportLocalAsync(string folder, CancellationToken token)
    {
        DriverIndexMetadata Rejected() => BuildCurrentMetadata("Import rejected. Previous files retained.") with { OperationRejected = true };
        if (!Directory.Exists(folder)) return Rejected();
        string work = Path.Combine(_cacheRoot, $".import-{Guid.NewGuid():N}");
        bool keepRecovery = false;
        var journal = new Stack<(string Target, string? Backup)>();
        try
        {
            // Enumerate before creating staging files. Never follow junctions into a second tree.
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint };
            var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(folder, "*", options))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                string ext = Path.GetExtension(name).ToLowerInvariant();
                if (name.Equals("index_manifest.json", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".verified.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (ext != ".json" && !(name.StartsWith("DP_", StringComparison.OrdinalIgnoreCase) &&
                    ext is ".bin" or ".txt" or ".7z")) continue;
                if (!sources.TryAdd(name, path)) return Rejected();
            }
            if (sources.Count == 0) return Rejected();

            Directory.CreateDirectory(work);
            var binaries = new List<string>();
            var text = new List<string>();
            var packs = new List<string>();
            foreach (var (name, path) in sources.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                string staged = Path.Combine(work, name);
                await using (var input = File.OpenRead(path))
                await using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await input.CopyToAsync(output, token).ConfigureAwait(false);
                switch (Path.GetExtension(name).ToLowerInvariant())
                {
                    case ".bin":
                        if (!IsReadableIndex(staged, token)) return Rejected();
                        binaries.Add(staged);
                        break;
                    case ".7z":
                        if (!IsValidSevenZipArchiveFile(staged)) return Rejected();
                        packs.Add(staged);
                        break;
                    case ".json":
                        var (entries, warning) = SdiTextIndexParser.ParseJsonIndex(File.ReadAllText(staged));
                        if (warning is not null || entries.Count == 0) return Rejected();
                        text.Add(staged);
                        break;
                    case ".txt":
                        if (SdiTextIndexParser.ParseSdiTextDump(File.ReadAllText(staged), Path.ChangeExtension(name, ".7z")).Count == 0)
                            return Rejected();
                        text.Add(staged);
                        break;
                }
            }

            // Manifest-backed indexes intentionally ignore text entries. Reject the
            // whole selection before any pack, sidecar or index is published.
            if (text.Count > 0 && (binaries.Count > 0 || File.Exists(Path.Combine(_indexDir, "index_manifest.json")) ||
                ResolveActiveIndexDirectory().ActiveDir is { } active && File.Exists(Path.Combine(active, "index_manifest.json"))))
                return BuildCurrentMetadata("Text and JSON indexes cannot overlay a manifest-backed database. No files imported.")
                    with { OperationRejected = true, MixedIndexFormats = true };

            string torrentFile = Path.Combine(folder, "SDI_Update.torrent");
            byte[]? torrent = binaries.Count != 0 && File.Exists(torrentFile)
                ? await File.ReadAllBytesAsync(torrentFile, token).ConfigureAwait(false) : null;
            if (torrent is not null && SdiTorrentCatalogParser.ParseTorrentBytes(torrent).Catalog is null) return Rejected();

            // Same-volume replacements keep the original bytes until the final index swap succeeds.
            void Publish(string staged, string directory)
            {
                token.ThrowIfCancellationRequested();
                Directory.CreateDirectory(directory);
                string target = Path.Combine(directory, Path.GetFileName(staged));
                string? backup = null;
                if (File.Exists(target))
                {
                    backup = Path.Combine(work, Guid.NewGuid().ToString("N"));
                    File.Replace(staged, target, backup);
                }
                else File.Move(staged, target);
                journal.Push((target, backup));
            }

            try
            {
                foreach (var pack in packs)
                {
                    Publish(pack, _driverPacksDir);
                    string sidecar = Path.Combine(_driverPacksDir, Path.GetFileName(pack)) + ".verified.json";
                    if (!File.Exists(sidecar)) continue;
                    string saved = Path.Combine(work, Guid.NewGuid().ToString("N"));
                    File.Move(sidecar, saved);
                    journal.Push((sidecar, saved));
                }
                if (binaries.Count > 0)
                    SwapVerifiedIndexesWithRecoveryBackup(binaries, torrent, token);
                else
                    foreach (var file in text) Publish(file, _indexDir);
            }
            catch
            {
                keepRecovery = true;
                while (journal.TryPop(out var old))
                {
                    if (old.Backup is null) File.Delete(old.Target);
                    else File.Move(old.Backup, old.Target, overwrite: true);
                }
                keepRecovery = false;
                throw;
            }
            Interlocked.Exchange(ref _pendingOffer, null);
            return BuildCurrentMetadata($"Imported {binaries.Count + text.Count} index file(s) and {packs.Count} driverpack(s).");
        }
        catch (Exception ex) when (!keepRecovery && ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Rejected();
        }
        finally
        {
            // A failed restoration must leave recoverable originals on disk.
            if (!keepRecovery && Directory.Exists(work))
            {
                try { Directory.Delete(work, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool IsReadableIndex(string file, CancellationToken token)
    {
        // Validate the payload structure without retaining an entire driver database in memory.
        var decoded = SdiBinaryIndexReader.DecodeBinaryIndex(File.ReadAllBytes(file),
            Path.ChangeExtension(Path.GetFileName(file), ".7z"), targetHwidFilter: new HashSet<string>(), cancellationToken: token);
        return decoded is { Succeeded: true, HwidCount: > 0, InfFileCount: > 0 };
    }
}
