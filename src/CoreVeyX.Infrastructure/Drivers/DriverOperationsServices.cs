using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CoreVeyX.Core.Drivers;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Services;
using CoreVeyX.Infrastructure.Persistence;

namespace CoreVeyX.Infrastructure.Drivers;

/// <summary>
/// Selective HTTPS driver package downloader with resumable HTTP Range support (206 Partial Content),
/// pause/resume, application restart recovery (persisted .part files), bounded retry on network drops,
/// SHA-256 verification, disk-space checks, progress/speed/ETA, and safe staging directory protection.
/// </summary>
public sealed class DriverDownloadService : IDriverDownloadService
{
    private readonly HttpClient _http;
    public int MaxRetries { get; set; } = 3;
    public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    private readonly HashSet<string> _approvedHosts;

    public DriverDownloadService(HttpClient? httpClient = null, IEnumerable<string>? trustedPackageHosts = null)
    {
        // Host policy comes from the application, never from an imported index.
        _approvedHosts = new HashSet<string>(trustedPackageHosts ??
            [new Uri(SdiTorrentCatalogParser.OfficialUpdateTorrentUrl).IdnHost], StringComparer.OrdinalIgnoreCase);
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromMinutes(10) };
    }

    public Task<(bool Success, string? StagedPath, string Message)> DownloadOrStagePackageAsync(
        DriverIndexEntry entry,
        string cacheDirectory,
        bool userApprovedDownload,
        bool allowPeerToPeerOptIn,
        IProgress<DriverDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => DownloadOrStagePackageResumableAsync(entry, cacheDirectory, userApprovedDownload, allowPeerToPeerOptIn, progress, waitWhilePausedAsync: null, cancellationToken);

    public async Task<(bool Success, string? StagedPath, string Message)> DownloadOrStagePackageResumableAsync(
        DriverIndexEntry entry,
        string cacheDirectory,
        bool userApprovedDownload,
        bool allowPeerToPeerOptIn,
        IProgress<DriverDownloadProgress>? progress = null,
        Func<CancellationToken, Task>? waitWhilePausedAsync = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!userApprovedDownload)
            return (false, null, "Download cancelled: explicit user approval is required before downloading driver packages.");

        if (entry.RequiresPeerToPeerTransfer && !allowPeerToPeerOptIn)
            return (false, null, "Blocked: package requires BitTorrent/P2P transfer, which requires explicit user opt-in.");

        if (!Uri.TryCreate(entry.DownloadUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.IsLoopback ||
            uri.HostNameType != UriHostNameType.Dns || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            !_approvedHosts.Contains(uri.IdnHost))
            return (false, null, "Package source is not an approved HTTPS host. Use a local import instead.");

        string? expected = entry.ExpectedSha256?.Trim();
        if (expected is not { Length: 64 } || !expected.All(char.IsAsciiHexDigit))
            return (false, null, "A complete SHA-256 digest is required before download.");

        Directory.CreateDirectory(cacheDirectory);

        // Check available disk space (require 2x package size + 256 MB safety headroom)
        long requiredBytes = Math.Max(entry.RequiredDownloadBytes, entry.FullDriverPackBytes);
        string? root = Path.GetPathRoot(Path.GetFullPath(cacheDirectory));
        if (!string.IsNullOrWhiteSpace(root))
        {
            var driveInfo = new DriveInfo(root);
            if (driveInfo.IsReady && driveInfo.AvailableFreeSpace < (requiredBytes * 2) + (256L * 1024 * 1024))
                return (false, null, $"Insufficient disk space on {root} (need at least {(requiredBytes * 2 + 256L * 1024 * 1024) / (1024 * 1024)} MB free).");
        }

        string safeName = Path.GetFileName(uri.LocalPath);
        if (string.IsNullOrWhiteSpace(safeName) || !SdiTextIndexParser.IsSafeRelativePath(safeName))
            safeName = $"driver_{Guid.NewGuid():N}.bin";

        string targetPath = Path.Combine(cacheDirectory, safeName);
        string partialPath = targetPath + ".part";
        var sw = Stopwatch.StartNew();

        int attempt = 0;
        while (true)
        {
            attempt++;
            try
            {
                if (waitWhilePausedAsync is not null)
                    await waitWhilePausedAsync(cancellationToken).ConfigureAwait(false);

                long existingBytes = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                if (existingBytes > 0)
                    req.Headers.Range = new global::System.Net.Http.Headers.RangeHeaderValue(existingBytes, null);

                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

                if (resp.RequestMessage?.RequestUri is { } destination && destination != uri)
                    return (false, null, "Package redirect rejected.");

                // If server returns 416 Range Not Satisfiable, check if partial file is already complete
                if (resp.StatusCode == global::System.Net.HttpStatusCode.RequestedRangeNotSatisfiable && existingBytes > 0 && requiredBytes > 0 && existingBytes >= requiredBytes)
                {
                    // Proceed straight to SHA-256 verification
                }
                else
                {
                    if (!resp.IsSuccessStatusCode)
                        return (false, null, $"Download failed with HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).");

                    bool isPartialAppend = resp.StatusCode == global::System.Net.HttpStatusCode.PartialContent && existingBytes > 0;
                    long contentLen = resp.Content.Headers.ContentLength ?? 0;
                    long total = isPartialAppend
                        ? (resp.Content.Headers.ContentRange?.Length ?? (existingBytes + contentLen))
                        : (contentLen > 0 ? contentLen : requiredBytes);
                    long received = isPartialAppend ? existingBytes : 0;

                    await using (var netStream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                    await using (var fs = new FileStream(partialPath, isPartialAppend ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                    {
                        var buffer = new byte[65536];
                        int read;
                        while ((read = await netStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            if (waitWhilePausedAsync is not null)
                                await waitWhilePausedAsync(cancellationToken).ConfigureAwait(false);

                            await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                            await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                            received += read;
                            double bps = received / Math.Max(0.05, sw.Elapsed.TotalSeconds);
                            TimeSpan? eta = total > 0 && bps > 1 ? TimeSpan.FromSeconds(Math.Max(0, (total - received) / bps)) : null;
                            progress?.Report(new DriverDownloadProgress(entry.PackageId, received, total, bps, eta,
                                isPartialAppend ? $"Resuming {safeName}..." : $"Downloading {safeName}..."));
                        }
                    }

                    // Detect premature stream EOF (network drop) before Content-Length was satisfied
                    if (total > 0 && received < total)
                        throw new IOException($"Connection interrupted prematurely after {received:N0} of {total:N0} bytes.");
                }

                // A complete or resumed file is published only after its digest matches.
                string actualHex;
                await using (var verifyFs = File.OpenRead(partialPath))
                    actualHex = Convert.ToHexString(await SHA256.HashDataAsync(verifyFs, cancellationToken).ConfigureAwait(false));
                if (!actualHex.Equals(expected, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(partialPath); } catch { }
                    return (false, null, $"Package integrity check failed: SHA-256 mismatch (expected {expected[..12]}..., got {actualHex[..12]}...).");
                }
                cancellationToken.ThrowIfCancellationRequested();

                File.Move(partialPath, targetPath, overwrite: true);
                return (true, targetPath, attempt > 1
                    ? $"Downloaded and verified {safeName} (recovered after {attempt - 1} network retry)."
                    : $"Downloaded and verified {safeName}.");
            }
            catch (OperationCanceledException)
            {
                // Preserve .part file on cancellation/pause so application restart or resume continues from last flushed byte!
                return (false, null, "Download paused or cancelled; partial progress preserved for resume.");
            }
            catch (Exception ex) when (attempt <= MaxRetries && (ex is HttpRequestException or IOException))
            {
                TimeSpan backoff = TimeSpan.FromMilliseconds(InitialRetryDelay.TotalMilliseconds * Math.Pow(2, attempt - 1));
                progress?.Report(new DriverDownloadProgress(entry.PackageId, File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0, requiredBytes, 0, null,
                    $"Network interrupted ({ex.Message}); retrying ({attempt}/{MaxRetries})..."));
                await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return (false, null, $"Download error after {attempt} attempt(s): {ex.Message}");
            }
        }
    }

    public long GetCacheSizeBytes(string cacheDirectory)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory) || !Directory.Exists(cacheDirectory))
            return 0;
        return Directory.EnumerateFiles(cacheDirectory, "*.*", SearchOption.AllDirectories)
            .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
    }

    public void ClearCache(string cacheDirectory)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory) || !Directory.Exists(cacheDirectory))
            return;
        foreach (var file in Directory.EnumerateFiles(cacheDirectory, "*.*", SearchOption.AllDirectories))
        {
            try { File.Delete(file); } catch { }
        }
    }
}

