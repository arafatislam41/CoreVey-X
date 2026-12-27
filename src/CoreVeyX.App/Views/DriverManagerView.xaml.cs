using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using CoreVeyX.App.ViewModels;
using CoreVeyX.Core.Drivers;
using CoreVeyX.Core.Models;

namespace CoreVeyX.App.Views;

public partial class DriverManagerView : UserControl
{
    public DriverManagerView()
    {
        InitializeComponent();
    }

    private DriverManagerViewModel? Vm => DataContext as DriverManagerViewModel;

    private string L(string key, params object?[] args) => Vm!.Text(key, args);

    private async void OnCheckOnlineClick(object sender, RoutedEventArgs e)
    {
        if (Vm is not { CanStartBatchOperation: true } vm) return;
        if (MessageBox.Show(L("Ui.ConfirmOnline", SdiTorrentCatalogParser.OfficialUpdateTorrentUrl),
                L("RefreshIndexBtn"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            await vm.RefreshIndexCommand.ExecuteAsync(null);
    }

    private async void OnIndexDownloadClick(object sender, RoutedEventArgs e)
    {
        if (Vm is not { CanStartBatchOperation: true, PendingIndexOffer: { } offer } vm) return;
        string details = L("Ui.ConfirmIndex", offer.Revision, offer.IndexFileCount,
            DriverDisplayFormatting.FormatIecBytes(offer.PayloadBytes)) + Environment.NewLine + L("Consent.Peers");
        var choice = MessageBox.Show(details, L("Ui.DownloadScan"), MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No);
        await vm.ConfirmIndexDownloadAsync(offer, choice == MessageBoxResult.Yes);
    }

    private async void OnImportPacksClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L("Pick") };
        if (dlg.ShowDialog() == true && Vm is not null)
            await Vm.ImportLocalDriverPacksAsync(dlg.FolderName);
    }

    private async void OnDownloadSelectedClick(object sender, RoutedEventArgs e)
    {
        await RunBatchActionAsync(prepareForInstall: false);
    }

    private async void OnDownloadAndInstallClick(object sender, RoutedEventArgs e)
    {
        await RunBatchActionAsync(prepareForInstall: true);
    }

    private async void OnResumeQueueClick(object sender, RoutedEventArgs e)
    {
        if (Vm is { HasRecoverableQueue: true }) await RunBatchActionAsync(false, true);
    }

    private async Task RunBatchActionAsync(bool prepareForInstall, bool recovering = false)
    {
        if (Vm is null) return;
        var selected = recovering ? Vm.RecoveredSelection() : Vm.GetAllSelectedDrivers();
        if (selected.Count == 0)
        {
            MessageBox.Show(L("Select"), Vm!.Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var plan = Vm.BuildBatchPlanForSelection(selected);
        var sb = new StringBuilder();
        if (recovering) sb.AppendLine(L("Resume"));
        sb.AppendLine(prepareForInstall
            ? L("Plan.Install", plan.SelectedDriverCount)
            : L("Plan.Download", plan.SelectedDriverCount));
        sb.AppendLine();
        sb.AppendLine(L("Plan.Selected", plan.SelectedDriverCount));
        sb.AppendLine(L("Plan.Packs", plan.UniquePackageCount, plan.CachedPackageCount));
        sb.AppendLine(L("Plan.Size", DriverDisplayFormatting.FormatIecBytes(plan.TotalUniqueDownloadBytes)));
        sb.AppendLine(L("Plan.Required", DriverDisplayFormatting.FormatIecBytes(plan.EstimatedRequiredTempDiskBytes)));
        if (plan.AvailableDiskBytes >= 0)
            sb.AppendLine(L("Plan.Free", DriverDisplayFormatting.FormatIecBytes(plan.AvailableDiskBytes)));

        if (!plan.HasSufficientDiskSpace)
        {
            MessageBox.Show(sb.ToString() + L("Plan.Low"),
                L("Plan.LowTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        sb.AppendLine();
        sb.AppendLine(L("Plan.Devices"));
        foreach (var d in selected.Take(12))
            sb.AppendLine($"  - {d.Device.DeviceName}: {d.Device.DriverVersion ?? "None"} → {d.AvailablePackage?.Version ?? "N/A"} [{d.StatusDisplay}]");
        if (selected.Count > 12)
            sb.AppendLine(L("Plan.More", selected.Count - 12));

        // List every distinct package source, even when the device preview is shortened.
        sb.AppendLine();
        foreach (var package in selected.Select(d => d.AvailablePackage).OfType<DriverIndexEntry>()
                     .DistinctBy(p => (p.DriverPackName, p.SourceName, p.DownloadUrl, p.ExpectedSha256, p.RequiresPeerToPeerTransfer)))
            sb.AppendLine(Vm.DescribePackageSource(package));

        if (plan.IncludesManualReviewDrivers)
            sb.AppendLine(L("Plan.Review"));
        if (plan.IncludesHighRiskDrivers)
            sb.AppendLine(L("Plan.Risk"));
        if (prepareForInstall && plan.IncludesDisplayDriver)
            sb.AppendLine(L("Plan.Display"));
        if (prepareForInstall && plan.IncludesNetworkDriver)
            sb.AppendLine(L("Plan.Network"));

        sb.AppendLine();
        sb.AppendLine(prepareForInstall
            ? L("Consent.Prepare")
            : L("Consent.Download"));
        if (selected.Any(d => d.AvailablePackage?.RequiresPeerToPeerTransfer == true))
            sb.AppendLine(L("Consent.Peers"));

        var confirm = MessageBox.Show(
            sb.ToString(),
            prepareForInstall ? L("Consent.InstallTitle") : L("Consent.DownloadTitle"),
            MessageBoxButton.YesNo,
            plan.IncludesHighRiskDrivers || plan.IncludesManualReviewDrivers ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No);

        if (confirm != MessageBoxResult.Yes) return;

        await Vm.StartBatchDownloadAsync(selected, prepareForInstall, userExplicitlyConsentedP2p: true);
    }

    private void OnRowActionClick(object sender, RoutedEventArgs e)
    {
        if (Vm is null || sender is not FrameworkElement fe || fe.DataContext is not DriverEvaluationResult item)
            return;

        Vm.SelectedDriver = item;
        if (item.Status == DriverStatus.ReviewRequired)
        {
            Vm.IsTechnicalDetailsExpanded = true;
            return;
        }

        item.IsSelectedForInstall = true;
        Vm.IsTechnicalDetailsExpanded = true;
    }

    private async void OnInstallVerifiedClick(object sender, RoutedEventArgs e)
    {
        if (Vm is null || Vm.ReadyToInstallItems.Count == 0) return;
        var approved = Vm.ReadyToInstallItems.Select(row => (Row: row, Inf: row.StagedInfPath)).ToArray();
        bool hasHighRisk = approved.Any(item => item.Row.Evaluation.IsHighRisk);
        string targets = string.Join("\n", approved.Select(item =>
            $"{item.Row.DeviceName} · {item.Row.Evaluation.Device.DeviceInstanceId} → {item.Row.Evaluation.AvailablePackage?.Version}" +
            (item.Row.Evaluation.IsHighRisk ? L("Consent.Risk") : "")));
        var confirm = MessageBox.Show(
            L("Consent.Install", targets),
            L("Consent.VerifiedTitle"),
            MessageBoxButton.YesNo,
            hasHighRisk ? MessageBoxImage.Warning : MessageBoxImage.Question);
        if (confirm == MessageBoxResult.Yes)
            await Vm.InstallVerifiedDriversAsync(approved, highRiskConfirmed: hasHighRisk);
    }

    private void OnCopyDeviceInfoClick(object sender, RoutedEventArgs e)
    {
        if (Vm?.SelectedDriver is null) return;
        var d = Vm.SelectedDriver;
        string text = $"{d.Device.DeviceName}\r\nInstalled: {d.Device.DriverVersion ?? "None"} ({d.InstalledDateDisplay})\r\nAvailable: {d.AvailablePackage?.Version ?? "N/A"} ({d.AvailableDateDisplay})\r\nStatus: {d.StatusDisplay}\r\nReason: {d.RecommendationReason}";
        Clipboard.SetText(text);
    }

    private void OnCopyHwidsClick(object sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        Clipboard.SetText(Vm.SelectedHardwareIdsText);
    }

    private async void OnRestoreBackupClick(object sender, RoutedEventArgs e)
    {
        if (Vm?.SelectedBackup is null) return;
        var approved = Vm.SelectedBackup;
        var confirm = MessageBox.Show(
            L("Consent.Restore", approved.DeviceName, approved.Version, approved.DeviceInstanceId),
            L("Consent.RestoreTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm == MessageBoxResult.Yes && ReferenceEquals(approved, Vm.SelectedBackup))
            await Vm.RestoreApprovedBackupAsync(approved);
    }

    private void OnCleanTempCacheClick(object sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var c = MessageBox.Show(L("Consent.Temp", Vm.CacheAudit.TemporaryDisplay),
            L("Ui.CleanTemporaryFiles"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (c == MessageBoxResult.Yes) Vm.ExecuteCleanTemporaryFiles();
    }

    private void OnRemoveDuplicateCacheClick(object sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var c = MessageBox.Show(L("Consent.Duplicate", Vm.CacheAudit.DuplicateDisplay),
            L("Ui.RemoveVerifiedDuplicates"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (c == MessageBoxResult.Yes) Vm.ExecuteRemoveVerifiedDuplicates();
    }

    private void OnClearDownloadCacheClick(object sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var c = MessageBox.Show(L("Consent.Cache", Vm.CacheSizeDisplay),
            L("Ui.ClearDownloadCache"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (c == MessageBoxResult.Yes) Vm.ExecuteClearAllDownloadCache();
    }

    private async void OnDeleteBackupClick(object sender, RoutedEventArgs e)
    {
        if (Vm?.SelectedBackup is null) return;
        var confirm = MessageBox.Show(
            L("Consent.Delete", Vm.SelectedBackup.BackupId, Vm.SelectedBackup.DeviceName),
            L("Consent.DeleteTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
            await Vm.DeleteSelectedBackupCommand.ExecuteAsync(null);
    }
}
