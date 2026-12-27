using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using CoreVeyX.Core.Drivers;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Services;
using CoreVeyX.Infrastructure.Persistence;

namespace CoreVeyX.Infrastructure.Drivers;

public sealed record SdiIndexManifest(
    string RevisionLabel,
    string InfoHashHex,
    int IndexFileCount,
    DateTime UpdatedUtc,
    bool IsBundled = false,
    long TotalIndexBytes = 0,
    string? TorrentSha256 = null,
    Dictionary<string, string>? FileChecksums = null);

/// <summary>
/// Clean-room MIT Snappy Driver Installer (SDI) compatible index provider.
/// Supports a built-in offline SDI database under AppContext.BaseDirectory\data\driver-index for instant first-run
/// offline scanning. On user request, compares local/bundled index_manifest.json InfoHash against official
/// https://sdi-tool.org/releases/SDI_Update.torrent over HTTPS (avoiding redundant P2P transfers),
/// selectively downloads updated Index/SDI/DP_*.bin or individual DP_*.7z packs via isolated MonoTorrent
/// only after explicit P2P consent, natively decodes SDW v0x204/v0x205/v0x206 LZMA86 binary indexes,
/// and preserves the last known working database if a refresh fails.
/// </summary>
public sealed partial class SdiDriverIndexProvider : IDriverIndexProvider, ICheckedDriverIndexDownloader
{
    private DriverIndexOffer? _pendingOffer;
    static SdiDriverIndexProvider()
    {
        // Official SDI DP_*.7z archives use Ultra LZMA2 dictionaries (up to 256-512 MiB) for .sys/.dll solid blocks.
        // Raise SharpCompress's 64 MiB default cap to a bounded 512 MiB limit for trusted verified SDI archives.
        SharpCompress.Common.DictionarySizeLimits.Lzma2 = 512 * 1024 * 1024;
    }

    private readonly string _cacheRoot;
    private readonly string _indexDir;
    private readonly string _bundledIndexDir;
    private readonly string _driverPacksDir;
    private readonly HttpClient _http;
    private readonly Func<ISdiTorrentDownloadService> _torrentServiceFactory;
    private readonly SemaphoreSlim _extractionGate = new(1, 1);
    private ISdiTorrentDownloadService? _torrentService;
    private string? _externalSdiExecutablePath;

    public string ProviderName => "Snappy Driver Installer (SDI) Compatible Index";
    public string CacheRoot => _cacheRoot;
    public string IndexDirectory => _indexDir;
    public string BundledIndexDirectory => _bundledIndexDir;
    public string DriverPacksDirectory => _driverPacksDir;
    public SdiOfficialCatalogSummary? OfficialCatalog { get; private set; }
    public bool IsTorrentEngineInitialized => _torrentService is not null;

    /// <summary>
    /// Canonical application-relative directory for the built-in offline SDI driver index database.
    /// Never depends on Environment.CurrentDirectory or developer project directories.
    /// </summary>
    public static string CanonicalBundledIndexDirectory => Path.Combine(AppContext.BaseDirectory, "Data", "SdiIndexes");

    /// <summary>
    /// Fast HTTPS mirror URL for the verified SDI R2611 index archive (secondary to official SDI upstream metadata).
    /// Only used when explicitly requested or when a genuinely newer verified archive is available.
    /// </summary>
    public const string DefaultGoogleDriveMirrorUrl = "https://drive.google.com/uc?export=download&id=1-6zvz0p-pIUU2rIeciJkBeK5zGDg8h9C";
    public static readonly TimeSpan DefaultAutoUpdateCheckInterval = TimeSpan.FromHours(24);

    public SdiDriverIndexProvider(
        string? cacheRoot = null,
        string? externalSdiExecutablePath = null,
        HttpClient? httpClient = null,
        Func<ISdiTorrentDownloadService>? torrentServiceFactory = null,
        string? bundledIndexDirectory = null)
    {
        _cacheRoot = string.IsNullOrWhiteSpace(cacheRoot)
            ? LegacyDataMigrationService.ResolveDriverCacheDirectory()
            : cacheRoot;
        _indexDir = Path.Combine(_cacheRoot, "indexes", "SDI");
        _bundledIndexDir = string.IsNullOrWhiteSpace(bundledIndexDirectory)
            ? CanonicalBundledIndexDirectory
            : bundledIndexDirectory;
        _driverPacksDir = Path.Combine(_cacheRoot, "drivers");
        _externalSdiExecutablePath = externalSdiExecutablePath;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        _torrentServiceFactory = torrentServiceFactory ?? (() => new MonoTorrentSdiDownloadService());
    }

    private ISdiTorrentDownloadService GetOrCreateTorrentService()
        => _torrentService ??= _torrentServiceFactory();

    public Task PauseActiveTransferAsync()
        => _torrentService is not null ? _torrentService.PauseActiveTransferAsync() : Task.CompletedTask;

    public Task ResumeActiveTransferAsync()
        => _torrentService is not null ? _torrentService.ResumeActiveTransferAsync() : Task.CompletedTask;

