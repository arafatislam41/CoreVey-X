using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using CoreVeyX.App.Services;
using CoreVeyX.Core.Diagnostics;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Services;

namespace CoreVeyX.App.ViewModels.Suite;

public sealed partial class ThermalThrottlingViewModel : ModuleViewModelBase
{
    private readonly IThermalThrottlingDetector _detector;
    private readonly IReportExportService _exportService;
    private readonly ISettingsService _settingsService;

    public override string ModuleKey => "throttling";
    public override string Title => "Thermal Throttling Detector";
    public override string Subtitle => "Confirmed hardware vs inferred thermal, power & current throttling diagnostics";

    [ObservableProperty] private string _statusSummary = "Evaluating thermal & power indicators...";
    [ObservableProperty] private HealthState _overallHealthState = HealthState.Unknown;
    [ObservableProperty] private string _cpuThrottleBadge = "Unknown";
    [ObservableProperty] private string _cpuProvenanceText = "None";
    [ObservableProperty] private string _gpuThrottleBadge = "Unknown";
    [ObservableProperty] private string _gpuProvenanceText = "None";
    [ObservableProperty] private string _cpuHeadroomDisplay = "N/A";
    [ObservableProperty] private string _cpuClockRatioDisplay = "N/A";
    [ObservableProperty] private string _gpuHeadroomDisplay = "N/A";
    [ObservableProperty] private string _idleProtectionDisplay = "Active";
    [ObservableProperty] private string _technicalExplanation = string.Empty;
    [ObservableProperty] private string _exportStatus = string.Empty;

    public ObservableCollection<KeyValueRow> CorrelationRows { get; } = [];
    public ObservableCollection<ThrottlingEventRecord> EventTimeline { get; } = [];

    public ThermalThrottlingViewModel(
        IThermalThrottlingDetector detector,
        IReportExportService exportService,
        ISettingsService settingsService,
        UiStateService uiState)
    {
        _detector = detector;
        _exportService = exportService;
        _settingsService = settingsService;
        AttachUiState(uiState, defaultTab: 0);
    }

    protected override void OnSnapshotUpdated(HardwareSnapshot snapshot, LiveTelemetryRingBuffer buffer, AppSettings settings)
    {
        ApplyThrottlingStatus(_detector.LatestStatus);
    }

    public override Task OnActivatedAsync()
    {
        ApplyThrottlingStatus(_detector.LatestStatus);
        return Task.CompletedTask;
    }

