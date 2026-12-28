using CoreVeyX.Core.Models;

namespace CoreVeyX.Core.Drivers;

/// <summary>
/// Matches enumerated Windows devices against a loaded SDI-compatible driver index,
/// evaluates local match priority, OEM specificity, high-risk protections, confirmed downgrade history,
/// and computes the compact Dashboard DriverHealthSummary.
/// </summary>
public sealed class DriverMatchingService
{
    public (IReadOnlyList<DriverEvaluationResult> Results, DriverHealthSummary Summary) EvaluateInventory(
        IReadOnlyList<InstalledDriverDevice> devices,
        IReadOnlyList<DriverIndexEntry> indexEntries,
        IReadOnlyDictionary<string, IReadOnlyList<DriverVersionHistoryRecord>>? versionHistoryByDevice = null,
        IReadOnlySet<string>? ignoredKeys = null,
        bool isIndexAvailable = false,
        bool isScanIncomplete = false,
        int osMajorVersion = 10,
        int osBuildNumber = 22631,
        string osArchitecture = "x64",
        DateTime? scanCompletedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(indexEntries);

        var results = new List<DriverEvaluationResult>(devices.Count);
        var now = scanCompletedUtc ?? DateTime.UtcNow;

        // Build O(1) HWID/CompatibleID lookup index so matching scales cleanly to millions of SDI records
        Dictionary<string, List<DriverIndexEntry>>? entriesById = null;
        if (isIndexAvailable && indexEntries.Count > 0)
        {
            entriesById = new Dictionary<string, List<DriverIndexEntry>>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in indexEntries)
            {
                foreach (var h in entry.HardwareIds)
                {
                    if (string.IsNullOrWhiteSpace(h)) continue;
                    if (!entriesById.TryGetValue(h, out var list)) { list = []; entriesById[h] = list; }
                    list.Add(entry);
                }
                foreach (var c in entry.CompatibleIds)
                {
                    if (string.IsNullOrWhiteSpace(c)) continue;
                    if (!entriesById.TryGetValue(c, out var list)) { list = []; entriesById[c] = list; }
                    list.Add(entry);
                }
            }
        }