    public static bool IsIndexBinaryPath(string normalizedPath)
    {
        string path = normalizedPath.Replace('\\', '/');
        if (!SdiTextIndexParser.IsSafeRelativePath(path) ||
            path.Split('/').Any(s => s is "" or "." || s.EndsWith(' ') || s.EndsWith('.'))) return false;
        string fileName = Path.GetFileName(path);
        return fileName.StartsWith("DP_", StringComparison.OrdinalIgnoreCase) &&
               fileName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);
    }

    public static int ParseNumericRevision(string? revisionLabel)
    {
        if (string.IsNullOrWhiteSpace(revisionLabel)) return 0;
        var m = Regex.Match(revisionLabel, @"[Rr](\d{3,6})");
        if (m.Success && int.TryParse(m.Groups[1].Value, out int rev))
            return rev;
        return 0;
    }

    private (string? ActiveDir, bool IsBundled) ResolveActiveIndexDirectory()
    {
        var bundle = ValidatedManifest(_bundledIndexDir);
        var cache = ValidatedManifest(_indexDir);
        if (bundle is not null)
        {
            if (cache is null || !Covers(cache, bundle) ||
                ParseNumericRevision(cache.RevisionLabel) <= ParseNumericRevision(bundle.RevisionLabel))
                return (_bundledIndexDir, true);
            return (_indexDir, false);
        }
        if (cache is not null) return (_indexDir, false);
        // Keep explicitly imported local text/JSON and legacy standalone indexes usable.
        foreach (var dir in new[] { _indexDir, _bundledIndexDir })
            if (!File.Exists(Path.Combine(dir, "index_manifest.json")) && DirectoryHasIndexFiles(dir))
                return (dir, dir == _bundledIndexDir);
        return (null, false);
    }

    private static bool Covers(SdiIndexManifest next, SdiIndexManifest current)
    {
        static string Family(string file) => Regex.Replace(file, @"_\d+(?=\.bin$)", "", RegexOptions.IgnoreCase);
        if (!string.IsNullOrEmpty(current.TorrentSha256) && string.IsNullOrEmpty(next.TorrentSha256)) return false;
        var families = next.FileChecksums!.Keys.Select(Family).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return next.IndexFileCount >= current.IndexFileCount && current.FileChecksums!.Keys.All(f => families.Contains(Family(f)));
    }

    private SdiIndexManifest? ValidatedManifest(string directory)
    {
        try
        {
            var m = ReadManifest(directory);
            if (m?.FileChecksums is not { Count: > 0 } checksums || checksums.Count != m.IndexFileCount ||
                string.IsNullOrWhiteSpace(m.RevisionLabel)) return null;
            var expected = new Dictionary<string, string>(checksums, StringComparer.OrdinalIgnoreCase);
            var files = Directory.EnumerateFiles(directory, "DP_*.bin", SearchOption.AllDirectories).ToArray();
            if (files.Length != expected.Count) return null;
            long total = 0;
            foreach (var file in files)
            {
                if (!expected.Remove(Path.GetFileName(file), out var hash)) return null;
                byte[] raw = File.ReadAllBytes(file);
                if (!SdiBinaryIndexReader.InspectBinaryHeader(raw).IsValid ||
                    !Convert.ToHexString(SHA256.HashData(raw)).Equals(hash, StringComparison.OrdinalIgnoreCase)) return null;
                total += raw.Length;
            }
            if (m.TotalIndexBytes != total) return null;
            if (!string.IsNullOrWhiteSpace(m.TorrentSha256) || !string.IsNullOrWhiteSpace(m.InfoHashHex))
            {
                var raw = File.ReadAllBytes(Path.Combine(directory, "SDI_Update.torrent"));
                if (!Convert.ToHexString(SHA256.HashData(raw)).Equals(m.TorrentSha256, StringComparison.OrdinalIgnoreCase)) return null;
                var (catalog, _) = SdiTorrentCatalogParser.ParseTorrentBytes(raw);
                if (catalog is null || catalog.IndexFileCount != files.Length ||
                    !catalog.InfoHashHex.Equals(m.InfoHashHex, StringComparison.OrdinalIgnoreCase) ||
                    !catalog.RevisionLabel.Equals(m.RevisionLabel, StringComparison.OrdinalIgnoreCase)) return null;
                var sizes = catalog.IndexFiles.ToDictionary(f => Path.GetFileName(f.RelativePath), f => f.LengthBytes,
                    StringComparer.OrdinalIgnoreCase);
                if (files.Any(f => !sizes.TryGetValue(Path.GetFileName(f), out long size) || new FileInfo(f).Length != size)) return null;
            }
            return m;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public static SdiIndexManifest GenerateManifestForDirectory(string directory, byte[]? torrentBytes, bool isBundled)
    {
        string rev = "SDI-Local";
        string infoHash = string.Empty;
        string? torrentSha256 = null;
        if (torrentBytes is not null && torrentBytes.Length > 0)
        {
            torrentSha256 = Convert.ToHexString(SHA256.HashData(torrentBytes)).ToLowerInvariant();
            var (cat, _) = SdiTorrentCatalogParser.ParseTorrentBytes(torrentBytes);
            if (cat is not null)
            {
                rev = cat.RevisionLabel;
                infoHash = cat.InfoHashHex;
            }
        }

        var checksums = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        foreach (var bf in Directory.EnumerateFiles(directory, "DP_*.bin", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            byte[] raw = File.ReadAllBytes(bf);
            if (!SdiBinaryIndexReader.InspectBinaryHeader(raw).IsValid) continue;
            totalBytes += raw.Length;
            checksums[Path.GetFileName(bf)] = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
        }

        var manifest = new SdiIndexManifest(
            RevisionLabel: rev,
            InfoHashHex: infoHash,
            IndexFileCount: checksums.Count,
            UpdatedUtc: DateTime.UtcNow,
            IsBundled: isBundled,
            TotalIndexBytes: totalBytes,
            TorrentSha256: torrentSha256,
            FileChecksums: checksums);

        File.WriteAllText(
            Path.Combine(directory, "index_manifest.json"),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

        return manifest;
    }

    private static bool DirectoryHasIndexFiles(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return false;
        return Directory.EnumerateFiles(dir, "DP_*.bin", SearchOption.AllDirectories).Any()
               || Directory.EnumerateFiles(dir, "DP_*.txt", SearchOption.AllDirectories).Any()
               || Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories)
                   .Any(f => !Path.GetFileName(f).Equals("index_manifest.json", StringComparison.OrdinalIgnoreCase));
    }

    private SdiIndexManifest? ReadManifest(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        string path = Path.Combine(dir, "index_manifest.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<SdiIndexManifest>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private void LoadOfflineTorrentCatalog(string? active)
    {
        OfficialCatalog = null;
        string[] candidates = active is null ? [Path.Combine(_cacheRoot, "SDI_Update.torrent")]
            : [Path.Combine(active, "SDI_Update.torrent"), Path.Combine(_cacheRoot, "SDI_Update.torrent")];
        foreach (string path in candidates)
        {
            if (!File.Exists(path)) continue;
            try
            {
                var (cat, _) = SdiTorrentCatalogParser.ParseTorrentBytes(File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path));
                if (cat is not null)
                {
                    OfficialCatalog = cat;
                    return;
                }
            }
            catch { }
        }
    }

    public async Task<(SdiOfficialCatalogSummary? Catalog, string StatusMessage)> FetchOfficialCatalogMetadataAsync(CancellationToken cancellationToken = default)
    {
        // All public metadata entry points apply the same checks before publishing any bytes.
        var (_, catalog, message) = await CheckForIndexUpdateAsync(cancellationToken).ConfigureAwait(false);
        return (catalog, message);
    }

    public async Task<(bool UpdateAvailable, SdiOfficialCatalogSummary? RemoteCatalog, string StatusMessage)> CheckForIndexUpdateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            Directory.CreateDirectory(_cacheRoot);
            string cachedTorrent = Path.Combine(_cacheRoot, "SDI_Update.torrent");
            byte[] bytes = await _http.GetByteArrayAsync(SdiTorrentCatalogParser.OfficialUpdateTorrentUrl, cancellationToken).ConfigureAwait(false);
            var (catalog, _) = SdiTorrentCatalogParser.ParseTorrentBytes(bytes, DateTime.UtcNow);
            if (catalog is null || catalog.IndexFileCount == 0 || catalog.IndexFiles.Any(f => f.LengthBytes <= 0) ||
                catalog.IndexFiles.Select(f => Path.GetFileName(f.RelativePath)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != catalog.IndexFileCount)
                return (false, null, "Invalid SDI_Update.torrent metadata. Previous catalog retained.");

            var decision = CompareIndexCatalog(catalog);
            if (!decision.UpdateAvailable) return decision;

            // A pending catalog can be newer than the active index. Its tracker list is
            // outside the torrent info hash, so use the whole-file digest as well.
            if (File.Exists(cachedTorrent))
            {
                byte[] prior = await File.ReadAllBytesAsync(cachedTorrent, cancellationToken).ConfigureAwait(false);
                var (cached, _) = SdiTorrentCatalogParser.ParseTorrentBytes(prior);
                if (cached is not null)
                {
                    if (cached.CatalogSha256 == catalog.CatalogSha256) return decision;
                    if (cached.InfoHashHex == catalog.InfoHashHex ||
                        ParseNumericRevision(catalog.RevisionLabel) < ParseNumericRevision(cached.RevisionLabel))
                        return (false, null, "Catalog change rejected. Previous catalog retained.");
                }
            }

            string download = cachedTorrent + "." + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllBytesAsync(download, bytes, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(download, cachedTorrent, overwrite: true);
            }
            finally { if (File.Exists(download)) File.Delete(download); }
            OfficialCatalog = catalog;
            return decision;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            LoadOfflineTorrentCatalog(ResolveActiveIndexDirectory().ActiveDir);
            return (false, null, "Online catalog unavailable. Local index retained. Update availability unknown.");
        }
    }

    private (bool UpdateAvailable, SdiOfficialCatalogSummary RemoteCatalog, string StatusMessage)
        CompareIndexCatalog(SdiOfficialCatalogSummary remote)
    {
        var (activeDir, _) = ResolveActiveIndexDirectory();
        var localManifest = ReadManifest(activeDir);

        // Fallback: if manifest is missing in activeDir, compare against bundled/local SDI_Update.torrent InfoHash
        string? localInfoHash = localManifest?.InfoHashHex;
        string? localRevLabel = localManifest?.RevisionLabel;
        if (string.IsNullOrWhiteSpace(localInfoHash) && activeDir is not null)
        {
            string localTorrent = Path.Combine(activeDir, "SDI_Update.torrent");
            if (File.Exists(localTorrent))
            {
                try
                {
                    var (localCat, _) = SdiTorrentCatalogParser.ParseTorrentBytes(File.ReadAllBytes(localTorrent));
                    localInfoHash = localCat?.InfoHashHex;
                    localRevLabel ??= localCat?.RevisionLabel;
                }
                catch { }
            }
        }

        if (activeDir is not null &&
            !string.IsNullOrWhiteSpace(localInfoHash) &&
            localInfoHash.Equals(remote.InfoHashHex, StringComparison.OrdinalIgnoreCase))
        {
            return (false, remote, $"Driver database is up to date ({remote.RevisionLabel}, {remote.IndexFileCount} index files).");
        }

        // Anti-downgrade guard: never replace a newer local revision with an older remote revision
        int localRev = ParseNumericRevision(localRevLabel);
        int remoteRev = ParseNumericRevision(remote.RevisionLabel);
        if (localRev > 0 && remoteRev < localRev)
        {
            return (false, remote, $"Local driver database ({localRevLabel}) is newer than upstream ({remote.RevisionLabel}); keeping local database.");
        }

        double idxMb = remote.TotalIndexBytes / (1024.0 * 1024.0);
        return (true, remote, $"Newer SDI driver database available ({remote.RevisionLabel}, {remote.IndexFileCount} index files, {idxMb:F2} MB).");
    }

    /// <summary>
    /// Throttled asynchronous check (once every 24 hours by default) against official SDI upstream metadata.
    /// Performs ZERO network calls when within the 24-hour window, never blocks startup, and never initializes P2P.
    /// </summary>
    public async Task<(bool CheckedNow, bool UpdateAvailable, SdiOfficialCatalogSummary? RemoteCatalog, string StatusMessage)> CheckForDailyIndexUpdateAsync(
        TimeSpan? minInterval = null,
        CancellationToken cancellationToken = default)
    {
        TimeSpan interval = minInterval ?? DefaultAutoUpdateCheckInterval;
        string stampFile = Path.Combine(_cacheRoot, "last_index_check_utc.txt");
        try
        {
            if (File.Exists(stampFile) &&
                DateTime.TryParse(File.ReadAllText(stampFile).Trim(), null, global::System.Globalization.DateTimeStyles.RoundtripKind, out DateTime lastCheckUtc) &&
                (DateTime.UtcNow - lastCheckUtc) < interval)
            {
                return (false, false, OfficialCatalog, "Skipped background index check (checked within the last 24 hours).");
            }
        }
        catch { }

        var (updateAvail, remote, msg) = await CheckForIndexUpdateAsync(cancellationToken).ConfigureAwait(false);
        if (remote is null) return (true, false, null, msg);
        try
        {
            Directory.CreateDirectory(_cacheRoot);
            await File.WriteAllTextAsync(stampFile, DateTime.UtcNow.ToString("O"), cancellationToken).ConfigureAwait(false);
        }
        catch { }

        return (true, updateAvail, remote, msg);
    }

    /// <summary>
    /// Downloads a verified ZIP/7z index snapshot from a fast HTTPS mirror (e.g., Google Drive mirror)
    /// when a genuinely newer verified database exists, validating SHA-256 and SDW headers before atomic swap,
    /// while preserving the previous working database in indexes/SDI.prev for recovery.
    /// </summary>
    public async Task<(bool Succeeded, string Summary)> ApplyVerifiedIndexMirrorZipAsync(
        string mirrorUrl,
        string expectedSha256Hex,
        byte[]? expectedTorrentBytes = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mirrorUrl) || string.IsNullOrWhiteSpace(expectedSha256Hex))
            return (false, "Mirror URL and expected SHA-256 are required.");

        string tmpDir = Path.Combine(_cacheRoot, $"mirror_staging_{Guid.NewGuid():N}");
        string tmpZip = Path.Combine(tmpDir, "sdi_indexes.zip");
        string extractDir = Path.Combine(tmpDir, "extracted");
        Directory.CreateDirectory(tmpDir);
        try
        {
            byte[] zipBytes = await _http.GetByteArrayAsync(mirrorUrl, cancellationToken).ConfigureAwait(false);
            string actualSha = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
            if (!actualSha.Equals(expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase))
                return (false, $"Mirror archive SHA-256 mismatch (expected {expectedSha256Hex[..12]}..., got {actualSha[..12]}...). Previous database preserved.");

            await File.WriteAllBytesAsync(tmpZip, zipBytes, cancellationToken).ConfigureAwait(false);
            ZipFile.ExtractToDirectory(tmpZip, extractDir, overwriteFiles: true);

            var validBins = new List<string>();
            foreach (var bf in Directory.EnumerateFiles(extractDir, "DP_*.bin", SearchOption.AllDirectories))
            {
                byte[] raw = await File.ReadAllBytesAsync(bf, cancellationToken).ConfigureAwait(false);
                if (SdiBinaryIndexReader.InspectBinaryHeader(raw).IsValid)
                    validBins.Add(bf);
            }
            if (validBins.Count == 0)
                return (false, "Mirror archive contained no valid SDW binary index files. Previous database preserved.");

            SwapVerifiedIndexesWithRecoveryBackup(validBins, expectedTorrentBytes);
            return (true, $"Updated and verified {validBins.Count} SDI index file(s) from fast HTTPS mirror.");
        }
        catch (Exception ex)
        {
            return (false, $"Mirror index update failed: {ex.Message}. Previous database preserved.");
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private void SwapVerifiedIndexesWithRecoveryBackup(IReadOnlyList<string> verifiedBinFiles, byte[]? torrentBytes, CancellationToken token = default)
    {
        string parent = Path.GetDirectoryName(_indexDir)!;
        Directory.CreateDirectory(parent);
        string next = Path.Combine(parent, $"SDI.next-{Guid.NewGuid():N}");
        string previous = Path.Combine(parent, "SDI.prev");
        if (Directory.Exists(previous)) previous += $"-{Guid.NewGuid():N}";
        Directory.CreateDirectory(next);
        try
        {
            foreach (var src in verifiedBinFiles)
            {
                token.ThrowIfCancellationRequested();
                File.Copy(src, Path.Combine(next, Path.GetFileName(src)));
            }
            if (torrentBytes is { Length: > 0 }) File.WriteAllBytes(Path.Combine(next, "SDI_Update.torrent"), torrentBytes);
            GenerateManifestForDirectory(next, torrentBytes, isBundled: false);
            var incoming = ValidatedManifest(next) ?? throw new InvalidDataException("Incomplete or mismatched index.");
            var current = ValidatedManifest(ResolveActiveIndexDirectory().ActiveDir ?? "");
            if (current is not null && (!Covers(incoming, current) ||
                ParseNumericRevision(incoming.RevisionLabel) < ParseNumericRevision(current.RevisionLabel)))
                throw new InvalidDataException("Refusing to replace a more complete or newer index.");
            token.ThrowIfCancellationRequested();
            bool moved = Directory.Exists(_indexDir);
            if (moved) Directory.Move(_indexDir, previous);
            try { Directory.Move(next, _indexDir); }
            catch
            {
                if (moved && !Directory.Exists(_indexDir)) Directory.Move(previous, _indexDir);
                throw;
            }
            OfficialCatalog = null;
        }
        finally { if (Directory.Exists(next)) Directory.Delete(next, true); }
    }

    public void SetExternalSdiExecutable(string? exePath) => _externalSdiExecutablePath = exePath;

    public Task<DriverIndexMetadata> GetMetadataAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => BuildCurrentMetadata(), cancellationToken);

    public Task<IReadOnlyList<DriverIndexEntry>> LoadEntriesAsync(CancellationToken cancellationToken = default)
        => LoadEntriesForHwidsAsync(targetHwidFilter: null, cancellationToken);

    public Task<IReadOnlyList<DriverIndexEntry>> LoadEntriesForHwidsAsync(
        IReadOnlySet<string>? targetHwidFilter,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<DriverIndexEntry>>(() =>
        {
            var all = new List<DriverIndexEntry>();
            var (activeDir, _) = ResolveActiveIndexDirectory();
            if (activeDir is null)
                return all;

            LoadOfflineTorrentCatalog(activeDir);
            var packSizes = OfficialCatalog?.DriverPacks
                .ToDictionary(p => Path.GetFileName(p.RelativePath), p => p.LengthBytes, StringComparer.OrdinalIgnoreCase);

            // 1. Natively decode genuine SDI binary index files (DP_*.bin — SDW v0x204/v0x205/v0x206 LZMA86)
            foreach (var binFile in Directory.EnumerateFiles(activeDir, "DP_*.bin", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    byte[] raw = File.ReadAllBytes(binFile);
                    string packName = Path.GetFileNameWithoutExtension(binFile) + ".7z";
                    long? knownPackBytes = packSizes is not null && packSizes.TryGetValue(packName, out long sz) ? sz : null;
                    var decoded = SdiBinaryIndexReader.DecodeBinaryIndex(raw, packName, knownPackBytes, targetHwidFilter, cancellationToken);
                    if (decoded.Succeeded)
                        all.AddRange(decoded.Entries);
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            if (File.Exists(Path.Combine(activeDir, "index_manifest.json"))) return all;
            // 2. Load SDI-compatible JSON index manifests (excluding index_manifest.json metadata)
            foreach (var jsonFile in Directory.EnumerateFiles(activeDir, "*.json", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Path.GetFileName(jsonFile).Equals("index_manifest.json", StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    string text = File.ReadAllText(jsonFile);
                    var (entries, _) = SdiTextIndexParser.ParseJsonIndex(text);
                    all.AddRange(entries);
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            // 3. Load SDI human-readable text index dumps (indexes\SDI\txt\DP_*.txt)
            foreach (var txtFile in Directory.EnumerateFiles(activeDir, "DP_*.txt", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    string packName = Path.GetFileNameWithoutExtension(txtFile) + ".7z";
                    string text = File.ReadAllText(txtFile);
                    all.AddRange(SdiTextIndexParser.ParseSdiTextDump(text, packName));
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            return all;
        }, cancellationToken);
    }

    public async Task<DriverIndexMetadata> RefreshIndexAsync(
        bool allowPeerToPeerOptIn = false,
        IProgress<DriverDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_indexDir);
        Directory.CreateDirectory(_driverPacksDir);

        // The refresh command is a metadata check only. A legacy checkbox cannot authorize
        // a transfer for a revision or payload size the user has not seen yet.
        Interlocked.Exchange(ref _pendingOffer, null);
        var (updateAvailable, cat, statusMsg) = await CheckForIndexUpdateAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (cat is null) return BuildCurrentMetadata(statusMsg) with { OnlineCheckUnavailable = true };
        if (!updateAvailable) return BuildCurrentMetadata($"{statusMsg} No P2P download needed.");

        var offer = new DriverIndexOffer(cat.RevisionLabel, cat.IndexFileCount, cat.TotalIndexBytes, cat.CatalogSha256);
        var metadata = BuildCurrentMetadata(statusMsg);
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref _pendingOffer, offer);
        return metadata with { DownloadOffer = offer };
    }

    public void DiscardIndexOffer(DriverIndexOffer offer)
        => Interlocked.CompareExchange(ref _pendingOffer, null, offer);

    public async Task<DriverIndexMetadata> DownloadCheckedIndexAsync(DriverIndexOffer offer, bool confirmed,
        IProgress<DriverDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        // Consume the exact object shown in the prompt once. Editing or replaying an offer
        // or changing the cached catalog (including trackers) requires another check.
        ArgumentNullException.ThrowIfNull(offer);
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _pendingOffer, null, offer), offer) || !confirmed)
            throw new OperationCanceledException("Index download not approved for the current catalog.");
        cancellationToken.ThrowIfCancellationRequested();
        var cachedTorrentPath = Path.Combine(_cacheRoot, "SDI_Update.torrent");
        byte[] torrentBytes = await File.ReadAllBytesAsync(cachedTorrentPath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(offer.CatalogSha256, Convert.ToHexString(SHA256.HashData(torrentBytes)), StringComparison.Ordinal))
            throw new InvalidDataException("The SDI catalog changed after approval.");

        var (catalog, _) = SdiTorrentCatalogParser.ParseTorrentBytes(torrentBytes);
        if (catalog is null || catalog.IndexFileCount != offer.IndexFileCount || catalog.TotalIndexBytes != offer.PayloadBytes)
            throw new InvalidDataException("Unconfirmed SDI index payload.");
        var allowed = catalog.IndexFiles.Select(file => file.RelativePath).ToHashSet(StringComparer.Ordinal);
        bool SelectApprovedIndex(string path) => allowed.Contains(path.Replace('\\', '/'));

        // No HTTPS request or external tool fallback on this path.
        string stagingDir = Path.Combine(_cacheRoot, $"index_staging_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            var torrentSvc = GetOrCreateTorrentService();
            var bridgedProgress = progress is null ? null : new Progress<SdiTorrentTransferProgress>(p =>
                progress.Report(new DriverDownloadProgress(
                    "sdi-index", p.BytesDownloaded, p.TotalSelectedBytes, p.DownloadSpeedBytesPerSecond, p.EstimatedRemaining, p.StatusMessage)));

            var dlResult = await torrentSvc.DownloadSelectedFilesAsync(
                torrentBytes,
                stagingDir,
                SelectApprovedIndex,
                new SdiTorrentDownloadOptions(UserExplicitlyConsentedP2p: true),
                bridgedProgress,
                cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            if (dlResult.WasCancelled) throw new OperationCanceledException("Index transfer cancelled.");
            if (dlResult.Succeeded && dlResult.DownloadedFilePaths.Count > 0)
            {
                int validCount = 0;
                var validatedFiles = new List<string>();
                var expected = catalog.IndexFiles.ToDictionary(f => Path.GetFileName(f.RelativePath),
                    f => f.LengthBytes, StringComparer.OrdinalIgnoreCase);
                foreach (var binPath in dlResult.DownloadedFilePaths)
                {
                    var relative = Path.GetRelativePath(stagingDir, binPath);
                    if (SdiTextIndexParser.IsSafeRelativePath(relative) &&
                        expected.Remove(Path.GetFileName(binPath), out long length) && new FileInfo(binPath).Length == length &&
                        IsReadableIndex(binPath, cancellationToken))
                    {
                        validatedFiles.Add(binPath);
                        validCount++;
                    }
                }

                // Atomic swap: only replace cached .bin files if valid SDW binary indexes were verified.
                // Preserves the previous working database in indexes/SDI.prev for recovery.
                if (validCount == offer.IndexFileCount && validCount == dlResult.DownloadedFilePaths.Count)
                {
                    try { SwapVerifiedIndexesWithRecoveryBackup(validatedFiles, torrentBytes, cancellationToken); }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                    {
                        return BuildCurrentMetadata("Index update rejected. Previous database retained.") with { OperationRejected = true };
                    }
                    var manifest = ReadManifest(_indexDir);
                    return BuildCurrentMetadata($"Updated and verified {validCount} SDI binary index file(s) ({manifest?.RevisionLabel ?? offer.Revision}). P2P session closed.");
                }

                return BuildCurrentMetadata("Downloaded index files failed SDW header verification; preserved previous local database.") with { OperationRejected = true };
            }

            return BuildCurrentMetadata("Index transfer failed. Previous local database preserved.") with { OperationRejected = true };
        }
        finally
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    // An external index export can only run when explicitly requested by its caller.
    public async Task<DriverIndexMetadata> ExportExternalIndexesAsync(
        IProgress<DriverDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(_externalSdiExecutablePath) && File.Exists(_externalSdiExecutablePath))
        {
            progress?.Report(new DriverDownloadProgress("sdi-index", 0, 0, 0, null, "Exporting human-readable SDI indexes via external SDI Lite (-index_hr)..."));
            string txtOut = Path.Combine(_indexDir, "txt");
            Directory.CreateDirectory(txtOut);

            var psi = new ProcessStartInfo
            {
                FileName = _externalSdiExecutablePath,
                Arguments = $"-nogui -license -disableinstall -norestorepnt -nologfile -nosnapshot -index_hr -index_dir:\"{_indexDir}\" -drp_dir:\"{_driverPacksDir}\" -output_dir:\"{txtOut}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };

            try
            {
                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                return BuildCurrentMetadata($"External SDI Lite index export failed: {ex.Message}");
            }
        }

        return BuildCurrentMetadata();
    }

    /// <summary>
    /// Selectively downloads ONLY the single required DP_*.7z driverpack (if not cached) and extracts
    /// ONLY the target INF's directory + payload files into a protected staging directory with path-traversal guards.
    /// </summary>
    public async Task<(bool Succeeded, string? StagedInfPath, string Summary)> DownloadAndExtractDriverPackAsync(
        DriverIndexEntry entry,
        bool userExplicitlyConsentedP2p,
        string stagingDirectory,
        IProgress<SdiTorrentTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entry.DriverPackName))
            return (false, null, "Driver entry does not specify a source driverpack.");

        Directory.CreateDirectory(_driverPacksDir);
        string targetPackFile = Path.GetFileName(entry.DriverPackName);
        string localPackPath = Path.Combine(_driverPacksDir, targetPackFile);

        byte[]? officialTorrentBytes = LoadCachedOrBundledTorrentBytes();
        bool cachedValid = File.Exists(localPackPath)
                           && IsValidSevenZipArchiveFile(localPackPath)
                           && (officialTorrentBytes is null ? !entry.RequiresPeerToPeerTransfer :
                               SdiTorrentPieceVerifier.VerifyFileAgainstTorrent(localPackPath, officialTorrentBytes, cancellationToken).IsVerified);

        if (!cachedValid)
        {
            if (!userExplicitlyConsentedP2p)
                return (false, null, $"Downloading {entry.DriverPackName} requires explicit peer-to-peer consent.");

            if (officialTorrentBytes is null)
                return (false, null, "SDI metadata unavailable. Use Check online first, then approve the download again.");

            var torrentSvc = GetOrCreateTorrentService();

            // Isolate P2P download in a temp dir so unrequested shared-boundary neighbor files are cleaned up
            // and the verified pack is MOVED (not copied) into _driverPacksDir, preventing 2x disk bloat.
            // A stable, source-specific directory lets the torrent engine hash existing pieces
            // on an explicitly approved retry. Never infer completion from file length.
            string job = Convert.ToHexString(SHA256.HashData(officialTorrentBytes)) + "-" +
                Convert.ToHexString(SHA256.HashData(global::System.Text.Encoding.UTF8.GetBytes(targetPackFile)));
            string isolatedDlDir = Path.Combine(_cacheRoot, ".dl_tmp", job);
            bool committed = false;
            Directory.CreateDirectory(isolatedDlDir);
            try
            {
                var dl = await torrentSvc.DownloadSelectedFilesAsync(
                    officialTorrentBytes,
                    isolatedDlDir,
                    relPath => Path.GetFileName(relPath).Equals(targetPackFile, StringComparison.OrdinalIgnoreCase),
                    new SdiTorrentDownloadOptions(UserExplicitlyConsentedP2p: true),
                    progress,
                    cancellationToken).ConfigureAwait(false);

                if (dl.WasCancelled) throw new OperationCanceledException("Driver pack transfer cancelled.", cancellationToken);
                if (!dl.Succeeded || dl.DownloadedFilePaths.Count == 0)
                    return (false, null, dl.Summary);

                string downloaded = dl.DownloadedFilePaths[0];
                // Verify 100% of torrent SHA-1 pieces (interior + boundary using MonoTorrent's adjacent slices in isolatedDlDir) BEFORE moving!
                var pieceCheck = SdiTorrentPieceVerifier.VerifyFileAgainstTorrent(downloaded, officialTorrentBytes, cancellationToken, isolatedDlDir);
                if (!pieceCheck.IsVerified)
                    return (false, null, $"Downloaded archive '{targetPackFile}' failed torrent SHA-1 piece verification: {pieceCheck.Summary}");

                if (!IsValidSevenZipArchiveFile(downloaded))
                    return (false, null, $"Downloaded archive '{targetPackFile}' failed 7-Zip archive integrity validation.");

                File.Move(downloaded, localPackPath, overwrite: true);
                committed = true;
                WritePackVerifiedSidecar(localPackPath, OfficialCatalog?.InfoHashHex ?? dl.RevisionLabel);
            }
            finally
            {
                try { if ((committed || cancellationToken.IsCancellationRequested) && Directory.Exists(isolatedDlDir)) Directory.Delete(isolatedDlDir, recursive: true); } catch { }
            }
        }

        // Serialize 7-Zip solid-block extraction to bound peak memory and prevent UI freezes
        await _extractionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var extractProgress = progress is null
                ? null
                : new Progress<SevenZipExtractionProgress>(p =>
                {
                    progress.Report(new SdiTorrentTransferProgress(
                        SdiTorrentTransferState.Verifying,
                        (long)Math.Round(p.Percent),
                        100,
                        p.Percent,
                        0,
                        0,
                        p.EstimatedRemaining,
                        0,
                        0,
                        0,
                        p.StatusMessage));
                });

            var nativeRes = await NativeSevenZipExtractor.ExtractInfFolderAsync(
                localPackPath, entry.InfRelativePath, stagingDirectory, extractProgress, cancellationToken).ConfigureAwait(false);

            if (nativeRes.Succeeded)
                return (true, nativeRes.StagedInfPath, nativeRes.Summary);

            // Preserve SharpCompress as a compatible fallback ONLY if 7zr.exe binary is unavailable (never bypass security rejections!)
            if (string.Equals(nativeRes.BackendUsed, "Unavailable", StringComparison.OrdinalIgnoreCase))
            {
                return await Task.Run(() => ExtractSelectiveInfPackage(localPackPath, entry.InfRelativePath, stagingDirectory, cancellationToken), cancellationToken).ConfigureAwait(false);
            }

            return (false, null, nativeRes.Summary);
        }
        finally
        {
            _extractionGate.Release();
        }
    }

    /// <summary>
    /// Extracts multiple INF driver packages sharing the same local .7z DriverPack in a SINGLE native 7zr.exe pass,
    /// avoiding redundant multi-GB solid-block decompression (e.g., AMD GPIO + PSP + SMBUS from DP_Chipset).
    /// </summary>
    public async Task<Dictionary<string, SevenZipExtractionResult>> ExtractSharedPackPackagesAsync(
        string localPackPath,
        IReadOnlyList<SevenZipMultiInfTarget> targets,
        IProgress<SevenZipExtractionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _extractionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await NativeSevenZipExtractor.ExtractMultipleInfFoldersAsync(
                localPackPath, targets, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _extractionGate.Release();
        }
    }

    public byte[]? LoadCachedOrBundledTorrentBytes()
    {
        var active = ResolveActiveIndexDirectory().ActiveDir;
        if (active is not null)
        {
            var local = Path.Combine(active, "SDI_Update.torrent");
            if (File.Exists(local)) return File.ReadAllBytes(local);
        }
        string cached = Path.Combine(_cacheRoot, "SDI_Update.torrent");
        if (File.Exists(cached)) return File.ReadAllBytes(cached);
        return null;
    }

    public static bool IsValidSevenZipArchiveFile(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists || fi.Length < 32) return false;
            byte[] sig = new byte[6];
            using (var fs = File.OpenRead(filePath))
            {
                if (fs.Read(sig, 0, 6) != 6) return false;
            }
            if (sig[0] != 0x37 || sig[1] != 0x7A || sig[2] != 0xBC || sig[3] != 0xAF || sig[4] != 0x27 || sig[5] != 0x1C)
                return false;

            // Validate full 7z end-header structure (catches preallocated sparse/incomplete torrent files!)
            using var archive = SevenZipArchive.OpenArchive(filePath);
            return archive.Entries.Any();
        }
        catch
        {
            return false;
        }
    }

    private static void WritePackVerifiedSidecar(string packPath, string revisionOrHash)
    {
        try
        {
            var fi = new FileInfo(packPath);
            var sidecar = new { FileName = fi.Name, LengthBytes = fi.Length, Revision = revisionOrHash, VerifiedUtc = DateTime.UtcNow };
            File.WriteAllText(packPath + ".verified.json", JsonSerializer.Serialize(sidecar));
        }
        catch { }
    }

    public static (bool Succeeded, string? StagedInfPath, string Summary) ExtractSelectiveInfPackage(
        string sevenZipPath,
        string infRelativePath,
        string stagingDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(sevenZipPath))
            return (false, null, $"Driverpack archive not found: {Path.GetFileName(sevenZipPath)}");

        string normalizedInf = infRelativePath.Replace('/', '\\').TrimStart('\\');
        string infFolderPrefix = Path.GetDirectoryName(normalizedInf)?.Replace('/', '\\') ?? string.Empty;
        string normalizedPrefix = string.IsNullOrEmpty(infFolderPrefix) ? string.Empty : infFolderPrefix.TrimEnd('\\') + "\\";

        Directory.CreateDirectory(stagingDirectory);
        string fullStagingRoot = Path.GetFullPath(stagingDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        int extractedCount = 0;
        string? stagedInf = null;

        try
        {
            using var archive = SevenZipArchive.OpenArchive(sevenZipPath);
            // Pre-count matching files from 7z header metadata (instant) so we break out of solid-block decompression
            // the moment all target INF + payload files are extracted instead of decompressing the rest of a 1-2 GB pack!
            int expectedMatches = 0;
            foreach (var metaEntry in archive.Entries)
            {
                if (metaEntry.IsDirectory || string.IsNullOrWhiteSpace(metaEntry.Key)) continue;
                string k = metaEntry.Key.Replace('/', '\\').TrimStart('\\');
                bool m = string.IsNullOrEmpty(normalizedPrefix)
                    ? k.Equals(normalizedInf, StringComparison.OrdinalIgnoreCase)
                    : k.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase);
                if (m) expectedMatches++;
            }

            if (expectedMatches == 0)
                return (false, null, $"Target INF '{infRelativePath}' was not found inside {Path.GetFileName(sevenZipPath)}.");

            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var archiveEntry = reader.Entry;
                if (archiveEntry.IsDirectory || string.IsNullOrWhiteSpace(archiveEntry.Key))
                    continue;

                string key = archiveEntry.Key.Replace('/', '\\').TrimStart('\\');
                bool matches = string.IsNullOrEmpty(normalizedPrefix)
                    ? key.Equals(normalizedInf, StringComparison.OrdinalIgnoreCase)
                    : key.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase);

                if (!matches)
                    continue;

                string relOut = string.IsNullOrEmpty(normalizedPrefix) ? Path.GetFileName(key) : key.Substring(normalizedPrefix.Length);
                string destPath = Path.GetFullPath(Path.Combine(stagingDirectory, relOut));

                if (!destPath.StartsWith(fullStagingRoot, StringComparison.OrdinalIgnoreCase))
                    return (false, null, $"Blocked unsafe archive path traversal entry: {archiveEntry.Key}");

                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                using var entryStream = reader.OpenEntryStream();
                using var outStream = File.Create(destPath);
                entryStream.CopyTo(outStream);
                extractedCount++;

                if (key.Equals(normalizedInf, StringComparison.OrdinalIgnoreCase))
                    stagedInf = destPath;

                if (extractedCount >= expectedMatches)
                    break;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (false, null, $"Selective 7z extraction failed: {ex.Message}");
        }

        if (stagedInf is null || !File.Exists(stagedInf))
            return (false, null, $"Target INF '{infRelativePath}' was not found inside {Path.GetFileName(sevenZipPath)}.");

        return (true, stagedInf, $"Extracted {extractedCount} file(s) for {Path.GetFileName(stagedInf)} into protected staging directory.");
    }


    private DriverIndexMetadata BuildCurrentMetadata(string? overrideMessage = null)
    {
        var (activeDir, isBundled) = ResolveActiveIndexDirectory();
        LoadOfflineTorrentCatalog(activeDir);
        int packCount = Directory.Exists(_driverPacksDir) ? Directory.EnumerateFiles(_driverPacksDir, "DP_*.7z", SearchOption.AllDirectories).Count() : 0;

        if (activeDir is null)
        {
            return new DriverIndexMetadata
            {
                ProviderName = ProviderName,
                IndexVersion = "Unavailable",
                LastUpdatedUtc = null,
                EntryCount = 0,
                DriverPackCount = packCount,
                IsAvailable = false,
                IsOfflineCache = true,
                StatusMessage = overrideMessage ?? "No local SDI index loaded. Update availability is unknown."
            };
        }

        int validBinCount = 0;
        foreach (var bf in Directory.EnumerateFiles(activeDir, "DP_*.bin", SearchOption.AllDirectories))
        {
            try
            {
                byte[] hdr = new byte[21];
                using var fs = File.OpenRead(bf);
                if (fs.Read(hdr, 0, hdr.Length) == hdr.Length && SdiBinaryIndexReader.InspectBinaryHeader(hdr).IsValid)
                    validBinCount++;
            }
            catch { }
        }

        int jsonCount = Directory.EnumerateFiles(activeDir, "*.json", SearchOption.AllDirectories)
            .Count(f => !Path.GetFileName(f).Equals("index_manifest.json", StringComparison.OrdinalIgnoreCase));
        int txtCount = Directory.EnumerateFiles(activeDir, "DP_*.txt", SearchOption.AllDirectories).Count();
        int totalIndexFiles = validBinCount + jsonCount + txtCount;

        // Avoid decoding 2.86M binary entries just for metadata checks; count exact entries only for small JSON/TXT files
        int quickEntryCount = validBinCount > 0 ? validBinCount : 0;
        if (validBinCount == 0 && (jsonCount > 0 || txtCount > 0))
            quickEntryCount = LoadEntriesAsync().GetAwaiter().GetResult().Count;

        var manifest = ReadManifest(activeDir);
        DateTime? latestWrite = manifest?.UpdatedUtc;
        if (latestWrite is null)
        {
            var files = Directory.EnumerateFiles(activeDir, "*.*", SearchOption.AllDirectories).ToList();
            if (files.Count > 0)
                latestWrite = files.Max(f => File.GetLastWriteTimeUtc(f));
        }

        bool available = totalIndexFiles > 0 && (validBinCount > 0 || quickEntryCount > 0);
        string revLabel = manifest?.RevisionLabel ?? OfficialCatalog?.RevisionLabel ?? $"SDI-Local-{latestWrite?.ToString("yyyyMMdd") ?? "Cache"}";
        string origin = isBundled ? "Built-in offline SDI database" : "Local SDI database";
        string statusMsg = overrideMessage ?? (available
            ? $"{origin} ({revLabel}) ready — {totalIndexFiles} index file(s), {packCount} cached driverpack(s)."
            : "No local SDI index loaded. Update availability is unknown.");

        return new DriverIndexMetadata
        {
            ProviderName = ProviderName,
            IndexVersion = available ? revLabel : "Unavailable",
            LastUpdatedUtc = latestWrite,
            EntryCount = quickEntryCount,
            DriverPackCount = packCount,
            IsAvailable = available,
            IsOfflineCache = true,
            StatusMessage = statusMsg
        };
    }
}
