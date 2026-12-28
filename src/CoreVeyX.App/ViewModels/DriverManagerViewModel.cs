using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CoreVeyX.App.Services;
using CoreVeyX.Core.Drivers;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Services;
using CoreVeyX.Infrastructure.Persistence;

namespace CoreVeyX.App.ViewModels;

public sealed partial class DriverManagerViewModel : ModuleViewModelBase
{
    private readonly IDriverInventoryService _inventoryService;
    private readonly IDriverIndexProvider _indexProvider;
    private readonly DriverMatchingService _matchingService;
    private readonly IDriverDownloadService _downloadService;
    private readonly IDriverBackupService _backupService;
    private readonly IDriverInstallationService _installationService;
    private readonly IDriverRollbackService _rollbackService;
    private readonly IDriverHistoryService _historyService;
    private readonly LocalizationService _localization;
    private readonly IDriverSignatureVerifier _signatureVerifier;

    private List<DriverEvaluationResult> _allResults = [];
    private CancellationTokenSource? _activeOpCts;
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    public override string ModuleKey => "driver-manager";
    internal string Text(string key, params object?[] args) => string.Format(_localization.Get("Drivers." + key), args);
    public string ManualReviewSummary => Text("ManualReviewSummary", HealthSummary.ManualReviewCount);
    public string IndexStatusDisplay => _localization.CurrentLanguageCode == "en" ? IndexMetadata.StatusMessage :
        IndexMetadata.IsAvailable ? Text("DbAvailable", IndexMetadata.IndexVersion) : Text("DbMissing");
    private string ScanSummary => _localization.CurrentLanguageCode == "en" ? HealthSummary.StatusHeadline :
        HealthSummary.IsScanIncompleteOrFailed ? Text("ScanFailed", HealthSummary.StatusHeadline) :
        !HealthSummary.HasCompletedScan ? Text("Start") :
        !HealthSummary.IsIndexAvailable ? Text("NoIndex", HealthSummary.TotalPresentDevices) :
        Text("ScanSummary", HealthSummary.TotalPresentDevices, HealthSummary.CoveredDevicesCount,
            HealthSummary.RecommendedUpdatesCount, HealthSummary.ManualReviewCount, HealthSummary.MissingDriversCount);

    private string Eta(TimeSpan? duration) => duration is null || duration.Value < TimeSpan.Zero
        ? Text("Calculating") : Text("Remaining", DriverDisplayFormatting.FormatEta(duration).Replace(" remaining", ""));

    partial void OnIndexMetadataChanged(DriverIndexMetadata value) => OnPropertyChanged(nameof(IndexStatusDisplay));
    partial void OnHealthSummaryChanged(DriverHealthSummary value) => OnPropertyChanged(nameof(ManualReviewSummary));

    public override string Title => _localization.Get("Page.driver-manager.Title");
    public override string Subtitle => _localization.Get("Page.driver-manager.Subtitle");

    public event Action<DriverHealthSummary>? DriverHealthUpdated;
    public event Action<string?>? ActiveDownloadStatusChanged;

    public ObservableCollection<DriverEvaluationResult> FilteredDrivers { get; } = [];
    public ObservableCollection<DriverEvaluationResult> AvailableUpdatesList { get; } = [];
    public ObservableCollection<DriverEvaluationResult> ManualReviewList { get; } = [];
    public ObservableCollection<DriverEvaluationResult> MissingDriversList { get; } = [];
    public ObservableCollection<DriverEvaluationResult> ProblemDriversList { get; } = [];
    public ObservableCollection<DriverDownloadQueueRow> DownloadQueue { get; } = [];
    public ObservableCollection<DriverDownloadQueueRow> ReadyToInstallItems { get; } = [];
    public ObservableCollection<DriverBackupRecord> Backups { get; } = [];
    public ObservableCollection<DriverInstallHistoryRecord> InstallHistory { get; } = [];

    // Keep item identities stable when the language changes so WPF retains the selected key.
    public sealed class CategoryChoice(string key, string resourceKey, LocalizationService localization) : ObservableObject
    {
        public string Key { get; } = key;
        public string Value => localization.Get(resourceKey);
        internal void RefreshLabel() => OnPropertyChanged(nameof(Value));
    }

    public IReadOnlyList<CategoryChoice> CategoryChoices { get; }
    public string[] CategoryFilterOptions => CategoryChoices.Select(c => c.Key).ToArray();

    public DriverIndexCheckSchedule[] ScheduleOptions { get; } = Enum.GetValues<DriverIndexCheckSchedule>();

    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedCategoryFilter = "All Categories";
    [ObservableProperty] private bool _showHiddenDevices;
    [ObservableProperty] private bool _isScanning;
    // Backward-compatible UI property. A previously checked box grants no access.
    [ObservableProperty] private bool _allowPeerToPeerOptIn;
    [ObservableProperty] private DriverIndexOffer? _pendingIndexOffer;
    public bool HasPendingIndexOffer => PendingIndexOffer is not null;
    partial void OnPendingIndexOfferChanged(DriverIndexOffer? value)
    {
        OnPropertyChanged(nameof(HasPendingIndexOffer));
        if (value is null) return;
        PendingDatabaseSizeDisplay = DriverDisplayFormatting.FormatIecBytes(value.PayloadBytes);
        PendingDatabaseRevisionDisplay = value.Revision;
        ShowFirstRunInitPanel = true;
    }
    [ObservableProperty] private DriverIndexCheckSchedule _indexCheckSchedule = DriverIndexCheckSchedule.Never;
    [ObservableProperty] private DriverEvaluationResult? _selectedDriver;
    [ObservableProperty] private DriverBackupRecord? _selectedBackup;
    [ObservableProperty] private DriverHealthSummary _healthSummary = new();
    [ObservableProperty] private DriverIndexMetadata _indexMetadata = new();
    [ObservableProperty] private string _statusNotice = string.Empty;
    [ObservableProperty] private string _cacheSizeDisplay = "0.0 MiB";
    [ObservableProperty] private DriverCacheAuditReport _cacheAudit = new(0, 0, 0, 0, 0, 0, 0, 0, 0, [], []);
    [ObservableProperty] private string _lastScanDisplay = "Not scanned";
    [ObservableProperty] private bool _showFirstRunInitPanel;
    [ObservableProperty] private string _pendingDatabaseSizeDisplay = "Checking size...";
    [ObservableProperty] private string _pendingDatabaseRevisionDisplay = "Snappy Driver Installer";
    [ObservableProperty] private string _indexLastUpdatedDisplay = "Never";

    // Compact Active Download Manager & Queue State Machine
    [ObservableProperty] private double _downloadProgressPercent;
    [ObservableProperty] private string _downloadStatusText = string.Empty;
    [ObservableProperty] private bool _isTransferActive;
    [ObservableProperty] private bool _isTransferPaused;
    [ObservableProperty] private bool _isTransferIndeterminate;
    [ObservableProperty] private DriverQueueItemState _activeOperationState = DriverQueueItemState.Queued;
    [ObservableProperty] private string _activeTransferHeadline = string.Empty;
    [ObservableProperty] private string _activeTransferSizeSummary = string.Empty;
    [ObservableProperty] private string _activeTransferPercentDisplay = "0.0%";
    [ObservableProperty] private string _activeTransferMetaLine = string.Empty;
    [ObservableProperty] private bool _isTransferDetailsExpanded;
    [ObservableProperty] private bool _isQueueExpanded;
    [ObservableProperty] private bool _isTechnicalDetailsExpanded;
    [ObservableProperty] private bool _showReadyToInstallPanel;
    [ObservableProperty] private string _readyToInstallSummary = string.Empty;
    [ObservableProperty] private string? _activeTrayDownloadSummary;

