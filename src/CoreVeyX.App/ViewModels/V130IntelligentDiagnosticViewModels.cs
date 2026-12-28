using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CoreVeyX.App.Controls;
using CoreVeyX.App.Services;
using CoreVeyX.Core.Analytics;
using CoreVeyX.Core.Export;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Security;
using CoreVeyX.Core.Services;
using CoreVeyX.Infrastructure.System;

namespace CoreVeyX.App.ViewModels;

public sealed partial class StorageHealthHistoryViewModel : ModuleViewModelBase
{
    private readonly IHistoryRepository _historyRepo;
    private readonly TelemetryCoordinator _coordinator;
    private readonly LocalizationService _localization;

    public override string ModuleKey => "storage-history";
    public override string Title => _localization.Get("Page.storage-history.Title");
    public override string Subtitle => _localization.Get("Page.storage-history.Subtitle");

    public ObservableCollection<TrackedStorageDriveSummary> TrackedDrives { get; } = [];
    public ObservableCollection<StorageHealthSnapshotRecord> Snapshots { get; } = [];
    public ObservableCollection<StorageAttributeComparisonRow> ComparisonRows { get; } = [];
    public ObservableCollection<HardwareEarlyWarning> ActiveStorageWarnings { get; } = [];

    public string[] TimeRangeOptions { get; } = ["24 Hours", "7 Days", "30 Days", "90 Days", "1 Year"];

    [ObservableProperty] private TrackedStorageDriveSummary? _selectedDrive;
    [ObservableProperty] private HardwareEarlyWarning? _selectedWarning;
    [ObservableProperty] private string _selectedTimeRange = "30 Days";
    [ObservableProperty] private string _summaryText = "Select a physical drive to inspect historical SMART trends.";
    [ObservableProperty] private string _lastChangeText = "N/A";
    [ObservableProperty] private int _snapshotCount;
    [ObservableProperty] private string _warningActionNotice = string.Empty;
    [ObservableProperty] private IReadOnlyList<ChartSeries> _temperatureHistorySeries = [];
    [ObservableProperty] private IReadOnlyList<DateTime> _temperatureHistoryTimestamps = [];