    private void ApplyThrottlingStatus(ThrottlingStatusSnapshot s)
    {
        bool cpuKnown = s.CpuTempC is > 0 and < 200, gpuKnown = s.GpuTempC is > 0 and < 200;
        bool cpuHot = s.CpuTempC >= s.CpuThermalLimitC, gpuHot = s.GpuTempC >= s.GpuThermalLimitC;
        StatusSummary = cpuHot || gpuHot ? "Thermal limit reached"
            : (!cpuKnown || !gpuKnown) && !s.AnyThrottlingActive ? "Incomplete thermal telemetry" : s.StatusSummary;
        OverallHealthState = (cpuHot || gpuHot || s.CpuThermalThrottling || s.GpuThermalThrottling)
            ? HealthState.Critical
            : ((s.CpuPowerThrottling || s.CpuCurrentThrottling || s.GpuPowerThrottling) ? HealthState.Warning : cpuKnown && gpuKnown ? HealthState.Healthy : HealthState.Unknown);

        CpuThrottleBadge = s.CpuThermalThrottling ? "THERMAL THROTTLING"
            : s.CpuPowerThrottling ? "POWER LIMIT"
            : s.CpuCurrentThrottling ? "CURRENT LIMIT"
            : !cpuKnown ? "Unknown" : cpuHot ? "HOT" : "Normal";
        CpuProvenanceText = s.CpuProvenance.ToString();

        GpuThrottleBadge = s.GpuThermalThrottling ? "THERMAL THROTTLING"
            : s.GpuPowerThrottling ? "POWER LIMIT"
            : !gpuKnown ? "Unknown" : gpuHot ? "HOT" : "Normal";
        GpuProvenanceText = s.GpuProvenance.ToString();

        CpuHeadroomDisplay = s.CpuHeadroomC.HasValue
            ? $"{s.CpuHeadroomC.Value:F1} °C ({FormatTemp(s.CpuTempC)} / {FormatTemp(s.CpuThermalLimitC)})"
            : "N/A (Requires CPU temp sensor)";
        CpuClockRatioDisplay = s.CpuClockRatioPercent.HasValue
            ? $"{s.CpuClockRatioPercent.Value:F1}% ({s.CpuEffectiveClockMhz:F0} / {s.CpuReportedClockMhz:F0} MHz)"
            : (s.CpuReportedClockMhz.HasValue ? $"{s.CpuReportedClockMhz.Value:F0} MHz (Effective N/A)" : "N/A");
        GpuHeadroomDisplay = s.GpuHeadroomC.HasValue
            ? $"{s.GpuHeadroomC.Value:F1} °C ({FormatTemp(s.GpuTempC)} / {FormatTemp(s.GpuThermalLimitC)})"
            : "N/A";
        IdleProtectionDisplay = s.IsIdleProtected
            ? "Active — Low load downclocking excluded from thermal throttling"
            : "Load Active — Full clock & thermal tracking active";
        TechnicalExplanation = s.TechnicalExplanation;

        var rows = new List<KeyValueRow>
        {
            new("CPU Thermal Throttling", CpuThrottleBadge, $"Provenance: {s.CpuProvenance}"),
            new("CPU Power / Current Limit", $"{(s.CpuPowerThrottling ? "Power Limit" : "No flag")} / {(s.CpuCurrentThrottling ? "Current Limit" : "No flag")}", $"Load: {FormatVal(s.CpuLoadPercent, "%", "F1")} · Power: {FormatVal(s.CpuPowerWatts, " W", "F1")}"),
            new("CPU Reported vs Effective Clock", CpuClockRatioDisplay, "Effective/Reported ratio drops sharply under clock stretching"),
            new("CPU Temperature & Headroom", FormatTemp(s.CpuTempC), CpuHeadroomDisplay),
            new("GPU Thermal / Power Throttling", $"{(GpuThrottleBadge)} / {(s.GpuPowerThrottling ? "POWER CAP" : "No flag")}", $"Provenance: {s.GpuProvenance}"),
            new("GPU Temperature & Clock", $"{FormatTemp(s.GpuTempC)} · {FormatVal(s.GpuClockMhz, " MHz", "F0")}", $"Load: {FormatVal(s.GpuLoadPercent, "%", "F1")} · Power: {FormatVal(s.GpuPowerWatts, " W", "F1")}"),
            new("Recorded Throttling Events", s.TotalEventsRecorded.ToString(), "Session timeline ring buffer")
        };

        SyncCollection(CorrelationRows, rows);
        SyncCollection(EventTimeline, s.RecentEvents);
    }

    [RelayCommand]
    private void ResetTimeline()
    {
        _detector.ResetHistory();
        ApplyThrottlingStatus(_detector.LatestStatus);
        ExportStatus = "Throttling event timeline cleared.";
    }

    [RelayCommand]
    private async Task ExportReportAsync()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export Thermal Throttling Diagnostics (HTML)",
            Filter = "HTML Report (*.html)|*.html",
            FileName = $"CoreVeyX_Throttling_{DateTime.Now:yyyyMMdd_HHmmss}.html"
        };
        if (dlg.ShowDialog() != true) return;

        var s = _detector.LatestStatus;
        var rec = new DiagnosticRunRecord
        {
            ToolKind = DiagnosticToolKind.ThermalThrottlingDetector,
            ToolDisplayName = Title,
            EngineName = "CoreVey X Thermal Throttling Detector",
            UpstreamAttribution = "LibreHardwareMonitor (MPL-2.0) + NVML explicit hardware throttle flags + idle-safe clock/thermal correlation.",
            CompletionReason = s.StatusSummary,
            PrimaryScoreLabel = "Throttling Events Recorded",
            PrimaryScoreValue = s.TotalEventsRecorded,
            PrimaryScoreUnit = "events",
            MaxCpuTempC = s.CpuTempC,
            MaxGpuTempC = s.GpuTempC,
            ThrottlingEventsDetected = s.TotalEventsRecorded,
            Metrics = CorrelationRows.Select(r => new DiagnosticMetricItem(r.Property, r.Value, "", "Live Status", r.Detail)).ToList(),
            Notes = s.TechnicalExplanation
        };
        await _exportService.ExportDiagnosticRunHtmlAsync(dlg.FileName, rec, null, _settingsService.Current.RedactSensitiveIdentifiersInExports);
        ExportStatus = $"Saved HTML report: {System.IO.Path.GetFileName(dlg.FileName)}";
    }
}