        foreach (var device in devices)
        {
            var (isHighRisk, highRiskReason) = DriverCompatibilityEvaluator.EvaluateHighRisk(device);

            // Local index hints are advisory. Actual activation still requires Windows evidence.
            DriverIndexEntry? bestCandidate = null;
            DriverMatchTier bestTier = DriverMatchTier.None;
            int bestLocalScore = int.MaxValue;
            bool bestOemBlocked = false;
            var equalScoreProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string bestMatchReason = isIndexAvailable ? "No matching package found in loaded SDI index." : "Online/local SDI index unavailable — update status unknown.";

            if (entriesById is not null)
            {
                var candidateSet = new HashSet<DriverIndexEntry>(ReferenceEqualityComparer.Instance);
                foreach (var hwid in device.HardwareIds)
                    if (entriesById.TryGetValue(hwid, out var list))
                        foreach (var e in list) candidateSet.Add(e);
                foreach (var compat in device.CompatibleIds)
                    if (entriesById.TryGetValue(compat, out var list))
                        foreach (var e in list) candidateSet.Add(e);

                foreach (var entry in candidateSet)
                {
                    var (tier, localScore, reason) = DriverCompatibilityEvaluator.EvaluateMatch(
                        device, entry, osMajorVersion, osBuildNumber, osArchitecture);
                    if (tier == DriverMatchTier.None) continue;

                    // A newer package from an unrelated OEM must not hide an equally specific
                    // package from the installed provider. Index claims never establish trust.
                    if (localScore < bestLocalScore) equalScoreProviders.Clear();
                    if (localScore <= bestLocalScore && tier >= DriverMatchTier.HardwareIdSubsystem)
                        equalScoreProviders.Add(DriverCompatibilityEvaluator.HasNamedProvider(entry.Provider)
                            ? entry.Provider.Trim() : string.Empty);
                    bool oemBlocked = DriverCompatibilityEvaluator.IsBlockedByOemSpecificityGuard(device, entry, tier);
                    bool better = bestCandidate is null || localScore < bestLocalScore;
                    if (bestCandidate is not null && localScore == bestLocalScore)
                    {
                        int version = DriverCompatibilityEvaluator.CompareNumericVersions(entry.Version, bestCandidate.Version);
                        better = oemBlocked != bestOemBlocked
                            ? !oemBlocked
                            : version > 0 || (version == 0 &&
                                (entry.ReleaseDateUtc ?? DateTime.MinValue) > (bestCandidate.ReleaseDateUtc ?? DateTime.MinValue));
                    }

                    if (better)
                    {
                        bestCandidate = entry;
                        bestTier = tier;
                        bestLocalScore = localScore;
                        bestOemBlocked = oemBlocked;
                        bestMatchReason = reason;
                    }
                }
            }

            // Check confirmed downgrade from local SQLite version history
            IReadOnlyList<DriverVersionHistoryRecord> devHist = versionHistoryByDevice is not null && versionHistoryByDevice.TryGetValue(device.DeviceInstanceId, out var h)
                ? h : [];
            string? confirmedPrevNewer = DriverCompatibilityEvaluator.DetectConfirmedDowngrade(device, devHist);

            // Determine authoritative status
            DriverStatus status;
            string recReason;
            string? localizedReason = null;
            string Explain(string key, params object?[] args)
            {
                var resource = "Drivers.Reason." + key;
                localizedReason = string.Format(Localization.LocalizationCatalog.Get(resource, "bn"), args);
                return string.Format(Localization.LocalizationCatalog.Get(resource, "en"), args);
            }
            bool isIgnored = bestCandidate is not null && ignoredKeys is not null
                && ignoredKeys.Contains($"{device.DeviceInstanceId}::{bestCandidate.Version}");

            bool ambiguousOem = equalScoreProviders.Count > 1 &&
                (!device.HasDriverInstalled || device.IsInboxMicrosoftDriver ||
                 !DriverCompatibilityEvaluator.HasNamedProvider(device.DriverProvider) ||
                 string.Equals(device.DriverProvider?.Trim(), "Microsoft", StringComparison.OrdinalIgnoreCase) ||
                 !equalScoreProviders.Contains(device.DriverProvider!.Trim()));
            if (ambiguousOem)
            {
                isHighRisk = true;
                highRiskReason = Explain("AmbiguousOem");
            }
            else if (bestCandidate is not null && bestOemBlocked)
            {
                isHighRisk = true;
                highRiskReason = "Vendor or subsystem provenance differs from the installed OEM driver.";
            }
            if (!device.IsPresent)
            {
                status = DriverStatus.Unknown;
                recReason = Explain("Disconnected");
            }
            else if (device.IsDisabled)
            {
                status = DriverStatus.DisabledDevice;
                recReason = Explain("Disabled");
            }
            else if (device.ProblemCode == 28 || (!device.HasDriverInstalled && device.ProblemCode == 1))
            {
                status = DriverStatus.MissingDriver;
                recReason = bestCandidate is not null
                    ? Explain("MissingMatch", device.ProblemCode, bestCandidate.Version, bestCandidate.Provider, bestTier)
                    : Explain("Missing", device.ProblemCode);
            }
            else if (!device.HasDriverInstalled && device.IsStatusOk && device.ProblemCode == 0)
            {
                // Healthy bus/service enumerator (e.g. Bluetooth SPP profile) managed by parent stack — NOT a missing driver!
                status = DriverStatus.Unknown;
                recReason = Explain("Parent");
            }
            else if (device.ProblemCode != 0)
            {
                status = DriverStatus.DriverProblem;
                recReason = Explain("Problem", device.ProblemCode, device.ProblemDescription ?? "Device error");
            }
            else if (device.IsRestartRequired)
            {
                status = DriverStatus.RestartRequired;
                recReason = Explain("Restart");
            }
            else if (!device.IsStatusOk)
            {
                status = DriverStatus.Unknown;
                recReason = Explain("Unconfirmed");
            }
            else if (ambiguousOem)
            {
                status = DriverStatus.ReviewRequired;
                recReason = Explain("AmbiguousOem");
            }
            else if (confirmedPrevNewer is not null)
            {
                status = DriverStatus.Downgraded;
                recReason = Explain("Downgrade", confirmedPrevNewer, device.DriverVersion);
            }
            else if (!isIndexAvailable)
            {
                status = DriverStatus.Unknown;
                recReason = Explain("NoIndex");
            }
            else if (bestCandidate is null)
            {
                status = DriverStatus.NoEligibleMatch;
                recReason = Explain("NoMatch");
            }
            else if (isScanIncomplete || string.IsNullOrWhiteSpace(device.DriverVersion) || !device.DriverVersion.Any(char.IsDigit) ||
                string.IsNullOrWhiteSpace(bestCandidate.Version) || !bestCandidate.Version.Any(char.IsDigit))
            {
                status = DriverStatus.Unknown;
                recReason = Explain("Incomplete");
            }
            else
            {
                int cmp = DriverCompatibilityEvaluator.CompareNumericVersions(bestCandidate.Version, device.DriverVersion);
                if (bestOemBlocked && cmp > 0)
                {
                    status = DriverStatus.ReviewRequired;
                    recReason = Explain("Generic", bestCandidate.Version, device.DriverVersion);
                }
                else if (cmp > 0)
                {
                    bool candidateIsOlderByDate = bestCandidate.ReleaseDateUtc.HasValue
                        && device.DriverDateUtc.HasValue
                        && bestCandidate.ReleaseDateUtc.Value.Date < device.DriverDateUtc.Value.Date;

                    if (isIgnored)
                    {
                        status = DriverStatus.OptionalUpdate;
                        recReason = Explain("Ignored", bestCandidate.Version);
                    }
                    else if (candidateIsOlderByDate)
                    {
                        status = DriverStatus.ReviewRequired;
                        recReason = Explain("OlderDate", bestCandidate.Version, bestCandidate.ReleaseDateUtc, device.DriverVersion, device.DriverDateUtc);
                    }
                    else if (isHighRisk)
                    {
                        status = DriverStatus.ReviewRequired;
                        recReason = Explain("HighRisk", bestCandidate.Version, highRiskReason);
                    }
                    else if (bestTier >= DriverMatchTier.HardwareIdSubsystem)
                    {
                        status = DriverStatus.RecommendedUpdate;
                        recReason = Explain("Exact", bestCandidate.Version, bestMatchReason);
                    }
                    else
                    {
                        status = DriverStatus.UpdateAvailable;
                        recReason = Explain("Compatible", bestCandidate.Version, bestMatchReason);
                    }
                }
                else if (cmp < 0)
                {
                    status = DriverStatus.CurrentDriverNewer;
                    recReason = Explain("Newer", device.DriverVersion, bestCandidate.Version);
                }
                else
                {
                    status = DriverStatus.UpToDate;
                    recReason = Explain("Current", device.DriverVersion);
                }
            }

            string compatDetails = bestCandidate is not null
                ? $"Arch: {bestCandidate.Architecture} · Min Win: {bestCandidate.MinWindowsMajor} ({bestCandidate.MinWindowsBuild}) · Local match score 0x{bestLocalScore:X4} · Package Verification: Pending download · Pack: {bestCandidate.DriverPackName}"
                : bestMatchReason;

            results.Add(new DriverEvaluationResult
            {
                Device = device,
                AvailablePackage = bestCandidate,
                Status = status,
                MatchTier = bestTier,
                LocalMatchScore = bestCandidate is null ? null : bestLocalScore,
                IsHighRisk = isHighRisk,
                HighRiskReason = highRiskReason,
                IsIgnoredVersion = isIgnored,
                RequiresRestart = device.IsRestartRequired || (bestCandidate?.RestartLikelyRequired == true),
                RecommendationReason = recReason,
                BengaliRecommendation = localizedReason,
                CompatibilityDetails = compatDetails,
                ConfirmedPreviousNewerVersion = confirmedPrevNewer,
                IsSelectedForInstall = false // Never preselect drivers automatically
            });
        }