    public StorageHealthHistoryViewModel(
        IHistoryRepository historyRepo,
        TelemetryCoordinator coordinator,
        LocalizationService localization)
    {
        _historyRepo = historyRepo;
        _coordinator = coordinator;
        _localization = localization;
        _localization.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Subtitle));
            if (_historyLoaded) UpdateHistorySummary();
        };
    }

    private bool _historyLoaded;

    private void UpdateHistorySummary()
    {
        if (SelectedDrive is null) return;
        string Text(object value) => LocalizedTextExtension.Caption(value, _localization.CurrentLanguageCode);
        var range = Text(SelectedTimeRange);
        SummaryText = Snapshots.LastOrDefault() is { } latest
            ? string.Format(_localization.Get("History.RangeStatus"), latest.DisplayModel, Text(latest.InterfaceBus),
                Text(latest.HealthState), Snapshots.Count, range)
            : string.Format(_localization.Get("History.EmptyRange"), SelectedDrive.DisplayModel, range);
    }

    private int _selectionVersion;
    private int _refreshVersion;
    public string LoggingStatus => _coordinator.StorageHistoryStatus;
    protected override void OnSnapshotUpdated(HardwareSnapshot snapshot, LiveTelemetryRingBuffer buffer, AppSettings settings)
        => OnPropertyChanged(nameof(LoggingStatus));

    public override async Task OnActivatedAsync() => await RefreshHistoryAsync();

    internal Task LatestSelectionLoad { get; private set; } = Task.CompletedTask;
    partial void OnSelectedDriveChanged(TrackedStorageDriveSummary? value) => LatestSelectionLoad = LoadSelectedDriveHistoryAsync();
    partial void OnSelectedTimeRangeChanged(string value) => LatestSelectionLoad = LoadSelectedDriveHistoryAsync();

    [RelayCommand]
    private async Task RefreshHistoryAsync()
    {
        int refresh = ++_refreshVersion;
        try
        {
            OnPropertyChanged(nameof(LoggingStatus));
            var drives = await _historyRepo.GetTrackedStorageDrivesAsync();
            if (refresh != _refreshVersion) return;
            string? selectedUid = SelectedDrive?.DriveUid;
            TrackedDrives.Clear();
            foreach (var d in drives) TrackedDrives.Add(d);

            ActiveStorageWarnings.Clear();
            foreach (var w in _coordinator.LatestEarlyWarnings.Where(w =>
                w.Category is HardwareWarningCategory.MediaDegradation or HardwareWarningCategory.CableOrInterface or HardwareWarningCategory.EnduranceWear or HardwareWarningCategory.PowerInterruption or HardwareWarningCategory.Thermal))
            {
                ActiveStorageWarnings.Add(w);
            }

            var next = TrackedDrives.FirstOrDefault(d => d.DriveUid == selectedUid) ?? TrackedDrives.FirstOrDefault();
            if (SelectedDrive != next)
                SelectedDrive = next;
            else
                await LoadSelectedDriveHistoryAsync();
        }
        catch (Exception ex)
        {
            if (refresh == _refreshVersion) SummaryText = $"History load error: {ex.Message}";
        }
    }

    private async Task LoadSelectedDriveHistoryAsync()
    {
        int version = ++_selectionVersion;
        Snapshots.Clear();
        ComparisonRows.Clear();
        SnapshotCount = 0;
        LastChangeText = "N/A";
        TemperatureHistorySeries = [];
        TemperatureHistoryTimestamps = [];
        _historyLoaded = false;
        SummaryText = "Loading drive history…";
        if (SelectedDrive is null)
        {
            SnapshotCount = 0;
            SummaryText = "No tracked drive history recorded yet.";
            return;
        }

        int days = SelectedTimeRange switch
        {
            "24 Hours" => 1,
            "7 Days" => 7,
            "30 Days" => 30,
            "90 Days" => 90,
            _ => 365
        };

        var fromUtc = DateTime.UtcNow.AddDays(-days);
        string uid = SelectedDrive.DriveUid;
        IReadOnlyList<StorageHealthSnapshotRecord> rows;
        try
        {
            rows = await _historyRepo.GetStorageHealthHistoryAsync(uid, fromUtc, DateTime.UtcNow.AddMinutes(5));
        }
        catch (Exception)
        {
            if (version == _selectionVersion) SummaryText = "Drive history unavailable. Retry refresh.";
            return;
        }
        if (version != _selectionVersion || SelectedDrive?.DriveUid != uid) return;
        foreach (var r in rows) Snapshots.Add(r);
        SnapshotCount = rows.Count;
        _historyLoaded = true;
        UpdateHistorySummary();

        if (rows.Count == 0)
        {
            LastChangeText = "N/A";
            return;
        }

        var first = rows[0];
        var latest = rows[^1];
        LastChangeText = latest.CapturedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

        var comp = DriveIdentityResolver.BuildComparisonTable(rows.Count > 1 ? first : null, latest);
        foreach (var c in comp) ComparisonRows.Add(c);

        var tempValues = rows.Select(r => r.TemperatureC).ToList();
        var tempTimes = rows.Select(r => r.CapturedUtc.ToLocalTime()).ToList();
        TemperatureHistoryTimestamps = tempTimes;
        TemperatureHistorySeries = tempValues.Any(v => v.HasValue)
            ? [new ChartSeries("Drive Temp (°C)", Color.FromRgb(56, 189, 248), tempValues)]
            : [];
    }

    [RelayCommand]
    private void AcknowledgeSelectedWarning()
    {
        if (SelectedWarning is null) return;
        _coordinator.EarlyWarningEngine.Acknowledge(SelectedWarning.DedupKey);
        WarningActionNotice = $"Acknowledged: {SelectedWarning.ComponentName}";
    }

    [RelayCommand]
    private void SnoozeSelectedWarning()
    {
        if (SelectedWarning is null) return;
        _coordinator.EarlyWarningEngine.Snooze(SelectedWarning.DedupKey, TimeSpan.FromHours(4));
        WarningActionNotice = $"Snoozed for 4 hours: {SelectedWarning.ComponentName}";
    }

    [RelayCommand]
    private void ClearResolvedWarnings()
    {
        _coordinator.EarlyWarningEngine.ClearResolved(ActiveStorageWarnings.Select(w => w.DedupKey));
        WarningActionNotice = "Cleared resolved warning states.";
    }
}