/// <summary>
/// Validates staged driver INF &amp; catalog relationships, rejects reparse-point/symlink redirection,
/// and verifies Windows Authenticode / X.509 catalog signatures.
/// </summary>
public sealed class DriverSignatureVerifier : IDriverSignatureVerifier
{
    public DriverSignatureVerificationResult VerifyStagedPackage(string stagedDirectory, string infRelativePath)
    {
        if (string.IsNullOrWhiteSpace(stagedDirectory) || !Directory.Exists(stagedDirectory))
            return new(false, false, false, "None", "Staged driver directory does not exist.");

        if (!SdiTextIndexParser.IsSafeRelativePath(infRelativePath))
            return new(false, false, false, "None", "Rejected unsafe INF path (path traversal detected).");

        // Reject reparse-point / symlink redirection on staging directory
        var dirInfo = new DirectoryInfo(stagedDirectory);
        if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            return new(false, false, false, "None", "Rejected staged directory: symbolic link or junction detected.");

        string fullRoot = Path.GetFullPath(stagedDirectory);
        string fullInf = Path.GetFullPath(Path.Combine(stagedDirectory, infRelativePath));
        // Support selective 7z extraction where leading archive folder prefix was stripped into stagedDirectory
        if (!File.Exists(fullInf))
        {
            string flatCandidate = Path.GetFullPath(Path.Combine(stagedDirectory, Path.GetFileName(infRelativePath)));
            if (flatCandidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(flatCandidate))
                fullInf = flatCandidate;
        }
        if (!fullInf.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullInf))
            return new(false, false, false, "None", "Target INF file is missing or escapes staging root.");

        if ((File.GetAttributes(fullInf) & FileAttributes.ReparsePoint) != 0)
            return new(false, false, false, "None", "Rejected INF file: symbolic link detected.");

        // Parse CatalogFile= (preferring CatalogFile.NTamd64 / CatalogFile.NT on x64) and ALL applicable [SourceDisksFiles*] sections
        string? catAmd64 = null, catNt = null, catDefault = null;
        var referencedFilesMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var diskSubDirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool inSourceDisksFiles = false;
        bool inSourceDisksNames = false;
        bool is64BitOs = Environment.Is64BitOperatingSystem;

        static bool IsApplicableSection(string sec, string baseName, bool is64)
        {
            if (sec.Equals(baseName, StringComparison.OrdinalIgnoreCase)) return true;
            string dotPrefix = baseName + ".";
            if (!sec.StartsWith(dotPrefix, StringComparison.OrdinalIgnoreCase)) return false;
            string suffix = sec[dotPrefix.Length..];
            if (is64)
            {
                return suffix.Equals("amd64", StringComparison.OrdinalIgnoreCase)
                    || suffix.StartsWith("amd64.", StringComparison.OrdinalIgnoreCase)
                    || suffix.Equals("ntamd64", StringComparison.OrdinalIgnoreCase)
                    || suffix.StartsWith("ntamd64.", StringComparison.OrdinalIgnoreCase)
                    || suffix.Equals("nt", StringComparison.OrdinalIgnoreCase)
                    || suffix.StartsWith("nt.", StringComparison.OrdinalIgnoreCase);
            }
            return suffix.Equals("x86", StringComparison.OrdinalIgnoreCase)
                || suffix.StartsWith("x86.", StringComparison.OrdinalIgnoreCase)
                || suffix.Equals("ntx86", StringComparison.OrdinalIgnoreCase)
                || suffix.StartsWith("ntx86.", StringComparison.OrdinalIgnoreCase)
                || suffix.Equals("nt", StringComparison.OrdinalIgnoreCase)
                || suffix.StartsWith("nt.", StringComparison.OrdinalIgnoreCase);
        }