    // Expandable Transfer Technical Details
    [ObservableProperty] private string _transferRevisionDisplay = "N/A";
    [ObservableProperty] private string _transferPackFileDisplay = "N/A";
    [ObservableProperty] private string _transferPeersDisplay = "0 / 0";
    [ObservableProperty] private string _transferUploadSpeedDisplay = "0.0 KiB/s";
    [ObservableProperty] private string _transferUploadedDisplay = "0 B";
    [ObservableProperty] private string _transferPayloadDisplay = "0 B";
    [ObservableProperty] private string _transferBoundaryOverheadDisplay = "0 B";
    [ObservableProperty] private string _transferDurationDisplay = "00:00";
    [ObservableProperty] private string _transferHashFailsDisplay = "0";

    // Optional Table Columns (remembered in session)
    [ObservableProperty] private bool _showManufacturerColumn;
    [ObservableProperty] private bool _showProviderColumn;
    [ObservableProperty] private bool _showInstalledDateColumn;
    [ObservableProperty] private bool _showAvailableDateColumn;
    [ObservableProperty] private bool _showCategoryColumn;
    [ObservableProperty] private bool _showMatchTypeColumn;
    [ObservableProperty] private bool _showSignatureColumn;

    // Intelligent Mutually-Exclusive Button States
    public bool ShowPauseButton => IsTransferActive && !IsTransferPaused && ActiveOperationState is DriverQueueItemState.Downloading or DriverQueueItemState.Connecting or DriverQueueItemState.WaitingForPeers;
    public bool ShowResumeButton => IsTransferActive && IsTransferPaused && ActiveOperationState == DriverQueueItemState.Paused;
    public bool CanCancelTransfer => IsTransferActive && ActiveOperationState != DriverQueueItemState.Installing;
    public bool CanStartBatchOperation => !IsTransferActive && !IsScanning && ActiveOperationState != DriverQueueItemState.Installing;
    public bool HasManualReviewItems => ManualReviewList.Count > 0;
    public bool HasDownloadQueueItems => DownloadQueue.Count > 0;