public sealed partial class CrashAnalyzerViewModel : ModuleViewModelBase
{
    private readonly TelemetryCoordinator _coordinator;
    private readonly ICrashEventCorrelator _correlator;
    private readonly LocalizationService _localization;

    public override string ModuleKey => "crash-analyzer";
    public override string Title => _localization.Get("Page.crash-analyzer.Title");
    public override string Subtitle => _localization.Get("Page.crash-analyzer.Subtitle");

    public ObservableCollection<CrashIncidentRecord> Incidents { get; } = [];
    public ObservableCollection<BlackBoxFrame> SelectedPreIncidentFrames { get; } = [];

    public int[] WindowOptionsMinutes { get; } = [5, 10, 15, 30];

    [ObservableProperty] private CrashIncidentRecord? _selectedIncident;
    [ObservableProperty] private int _blackBoxWindowMinutes = 10;
    [ObservableProperty] private int _bufferedFramesCount;
    [ObservableProperty] private string _recorderStatusText = "Black Box active (rolling RAM buffer).";
    [ObservableProperty] private string _incidentStatusText = "Click Scan Event Logs to correlate Windows incidents.";
    [ObservableProperty] private string _exportIncidentStatusText = string.Empty;
    [ObservableProperty] private IReadOnlyList<ChartSeries> _preIncidentChartSeries = [];
    [ObservableProperty] private IReadOnlyList<DateTime> _preIncidentChartTimestamps = [];

    private readonly ISettingsService? _settingsService;

    public CrashAnalyzerViewModel(
        TelemetryCoordinator coordinator,
        ICrashEventCorrelator correlator,
        LocalizationService localization,
        ISettingsService? settingsService = null)
    {
        _coordinator = coordinator;
        _correlator = correlator;
        _localization = localization;
        _settingsService = settingsService;
        _localization.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Subtitle));
            UpdateRecorderStatus();
            if (_lastScan is not null) UpdateScanSummary(_lastScan);
        };
        UpdateRecorderStatus();
    }

    private IncidentScan? _lastScan;

    private void UpdateScanSummary(IncidentScan scan)
    {
        string title = _localization.Get(scan.Complete ? "Crash.RecentLogs" : "Crash.PartialLogs");
        var channels = scan.Channels.Select(c => c.Failure is not null ? c.Description
            : string.Format(_localization.Get("Crash.ChannelCount"), c.Channel, c.Matches));
        IncidentStatusText = string.Join(" · ", channels.Prepend(title));
    }

    partial void OnBlackBoxWindowMinutesChanged(int value)
    {
        _coordinator.BlackBox.WindowMinutes = value;
        UpdateRecorderStatus();
    }

    partial void OnSelectedIncidentChanged(CrashIncidentRecord? value)
    {
        SelectedPreIncidentFrames.Clear();
        if (value is null)
        {
            PreIncidentChartSeries = [];
            PreIncidentChartTimestamps = [];
            return;
        }
        foreach (var f in value.PreIncidentFrames)
            SelectedPreIncidentFrames.Add(f);

        PreIncidentChartTimestamps = value.PreIncidentFrames.Select(f => f.TimestampUtc.ToLocalTime()).ToList();
        var cpuTemps = value.PreIncidentFrames.Select(f => f.CpuTempC).ToList();
        var gpuTemps = value.PreIncidentFrames.Select(f => f.GpuTempC).ToList();
        var series = new List<ChartSeries>();
        if (cpuTemps.Any(v => v.HasValue))
            series.Add(new ChartSeries("CPU °C", Color.FromRgb(251, 146, 60), cpuTemps));
        if (gpuTemps.Any(v => v.HasValue))
            series.Add(new ChartSeries("GPU °C", Color.FromRgb(56, 189, 248), gpuTemps));
        PreIncidentChartSeries = series;
    }

    public override Task OnActivatedAsync()
    {
        UpdateRecorderStatus();
        return ScanEventLogsAsync();
    }

    [RelayCommand]
    private async Task ScanEventLogsAsync()
    {
        UpdateRecorderStatus();
        _lastScan = null;
        IncidentStatusText = "Reading System and Application logs…";
        var scan = await Task.Run(() => _correlator.Scan(_coordinator.BlackBox, lookbackDays: 14, maxEvents: 40));
        Incidents.Clear();
        foreach (var inc in scan.Incidents) Incidents.Add(inc);
        SelectedIncident = Incidents.FirstOrDefault();
        _lastScan = scan;
        UpdateScanSummary(scan);
    }

    [RelayCommand]
    private void ClearBlackBox()
    {
        _coordinator.BlackBox.Clear();
        UpdateRecorderStatus();
    }

    [RelayCommand]
    private async Task ExportIncidentJsonAsync()
    {
        if (SelectedIncident is null)
        {
            ExportIncidentStatusText = _localization.Get("Crash.SelectFirst");
            return;
        }
        string dir = _settingsService?.Current.DefaultExportDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "CoreVeyX", "Reports");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"CoreVeyX-Incident-{SelectedIncident.OccurredUtc:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
        string json = IncidentExport.Serialize(SelectedIncident, _settingsService?.Current.RedactSensitiveIdentifiersInExports ?? true);
        await File.WriteAllTextAsync(path, json);
        ExportIncidentStatusText = string.Format(_localization.Get("Crash.ExportedFile"), Path.GetFileName(path));
    }

    private void UpdateRecorderStatus()
    {
        BufferedFramesCount = _coordinator.BlackBox.FrameCount;
        RecorderStatusText = string.Format(_localization.Get("Crash.FrameStatus"), BufferedFramesCount,
            _coordinator.BlackBox.WindowMinutes, _localization.Get("Crash.SessionNote"));
    }
}