        foreach (var line in File.ReadLines(fullInf))
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith(';')) continue;
            if (t.StartsWith('[') && t.EndsWith(']'))
            {
                string sec = t[1..^1].Trim();
                inSourceDisksNames = IsApplicableSection(sec, "SourceDisksNames", is64BitOs);
                inSourceDisksFiles = IsApplicableSection(sec, "SourceDisksFiles", is64BitOs);
                continue;
            }
            if (t.StartsWith("CatalogFile", StringComparison.OrdinalIgnoreCase) && t.Contains('='))
            {
                int eq = t.IndexOf('=');
                string key = t[..eq].Trim();
                string val = t[(eq + 1)..].Split(';')[0].Trim().Trim('"');
                if (key.Equals("CatalogFile.NTamd64", StringComparison.OrdinalIgnoreCase)) catAmd64 ??= val;
                else if (key.Equals("CatalogFile.NT", StringComparison.OrdinalIgnoreCase)) catNt ??= val;
                else if (key.Equals("CatalogFile", StringComparison.OrdinalIgnoreCase)) catDefault ??= val;
                continue;
            }
            if (inSourceDisksNames && t.Contains('='))
            {
                int eq = t.IndexOf('=');
                string diskId = t[..eq].Trim();
                string[] parts = t[(eq + 1)..].Split(';')[0].Split(',');
                if (parts.Length >= 4)
                {
                    string sub = parts[3].Trim().Trim('"').TrimStart('\\', '/');
                    if (!string.IsNullOrWhiteSpace(sub))
                        diskSubDirs[diskId] = sub;
                }
                continue;
            }
            if (inSourceDisksFiles && t.Contains('='))
            {
                int eq = t.IndexOf('=');
                string fileName = t[..eq].Trim().Trim('"');
                string rhs = t[(eq + 1)..].Split(';')[0].Trim();
                string[] rhsParts = rhs.Split(',');
                string diskId = rhsParts.Length > 0 ? rhsParts[0].Trim() : string.Empty;
                string? explicitSub = rhsParts.Length > 1 ? rhsParts[1].Trim().Trim('"').TrimStart('\\', '/') : null;
                if (string.IsNullOrWhiteSpace(explicitSub) && diskSubDirs.TryGetValue(diskId, out var mappedSub))
                    explicitSub = mappedSub;
                if (!string.IsNullOrWhiteSpace(fileName) && SdiTextIndexParser.IsSafeRelativePath(fileName))
                    referencedFilesMap.TryAdd(fileName, explicitSub);
            }
        }

        string? catName = (is64BitOs ? catAmd64 : null) ?? catNt ?? catDefault;
        if (string.IsNullOrWhiteSpace(catName) || !SdiTextIndexParser.IsSafeRelativePath(catName))
            return new(false, false, false, "Unsigned", "INF does not declare a valid signed CatalogFile (.cat).");

        string infDir = Path.GetDirectoryName(fullInf)!;
        string catPath = Path.Combine(infDir, catName);
        if (!File.Exists(catPath))
            return new(false, false, false, "Missing Catalog", $"Declared catalog file '{catName}' is missing.");

        // Build lookup of staged files (supporting subdirectories from [SourceDisksNames] and compressed *.sy_/*.dl_ names)
        var allStagedFiles = Directory.EnumerateFiles(infDir, "*.*", SearchOption.AllDirectories).ToList();
        var stagedFilesByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sf in allStagedFiles)
            stagedFilesByName.TryAdd(Path.GetFileName(sf), sf);

        // Resolve EVERY architecture-applicable INF-referenced driver binary (no arbitrary cap)
        var resolvedRequiredFiles = new List<(string LogicalName, string FullPath)>(referencedFilesMap.Count + 1)
        {
            (Path.GetFileName(fullInf), fullInf)
        };

        foreach (var (refFile, subDir) in referencedFilesMap)
        {
            string? resolved = null;
            string direct = Path.Combine(infDir, refFile);
            if (File.Exists(direct))
                resolved = direct;
            else if (!string.IsNullOrWhiteSpace(subDir) && File.Exists(Path.Combine(infDir, subDir, refFile)))
                resolved = Path.Combine(infDir, subDir, refFile);
            else if (stagedFilesByName.TryGetValue(Path.GetFileName(refFile), out var foundAny))
                resolved = foundAny;
            else
            {
                string fn = Path.GetFileName(refFile);
                if (fn.Length > 1 && stagedFilesByName.TryGetValue(fn[..^1] + "_", out var foundComp))
                    resolved = foundComp;
            }

            if (resolved is null)
                return new(false, true, false, "Incomplete Package", $"INF-referenced driver file '{refFile}' is missing from staged package.");
            if ((File.GetAttributes(resolved) & FileAttributes.ReparsePoint) != 0)
                return new(false, true, false, "Unsafe Link", $"Rejected INF-referenced file '{refFile}': symbolic link detected.");

            resolvedRequiredFiles.Add((refFile, resolved));
        }

        // Genuine Windows WinVerifyTrust Authenticode verification for PKCS#7 .cat file
        try
        {
            int wvtStatus = VerifyAuthenticodeFileWithWinVerifyTrust(catPath);
            string signer = ExtractSignerNameFromCatalog(catPath);
            if (wvtStatus != 0)
                return new(false, true, false, signer, $"Windows catalog trust verification failed (WinVerifyTrust 0x{wvtStatus:X8}, signer: {signer}).");

            // Enumerate all signed cryptographic member hashes inside the verified .cat via CryptCATOpen/CryptCATEnumerateMember
            var catalogMemberTags = ReadCatalogMemberTags(catPath);
            if (catalogMemberTags.Count == 0)
                return new(false, true, false, signer, $"Signed catalog '{catName}' contains no verifiable cryptographic member hashes.");

            // Verify EVERY required file cryptographically:
            // - The INF file MUST be cryptographically verified inside the signed .cat catalog (no exceptions).
            // - Every [SourceDisksFiles*] binary MUST either match a cryptographic hash in the signed .cat
            //   OR carry its own valid Windows-trusted embedded Authenticode signature (WinVerifyTrust == 0).
            int catalogVerifiedCount = 0;
            int embeddedSignedCount = 0;
            for (int i = 0; i < resolvedRequiredFiles.Count; i++)
            {
                var (logicalName, filePath) = resolvedRequiredFiles[i];
                bool isInf = i == 0;
                if (VerifyFileHashInCatalog(filePath, catalogMemberTags))
                {
                    catalogVerifiedCount++;
                }
                else if (!isInf && VerifyAuthenticodeFileWithWinVerifyTrust(filePath) == 0)
                {
                    embeddedSignedCount++;
                }
                else
                {
                    return new(false, true, false, signer,
                        $"Cryptographic signature verification failed: required driver file '{logicalName}' is neither signed in catalog '{catName}' nor carries a valid Windows-trusted embedded Authenticode signature.");
                }
            }

            int totalVerified = catalogVerifiedCount + embeddedSignedCount;
            int extraStaged = Math.Max(0, allStagedFiles.Count - resolvedRequiredFiles.Count - 1); // excluding .cat itself
            string breakdown = embeddedSignedCount > 0
                ? $"{catalogVerifiedCount} via catalog {catName}, {embeddedSignedCount} via embedded Authenticode"
                : $"{catalogVerifiedCount} via catalog {catName}";
            return new(true, true, true, signer,
                $"Verified {totalVerified}/{resolvedRequiredFiles.Count} required driver file(s) ({Path.GetFileName(fullInf)} + {referencedFilesMap.Count} [SourceDisksFiles]: {breakdown}; signer: {signer}); {extraStaged} non-referenced OEM/optional file(s) in folder.");
        }
        catch (Exception ex)
        {
            return new(false, true, false, "Invalid", $"Catalog signature verification failed: {ex.Message}");
        }
    }

    private static HashSet<string> ReadCatalogMemberTags(string catPath)
    {
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IntPtr hCat = CryptCATOpen(catPath, 0, IntPtr.Zero, 0, 0);
        if (hCat == IntPtr.Zero || hCat == new IntPtr(-1))
            return tags;

        try
        {
            IntPtr prev = IntPtr.Zero;
            while (true)
            {
                IntPtr pMember = CryptCATEnumerateMember(hCat, prev);
                if (pMember == IntPtr.Zero) break;
                var member = global::System.Runtime.InteropServices.Marshal.PtrToStructure<CRYPTCATMEMBER>(pMember);
                if (!string.IsNullOrWhiteSpace(member.pwszReferenceTag))
                    tags.Add(member.pwszReferenceTag.Trim());
                prev = pMember;
            }
        }
        finally
        {
            CryptCATClose(hCat);
        }
        return tags;
    }

    private static bool VerifyFileHashInCatalog(string filePath, HashSet<string> catalogMemberTags)
    {
        // Compute Windows Authenticode/Catalog hashes using CryptCATAdminCalcHashFromFileHandle2 (SHA256 then SHA1)
        foreach (string alg in new[] { "SHA256", "SHA1" })
        {
            string? tag = ComputeWindowsCatalogHashHex(filePath, alg);
            if (!string.IsNullOrEmpty(tag) && catalogMemberTags.Contains(tag))
                return true;
        }
        return false;
    }

    private static string? ComputeWindowsCatalogHashHex(string filePath, string hashAlgorithm)
    {
        if (!CryptCATAdminAcquireContext2(out IntPtr hCatAdmin, IntPtr.Zero, hashAlgorithm, IntPtr.Zero, 0) || hCatAdmin == IntPtr.Zero)
            return null;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            uint hashLen = 0;
            CryptCATAdminCalcHashFromFileHandle2(hCatAdmin, fs.SafeFileHandle.DangerousGetHandle(), ref hashLen, null, 0);
            if (hashLen == 0) return null;

            byte[] hash = new byte[hashLen];
            if (!CryptCATAdminCalcHashFromFileHandle2(hCatAdmin, fs.SafeFileHandle.DangerousGetHandle(), ref hashLen, hash, 0))
                return null;

            return Convert.ToHexString(hash, 0, (int)hashLen);
        }
        finally
        {
            CryptCATAdminReleaseContext(hCatAdmin, 0);
        }
    }

    [global::System.Runtime.InteropServices.DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = global::System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr CryptCATOpen(string pwszFileName, uint fdwOpenFlags, IntPtr hProv, uint dwPublicVersion, uint dwEncodingType);

    [global::System.Runtime.InteropServices.DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CryptCATClose(IntPtr hCatalog);

    [global::System.Runtime.InteropServices.DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CryptCATEnumerateMember(IntPtr hCatalog, IntPtr pPrevMember);

    [global::System.Runtime.InteropServices.DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = global::System.Runtime.InteropServices.CharSet.Unicode)]
    [return: global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CryptCATAdminAcquireContext2(out IntPtr phCatAdmin, IntPtr pgSubsystem, string pwszHashAlgorithm, IntPtr pStrongHashPolicy, uint dwFlags);

    [global::System.Runtime.InteropServices.DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseContext(IntPtr hCatAdmin, uint dwFlags);

    [global::System.Runtime.InteropServices.DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr hCatAdmin, IntPtr hFile, ref uint pcbHash, byte[]? pbHash, uint dwFlags);

    [global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = global::System.Runtime.InteropServices.CharSet.Unicode)]
    private struct CRYPTCATMEMBER
    {
        public uint cbStruct;
        [global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.LPWStr)]
        public string pwszReferenceTag;
        [global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.LPWStr)]
        public string pwszFileName;
        public Guid gSubjectType;
        public uint fdwMemberFlags;
        public IntPtr pIndirectData;
        public uint dwCertVersion;
        public uint dwReserved;
        public IntPtr hReserved;
        public IntPtr sEncodedIndirectData_cbData;
        public IntPtr sEncodedIndirectData_pbData;
        public IntPtr sEncodedMemberInfo_cbData;
        public IntPtr sEncodedMemberInfo_pbData;
    }

    private static string ExtractSignerNameFromCatalog(string catPath)
    {
        try
        {
#pragma warning disable SYSLIB0057
            using var signedCert = new X509Certificate2(X509Certificate.CreateFromSignedFile(catPath));
#pragma warning restore SYSLIB0057
            string name = signedCert.GetNameInfo(X509NameType.SimpleName, false);
            if (!string.IsNullOrWhiteSpace(name)) return name;
            return signedCert.Subject;
        }
        catch { }

        try
        {
            using var cert = X509CertificateLoader.LoadCertificateFromFile(catPath);
            return cert.GetNameInfo(X509NameType.SimpleName, false) ?? cert.Subject;
        }
        catch
        {
            return "Unknown Signer";
        }
    }

    private static int VerifyAuthenticodeFileWithWinVerifyTrust(string filePath)
    {
        var actionGuid = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)global::System.Runtime.InteropServices.Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = filePath,
            hFile = IntPtr.Zero,
            pgKnownSubject = IntPtr.Zero
        };
        IntPtr pFileInfo = global::System.Runtime.InteropServices.Marshal.AllocHGlobal((int)fileInfo.cbStruct);
        try
        {
            global::System.Runtime.InteropServices.Marshal.StructureToPtr(fileInfo, pFileInfo, false);
            var wtd = new WINTRUST_DATA
            {
                cbStruct = (uint)global::System.Runtime.InteropServices.Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,             // WTD_UI_NONE
                fdwRevocationChecks = 0,    // WTD_REVOKE_NONE (supports offline verification)
                dwUnionChoice = 1,          // WTD_CHOICE_FILE
                pFile = pFileInfo,
                dwStateAction = 1,          // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x00000010    // WTD_REVOCATION_CHECK_NONE
            };
            int status = WinVerifyTrust(IntPtr.Zero, ref actionGuid, ref wtd);
            wtd.dwStateAction = 2;          // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ref actionGuid, ref wtd);
            return status;
        }
        finally
        {
            global::System.Runtime.InteropServices.Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFileInfo);
            global::System.Runtime.InteropServices.Marshal.FreeHGlobal(pFileInfo);
        }
    }

    [global::System.Runtime.InteropServices.DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = global::System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = global::System.Runtime.InteropServices.CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.LPWStr)]
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = global::System.Runtime.InteropServices.CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    private static bool ContainsBytes(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length) return false;
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j]) { match = false; break; }
            }
            if (match) return true;
        }
        return false;
    }
}