    public string DescribePackageSource(DriverIndexEntry package)
    {
        static string Field(string? value) => string.IsNullOrWhiteSpace(value)
            ? "—" : string.Concat(value.Where(c => !char.IsControl(c)));
        string location = package.RequiresPeerToPeerTransfer ? Text("Ui.PeerSource")
            : Uri.TryCreate(package.DownloadUrl, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0
                ? uri.AbsoluteUri : Text("Ui.NoDirectUrl");
        return Text("Consent.Source", Field(string.IsNullOrWhiteSpace(package.DriverPackName) ? package.PackageId : package.DriverPackName),
            Field(package.SourceName), location, package.RequiresPeerToPeerTransfer ? Text("Ui.HashByPieces") : Field(package.ExpectedSha256));
    }

    public string SelectedHardwareIdsText => SelectedDriver is null ? "N/A" : string.Join(Environment.NewLine, SelectedDriver.Device.HardwareIds);
    public string SelectedCompatibleIdsText => SelectedDriver is null || SelectedDriver.Device.CompatibleIds.Count == 0 ? "None" : string.Join(Environment.NewLine, SelectedDriver.Device.CompatibleIds);
    public string SelectedDownloadSizeText => SelectedDriver?.AvailablePackage is null
        ? "N/A"
        : $"{DriverDisplayFormatting.FormatIecBytes(SelectedDriver.AvailablePackage.FullDriverPackBytes > 0 ? SelectedDriver.AvailablePackage.FullDriverPackBytes : SelectedDriver.AvailablePackage.RequiredDownloadBytes)} ({SelectedDriver.AvailablePackage.DriverPackName})";

    public string DefaultCacheDirectory => (_indexProvider as CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider)?.CacheRoot
        ?? LegacyDataMigrationService.ResolveDriverCacheDirectory();
    [ObservableProperty] private bool _hasRecoverableQueue;
    private string? CurrentInfoHash => (_indexProvider as CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider)?.OfficialCatalog?.InfoHashHex;
    public string DefaultBackupDirectory => LegacyDataMigrationService.ResolveDriverBackupsDirectory();

    public DriverManagerViewModel(
        IDriverInventoryService inventoryService,
        IDriverIndexProvider indexProvider,
        DriverMatchingService matchingService,
        IDriverDownloadService downloadService,
        IDriverBackupService backupService,
        IDriverInstallationService installationService,
        IDriverRollbackService rollbackService,
        IDriverHistoryService historyService,
        LocalizationService localization,
        IDriverSignatureVerifier? signatureVerifier = null,
        ISettingsService? settings = null)
    {
        _inventoryService = inventoryService;
        _indexProvider = indexProvider;
        _matchingService = matchingService;
        _downloadService = downloadService;
        _backupService = backupService;
        _installationService = installationService;
        _rollbackService = rollbackService;
        _historyService = historyService;
        _localization = localization;
        CategoryChoices = [
            new("All Categories", "Drivers.Category.All", localization),
            .. Enum.GetValues<DriverDeviceCategory>().Select(category =>
                new CategoryChoice(CategoryDisplay(category), "Drivers.Category." + category, localization))
        ];
        _signatureVerifier = signatureVerifier ?? new CoreVeyX.Infrastructure.Drivers.DriverSignatureVerifier();
        StatusNotice = Text("Start");
        LastScanDisplay = Text("NotScanned");
        IndexLastUpdatedDisplay = Text("Never");
        _localization.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(ManualReviewSummary));
            foreach (var category in CategoryChoices) category.RefreshLabel();
            OnPropertyChanged(nameof(IndexStatusDisplay));
            if (!IsTransferActive && !IsScanning) StatusNotice = ScanSummary;
            if (!HealthSummary.HasCompletedScan) LastScanDisplay = Text("NotScanned");
            if (IndexMetadata.LastUpdatedUtc is null) IndexLastUpdatedDisplay = Text("Never");
            if (ShowFirstRunInitPanel && PendingIndexOffer is null)
            {
                PendingDatabaseSizeDisplay = Text("UnknownOffline");
                PendingDatabaseRevisionDisplay = Text("LocalInventory");
            }
            if (ReadyToInstallItems.Count > 0) ReadyToInstallSummary = Text("Ready", ReadyToInstallItems.Count);
            ApplyFilters();
            if (SelectedDriver is { } selected)
            {
                // The selected record stays the same while its localized display values change.
                selected.DisplayLanguage = _localization.CurrentLanguageCode;
                OnPropertyChanged(nameof(SelectedDriver));
            }
            foreach (var row in DownloadQueue)
            {
                row.Evaluation.DisplayLanguage = _localization.CurrentLanguageCode;
                row.RefreshLanguage();
            }
            for (int i = 0; i < InstallHistory.Count; i++)
                InstallHistory[i] = InstallHistory[i] with { DisplayLanguage = _localization.CurrentLanguageCode };
        };
    }

    partial void OnSelectedDriverChanged(DriverEvaluationResult? value)
    {
        OnPropertyChanged(nameof(SelectedHardwareIdsText));
        OnPropertyChanged(nameof(SelectedCompatibleIdsText));
        OnPropertyChanged(nameof(SelectedDownloadSizeText));
    }

    partial void OnIsTransferActiveChanged(bool value) => NotifyTransferButtonStates();
    partial void OnIsTransferPausedChanged(bool value) => NotifyTransferButtonStates();
    partial void OnActiveOperationStateChanged(DriverQueueItemState value) => NotifyTransferButtonStates();
    partial void OnIsScanningChanged(bool value) => NotifyTransferButtonStates();

    private void NotifyTransferButtonStates()
    {
        OnPropertyChanged(nameof(ShowPauseButton));
        OnPropertyChanged(nameof(ShowResumeButton));
        OnPropertyChanged(nameof(CanCancelTransfer));
        OnPropertyChanged(nameof(CanStartBatchOperation));
        OnPropertyChanged(nameof(HasDownloadQueueItems));
    }

    partial void OnSearchQueryChanged(string value) => ApplyFilters();
    partial void OnSelectedCategoryFilterChanged(string value) => ApplyFilters();
    partial void OnShowHiddenDevicesChanged(bool value)
    {
        if (!IsTransferActive) _ = ScanDriversAsync();
    }

    public void OpenFilteredTab(int tabIndex)
    {
        SelectedTabIndex = Math.Clamp(tabIndex, 0, 6);
    }

    public override async Task OnActivatedAsync()
    {
        await LoadBackupsAndHistoryAsync();
        if (!HealthSummary.HasCompletedScan && !IsScanning)
        {
            await ScanDriversAsync();
            return;
        }
        await RefreshCacheSizeAsync();
        if (DownloadQueue.Count == 0 && HealthSummary.HasCompletedScan) await RestoreQueueAsync();
    }

    internal async Task RestoreQueueAsync()
    {
        if (!CanStartBatchOperation || !IndexMetadata.IsAvailable) return;
        var snapshot = _allResults;
        string revision = IndexMetadata.IndexVersion;
        string? source = CurrentInfoHash;
        string statePath = QueueStateFilePath;
        var provider = _indexProvider as CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider;
        var recovered = await Task.Run(() => DriverDownloadQueuePersistence.Recover(
            statePath, snapshot, revision, source, pkg =>
            {
                if (provider is null || !pkg.RequiresPeerToPeerTransfer) return false;
                var path = Path.Combine(provider.DriverPacksDirectory, Path.GetFileName(pkg.DriverPackName));
                return VerifyPeerArchive(provider, path, CancellationToken.None);
            }).ToArray());
        if (snapshot != _allResults || !CanStartBatchOperation || DownloadQueue.Count > 0) return;
        foreach (var (item, driver, cached) in recovered)
            DownloadQueue.Add(new(driver, item.PackageIdentityKey, item.DriverPackName, item.TotalSizeBytes, cached)
            {
                State = DriverQueueItemState.Paused, ProgressPercent = cached ? 100 : 0,
                DetailMessage = cached ? Text("Cached") : Text("Recheck")
            });
        HasRecoverableQueue = DownloadQueue.Count > 0;
        if (HasRecoverableQueue) IsQueueExpanded = true;
        NotifyTransferButtonStates();
    }

    private static bool VerifyPeerArchive(CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider provider,
        string path, CancellationToken ct)
    {
        try
        {
            return CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider.IsValidSevenZipArchiveFile(path) &&
                provider.LoadCachedOrBundledTorrentBytes() is { } torrent &&
                SdiTorrentPieceVerifier.VerifyFileAgainstTorrent(path, torrent, ct).IsVerified;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    internal IReadOnlyList<DriverEvaluationResult> RecoveredSelection() =>
        DownloadQueue.Where(q => HasRecoverableQueue && HealthSummary.HasCompletedScan && IndexMetadata.IsAvailable &&
            q.State == DriverQueueItemState.Paused && _allResults.Any(x => ReferenceEquals(x, q.Evaluation)))
            .Select(q => q.Evaluation).ToArray();

    [RelayCommand]
    private void DiscardRecoveredQueue()
    {
        if (!HasRecoverableQueue || !CanStartBatchOperation) return;
        DownloadQueue.Clear();
        HasRecoverableQueue = false;
        PersistDownloadQueueSnapshot();
        NotifyTransferButtonStates();
    }

    // Selection Commands — strictly excluding Manual Review / High-Risk / Incompatible from bulk selection
    [RelayCommand]
    private void SelectRecommended()
    {
        foreach (var item in AvailableUpdatesList)
            item.IsSelectedForInstall = item.Status == DriverStatus.RecommendedUpdate && item.IsEligibleForBulkSelect;
        foreach (var item in ManualReviewList)
            item.IsSelectedForInstall = false;
        RefreshListSelections();
    }

    [RelayCommand]
    private void SelectEligibleUpdates()
    {
        foreach (var item in AvailableUpdatesList)
            item.IsSelectedForInstall = item.IsEligibleForBulkSelect;
        foreach (var item in ManualReviewList)
            item.IsSelectedForInstall = false;
        RefreshListSelections();
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var item in _allResults)
            item.IsSelectedForInstall = false;
        RefreshListSelections();
    }

    private void RefreshListSelections()
    {
        // Trigger UI refresh on ObservableCollections without clearing scroll state
        int selectedCount = GetAllSelectedDrivers().Count;
        StatusNotice = selectedCount == 0
            ? Text("Clear")
            : Text("Count", selectedCount);
    }

    public IReadOnlyList<DriverEvaluationResult> GetAllSelectedDrivers()
        => _allResults.Where(r => r.IsSelectedForInstall && r.AvailablePackage is not null).ToList();

    public DriverBatchTransferPlan BuildBatchPlanForSelection(IReadOnlyList<DriverEvaluationResult> selected)
    {
        string rev = IndexMetadata.IndexVersion;
        string packsDir = _indexProvider is CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider sdi
            ? sdi.DriverPacksDirectory
            : Path.Combine(DefaultCacheDirectory, "drivers");
        var incomplete = HasRecoverableQueue
            ? DownloadQueue.Where(q => !q.IsCached).Select(q => q.PackageIdentityKey).ToHashSet() : null;
        return DriverPackDeduplicator.BuildBatchPlan(selected, rev, packsDir, incompletePacks: incomplete);
    }

    [RelayCommand]
    private void OpenTechnicalDetails(DriverEvaluationResult? item)
    {
        if (item is not null)
            SelectedDriver = item;
        IsTechnicalDetailsExpanded = true;
    }

    [RelayCommand]
    private void ToggleTransferDetails() => IsTransferDetailsExpanded = !IsTransferDetailsExpanded;

    [RelayCommand]
    private void ToggleQueueExpanded() => IsQueueExpanded = !IsQueueExpanded;

    [RelayCommand]
    public async Task ScanDriversAsync()
    {
        if (IsScanning) return;
        IsScanning = true;
        DiscardPendingIndexOffer();
        try
        {
            StatusNotice = Text("Read");
            var devices = await _inventoryService.EnumerateDevicesAsync(ShowHiddenDevices);
            await _historyService.RecordDeviceVersionsAsync(devices, "LocalScan");
            await _historyService.ReconcilePendingRestartsAsync(devices);

            StatusNotice = Text("Check");
            var meta = await _indexProvider.GetMetadataAsync();
            IndexMetadata = meta;
            await RefreshCacheSizeAsync();
            IndexLastUpdatedDisplay = meta.LastUpdatedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? Text("Never");

            IReadOnlyList<DriverIndexEntry> entries = [];
            if (meta.IsAvailable)
            {
                if (_indexProvider is CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider sdiFast)
                {
                    var localHwids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var d in devices)
                    {
                        foreach (var h in d.HardwareIds) if (!string.IsNullOrWhiteSpace(h)) localHwids.Add(h.Trim().ToUpperInvariant());
                        foreach (var c in d.CompatibleIds) if (!string.IsNullOrWhiteSpace(c)) localHwids.Add(c.Trim().ToUpperInvariant());
                    }
                    entries = await sdiFast.LoadEntriesForHwidsAsync(localHwids);
                }
                else
                {
                    entries = await _indexProvider.LoadEntriesAsync();
                }
            }

            if (!meta.IsAvailable)
            {
                ShowFirstRunInitPanel = true;
                PendingDatabaseSizeDisplay = Text("UnknownOffline");
                PendingDatabaseRevisionDisplay = Text("LocalInventory");
            }
            else
            {
                ShowFirstRunInitPanel = false;
            }

            StatusNotice = Text("Match");
            var ignored = await _historyService.GetIgnoredKeysAsync();
            var versionHist = new Dictionary<string, IReadOnlyList<DriverVersionHistoryRecord>>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in devices)
            {
                var h = await _historyService.GetVersionHistoryAsync(d.DeviceInstanceId);
                if (h.Count > 0) versionHist[d.DeviceInstanceId] = h;
            }

            StatusNotice = Text("Compatibility");
            int osMajor = Environment.OSVersion.Version.Major;
            int osBuild = Environment.OSVersion.Version.Build;
            string osArch = RuntimeInformation.OSArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "x86",
                _ => "x64"
            };

            var (results, summary) = _matchingService.EvaluateInventory(
                devices, entries, versionHist, ignored,
                isIndexAvailable: meta.IsAvailable,
                isScanIncomplete: false,
                osMajorVersion: osMajor,
                osBuildNumber: osBuild,
                osArchitecture: osArch);

            StatusNotice = Text("Result");
            _allResults = results.ToList();
            if (HasRecoverableQueue)
            {
                HasRecoverableQueue = false;
                DownloadQueue.Clear();
            }
            HealthSummary = summary;
            LastScanDisplay = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            StatusNotice = ScanSummary;
            ApplyFilters();
            DriverHealthUpdated?.Invoke(summary);

        }
        catch (Exception ex)
        {
            HealthSummary = new DriverHealthSummary
            {
                HasCompletedScan = false,
                IsScanIncompleteOrFailed = true,
                StatusHeadline = $"Scan failed: {ex.Message}"
            };
            StatusNotice = Text("ScanFailed", ex.Message);
            DriverHealthUpdated?.Invoke(HealthSummary);
        }
        finally
        {
            IsScanning = false;
        }
        if (DownloadQueue.Count == 0 && HealthSummary.HasCompletedScan) await RestoreQueueAsync();
    }

    private void DiscardPendingIndexOffer()
    {
        if (PendingIndexOffer is { } previous && _indexProvider is ICheckedDriverIndexDownloader downloader)
            downloader.DiscardIndexOffer(previous);
        PendingIndexOffer = null;
    }

    public async Task ConfirmIndexDownloadAsync(DriverIndexOffer offer, bool confirmed)
    {
        if (!ReferenceEquals(PendingIndexOffer, offer) || !CanStartBatchOperation) return;
        ShowFirstRunInitPanel = false;
        if (!confirmed)
        {
            DiscardPendingIndexOffer();
            StatusNotice = Text("IndexCancelled");
            return;
        }
        PendingIndexOffer = null;
        await RunIndexOperationAsync(offer);
    }

    [RelayCommand]
    private void DismissFirstRunInit()
    {
        DiscardPendingIndexOffer();
        ShowFirstRunInitPanel = false;
        StatusNotice = Text("IndexCancelled");
    }

    [RelayCommand]
    private Task RefreshIndexAsync() => RunIndexOperationAsync(null);

    // Progress<T> posts asynchronously. Each transfer owns its callbacks until its
    // phase ends. Stop accepting reports and drain an in-flight render before the
    // caller advances the queue, even on exceptions and cancellation.
    private static async Task<TResult> WithProgressAsync<T, TResult>(
        CancellationToken token, Action<T> render, Func<IProgress<T>, Task<TResult>> transfer)
    {
        var gate = new object();
        bool closed = false, rendering = false;
        TaskCompletionSource? drained = null;
        var progress = new Progress<T>(value =>
        {
            lock (gate)
            {
                // Skip overlapping redraws on a thread pool. Never
                // hold the gate across property notifications or dispatcher calls.
                if (closed || rendering || token.IsCancellationRequested) return;
                rendering = true;
            }
            try { render(value); }
            finally
            {
                lock (gate)
                {
                    rendering = false;
                    drained?.TrySetResult();
                }
            }
        });

        try { return await transfer(progress); }
        finally
        {
            lock (gate)
            {
                closed = true;
                if (rendering) drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            if (drained is not null) await drained.Task;
        }
    }

    private async Task RunIndexOperationAsync(DriverIndexOffer? offer)
    {
        if (!CanStartBatchOperation || !await _operationGate.WaitAsync(0)) return;
        DiscardPendingIndexOffer();
        ShowFirstRunInitPanel = false;
        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        using var operation = new CancellationTokenSource();
        _activeOpCts = operation;
        IsTransferActive = true;
        IsTransferPaused = false;
        ActiveOperationState = DriverQueueItemState.Connecting;
        ActiveTransferHeadline = offer is null ? Text("CheckingDb") : Text("Ui.IndexTransfer");
        ActiveTransferMetaLine = offer is null ? Text("CheckingCatalog") : offer.Revision;
        IsTransferIndeterminate = true;

        try
        {
            StatusNotice = Text("Checking");
            var updated = await WithProgressAsync(operation.Token, (DriverDownloadProgress p) =>
            {
                IsTransferIndeterminate = p.TotalBytes <= 0;
                DownloadProgressPercent = p.TotalBytes > 0 ? Math.Clamp(p.BytesReceived * 100.0 / p.TotalBytes, 0, 100) : 0;
                ActiveTransferPercentDisplay = $"{DownloadProgressPercent:F1}%";
                ActiveTransferSizeSummary = p.TotalBytes > 0
                    ? $"{DriverDisplayFormatting.FormatIecBytes(p.BytesReceived)} / {DriverDisplayFormatting.FormatIecBytes(p.TotalBytes)}"
                    : DriverDisplayFormatting.FormatIecBytes(p.BytesReceived);
                ActiveTransferMetaLine = $"{DriverDisplayFormatting.FormatIecSpeed((long)p.BytesPerSecond)} · {Eta(p.EstimatedRemaining)}";
                DownloadStatusText = p.StatusText;
                ActiveOperationState = DriverQueueItemState.Downloading;
                UpdateTrayDownloadStatus($"Downloading SDI Index: {DownloadProgressPercent:F0}% ({DriverDisplayFormatting.FormatIecSpeed((long)p.BytesPerSecond)})");
            }, progress => offer is null
                ? _indexProvider.RefreshIndexAsync(false, progress, operation.Token)
                : ((ICheckedDriverIndexDownloader)_indexProvider).DownloadCheckedIndexAsync(
                    offer, confirmed: true, progress, operation.Token));
            operation.Token.ThrowIfCancellationRequested();
            IndexMetadata = updated;
            IndexLastUpdatedDisplay = IndexMetadata.LastUpdatedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? Text("Never");
            string updateStatus = updated.OnlineCheckUnavailable ? Text("Ui.OnlineUnavailable") : updated.StatusMessage;
            await ScanDriversAsync();
            operation.Token.ThrowIfCancellationRequested();
            if (updated.OperationRejected || HealthSummary.IsScanIncompleteOrFailed)
            {
                StatusNotice = DownloadStatusText = Text("IndexRefreshFailed");
                ActiveOperationState = DriverQueueItemState.Failed;
                return;
            }
            PendingIndexOffer = updated.DownloadOffer;
            StatusNotice = $"{ScanSummary} · {Text("IndexResult")} · {updateStatus}";
            ActiveOperationState = DriverQueueItemState.Completed;
        }
        catch (OperationCanceledException)
        {
            ActiveOperationState = DriverQueueItemState.Cancelled;
            StatusNotice = DownloadStatusText = Text("IndexCancelled");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Driver index refresh failed ({ex.GetType().Name})");
            ActiveOperationState = DriverQueueItemState.Failed;
            StatusNotice = DownloadStatusText = Text("IndexRefreshFailed");
        }
        finally
        {
            _activeOpCts = null;
            IsTransferActive = false;
            IsTransferPaused = false;
            IsTransferIndeterminate = false;
            UpdateTrayDownloadStatus(null);
            _operationGate.Release();
        }
        if (ActiveOperationState == DriverQueueItemState.Completed && DownloadQueue.Count == 0 && HealthSummary.HasCompletedScan)
            await RestoreQueueAsync();
    }

    public async Task ImportLocalDriverPacksAsync(string folderPath)
    {
        if (!CanStartBatchOperation || !await _operationGate.WaitAsync(0)) return;
        using var operation = new CancellationTokenSource();
        _activeOpCts = operation;
        try
        {
            IsTransferActive = IsTransferIndeterminate = true;
            IsTransferPaused = false;
            ActiveOperationState = DriverQueueItemState.Verifying;
            DiscardPendingIndexOffer();
            ShowFirstRunInitPanel = false;
            ActiveTransferHeadline = StatusNotice = Text("Import");
            ActiveTransferMetaLine = string.Empty;
            var imported = await _indexProvider.ImportLocalDriverPacksAsync(folderPath, operation.Token);
            if (imported.OperationRejected)
            {
                StatusNotice = Text(imported.MixedIndexFormats ? "ImportMixed" : "ImportFailed");
                ActiveOperationState = DriverQueueItemState.Failed;
                return;
            }
            IndexMetadata = imported;
            string importStatus = imported.StatusMessage;
            await ScanDriversAsync();
            StatusNotice = $"{ScanSummary} · {Text("IndexResult")} · {importStatus}";
            ActiveOperationState = DriverQueueItemState.Completed;
        }
        catch (OperationCanceledException)
        {
            ActiveOperationState = DriverQueueItemState.Cancelled;
            StatusNotice = Text("ImportCancelled");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Local driver pack import failed ({ex.GetType().Name})");
            ActiveOperationState = DriverQueueItemState.Failed;
            StatusNotice = Text("ImportFailed");
        }
        finally
        {
            _activeOpCts = null;
            IsTransferIndeterminate = false;
            IsTransferActive = false;
            _operationGate.Release();
        }
        if (ActiveOperationState == DriverQueueItemState.Completed && DownloadQueue.Count == 0 && HealthSummary.HasCompletedScan)
            await RestoreQueueAsync();
    }

    public void ExecuteCleanTemporaryFiles()
    {
        if (IsTransferActive) { StatusNotice = Text("TempBusy"); return; }
        var (cnt, bytes) = DriverCacheManager.CleanTemporaryFiles(DefaultCacheDirectory, IsTransferActive);
        _ = RefreshCacheSizeAsync();
        StatusNotice = Text("Cleaned", cnt, DriverDisplayFormatting.FormatIecBytes(bytes));
    }

    public void ExecuteRemoveVerifiedDuplicates()
    {
        if (IsTransferActive) { StatusNotice = Text("DuplicateBusy"); return; }
        byte[]? torrentBytes = _indexProvider is CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider sdi ? sdi.LoadCachedOrBundledTorrentBytes() : null;
        var (cnt, bytes) = DriverCacheManager.RemoveVerifiedDuplicates(DefaultCacheDirectory, IsTransferActive, torrentBytes);
        _ = RefreshCacheSizeAsync();
        StatusNotice = Text("Removed", cnt, DriverDisplayFormatting.FormatIecBytes(bytes));
    }

    public void ExecuteClearAllDownloadCache()
    {
        if (IsTransferActive) { StatusNotice = Text("CacheBusy"); return; }
        var (cnt, bytes) = DriverCacheManager.ClearDownloadCache(DefaultCacheDirectory, IsTransferActive);
        _ = RefreshCacheSizeAsync();
        StatusNotice = Text("Cleared", cnt, DriverDisplayFormatting.FormatIecBytes(bytes));
    }

    [RelayCommand]
    private void ClearDownloadedCache() => ExecuteCleanTemporaryFiles();

    [RelayCommand]
    private async Task BackupSelectedDriverAsync()
    {
        if (SelectedDriver is null)
        {
            StatusNotice = Text("ChooseDriver");
            return;
        }
        StatusNotice = Text("BackingUp", SelectedDriver.Device.DeviceName);
        var (ok, rec, msg) = await _backupService.BackupDriverAsync(SelectedDriver.Device, DefaultBackupDirectory);
        if (ok && rec is not null)
        {
            await _historyService.SaveBackupRecordAsync(rec);
            await LoadBackupsAndHistoryAsync();
        }
        StatusNotice = $"{Text(ok ? "BackupOk" : "BackupError")} · {msg}";
    }

    [RelayCommand]
    private async Task IgnoreSelectedVersionAsync()
    {
        if (SelectedDriver?.AvailablePackage is null)
        {
            StatusNotice = Text("IgnoreError");
            return;
        }
        await _historyService.IgnoreVersionAsync(SelectedDriver.Device.DeviceInstanceId, SelectedDriver.AvailablePackage.Version);
        StatusNotice = Text("Ignored", SelectedDriver.AvailablePackage.Version, SelectedDriver.Device.DeviceName);
        await ScanDriversAsync();
    }

    [RelayCommand]
    private async Task DeleteSelectedBackupAsync()
    {
        if (SelectedBackup is null) return;
        var target = SelectedBackup;
        await _backupService.DeleteBackupAsync(target);
        await _historyService.DeleteBackupRecordAsync(target.BackupId);
        await LoadBackupsAndHistoryAsync();
        StatusNotice = Text("Deleted", target.BackupId);
    }

    internal async Task RestoreApprovedBackupAsync(DriverBackupRecord approved)
    {
        if (!ReferenceEquals(SelectedBackup, approved)) return;
        var rec = await _rollbackService.RestoreBackupAsync(approved, userExplicitlyConfirmed: true);
        StatusNotice = $"{Text("Outcome." + rec.Outcome)}: {rec.Details}";
        await LoadBackupsAndHistoryAsync();
    }

    [RelayCommand]
    private async Task PauseTransferAsync()
    {
        if (!ShowPauseButton) return;
        if (_indexProvider is CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider sdi)
            await sdi.PauseActiveTransferAsync();
        IsTransferPaused = true;
        ActiveOperationState = DriverQueueItemState.Paused;
        foreach (var q in DownloadQueue.Where(x => x.State is DriverQueueItemState.Downloading or DriverQueueItemState.Connecting))
            q.State = DriverQueueItemState.Paused;
        ActiveTransferMetaLine = Text("PauseTip");
        UpdateTrayDownloadStatus($"Driver download paused ({ActiveTransferPercentDisplay})");
    }

    [RelayCommand]
    private async Task ResumeTransferAsync()
    {
        if (!ShowResumeButton) return;
        if (_indexProvider is CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider sdi)
            await sdi.ResumeActiveTransferAsync();
        IsTransferPaused = false;
        ActiveOperationState = DriverQueueItemState.Downloading;
        foreach (var q in DownloadQueue.Where(x => x.State == DriverQueueItemState.Paused))
            q.State = DriverQueueItemState.Downloading;
        ActiveTransferMetaLine = Text("Resuming");
    }

    [RelayCommand]
    private void CancelActiveOperation()
    {
        if (!CanCancelTransfer) return;
        _activeOpCts?.Cancel();
        ActiveTransferMetaLine = Text("Stopping");
        DownloadStatusText = Text("Cancelling");
    }

    [RelayCommand]
    private void RemoveQueuedItem(DriverDownloadQueueRow? row)
    {
        if (row is null || !row.CanRemove) return;
        DownloadQueue.Remove(row);
        ReadyToInstallItems.Remove(row);
        PersistDownloadQueueSnapshot();
        ShowReadyToInstallPanel = ReadyToInstallItems.Count > 0 && !IsTransferActive;
        NotifyTransferButtonStates();
    }

    [RelayCommand]
    private void ClearCompletedQueue()
    {
        var toRemove = DownloadQueue.Where(q => q.State is DriverQueueItemState.Completed or DriverQueueItemState.Cancelled or DriverQueueItemState.Failed).ToList();
        foreach (var r in toRemove) DownloadQueue.Remove(r);
        PersistDownloadQueueSnapshot();
        NotifyTransferButtonStates();
    }

    [RelayCommand]
    private void CancelAllQueue()
    {
        CancelActiveOperation();
        foreach (var q in DownloadQueue.Where(x => x.State == DriverQueueItemState.Queued))
            q.State = DriverQueueItemState.Cancelled;
    }

    [RelayCommand]
    private void InstallLater()
    {
        ShowReadyToInstallPanel = false;
        StatusNotice = Text("InstallLater", ReadyToInstallItems.Count);
    }

    private void DiscardInstallPreparation()
    {
        // Keep verified bytes, but don't save a cancelled preparation as recoverable consent.
        foreach (var row in ReadyToInstallItems)
        {
            if (row.State != DriverQueueItemState.ReadyToInstall) continue;
            row.State = DriverQueueItemState.Completed;
            row.DetailMessage = Text("Downloaded", row.SignatureVerification?.SignerName ?? "—");
        }
        ReadyToInstallItems.Clear();
        ShowReadyToInstallPanel = false;
        ReadyToInstallSummary = string.Empty;
    }

    [RelayCommand]
    private void CancelReadyToInstall()
    {
        DiscardInstallPreparation();
        PersistDownloadQueueSnapshot();
        StatusNotice = Text("InstallCancelled");
    }

    /// <summary>
    /// Deduplicated batch download + extraction + verification pipeline.
    /// - When prepareForInstall == false ("Download Selected"): downloads & verifies ONLY; NEVER triggers installation.
    /// - When prepareForInstall == true ("Download & Install"): downloads & verifies, then displays Ready to Install
    ///   panel requiring explicit user approval via InstallVerifiedDriversAsync (NEVER auto-installs at 100%).
    /// </summary>
    public async Task StartBatchDownloadAsync(
        IReadOnlyList<DriverEvaluationResult> selectedDrivers,
        bool prepareForInstall,
        bool userExplicitlyConsentedP2p)
    {
        if (selectedDrivers.Count == 0)
        {
            StatusNotice = Text("SelectOne");
            return;
        }
        if (!await _operationGate.WaitAsync(0))
        {
            StatusNotice = Text("Busy");
            return;
        }

        var plan = BuildBatchPlanForSelection(selectedDrivers);
        if (!plan.HasSufficientDiskSpace)
        {
            _operationGate.Release();
            StatusNotice = Text("SpaceError", DriverDisplayFormatting.FormatIecBytes(plan.EstimatedRequiredTempDiskBytes), DriverDisplayFormatting.FormatIecBytes(plan.AvailableDiskBytes));
            return;
        }
        _activeOpCts?.Dispose();
        using var operation = new CancellationTokenSource();
        _activeOpCts = operation;
        static bool Transferring(DriverDownloadQueueRow row) => row.State is
            DriverQueueItemState.Connecting or DriverQueueItemState.WaitingForPeers or
            DriverQueueItemState.Downloading or DriverQueueItemState.Paused;
        static bool InProgress(DriverDownloadQueueRow row) => Transferring(row) ||
            row.State is DriverQueueItemState.Queued or DriverQueueItemState.Verifying or DriverQueueItemState.Extracting;
        IsTransferActive = true;
        IsTransferPaused = false;
        ShowReadyToInstallPanel = false;
        ReadyToInstallItems.Clear();
        HasRecoverableQueue = false;
        DownloadQueue.Clear();

        foreach (var packGroup in plan.UniquePackages)
        {
            foreach (var drv in packGroup.Drivers)
            {
                DownloadQueue.Add(new DriverDownloadQueueRow(
                    drv, packGroup.PackageIdentityKey, packGroup.DriverPackName,
                    packGroup.ExpectedSizeBytes, packGroup.IsAlreadyCached));
            }
        }
        PersistDownloadQueueSnapshot();
        NotifyTransferButtonStates();

        var batchSw = Stopwatch.StartNew();
        int packIdx = 0;
        int verifiedReadyCount = 0;

        try
        {
            foreach (var packGroup in plan.UniquePackages)
            {
                _activeOpCts.Token.ThrowIfCancellationRequested();
                packIdx++;
                var packRows = DownloadQueue.Where(r => r.PackageIdentityKey == packGroup.PackageIdentityKey).ToList();
                string primaryDevice = packRows.Count == 1 ? packRows[0].DeviceName : $"{packRows[0].DeviceName} (+{packRows.Count - 1} more)";

                TransferRevisionDisplay = packGroup.CatalogRevision;
                TransferPackFileDisplay = packGroup.DriverPackName;
                TransferPayloadDisplay = DriverDisplayFormatting.FormatIecBytes(packGroup.ExpectedSizeBytes);
                ActiveTransferHeadline = packGroup.IsAlreadyCached
                    ? Text("VerifyingCache", primaryDevice)
                    : Text("Downloading", primaryDevice);
                ActiveOperationState = packGroup.IsAlreadyCached ? DriverQueueItemState.Extracting : DriverQueueItemState.Connecting;

                foreach (var row in packRows)
                    row.State = ActiveOperationState;

                // Single-pass shared DriverPack extraction when multiple selected drivers share an already-cached .7z pack
                Dictionary<string, CoreVeyX.Infrastructure.Drivers.SevenZipExtractionResult>? sharedExtractions = null;
                if (packGroup.IsAlreadyCached && !string.IsNullOrWhiteSpace(packGroup.CachedFilePath) &&
                    packRows.Count > 1 && _indexProvider is CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider sdiShared &&
                    (packRows.All(r => r.Evaluation.AvailablePackage is { RequiresPeerToPeerTransfer: false, DownloadUrl: null }) ||
                     (packRows.All(r => r.Evaluation.AvailablePackage!.RequiresPeerToPeerTransfer) &&
                      await Task.Run(() => VerifyPeerArchive(sdiShared, packGroup.CachedFilePath, operation.Token)))))
                {
                    var multiTargets = packRows
                        .Select(r => new CoreVeyX.Infrastructure.Drivers.SevenZipMultiInfTarget(
                            r.QueueId,
                            r.Evaluation.AvailablePackage!.InfRelativePath,
                            Path.Combine(DefaultCacheDirectory, "staging", r.QueueId)))
                        .ToList();
                    sharedExtractions = await WithProgressAsync(operation.Token, (CoreVeyX.Infrastructure.Drivers.SevenZipExtractionProgress p) =>
                    {
                        IsTransferIndeterminate = false;
                        DownloadProgressPercent = p.Percent;
                        ActiveTransferPercentDisplay = $"{p.Percent:F1}%";
                        ActiveTransferMetaLine = $"{p.StatusMessage} · {Eta(p.EstimatedRemaining)} · Shared Package {packIdx} of {plan.UniquePackageCount}";
                        foreach (var pr in packRows)
                            pr.ProgressPercent = p.Percent;
                    }, progress => sdiShared.ExtractSharedPackPackagesAsync(
                        packGroup.CachedFilePath, multiTargets, progress, operation.Token));
                }

                foreach (var row in packRows)
                {
                    _activeOpCts.Token.ThrowIfCancellationRequested();
                    var pkg = row.Evaluation.AvailablePackage!;
                    string stageDir = Path.Combine(DefaultCacheDirectory, "staging", $"{row.QueueId}");
                    string? stagedInfPath = null;
                    string dlMsg;

                    if (sharedExtractions is not null && sharedExtractions.TryGetValue(row.QueueId, out var sharedRes))
                    {
                        stagedInfPath = sharedRes.Succeeded ? sharedRes.StagedInfPath : null;
                        dlMsg = sharedRes.Summary;
                    }
                    else if (pkg.RequiresPeerToPeerTransfer &&
                        _indexProvider is CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider sdiProv)
                    {
                        var (ok, infPath, msg) = await WithProgressAsync(operation.Token, (SdiTorrentTransferProgress p) =>
                        {
                            // The service owns the result. Its final notification cannot restart the
                            // transfer, nor may a later row rewrite a verified sibling sharing this pack.
                            if (p.State is SdiTorrentTransferState.Completed or SdiTorrentTransferState.Failed or SdiTorrentTransferState.Cancelled)
                                return;
                            if (!Transferring(row) && p.State != SdiTorrentTransferState.Verifying) return;
                            IsTransferIndeterminate = p.TotalSelectedBytes <= 0;
                            DownloadProgressPercent = p.PercentComplete;
                            ActiveTransferPercentDisplay = $"{p.PercentComplete:F1}%";
                            ActiveTransferSizeSummary = p.TotalSelectedBytes > 0
                                ? $"{DriverDisplayFormatting.FormatIecBytes(p.BytesDownloaded)} / {DriverDisplayFormatting.FormatIecBytes(p.TotalSelectedBytes)}"
                                : DriverDisplayFormatting.FormatIecBytes(p.BytesDownloaded);
                            ActiveTransferMetaLine = Text("PackageProgress", DriverDisplayFormatting.FormatIecSpeed(p.DownloadSpeedBytesPerSecond), Eta(p.EstimatedRemaining), packIdx, plan.UniquePackageCount);
                            TransferPeersDisplay = Text("Peers", p.ConnectedPeers, p.AvailablePeers);
                            TransferUploadSpeedDisplay = DriverDisplayFormatting.FormatIecSpeed(p.UploadSpeedBytesPerSecond);
                            TransferDurationDisplay = batchSw.Elapsed.ToString(@"mm\:ss");
                            TransferHashFailsDisplay = p.HashFailCount.ToString();

                            var mappedState = p.State switch
                            {
                                SdiTorrentTransferState.Paused => DriverQueueItemState.Paused,
                                SdiTorrentTransferState.Verifying => DriverQueueItemState.Verifying,
                                SdiTorrentTransferState.Downloading => p.ConnectedPeers == 0 && p.BytesDownloaded == 0 ? DriverQueueItemState.WaitingForPeers : DriverQueueItemState.Downloading,
                                _ => DriverQueueItemState.Connecting
                            };
                            ActiveOperationState = row.State == DriverQueueItemState.Extracting ? row.State : mappedState;
                            foreach (var pr in packRows)
                            {
                                if (!Transferring(pr) && !ReferenceEquals(pr, row)) continue;
                                pr.ProgressPercent = p.PercentComplete;
                                pr.State = ActiveOperationState;
                            }
                            UpdateTrayDownloadStatus($"Downloading {primaryDevice}: {p.PercentComplete:F0}% ({DriverDisplayFormatting.FormatIecSpeed(p.DownloadSpeedBytesPerSecond)})");
                        }, progress => sdiProv.DownloadAndExtractDriverPackAsync(
                            pkg, userExplicitlyConsentedP2p, stageDir, progress, operation.Token));
                        stagedInfPath = ok ? infPath : null;
                        dlMsg = msg;
                    }
                    else
                    {
                        string downloadDir = Path.Combine(DefaultCacheDirectory, "downloads");
                        var (ok, path, msg) = await WithProgressAsync(operation.Token, (DriverDownloadProgress p) =>
                        {
                            if (!Transferring(row)) return;
                            IsTransferIndeterminate = p.TotalBytes <= 0;
                            double pct = p.TotalBytes > 0 ? Math.Clamp(p.BytesReceived * 100.0 / p.TotalBytes, 0, 100) : 0;
                            DownloadProgressPercent = pct;
                            ActiveTransferPercentDisplay = $"{pct:F1}%";
                            ActiveTransferSizeSummary = p.TotalBytes > 0
                                ? $"{DriverDisplayFormatting.FormatIecBytes(p.BytesReceived)} / {DriverDisplayFormatting.FormatIecBytes(p.TotalBytes)}"
                                : DriverDisplayFormatting.FormatIecBytes(p.BytesReceived);
                            ActiveTransferMetaLine = Text("PackageProgress", DriverDisplayFormatting.FormatIecSpeed((long)p.BytesPerSecond), Eta(p.EstimatedRemaining), packIdx, plan.UniquePackageCount);
                            ActiveOperationState = DriverQueueItemState.Downloading;
                            row.ProgressPercent = pct;
                            row.State = DriverQueueItemState.Downloading;
                        }, progress => _downloadService.DownloadOrStagePackageAsync(
                            pkg, downloadDir, userExplicitlyConsentedP2p, userExplicitlyConsentedP2p && pkg.RequiresPeerToPeerTransfer, progress, operation.Token));
                        stagedInfPath = ok ? path : null;
                        dlMsg = msg;
                    }

                    operation.Token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(stagedInfPath))
                    {
                        row.State = DriverQueueItemState.Failed;
                        row.DetailMessage = dlMsg;
                        continue;
                    }

                    // Genuine post-download Windows Authenticode + Catalog + [SourceDisksFiles] verification
                    ActiveOperationState = DriverQueueItemState.Verifying;
                    row.State = DriverQueueItemState.Verifying;
                    string stagedDir = Path.GetDirectoryName(stagedInfPath)!;
                    string infName = Path.GetFileName(stagedInfPath);
                    var sig = _signatureVerifier.VerifyStagedPackage(stagedDir, infName);
                    row.SignatureVerification = sig;
                    row.Evaluation.DownloadedPackageVerification = sig;
                    row.StagedInfPath = stagedInfPath;
                    row.ProgressPercent = 100;

                    if (!sig.IsValid || !sig.IsWindowsTrusted || !sig.HasCatalogFile)
                    {
                        row.State = DriverQueueItemState.Failed;
                        row.DetailMessage = Text("Blocked", sig.Summary);
                        continue;
                    }

                    if (prepareForInstall)
                    {
                        row.State = DriverQueueItemState.ReadyToInstall;
                        row.DetailMessage = Text("Verified", sig.SignerName);
                        ReadyToInstallItems.Add(row);
                        verifiedReadyCount++;
                    }
                    else
                    {
                        row.State = DriverQueueItemState.Completed;
                        row.DetailMessage = Text("Downloaded", sig.SignerName);
                        verifiedReadyCount++;
                    }
                }
            }

            operation.Token.ThrowIfCancellationRequested();
            bool failed = verifiedReadyCount == 0 || DownloadQueue.Any(r => r.State == DriverQueueItemState.Failed);
            ActiveOperationState = failed ? DriverQueueItemState.Failed : DriverQueueItemState.Completed;
            if (prepareForInstall && verifiedReadyCount > 0)
            {
                ReadyToInstallSummary = Text("Ready", verifiedReadyCount);
                ShowReadyToInstallPanel = true;
            }
            StatusNotice = verifiedReadyCount == 0 ? Text("Failed") :
                failed ? Text("PartialFailure", verifiedReadyCount) :
                prepareForInstall ? ReadyToInstallSummary : Text("Complete", verifiedReadyCount);
        }
        catch (OperationCanceledException)
        {
            DiscardInstallPreparation();
            foreach (var row in DownloadQueue.Where(InProgress))
            {
                row.State = DriverQueueItemState.Cancelled;
                row.DetailMessage = Text("Queue.Cancelled");
            }
            ActiveOperationState = DriverQueueItemState.Cancelled;
            StatusNotice = Text("Stopped");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Driver transfer failed ({ex.GetType().Name})");
            DiscardInstallPreparation();
            foreach (var q in DownloadQueue.Where(InProgress)) q.State = DriverQueueItemState.Failed;
            ActiveOperationState = DriverQueueItemState.Failed;
            StatusNotice = Text("Failed");
        }
        finally
        {
            _activeOpCts = null;
            IsTransferActive = false;
            IsTransferPaused = false;
            IsTransferIndeterminate = false;
            UpdateTrayDownloadStatus(null);
            PersistDownloadQueueSnapshot();
            _operationGate.Release();
            await RefreshCacheSizeAsync();
        }
    }

    private string QueueStateFilePath => Path.Combine(DefaultCacheDirectory, "driver_queue_state.json");

    private void PersistDownloadQueueSnapshot()
    {
        try
        {
            var items = DownloadQueue.Select(r => new PersistedDriverQueueItem(
                r.PackageIdentityKey,
                r.DriverPackName,
                r.DeviceName,
                r.Evaluation.Device.DeviceInstanceId,
                r.Evaluation.AvailablePackage?.InfRelativePath ?? string.Empty,
                r.Evaluation.AvailablePackage?.Version ?? string.Empty,
                r.PackageSizeBytes,
                (long)Math.Round(r.PackageSizeBytes * Math.Clamp(r.ProgressPercent, 0, 100) / 100.0),
                r.State,
                r.DetailMessage,
                DateTime.UtcNow)
                { SourceIdentity = r.Evaluation.AvailablePackage is { } pkg
                    ? DriverDownloadQueuePersistence.SourceIdentity(pkg, CurrentInfoHash) : null });
            DriverDownloadQueuePersistence.SaveQueueAtomic(QueueStateFilePath, items);
        }
        catch { }
    }

    internal async Task InstallVerifiedDriversAsync(
        IReadOnlyList<(DriverDownloadQueueRow Row, string? Inf)> approved, bool highRiskConfirmed)
    {
        var items = approved.ToArray();
        if (items.Length == 0 || !items.Select(item => item.Row).SequenceEqual(ReadyToInstallItems) ||
            items.Any(item => string.IsNullOrWhiteSpace(item.Inf) || item.Inf != item.Row.StagedInfPath))
        {
            StatusNotice = Text("Changed");
            return;
        }
        if (!await _operationGate.WaitAsync(0))
        {
            StatusNotice = Text("Installing");
            return;
        }

        ShowReadyToInstallPanel = false;
        IsTransferActive = true;
        ActiveOperationState = DriverQueueItemState.Installing;
        int succeeded = 0, restartReq = 0, failed = 0, staged = 0, unchanged = 0;
        string? firstFailure = null;

        try
        {
            var requests = items.Select(item => new DriverInstallRequest(
                item.Row.Evaluation,
                Path.GetDirectoryName(item.Inf!)!,
                CreateBackup: item.Row.Evaluation.Device.HasDriverInstalled && !item.Row.Evaluation.Device.IsInboxMicrosoftDriver,
                CreateRestorePoint: true,
                UserExplicitlyConfirmed: true,
                HighRiskExplicitlyConfirmed: highRiskConfirmed || !item.Row.Evaluation.IsHighRisk)).ToArray();
            ActiveTransferMetaLine = Text("Recovery");
            await using var batch = _installationService.InstallBatchAsync(requests).GetAsyncEnumerator();
            foreach (var (row, _) in items)
            {
                ActiveTransferHeadline = Text("InstallingDevice", row.DeviceName);
                row.State = DriverQueueItemState.Installing;
                if (!await batch.MoveNextAsync()) throw new InvalidOperationException("Driver operation ended early.");
                var result = batch.Current;

                row.State = DriverQueueItemState.VerifyingInstallation;
                row.State = DriverActivation.QueueState(result.Outcome);
                switch (row.State)
                {
                    case DriverQueueItemState.Installed: succeeded++; break;
                    case DriverQueueItemState.Staged: staged++; break;
                    case DriverQueueItemState.RestartRequired: restartReq++; break;
                    case DriverQueueItemState.Failed: firstFailure ??= result.Details; failed++; break;
                    default: unchanged++; break;
                }
                row.DetailMessage = $"[{Text("Outcome." + result.Outcome)}] {result.Details}";
            }

            ReadyToInstallItems.Clear();
            PersistDownloadQueueSnapshot();
            await LoadBackupsAndHistoryAsync();
            await ScanDriversAsync();
            StatusNotice = Text("Totals", succeeded, staged, restartReq, unchanged, failed, firstFailure).TrimEnd();
        }
        finally
        {
            IsTransferActive = false;
            ActiveOperationState = DriverQueueItemState.Completed;
            _operationGate.Release();
        }
    }

    public Task ExecuteInstallForDriverAsync(DriverEvaluationResult item, bool createBackup, bool userConfirmed, bool highRiskConfirmed)
        => StartBatchDownloadAsync([item], prepareForInstall: true, userExplicitlyConsentedP2p: userConfirmed);

    private void UpdateTrayDownloadStatus(string? text)
    {
        ActiveTrayDownloadSummary = text;
        ActiveDownloadStatusChanged?.Invoke(text);
    }

    private void ApplyFilters()
    {
        foreach (var driver in _allResults) driver.DisplayLanguage = _localization.CurrentLanguageCode;
        IEnumerable<DriverEvaluationResult> q = _allResults;

        if (!string.IsNullOrWhiteSpace(SelectedCategoryFilter) && SelectedCategoryFilter != "All Categories")
            q = q.Where(r => CategoryDisplay(r.Device.Category).Equals(SelectedCategoryFilter, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            string s = SearchQuery.Trim();
            q = q.Where(r =>
                r.Device.DeviceName.Contains(s, StringComparison.OrdinalIgnoreCase)
                || r.Device.Manufacturer.Contains(s, StringComparison.OrdinalIgnoreCase)
                || (r.Device.DriverProvider?.Contains(s, StringComparison.OrdinalIgnoreCase) == true)
                || (r.Device.InfFileName?.Contains(s, StringComparison.OrdinalIgnoreCase) == true));
        }

        var list = q.ToList();
        FilteredDrivers.Clear();
        AvailableUpdatesList.Clear();
        ManualReviewList.Clear();
        MissingDriversList.Clear();
        ProblemDriversList.Clear();

        foreach (var item in list)
        {
            FilteredDrivers.Add(item);
            if (item.Status is DriverStatus.RecommendedUpdate or DriverStatus.UpdateAvailable or DriverStatus.OptionalUpdate or DriverStatus.Downgraded)
                AvailableUpdatesList.Add(item);
            else if (item.Status == DriverStatus.ReviewRequired)
                ManualReviewList.Add(item);
            if (item.Status == DriverStatus.MissingDriver)
                MissingDriversList.Add(item);
            if (item.Status is DriverStatus.DriverProblem or DriverStatus.Incompatible or DriverStatus.RestartRequired or DriverStatus.DisabledDevice)
                ProblemDriversList.Add(item);
        }

        OnPropertyChanged(nameof(HasManualReviewItems));
        if (SelectedDriver is null && FilteredDrivers.Count > 0)
            SelectedDriver = FilteredDrivers[0];
    }

    private async Task LoadBackupsAndHistoryAsync()
    {
        var bkps = await _historyService.GetBackupRecordsAsync();
        Backups.Clear();
        foreach (var b in bkps) Backups.Add(b);

        var hist = await _historyService.GetInstallHistoryAsync(150);
        InstallHistory.Clear();
        foreach (var h in hist) InstallHistory.Add(h with { DisplayLanguage = _localization.CurrentLanguageCode });
    }

    private int _cacheInspection;

    private async Task RefreshCacheSizeAsync()
    {
        int generation = Interlocked.Increment(ref _cacheInspection);
        try
        {
            string directory = DefaultCacheDirectory;
            var (bytes, report) = await Task.Run(() =>
            {
                var sdi = _indexProvider as CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider;
                var torrent = sdi?.LoadCachedOrBundledTorrentBytes();
                return (_downloadService.GetCacheSizeBytes(directory), DriverCacheManager.InspectCache(directory, torrent));
            });
            if (generation != _cacheInspection) return;
            CacheSizeDisplay = DriverDisplayFormatting.FormatIecBytes(bytes);
            CacheAudit = report;
        }
        catch (Exception ex)
        {
            if (generation != _cacheInspection) return;
            System.Diagnostics.Debug.WriteLine($"Driver cache unavailable ({ex.GetType().Name})");
            CacheSizeDisplay = "—";
            CacheAudit = new(0, 0, 0, 0, 0, 0, 0, 0, 0, [], []);
        }
    }

    private static string CategoryDisplay(DriverDeviceCategory cat) => cat switch
    {
        DriverDeviceCategory.WiFi => "Wi-Fi",
        DriverDeviceCategory.StorageControllers => "Storage Controllers",
        DriverDeviceCategory.Usb => "USB",
        DriverDeviceCategory.KeyboardAndMouse => "Keyboard & Mouse",
        DriverDeviceCategory.SystemDevices => "System Devices",
        DriverDeviceCategory.OtherDevices => "Other Devices",
        _ => cat.ToString()
    };
}