public sealed partial class PcInspectionViewModel : ModuleViewModelBase
{
    private readonly TelemetryCoordinator _coordinator;
    private readonly ICrashEventCorrelator _correlator;
    private readonly ISettingsService _settingsService;
    private readonly LocalizationService _localization;

    private ManualHardwareCheckState _manualState = new();

    public override string ModuleKey => "pc-inspection";
    public override string Title => _localization.Get("Page.pc-inspection.Title");
    public override string Subtitle => _localization.Get("Page.pc-inspection.Subtitle");

    public ObservableCollection<InspectionComponentResult> Components { get; } = [];
    public InspectionMode[] ModeOptions { get; } = Enum.GetValues<InspectionMode>();

    [ObservableProperty] private InspectionMode _selectedMode = InspectionMode.QuickReadOnly;
    [ObservableProperty] private PcInspectionReport? _latestReport;
    [ObservableProperty] private string _overallVerdictText = "Ready — click Start Inspection for a read-only hardware check.";
    [ObservableProperty] private string _coverageSummaryText = "0 checks completed";
    [ObservableProperty] private string _exportStatusText = string.Empty;
    [ObservableProperty] private bool _hideSerialNumbers = true;
    [ObservableProperty] private bool _hideComputerName = true;
    [ObservableProperty] private bool _hideUsernamesAndPaths = true;

