using CommunityToolkit.Mvvm.ComponentModel;
using CoreVeyX.Core.Drivers;
using CoreVeyX.Core.Models;

namespace CoreVeyX.App.ViewModels;

public sealed partial class DriverDownloadQueueRow : ObservableObject
{
    public string QueueId { get; } = Guid.NewGuid().ToString("N")[..10];
    public DriverEvaluationResult Evaluation { get; }
    public string PackageIdentityKey { get; }
    public string DeviceName => Evaluation.Device.DeviceName;
    public string DriverPackName { get; }
    public long PackageSizeBytes { get; }
    public string PackageSizeDisplay => IsCached ? string.Format(Core.Localization.LocalizationCatalog.Get("Drivers.CachedSize", Evaluation.DisplayLanguage), DriverDisplayFormatting.FormatIecBytes(PackageSizeBytes)) : DriverDisplayFormatting.FormatIecBytes(PackageSizeBytes);

    [ObservableProperty] private bool _isCached;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private DriverQueueItemState _state = DriverQueueItemState.Queued;
    [ObservableProperty] private string? _stagedInfPath;
    [ObservableProperty] private DriverSignatureVerificationResult? _signatureVerification;
    [ObservableProperty] private string _detailMessage = "Waiting in queue";

    public string StateDisplay => Core.Localization.LocalizationCatalog.Get("Drivers.Queue." + State, Evaluation.DisplayLanguage);
    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(StateDisplay));
        OnPropertyChanged(nameof(PackageSizeDisplay));
    }

    public bool CanRemove => State is DriverQueueItemState.Queued or DriverQueueItemState.Failed or DriverQueueItemState.Cancelled or DriverQueueItemState.Completed or DriverQueueItemState.Staged or DriverQueueItemState.Installed or DriverQueueItemState.AlreadyCurrent or DriverQueueItemState.Skipped;
    public bool CanRetry => State is DriverQueueItemState.Failed or DriverQueueItemState.Cancelled;

    partial void OnStateChanged(DriverQueueItemState value)
    {
        OnPropertyChanged(nameof(StateDisplay));
        OnPropertyChanged(nameof(CanRemove));
        OnPropertyChanged(nameof(CanRetry));
    }

    partial void OnIsCachedChanged(bool value) => OnPropertyChanged(nameof(PackageSizeDisplay));

    public DriverDownloadQueueRow(DriverEvaluationResult evaluation, string packageIdentityKey, string driverPackName, long packageSizeBytes, bool isCached)
    {
        Evaluation = evaluation;
        PackageIdentityKey = packageIdentityKey;
        DriverPackName = driverPackName;
        PackageSizeBytes = packageSizeBytes;
        _isCached = isCached;
        _detailMessage = Core.Localization.LocalizationCatalog.Get("Drivers.Wait", evaluation.DisplayLanguage);
    }
}