        // Compute separated Dashboard summary (never lumping ReviewRequired into eligible UpdatesAvailableCount)
        var present = results.Where(r => r.Device.IsPresent).ToList();
        int currentNewer = present.Count(r => r.Status == DriverStatus.CurrentDriverNewer);
        int upToDate = present.Count(r => r.Status is DriverStatus.UpToDate or DriverStatus.CurrentDriverNewer);
        int recommended = present.Count(r => r.Status == DriverStatus.RecommendedUpdate);
        int optional = present.Count(r => r.Status is DriverStatus.UpdateAvailable or DriverStatus.OptionalUpdate);
        int manualReview = present.Count(r => r.Status == DriverStatus.ReviewRequired);
        int eligibleUpdates = recommended + optional;
        int missing = present.Count(r => r.Status == DriverStatus.MissingDriver);
        int downgraded = present.Count(r => r.Status == DriverStatus.Downgraded);
        int problems = present.Count(r => r.Status is DriverStatus.DriverProblem or DriverStatus.Incompatible or DriverStatus.RestartRequired);
        int disabled = present.Count(r => r.Status == DriverStatus.DisabledDevice);
        int unknown = present.Count(r => r.Status is DriverStatus.Unknown or DriverStatus.NoEligibleMatch);
        int covered = present.Count(r => r.AvailablePackage is not null);

        string headline;
        if (isScanIncomplete)
            headline = "Scan incomplete — update status unknown";
        else if (!isIndexAvailable)
            headline = $"{present.Count} devices inventoried · Index unavailable (update status unknown)";
        else if (missing > 0 || problems > 0)
            headline = $"{recommended} recommended · {optional} available · {missing} missing · {problems} problem(s)";
        else if (eligibleUpdates > 0 || manualReview > 0 || downgraded > 0)
            headline = $"{recommended} recommended · {optional} available · {manualReview} manual review";
        else
            headline = $"{upToDate} current · {unknown} unknown";
        if (isIndexAvailable) headline += $" · {covered}/{present.Count} matched";

        var summary = new DriverHealthSummary
        {
            HasCompletedScan = !isScanIncomplete,
            IsIndexAvailable = isIndexAvailable,
            IsScanIncompleteOrFailed = isScanIncomplete,
            LastSuccessfulScanUtc = isScanIncomplete ? null : now,
            TotalPresentDevices = present.Count,
            CoveredDevicesCount = covered,
            NoEligibleMatchCount = present.Count(r => r.Status == DriverStatus.NoEligibleMatch),
            UpToDateCount = upToDate,
            RecommendedUpdatesCount = recommended,
            OptionalUpdatesCount = optional,
            ManualReviewCount = manualReview,
            CurrentDriverNewerCount = currentNewer,
            UpdatesAvailableCount = eligibleUpdates,
            MissingDriversCount = missing,
            DowngradedCount = downgraded,
            DriverProblemsCount = problems,
            DisabledDevicesCount = disabled,
            UnknownUpdateStatusCount = unknown,
            StatusHeadline = headline
        };

        return (results, summary);
    }
}