    public PcInspectionViewModel(
        TelemetryCoordinator coordinator,
        ICrashEventCorrelator correlator,
        ISettingsService settingsService,
        LocalizationService localization)
    {
        _coordinator = coordinator;
        _correlator = correlator;
        _settingsService = settingsService;
        _localization = localization;
        _localization.LanguageChanged += (_, _) => { OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(Subtitle)); };
    }

    private InspectionSession? _session;
    [ObservableProperty] private string _exportPreview = string.Empty;

    partial void OnHideComputerNameChanged(bool value) => RebuildReport();
    partial void OnHideSerialNumbersChanged(bool value) => RebuildReport();
    partial void OnHideUsernamesAndPathsChanged(bool value) => RebuildReport();
    partial void OnSelectedModeChanged(InspectionMode value) => RebuildReport();

    [RelayCommand]
    private async Task StartInspectionAsync()
    {
        OverallVerdictText = "Running read-only hardware inspection...";
        var incidentsTask = Task.Run(() => _correlator.Scan(_coordinator.BlackBox, lookbackDays: 14, maxEvents: 25));
        var secTask = Task.Run(() => PlatformSecurityProbe.Probe());
        await Task.WhenAll(incidentsTask, secTask);
        _session = new InspectionSession(_coordinator.LatestSnapshot, _coordinator.LatestInventory,
            _coordinator.LatestEarlyWarnings, incidentsTask.Result.Incidents, SelectedMode, secTask.Result, DateTime.UtcNow, incidentsTask.Result);
        RebuildReport();
    }

    public void RecordManualCheckResult(string checkKey, InspectionComponentStatus status, string notes)
    {
        _manualState = checkKey switch
        {
            "display" => _manualState with { DisplayPixels = status, DisplayNotes = notes },
            "keyboard" => _manualState with { Keyboard = status, KeyboardNotes = notes },
            "mouse" => _manualState with { Mouse = status, MouseNotes = notes },
            "audio" => _manualState with { AudioOutput = status, AudioNotes = notes },
            "mic" => _manualState with { Microphone = status, MicrophoneNotes = notes },
            "webcam" => _manualState with { Webcam = status, WebcamNotes = notes },
            "usb" => _manualState with { UsbPorts = status, UsbNotes = notes },
            _ => _manualState
        };
        if (LatestReport is not null)
            RebuildReport();
    }

    private void RebuildReport()
    {
        if (_session is null) return;
        var privacy = new InspectionPrivacyOptions
        {
            HideSerialNumbers = HideSerialNumbers,
            HideComputerName = HideComputerName,
            HideUsernamesAndPaths = HideUsernamesAndPaths,
            HideNetworkAddresses = true
        };

        var report = _session.Review(_manualState, privacy, SelectedMode);
        ExportPreview = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true,
            Encoder = global::System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        LatestReport = report;
        OverallVerdictText = $"[{report.OverallStatus.ToString().ToUpperInvariant()}] {report.OverallSummary}";
        CoverageSummaryText = string.Format(_localization.Get("Inspect.Coverage"), report.ChecksCompleted, report.ChecksUnavailable, report.ChecksRequiringManualConfirmation);
        Components.Clear();
        foreach (var c in report.Components) Components.Add(c);
    }

    [RelayCommand]
    private async Task ExportPdfAsync()
    {
        if (LatestReport is null) await StartInspectionAsync();
        if (LatestReport is null) return;
        string dir = _settingsService.Current.DefaultExportDirectory;
        Directory.CreateDirectory(dir);
        string lang = _localization.CurrentLanguageCode;
        string path = Path.Combine(dir, $"CoreVeyX-Inspection-{LatestReport.InspectionId}-{lang}.pdf");
        try
        {
            var (_, shaped) = await UnicodeInspectionPdfExporter.ExportA4PdfAsync(path, LatestReport, lang);
            ExportStatusText = shaped ? $"Unicode A4 PDF exported: {Path.GetFileName(path)}" : $"PDF exported: {Path.GetFileName(path)}";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            ExportStatusText = lang.StartsWith("bn", StringComparison.OrdinalIgnoreCase)
                ? "বাংলা পিডিএফ যাচাই করা যায়নি। ইউনিকোড HTML রপ্তানি করুন।"
                : $"PDF export failed. {ex.Message} Use HTML export for Unicode text.";
        }
    }

    [RelayCommand]
    private async Task ExportHtmlAsync()
    {
        if (LatestReport is null) await StartInspectionAsync();
        if (LatestReport is null) return;
        string dir = _settingsService.Current.DefaultExportDirectory;
        Directory.CreateDirectory(dir);
        string lang = _localization.CurrentLanguageCode;
        string path = Path.Combine(dir, $"CoreVeyX-Inspection-{LatestReport.InspectionId}-{lang}.html");
        await InspectionPdfReportWriter.ExportHtmlAsync(path, LatestReport, languageCode: lang);
        ExportStatusText = $"HTML exported: {Path.GetFileName(path)}";
    }

    [RelayCommand]
    private async Task ExportJsonAsync()
    {
        if (LatestReport is null) await StartInspectionAsync();
        if (LatestReport is null) return;
        string dir = _settingsService.Current.DefaultExportDirectory;
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"CoreVeyX-Inspection-{LatestReport.InspectionId}.json");
        await InspectionPdfReportWriter.ExportJsonAsync(path, LatestReport);
        ExportStatusText = $"JSON exported: {Path.GetFileName(path)}";
    }

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        if (LatestReport is null) await StartInspectionAsync();
        if (LatestReport is null) return;
        string dir = _settingsService.Current.DefaultExportDirectory;
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"CoreVeyX-Inspection-{LatestReport.InspectionId}.csv");
        await InspectionPdfReportWriter.ExportCsvAsync(path, LatestReport);
        ExportStatusText = $"CSV exported: {Path.GetFileName(path)}";
    }
}