/// <summary>
/// Exports eligible third-party drivers using Windows pnputil.exe /export-driver,
/// records SHA-256 integrity manifests, and clearly identifies non-exportable inbox drivers.
/// </summary>
public sealed class DriverBackupService : IDriverBackupService
{
    public async Task<(bool Success, DriverBackupRecord? Record, string Message)> BackupDriverAsync(
        InstalledDriverDevice device,
        string backupRootDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!device.HasDriverInstalled || string.IsNullOrWhiteSpace(device.InfFileName))
            return (false, null, "No installed driver INF available to back up.");

        if (device.IsInboxMicrosoftDriver || !device.InfFileName.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
            return (false, null, $"'{device.InfFileName}' is a built-in Windows inbox driver and cannot be exported as a third-party driver package.");

        string backupId = Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        string targetDir = Path.Combine(backupRootDirectory, $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{backupId}");
        Directory.CreateDirectory(targetDir);

        string pnputil = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe");
        var psi = new ProcessStartInfo
        {
            FileName = pnputil,
            Arguments = $"/export-driver \"{device.InfFileName}\" \"{targetDir}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, null, "Failed to start pnputil.exe.");
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (proc.ExitCode != 0)
            {
                string err = await proc.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                return (false, null, $"pnputil /export-driver failed (exit {proc.ExitCode}): {err.Trim()}");
            }

            if (!HasSingleExportedInf(targetDir))
                return (false, null, "The export did not contain one usable INF for this driver.");
            string manifestHash = ComputeDirectorySha256(targetDir, out long totalBytes);
            var rec = new DriverBackupRecord
            {
                BackupId = backupId,
                CreatedUtc = DateTime.UtcNow,
                DeviceInstanceId = device.DeviceInstanceId,
                DeviceName = device.DeviceName,
                Provider = device.DriverProvider ?? "Unknown",
                Version = device.DriverVersion ?? "Unknown",
                InfFileName = device.InfFileName,
                BackupDirectory = targetDir,
                ManifestSha256 = manifestHash,
                SizeBytes = totalBytes,
                IsRestorable = true,
                Notes = "Exported via Windows PnPUtil."
            };
            return (true, rec, $"Backed up {device.InfFileName} ({totalBytes / 1024:N0} KB).");
        }
        catch (Exception ex)
        {
            return (false, null, $"Backup error: {ex.Message}");
        }
    }

    private static bool HasSingleExportedInf(string directory)
    {
        var files = Directory.EnumerateFiles(directory, "*.inf", SearchOption.AllDirectories).Take(2).ToArray();
        return files.Length == 1 && new FileInfo(files[0]).Length > 0;
    }

    public Task<bool> VerifyBackupIntegrityAsync(DriverBackupRecord backup, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            if (backup is null || string.IsNullOrWhiteSpace(backup.BackupDirectory) || !Directory.Exists(backup.BackupDirectory))
                return false;
            if (!HasSingleExportedInf(backup.BackupDirectory)) return false;
            string current = ComputeDirectorySha256(backup.BackupDirectory, out long size);
            return size == backup.SizeBytes && current.Equals(backup.ManifestSha256, StringComparison.OrdinalIgnoreCase);
        }, cancellationToken);
    }

    public Task<bool> DeleteBackupAsync(DriverBackupRecord backup, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            if (backup is null || string.IsNullOrWhiteSpace(backup.BackupDirectory)) return false;
            try
            {
                if (Directory.Exists(backup.BackupDirectory))
                    Directory.Delete(backup.BackupDirectory, recursive: true);
                return true;
            }
            catch { return false; }
        }, cancellationToken);
    }

    public static string ComputeDirectorySha256(string dir, out long totalBytes)
    {
        totalBytes = 0;
        var sb = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var fi = new FileInfo(file);
            totalBytes += fi.Length;
            using var fs = File.OpenRead(file);
            string h = Convert.ToHexString(SHA256.HashData(fs));
            sb.Append(Path.GetRelativePath(dir, file)).Append('=').Append(h).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}

/// <summary>
/// Controlled, security-gated driver installation and rollback coordinator.
/// Enforces explicit user confirmation, High-Risk confirmation, ISafetySupervisor exclusivity,
/// catalog signature verification, pre-install backup, UAC-only pnputil execution, and post-install re-enumeration.
/// Never auto-reboots, never disables OS security, and never trusts subprocess exit codes blindly.
/// </summary>
public sealed class DriverInstallationService : IDriverInstallationService, IDriverRollbackService
{
    private readonly IDriverInventoryService _inventory;
    private readonly IDriverSignatureVerifier _sigVerifier;
    private readonly IDriverBackupService _backupService;
    private readonly IDriverHistoryService _historyService;
    private readonly ISafetySupervisor? _safetySupervisor;
    private readonly Func<string, CancellationToken, Task<(int ExitCode, string Output)>> _elevatedPnpUtilRunner;
    private readonly string? _backupRoot;
    private readonly bool _useWindows;
    private readonly Func<CancellationToken, Task<bool>> _createRestorePoint;
    private readonly Func<string, string, Action<string>, CancellationToken, Task<(int ExitCode, string Output)>> _applyDevice;

    public DriverInstallationService(
        IDriverInventoryService inventory,
        IDriverSignatureVerifier sigVerifier,
        IDriverBackupService backupService,
        IDriverHistoryService historyService,
        ISafetySupervisor? safetySupervisor = null,
        Func<string, CancellationToken, Task<(int ExitCode, string Output)>>? elevatedPnpUtilRunner = null,
        string? backupRoot = null,
        Func<CancellationToken, Task<bool>>? createRestorePoint = null,
        Func<string, string, CancellationToken, Task<(int ExitCode, string Output)>>? applyDevice = null,
        Func<string, string?>? simulatedPublishedInf = null)
    {
        _inventory = inventory;
        _sigVerifier = sigVerifier;
        _backupService = backupService;
        _historyService = historyService;
        _safetySupervisor = safetySupervisor;
        _elevatedPnpUtilRunner = elevatedPnpUtilRunner ?? RunElevatedPnpUtilAsync;
        _useWindows = elevatedPnpUtilRunner is null;
        _backupRoot = backupRoot;
        // A substitute runner must never fall through to a real system change.
        _createRestorePoint = createRestorePoint ?? (_useWindows
            ? WindowsDeviceInstallation.CreateRestorePointAsync : _ => Task.FromResult(false));
        _applyDevice = _useWindows ? WindowsDeviceInstallation.ApplyAsync : (instance, inf, publish, ct) =>
        {
            if (simulatedPublishedInf?.Invoke(inf) is string name) publish(name);
            return applyDevice?.Invoke(instance, inf, ct) ?? Task.FromResult((0, "Staging simulation only."));
        };
    }

    public Task<DriverInstallHistoryRecord> InstallDriverAsync(
        DriverInstallRequest request, CancellationToken cancellationToken = default) =>
        InstallCoreAsync(request, _createRestorePoint, cancellationToken);

    public async IAsyncEnumerable<DriverInstallHistoryRecord> InstallBatchAsync(
        IReadOnlyList<DriverInstallRequest> requests,
        [global::System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // A Windows checkpoint covers one explicitly approved batch. Never reuse it in another operation.
        var checkpoint = new Lazy<Task<bool>>(() => _createRestorePoint(cancellationToken));
        foreach (var request in requests.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return await InstallCoreAsync(request, _ => checkpoint.Value, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<DriverInstallHistoryRecord> InstallCoreAsync(
        DriverInstallRequest request, Func<CancellationToken, Task<bool>> createRestorePoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var dev = request.Evaluation.Device;
        var pkg = request.Evaluation.AvailablePackage;

        if (!request.UserExplicitlyConfirmed)
            return await RecordAndReturnAsync(dev, "Install", pkg?.Version, DriverInstallOutcomeState.CancelledByUser, false, false, false, "Explicit user confirmation is required.", cancellationToken);

        if (request.Evaluation.IsHighRisk && !request.HighRiskExplicitlyConfirmed)
            return await RecordAndReturnAsync(dev, "Install", pkg?.Version, DriverInstallOutcomeState.BlockedBySecurity, false, false, false, $"High-risk device blocked without explicit Advanced Review confirmation ({request.Evaluation.HighRiskReason}).", cancellationToken);

        if (_safetySupervisor?.IsAnyIntensiveToolRunning == true)
            return await RecordAndReturnAsync(dev, "Install", pkg?.Version, DriverInstallOutcomeState.BlockedBySecurity, false, false, false, "Blocked: stop active benchmarks or stress tests before installing drivers.", cancellationToken);

        if (pkg is null)
            return await RecordAndReturnAsync(dev, "Install", null, DriverInstallOutcomeState.Failed, false, false, false, "No compatible driver package selected.", cancellationToken);

        // 1. Re-enumerate device before install
        var liveDevices = await _inventory.EnumerateDevicesAsync(includeHiddenDevices: false, cancellationToken).ConfigureAwait(false);
        var liveTarget = liveDevices.FirstOrDefault(d => d.DeviceInstanceId.Equals(dev.DeviceInstanceId, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(dev.DeviceInstanceId) || liveTarget is not { IsPresent: true } ||
            liveDevices.Count(d => string.Equals(d.DeviceInstanceId, dev.DeviceInstanceId, StringComparison.OrdinalIgnoreCase)) != 1)
            return await RecordAndReturnAsync(dev, "Install", pkg.Version, DriverInstallOutcomeState.Failed, false, false, false, "Target device is no longer present during pre-install re-enumeration.", cancellationToken);

        // 2. Resolve staged INF path (handling selective 7z extraction where archive folder prefix was stripped)
        string resolvedRelInf = pkg.InfRelativePath;
        string candidateFull = Path.GetFullPath(Path.Combine(request.StagedPackagePath, pkg.InfRelativePath));
        if (!File.Exists(candidateFull))
        {
            string flatInf = Path.GetFileName(pkg.InfRelativePath);
            string flatFull = Path.GetFullPath(Path.Combine(request.StagedPackagePath, flatInf));
            if (File.Exists(flatFull))
                resolvedRelInf = flatInf;
        }

        // Check requested recovery protections before any package is staged.
        string fullInf = Path.GetFullPath(Path.Combine(request.StagedPackagePath, resolvedRelInf));
        bool backupCreated = false, restorePointCreated = false;
        Task<DriverInstallHistoryRecord> Block(string reason) =>
            RecordAndReturnAsync(dev, "Install", pkg.Version, DriverInstallOutcomeState.BlockedBySecurity,
                backupCreated, restorePointCreated, false, reason, cancellationToken);

        if (_useWindows && !IsProcessElevated())
            return await Block("Run CoreVey X as administrator to install a driver on one device. No changes were made.");
        using var heldInf = OpenSingleInf(fullInf, request.StagedPackagePath);
        if (heldInf is null)
            return await Block("Choose one readable INF in the staged package.");
        // Verify catalog & Authenticode signature on staged package
        var sig = _sigVerifier.VerifyStagedPackage(request.StagedPackagePath, resolvedRelInf);
        if (!sig.IsValid || !sig.HasCatalogFile || !sig.IsWindowsTrusted)
            return await RecordAndReturnAsync(dev, "Install", pkg.Version, DriverInstallOutcomeState.SignatureVerificationFailed, false, false, false, $"Signature verification failed: {sig.Summary}", cancellationToken);
        if (liveTarget.DriverProvider != dev.DriverProvider || liveTarget.DriverVersion != dev.DriverVersion ||
            liveTarget.InfFileName != dev.InfFileName ||
            liveTarget.HasDriverInstalled != dev.HasDriverInstalled || liveTarget.IsInboxMicrosoftDriver != dev.IsInboxMicrosoftDriver)
            return await Block("The selected driver changed. Rescan and review the current device before installing.");

        try
        {
            if (request.CreateBackup)
            {
                if (!liveTarget.HasDriverInstalled || liveTarget.IsInboxMicrosoftDriver)
                    return await Block("The requested backup is unavailable for this device.");
                var (ok, rec, reason) = await _backupService.BackupDriverAsync(liveTarget,
                    _backupRoot ?? LegacyDataMigrationService.ResolveDriverBackupsDirectory(), cancellationToken).ConfigureAwait(false);
                if (!ok || rec is null)
                    return await Block($"Driver backup failed. {reason}");
                if (!rec.IsRestorable || rec.SizeBytes <= 0 || string.IsNullOrWhiteSpace(rec.BackupId) ||
                    string.IsNullOrWhiteSpace(rec.BackupDirectory) || string.IsNullOrWhiteSpace(rec.InfFileName) ||
                    !string.Equals(rec.Provider, liveTarget.DriverProvider ?? "Unknown", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(rec.DeviceInstanceId, liveTarget.DeviceInstanceId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(rec.InfFileName, liveTarget.InfFileName, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(rec.Version, liveTarget.DriverVersion ?? "Unknown", StringComparison.OrdinalIgnoreCase) ||
                    !await _backupService.VerifyBackupIntegrityAsync(rec, cancellationToken).ConfigureAwait(false))
                    return await Block("The exported backup did not pass identity and integrity checks.");
                await _historyService.SaveBackupRecordAsync(rec, cancellationToken).ConfigureAwait(false);
                backupCreated = true;
            }

            if (request.CreateRestorePoint)
            {
                restorePointCreated = await createRestorePoint(cancellationToken).ConfigureAwait(false);
                if (!restorePointCreated)
                    return await Block("Windows did not confirm a new restore point. Check System Protection and try again later.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return await Block($"Could not verify requested recovery protection. {ex.Message}");
        }

        string? publishedInf = null;
        var (exitCode, output) = await StageAndApplyAsync(liveTarget, heldInf, name => publishedInf = name, cancellationToken).ConfigureAwait(false);
        string rollbackNote = backupCreated ? " Rollback available from pre-install backup." : string.Empty;

        if (exitCode == 1223) // ERROR_CANCELLED (UAC denied/cancelled)
            return await RecordAndReturnAsync(dev, "Install", pkg.Version, DriverInstallOutcomeState.CancelledByUser, backupCreated, restorePointCreated, false, "Windows UAC elevation was cancelled by user. Click Install Verified Drivers again to retry.", cancellationToken);

        if (exitCode != 0 && exitCode != 3010 && exitCode != 259) // 3010 = reboot required; 259 = ERROR_NO_MORE_ITEMS
        {
            DriverInstallOutcomeState failOutcome;
            string hint;
            if (exitCode == -536870329) // 0xE0000247 = ERROR_DRIVER_STORE_ADD_FAILED (general store failure, NOT exclusively signature!)
            {
                var (classifiedOutcome, classifiedReason) = SetupApiLogInspector.ClassifyDriverStoreFailure(Path.GetFileName(fullInf));
                failOutcome = classifiedOutcome;
                hint = classifiedReason;
            }
            else if (exitCode is -2146762496 or -536870334 or -536870332) // TRUST_E_NOSIGNATURE / 0xE0000242 / 0xE0000244
            {
                failOutcome = DriverInstallOutcomeState.SignatureVerificationFailed;
                hint = $"Signature verification failed (0x{unchecked((uint)exitCode):X8}): Windows rejected the driver package signature.";
            }
            else
            {
                failOutcome = DriverInstallOutcomeState.Failed;
                hint = exitCode switch
                {
                    5 => "Driver Store error (Access Denied): Administrator approval is required.",
                    1603 or 1618 => "Driver Store transaction failure: another Windows installation is currently running.",
                    _ => "Driver Store installation failed. Verify the downloaded archive or inspect C:\\Windows\\INF\\setupapi.dev.log."
                };
            }
            return await RecordAndReturnAsync(dev, "Install", pkg.Version, failOutcome, backupCreated, restorePointCreated, false, $"PnPUtil installation failed (exit {exitCode}): {output}. {hint}{rollbackNote}", cancellationToken);
        }

        // 5. Post-install verification via live device re-enumeration (compare Instance ID, INF, Provider, Version — NEVER trust exit code alone!)
        var postDevices = await _inventory.EnumerateDevicesAsync(includeHiddenDevices: false, cancellationToken).ConfigureAwait(false);
        var postTarget = postDevices.FirstOrDefault(d => d.DeviceInstanceId.Equals(dev.DeviceInstanceId, StringComparison.OrdinalIgnoreCase));
        bool restartPending = exitCode == 3010 || postTarget is { IsRestartRequired: true } or { ProblemCode: 14 };

        if (postTarget is not null && postTarget.ProblemCode != 0 && postTarget.ProblemCode != 14)
            return await RecordAndReturnAsync(dev, "Install", pkg.Version, DriverInstallOutcomeState.Failed, backupCreated, restorePointCreated, restartPending, $"Post-install verification detected device problem code {postTarget.ProblemCode}.{rollbackNote}", cancellationToken);

        bool activeMatch = DriverActivation.Matches(postDevices, dev.DeviceInstanceId, pkg.Provider, pkg.Version, publishedInf);

        DriverInstallOutcomeState outcome;
        string details;
        if (exitCode == 259)
        {
            // Microsoft pnputil exit 259 (ERROR_NO_MORE_ITEMS): do NOT automatically claim Staged!
            // Re-enumeration proves whether the intended version is already active, a better driver is installed, or no device matched.
            if (activeMatch)
            {
                outcome = DriverInstallOutcomeState.AlreadyCurrent;
                details = $"Already current: device is already running version {postTarget!.DriverVersion} ({postTarget.DriverProvider}, {postTarget.InfFileName ?? "N/A"}).";
            }
            else if (postTarget is null)
            {
                outcome = DriverInstallOutcomeState.NoMatchingDevice;
                details = "No matching device was present for this driver package (pnputil exit 259).";
            }
            else if (DriverCompatibilityEvaluator.CompareNumericVersions(postTarget.DriverVersion, pkg.Version) > 0)
            {
                outcome = DriverInstallOutcomeState.BetterDriverAlreadyInstalled;
                details = $"Better driver already installed: Windows kept newer active driver {postTarget.DriverVersion} ({postTarget.DriverProvider}, {postTarget.InfFileName ?? "N/A"}) over {pkg.Version}.";
            }
            else
            {
                outcome = DriverInstallOutcomeState.Skipped;
                details = $"Skipped (pnputil exit 259): Windows kept active driver {postTarget.DriverVersion ?? "Unknown"} ({postTarget.DriverProvider ?? "Unknown"}, {postTarget.InfFileName ?? "N/A"}) because no matching device needed update or the current driver ranked higher.";
            }
        }
        else if (restartPending)
        {
            outcome = DriverInstallOutcomeState.RestartPending;
            details = $"Restart required for driver {pkg.Version}. Activation is pending verification (current active: {postTarget?.DriverVersion ?? "Unknown"}).{rollbackNote}";
        }
        else if (activeMatch)
        {
            outcome = DriverInstallOutcomeState.Active;
            details = $"Installed successfully: verified active driver version {postTarget!.DriverVersion} (Provider: {postTarget.DriverProvider}, INF: {postTarget.InfFileName ?? "N/A"}).{rollbackNote}";
        }
        else
        {
            outcome = DriverInstallOutcomeState.Staged;
            details = $"Staged. Activation could not be verified. Reported version {postTarget?.DriverVersion ?? "Unknown"} ({postTarget?.DriverProvider ?? "Unknown"}, INF: {postTarget?.InfFileName ?? "N/A"}).{rollbackNote}";
        }

        return await RecordAndReturnAsync(dev, "Install", pkg.Version, outcome, backupCreated, restorePointCreated, restartPending, details, cancellationToken, pkg.Provider, publishedInf);
    }

    public async Task<DriverInstallHistoryRecord> RestoreBackupAsync(
        DriverBackupRecord backup,
        bool userExplicitlyConfirmed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backup);
        var stubDev = new InstalledDriverDevice { DeviceInstanceId = backup.DeviceInstanceId, DeviceName = backup.DeviceName, DriverVersion = "Current" };

        if (!userExplicitlyConfirmed)
            return await RecordAndReturnAsync(stubDev, "Restore", backup.Version, DriverInstallOutcomeState.CancelledByUser, false, false, false, "Restore cancelled: explicit user confirmation required.", cancellationToken);

        using var heldInf = OpenBackupInf(backup);
        if (heldInf is null || !await _backupService.VerifyBackupIntegrityAsync(backup, cancellationToken).ConfigureAwait(false))
            return await RecordAndReturnAsync(stubDev, "Restore", backup.Version, DriverInstallOutcomeState.BlockedBySecurity, false, false, false, "Backup requires one accessible INF and verified contents.", cancellationToken);

        var live = await _inventory.EnumerateDevicesAsync(false, cancellationToken).ConfigureAwait(false);
        var selected = live.Where(d => d.IsPresent && string.Equals(d.DeviceInstanceId, backup.DeviceInstanceId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (selected.Length != 1 || (_useWindows && !IsProcessElevated()))
            return await RecordAndReturnAsync(stubDev, "Restore", backup.Version, DriverInstallOutcomeState.BlockedBySecurity, false, false, false,
                "Restore requires administrator access, a single backup INF and the original device.", cancellationToken);

        string? publishedInf = null;
        var (exitCode, output) = await StageAndApplyAsync(selected[0], heldInf, name => publishedInf = name, cancellationToken).ConfigureAwait(false);
        if (exitCode == 1223)
            return await RecordAndReturnAsync(stubDev, "Restore", backup.Version, DriverInstallOutcomeState.CancelledByUser, false, false, false, "Windows UAC elevation cancelled by user.", cancellationToken);

        if (exitCode != 0 && exitCode != 3010 && exitCode != 259)
            return await RecordAndReturnAsync(stubDev, "Restore", backup.Version, DriverInstallOutcomeState.Failed, false, false, false, $"Restore failed (exit {exitCode}): {output}", cancellationToken);

        // Post-rollback live re-enumeration: NEVER assume pnputil /add-driver activated the older version!
        var postDevices = await _inventory.EnumerateDevicesAsync(includeHiddenDevices: false, cancellationToken).ConfigureAwait(false);
        var postTarget = postDevices.FirstOrDefault(d => d.DeviceInstanceId.Equals(backup.DeviceInstanceId, StringComparison.OrdinalIgnoreCase));
        bool restartPending = exitCode == 3010 || postTarget is { IsRestartRequired: true } or { ProblemCode: 14 };
        bool versionActivated = exitCode == 0 &&
            DriverActivation.Matches(postDevices, backup.DeviceInstanceId, backup.Provider, backup.Version, publishedInf);

        var outcome = restartPending
            ? DriverInstallOutcomeState.RestartPending
            : (versionActivated ? DriverInstallOutcomeState.Active : DriverInstallOutcomeState.Staged);

        string details = outcome switch
        {
            DriverInstallOutcomeState.Active => $"Rollback verified active: device now running {postTarget!.DriverVersion} from backup {backup.BackupId}.",
            DriverInstallOutcomeState.RestartPending => $"Backup {backup.BackupId} ({backup.Version}) requires restart and verification.",
            _ => $"Backup {backup.BackupId} ({backup.Version}) was staged in Driver Store, but Windows kept active version {postTarget?.DriverVersion ?? "Unknown"} (use Device Manager > Roll Back Driver if Windows ranks a newer driver higher)."
        };
        return await RecordAndReturnAsync(stubDev, "Restore", backup.Version, outcome, false, false, restartPending, details, cancellationToken, backup.Provider, publishedInf);
    }

    private async Task<DriverInstallHistoryRecord> RecordAndReturnAsync(
        InstalledDriverDevice dev, string action, string? targetVersion, DriverInstallOutcomeState outcome,
        bool backupCreated, bool restorePointCreated, bool restartRequired, string details, CancellationToken ct,
        string? provider = null, string? publishedInf = null)
    {
        var rec = new DriverInstallHistoryRecord
        {
            TimestampUtc = DateTime.UtcNow,
            DeviceInstanceId = dev.DeviceInstanceId,
            DeviceName = dev.DeviceName,
            Action = action,
            PreviousVersion = dev.DriverVersion,
            TargetVersion = targetVersion,
            TargetProvider = provider,
            PublishedInf = publishedInf,
            Outcome = outcome,
            BackupCreated = backupCreated,
            RestorePointCreated = restorePointCreated,
            RestartRequired = restartRequired,
            Details = details
        };
        if (_useWindows) DriverInstallLogger.LogEvent(action, dev.DeviceName, dev.DeviceInstanceId, dev.DriverVersion, targetVersion, outcome.ToString(), details);
        try { await _historyService.RecordInstallHistoryAsync(rec, ct).ConfigureAwait(false); } catch { }
        return rec;
    }

    /// <summary>
    /// Executes the complete driver installation preflight workflow in strict read-only DRY-RUN mode.
    /// Verifies live hardware presence, HWID/architecture compatibility, INF resolution, cryptographic
    /// catalog verification of every required file, elevation readiness, OEM backup readiness,
    /// exact pnputil.exe arguments, and rollback capability — NEVER invoking pnputil or modifying any physical driver.
    /// </summary>
    public async Task<DriverDryRunReport> DryRunInstallDriverAsync(
        DriverInstallRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var dev = request.Evaluation.Device;
        var pkg = request.Evaluation.AvailablePackage;

        if (pkg is null)
            return LogAndReturnDryRun(new DriverDryRunReport(
                dev.DeviceName, dev.DeviceInstanceId, dev.DriverVersion ?? "None", "N/A",
                false, false, false, null, false, "None", "No compatible package selected.",
                IsProcessElevated(), !IsProcessElevated(), false, "No package selected.",
                string.Empty, "Unavailable", request.Evaluation.IsHighRisk, request.Evaluation.HighRiskReason,
                false, "No compatible driver package selected.", DriverInstallLogger.LogFilePath));

        // 1. Live hardware inventory re-enumeration & compatibility check
        var liveDevices = await _inventory.EnumerateDevicesAsync(includeHiddenDevices: false, cancellationToken).ConfigureAwait(false);
        var liveTarget = liveDevices.FirstOrDefault(d => d.DeviceInstanceId.Equals(dev.DeviceInstanceId, StringComparison.OrdinalIgnoreCase));
        bool devicePresent = liveTarget is { IsPresent: true } && !string.IsNullOrWhiteSpace(dev.DeviceInstanceId) &&
            liveDevices.Count(d => string.Equals(d.DeviceInstanceId, dev.DeviceInstanceId, StringComparison.OrdinalIgnoreCase)) == 1;

        bool hwidMatched = false;
        bool archCompatible = false;
        if (liveTarget is not null)
        {
            var (tier, _, _) = DriverCompatibilityEvaluator.EvaluateMatch(
                liveTarget, pkg, Environment.OSVersion.Version.Major, Environment.OSVersion.Version.Build,
                Environment.Is64BitOperatingSystem ? "x64" : "x86");
            hwidMatched = tier != DriverMatchTier.None;
            archCompatible = string.IsNullOrWhiteSpace(pkg.Architecture) ||
                pkg.Architecture.Equals(Environment.Is64BitOperatingSystem ? "x64" : "x86", StringComparison.OrdinalIgnoreCase) ||
                pkg.Architecture.Equals("any", StringComparison.OrdinalIgnoreCase);
        }

        // 2. INF resolution & full cryptographic catalog verification
        string resolvedRelInf = pkg.InfRelativePath;
        string candidateFull = Path.GetFullPath(Path.Combine(request.StagedPackagePath, pkg.InfRelativePath));
        if (!File.Exists(candidateFull))
        {
            string flatInf = Path.GetFileName(pkg.InfRelativePath);
            string flatFull = Path.GetFullPath(Path.Combine(request.StagedPackagePath, flatInf));
            if (File.Exists(flatFull))
                resolvedRelInf = flatInf;
        }
        string fullInf = Path.GetFullPath(Path.Combine(request.StagedPackagePath, resolvedRelInf));
        var sig = _sigVerifier.VerifyStagedPackage(request.StagedPackagePath, resolvedRelInf);

        // 3. Elevation readiness
        bool elevated = IsProcessElevated();
        bool requiresUac = !elevated;

        // 4. Backup readiness (OEM third-party INF vs Windows Inbox driver)
        bool canBackup = liveTarget is not null && liveTarget.HasDriverInstalled && !liveTarget.IsInboxMicrosoftDriver
            && !string.IsNullOrWhiteSpace(liveTarget.InfFileName)
            && liveTarget.InfFileName.StartsWith("oem", StringComparison.OrdinalIgnoreCase);
        string backupReason = liveTarget is null
            ? "Target device not present."
            : (canBackup
                ? $"Ready: third-party OEM driver ({liveTarget.InfFileName}, v{liveTarget.DriverVersion}) can be exported via pnputil /export-driver."
                : $"Windows Inbox/Non-OEM driver ({liveTarget.InfFileName ?? "None"}, v{liveTarget.DriverVersion ?? "N/A"}): built-in Windows inbox driver cannot be exported by pnputil, but remains in Windows Driver Store for rollback.");

        // 5. Exact pnputil command-line arguments (dry-run only — NOT executed)
        string pnputilExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe");
        string pnputilCmd = $"\"{pnputilExe}\" /add-driver \"{fullInf}\"";

        // 6. Rollback capability assessment
        string rollbackCap = canBackup
            ? $"OEM export is eligible ({liveTarget!.InfFileName}). Recovery requires a successful, verified export."
            : "OEM export is unavailable. Windows rollback availability is unknown.";
        if (request.CreateRestorePoint)
            rollbackCap += " A new restore point must be confirmed during installation. This preview creates none.";

        // 7. Determine overall dry-run verdict
        string? blocker = null;
        if (!devicePresent) blocker = "A single present device could not be identified.";
        else if (request.CreateBackup && !canBackup) blocker = "The requested OEM backup is unavailable.";
        else if (!elevated) blocker = "Run CoreVey X as administrator for device-specific installation.";
        else if (!hwidMatched) blocker = "Package Hardware IDs do not match the live device.";
        else if (!archCompatible) blocker = $"Package architecture '{pkg.Architecture}' is incompatible with OS architecture.";
        else if (!File.Exists(fullInf)) blocker = $"Resolved INF file does not exist: {fullInf}";
        else if (!sig.IsValid || !sig.HasCatalogFile || !sig.IsWindowsTrusted) blocker = $"Cryptographic catalog signature verification failed: {sig.Summary}";
        else if (_safetySupervisor?.IsAnyIntensiveToolRunning == true) blocker = "Intensive benchmark or stress test is currently active.";

        var report = new DriverDryRunReport(
            dev.DeviceName,
            dev.DeviceInstanceId,
            liveTarget?.DriverVersion ?? dev.DriverVersion ?? "None",
            pkg.Version,
            devicePresent,
            hwidMatched,
            archCompatible,
            fullInf,
            sig.IsValid && sig.HasCatalogFile && sig.IsWindowsTrusted,
            sig.SignerName,
            sig.Summary,
            elevated,
            requiresUac,
            canBackup,
            backupReason,
            pnputilCmd,
            rollbackCap,
            request.Evaluation.IsHighRisk,
            request.Evaluation.HighRiskReason,
            blocker is null,
            blocker,
            DriverInstallLogger.LogFilePath);

        return LogAndReturnDryRun(report);
    }

    private static DriverDryRunReport LogAndReturnDryRun(DriverDryRunReport r)
    {
        DriverInstallLogger.LogEvent(
            "DryRun",
            r.DeviceName,
            r.DeviceInstanceId,
            r.InstalledVersion,
            r.TargetVersion,
            r.AllChecksPassed ? "DRY_RUN_READY" : "DRY_RUN_BLOCKED",
            $"Present={r.DevicePresent} HWID={r.HardwareIdMatched} Arch={r.ArchitectureCompatible} Sig={r.SignaturePassed} ({r.CatalogSigner}) | {r.SignatureSummary} | Backup={r.BackupReadinessReason} | Cmd={r.PnpUtilCommandLine} | Blocker={r.BlockingReason ?? "None"}");
        return r;
    }

    private static FileStream? OpenBackupInf(DriverBackupRecord backup)
    {
        if (!backup.IsRestorable || !Directory.Exists(backup.BackupDirectory)) return null;
        try
        {
            var candidates = Directory.EnumerateFiles(backup.BackupDirectory, "*.inf", SearchOption.AllDirectories).Take(2).ToArray();
            return candidates.Length == 1 ? OpenSingleInf(candidates[0], backup.BackupDirectory) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // Keep the exact INF read-only from signature/integrity verification through Windows selection.
    private static FileStream? OpenSingleInf(string path, string root)
    {
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !path.EndsWith(".inf", StringComparison.OrdinalIgnoreCase) || path.IndexOfAny(['*', '?', '"']) >= 0)
            return null;
        try
        {
            for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
                if (current.Equals(directory, StringComparison.OrdinalIgnoreCase)) break;
            }
            return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private async Task<(int ExitCode, string Output)> StageAndApplyAsync(
        InstalledDriverDevice approved, FileStream heldInf, Action<string> publish, CancellationToken ct)
    {
        async Task<bool> TargetStillMatchesAsync()
        {
            var devices = await _inventory.EnumerateDevicesAsync(false, ct).ConfigureAwait(false);
            var matches = devices.Where(d =>
                string.Equals(d.DeviceInstanceId, approved.DeviceInstanceId, StringComparison.OrdinalIgnoreCase)).ToArray();
            return matches.Length == 1 && matches[0].IsPresent &&
                   matches[0].DriverVersion == approved.DriverVersion && matches[0].InfFileName == approved.InfFileName &&
                   matches[0].DriverProvider == approved.DriverProvider && matches[0].HasDriverInstalled == approved.HasDriverInstalled &&
                   matches[0].IsInboxMicrosoftDriver == approved.IsInboxMicrosoftDriver;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            if (_safetySupervisor?.IsAnyIntensiveToolRunning == true || string.IsNullOrWhiteSpace(approved.DeviceInstanceId))
                return (-1, "Stop diagnostics and review the selected device.");
            string inf = heldInf.Name;
            if (!await TargetStillMatchesAsync().ConfigureAwait(false))
                return (-1, "Device or driver changed after approval. Rescan and confirm again.");

            // PnPUtil adds the verified package to the store only. Never apply it to all matching devices.
            var staged = await _elevatedPnpUtilRunner($"/add-driver \"{inf}\"", ct).ConfigureAwait(false);
            if (staged.ExitCode != 0) return staged;
            ct.ThrowIfCancellationRequested();
            if (!await TargetStillMatchesAsync().ConfigureAwait(false) || _safetySupervisor?.IsAnyIntensiveToolRunning == true)
                return (-1, "The device or diagnostics state changed after staging. Device installation stopped.");
            return await _applyDevice(approved.DeviceInstanceId, inf, publish, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (-1, $"Device-specific driver operation stopped. {ex.Message}");
        }
    }

    private static bool IsProcessElevated()
    {
        try
        {
            using var id = global::System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new global::System.Security.Principal.WindowsPrincipal(id);
            return principal.IsInRole(global::System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static async Task<(int ExitCode, string Output)> RunElevatedPnpUtilAsync(string arguments, CancellationToken ct)
    {
        string pnputil = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe");
        var psi = new ProcessStartInfo
        {
            FileName = pnputil,
            Arguments = arguments,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };
        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return (-1, "Could not launch elevated pnputil.exe.");
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return (proc.ExitCode, $"PnPUtil exited with code {proc.ExitCode}.");
        }
        catch (global::System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (1223, "UAC cancelled by user.");
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}

/// <summary>
/// Read-only tail inspector for C:\Windows\INF\setupapi.dev.log used to classify
/// Windows ERROR_DRIVER_STORE_ADD_FAILED (0xE0000247) into specific root causes
/// (signature rejection vs missing INF-referenced file vs corrupt INF vs general Driver Store error)
/// instead of blindly misreporting every 0xE0000247 failure as a signature error.
/// </summary>
public static class SetupApiLogInspector
{
    public const string DefaultSetupApiLogPath = @"C:\Windows\INF\setupapi.dev.log";
    private const int MaxTailBytes = 256 * 1024;

    public static (DriverInstallOutcomeState Outcome, string Reason) ClassifyDriverStoreFailure(
        string infFileName,
        string? setupApiLogPath = null)
    {
        string path = string.IsNullOrWhiteSpace(setupApiLogPath) ? DefaultSetupApiLogPath : setupApiLogPath;
        string? relevantText = ReadTailForInf(path, infFileName);
        return ClassifyLogText(relevantText, infFileName);
    }

    public static (DriverInstallOutcomeState Outcome, string Reason) ClassifyLogText(
        string? logText,
        string infFileName)
    {
        if (string.IsNullOrWhiteSpace(logText))
        {
            return (DriverInstallOutcomeState.Failed,
                "Driver Store addition failed (0xE0000247 / ERROR_DRIVER_STORE_ADD_FAILED). Inspect C:\\Windows\\INF\\setupapi.dev.log for Windows PnP details.");
        }

        // Check signature-specific SetupAPI/Trust error codes first
        if (logText.Contains("0xe0000242", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("0xe0000244", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("0x800b0100", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("0x800b0109", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("0x80096004", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("TRUST_E_", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("signature is invalid", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("hash for the file is not present", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("third-party INF does not contain digital signature", StringComparison.OrdinalIgnoreCase))
        {
            return (DriverInstallOutcomeState.SignatureVerificationFailed,
                $"Signature verification failed (0xE0000247 confirmed by SetupAPI log for {infFileName}): Windows rejected the driver catalog or digital signature.");
        }

        // Check missing file / dependency errors
        if (logText.Contains("0x00000002", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("ERROR_FILE_NOT_FOUND", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("cannot find the file specified", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("Failed to copy file", StringComparison.OrdinalIgnoreCase))
        {
            return (DriverInstallOutcomeState.Failed,
                $"Driver Store addition failed (0xE0000247 for {infFileName}): one or more files referenced by the INF were missing from the staged package.");
        }

        // Check INF syntax / format errors
        if (logText.Contains("0xe0000100", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("0xe0000101", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("ERROR_WRONG_INF_STYLE", StringComparison.OrdinalIgnoreCase) ||
            logText.Contains("INF syntax", StringComparison.OrdinalIgnoreCase))
        {
            return (DriverInstallOutcomeState.Failed,
                $"Driver Store addition failed (0xE0000247 for {infFileName}): invalid or unsupported INF syntax.");
        }

        return (DriverInstallOutcomeState.Failed,
            $"Driver Store addition failed (0xE0000247 / ERROR_DRIVER_STORE_ADD_FAILED for {infFileName}). Inspect C:\\Windows\\INF\\setupapi.dev.log for Windows PnP details.");
    }

    private static string? ReadTailForInf(string logPath, string infFileName)
    {
        try
        {
            if (!File.Exists(logPath)) return null;
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long start = Math.Max(0, fs.Length - MaxTailBytes);
            fs.Position = start;
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string tail = sr.ReadToEnd();
            if (string.IsNullOrWhiteSpace(infFileName))
                return tail;

            int idx = tail.LastIndexOf(infFileName, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return null; // Don't misattribute an unrelated earlier INF's error!

            int sectionStart = Math.Max(0, idx - 2048);
            int sectionEnd = Math.Min(tail.Length, idx + 8192);
            return tail[sectionStart..sectionEnd];
        }
        catch
        {
            return null;
        }
    }
}

public sealed record DriverDryRunReport(
    string DeviceName,
    string DeviceInstanceId,
    string InstalledVersion,
    string TargetVersion,
    bool DevicePresent,
    bool HardwareIdMatched,
    bool ArchitectureCompatible,
    string? ResolvedInfPath,
    bool SignaturePassed,
    string CatalogSigner,
    string SignatureSummary,
    bool IsProcessElevated,
    bool RequiresUacElevation,
    bool CanBackupCurrentDriver,
    string BackupReadinessReason,
    string PnpUtilCommandLine,
    string RollbackCapabilitySummary,
    bool IsHighRisk,
    string? HighRiskReason,
    bool AllChecksPassed,
    string? BlockingReason,
    string LogFilePath);

/// <summary>
/// Thread-safe structured diagnostic logger for Driver Manager dry-run and real installation operations.
/// Writes actionable, timestamped entries to the active CoreVey X Logs directory (or .\data\Logs in Portable Mode)
/// with automatic size rotation (5 MiB cap).
/// </summary>
public static class DriverInstallLogger
{
    private static readonly object SyncLock = new();
    private const long MaxLogSizeBytes = 5L * 1024 * 1024;

    public static string LogFilePath => Path.Combine(
        LegacyDataMigrationService.ResolveLogsDirectory(), "driver-install.log");

    public static void LogEvent(
        string action,
        string deviceName,
        string deviceInstanceId,
        string? installedVersion,
        string? targetVersion,
        string outcome,
        string details)
    {
        try
        {
            string path = LogFilePath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            lock (SyncLock)
            {
                if (File.Exists(path) && new FileInfo(path).Length > MaxLogSizeBytes)
                {
                    string rotated = path + ".prev";
                    File.Move(path, rotated, overwrite: true);
                }
                string line = $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}Z] [{action}] Outcome={outcome} | Device=\"{deviceName}\" ({deviceInstanceId}) | Installed={installedVersion ?? "None"} -> Target={targetVersion ?? "N/A"} | {details}{Environment.NewLine}";
                File.AppendAllText(path, line, Encoding.UTF8);
            }
        }
        catch { }
    }
}
