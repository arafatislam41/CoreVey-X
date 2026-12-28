using System.Collections.Concurrent;
using System.Text.Json;
using CoreVeyX.App.ViewModels;
using CoreVeyX.Core.Drivers;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Services;
using Xunit;

namespace CoreVeyX.Tests;

public sealed partial class PhaseThreeReviewTests
{
    private static readonly TimeSpan TimeoutLimit = TimeSpan.FromSeconds(8);

    [Theory]
    [InlineData("  OEM-Alpha  ", "OEM-Alpha")]
    [InlineData("OEM-Alpha", "  OEM-Alpha  ")]
    [InlineData(" OEM-Alpha ", "\toem-alpha ")]
    public void R08_OemSpecificityGuardTrimsProvidersAndIgnoresPlaceholders(string installed, string provider)
    {
        string[] ids = [@"PCI\VEN_1969&DEV_E0B1&SUBSYS_55121043&REV_10"];
        var device = Device with { DriverProvider = installed, DriverVersion = "2.0.0.1", HardwareIds = ids };
        var local = Package with { Provider = provider, PackageId = "Alpha", Version = "2.2.0.1", HardwareIds = ids };
        var other = local with { Provider = "OEM-Beta", PackageId = "Beta", Version = "2.9.0.1" };
        var matcher = new DriverMatchingService();
        foreach (var pair in new[] { new[] { local, other }, new[] { other, local } })
        {
            var row = Assert.Single(matcher.EvaluateInventory([device], pair, isIndexAvailable: true).Results);
            Assert.Same(local, row.AvailablePackage);
            Assert.Equal(DriverStatus.RecommendedUpdate, row.Status);
        }
        Assert.False(DriverCompatibilityEvaluator.IsBlockedByOemSpecificityGuard(device, local, DriverMatchTier.HardwareIdSubsystem));
        Assert.True(DriverCompatibilityEvaluator.IsBlockedByOemSpecificityGuard(device, other, DriverMatchTier.HardwareIdSubsystem));
    }

    [Theory]
    [InlineData(" Unknown ")]
    [InlineData("n/a")]
    [InlineData(" (UNKNOWN) ")]
    [InlineData("  mICROSOFT  ")]
    public void R08_ProviderSpellingDoesNotCreateAnOem(string installed)
    {
        string[] ids = [@"PCI\VEN_1969&DEV_E0B1&SUBSYS_55121043"];
        var device = Device with { DriverProvider = installed, HardwareIds = ids };
        var entry = Package with { HardwareIds = ids };
        var matcher = new DriverMatchingService();
        DriverStatus Evaluate(InstalledDriverDevice d) =>
            Assert.Single(matcher.EvaluateInventory([d], [entry], isIndexAvailable: true).Results).Status;
        Assert.Equal(Evaluate(device with { DriverProvider = null }), Evaluate(device));
        Assert.False(DriverCompatibilityEvaluator.IsBlockedByOemSpecificityGuard(device, entry, DriverMatchTier.HardwareIdSubsystem));
    }

    private sealed class Staging : IDriverDownloadService, IDriverSignatureVerifier
    {
        public Action<IProgress<DriverDownloadProgress>>? OnDownload { get; init; }
        public Action? OnVerification { get; init; }
        public Func<CancellationToken, Task>? SecondRequest { get; init; }
        public bool RefuseSecond { get; init; }
        public int Requests { get; private set; }

        public async Task<(bool Success, string? StagedPath, string Message)> DownloadOrStagePackageAsync(
            DriverIndexEntry entry, string cacheDirectory, bool userApprovedDownload, bool allowPeerToPeerOptIn,
            IProgress<DriverDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Requests++;
            OnDownload?.Invoke(progress!);
            if (Requests == 2 && SecondRequest is not null) await SecondRequest(cancellationToken);
            if (Requests == 2 && RefuseSecond) return (false, null, "refused");
            Directory.CreateDirectory(cacheDirectory);
            string path = Path.Combine(cacheDirectory, entry.PackageId + ".inf");
            File.WriteAllText(path, "[Version]");
            return (true, path, "synthetic");
        }

        public DriverSignatureVerificationResult VerifyStagedPackage(string directory, string inf)
        {
            OnVerification?.Invoke();
            return new(true, true, true, "Fixture", "synthetic");
        }

        public long GetCacheSizeBytes(string directory) => 0;
        public void ClearCache(string directory) => throw new InvalidOperationException("Unexpected cache deletion");
    }

    private static DriverEvaluationResult Selection(string id, bool peer = false) => new()
    {
        Device = Device with { DeviceInstanceId = id },
        AvailablePackage = peer ? Package : Package with
        {
            PackageId = id, DriverPackName = $"DP_{id}_27351.7z", RequiresPeerToPeerTransfer = false,
            DownloadUrl = $"https://example.invalid/{id}.7z", ExpectedSha256 = Digest
        },
        Status = DriverStatus.UpdateAvailable
    };

    private static DriverDownloadProgress Halfway => new("Alpha", 10, 20, 500, null, "half");

    private sealed class QueuedContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<Action> _pending = new();
        public override void Post(SendOrPostCallback callback, object? state) => _pending.Add(() => callback(state));
        public void Drain()
        {
            while (_pending.TryTake(out var action)) action();
        }

        public Task RunAsync(Func<Task> start) => Task.Run(() =>
        {
            var previous = Current;
            try
            {
                SetSynchronizationContext(this);
                var task = start();
                while (!task.IsCompleted)
                {
                    if (!_pending.TryTake(out var action, TimeoutLimit))
                        throw new TimeoutException("No pending dispatcher callback.");
                    action();
                }
                Drain();
                return task;
            }
            finally { SetSynchronizationContext(previous); }
        });

        public void Dispose() => _pending.Dispose();
    }

    [Fact]
    public async Task R09_StaleProgressNeverRegressesVerifyingOrTerminalStates_QueuedContext()
    {
        using var context = new QueuedContext();
        DriverManagerViewModel vm = null!;
        (DriverQueueItemState Op, DriverQueueItemState Row)? duringVerification = null;
        var staging = new Staging
        {
            OnDownload = progress => progress.Report(Halfway),
            OnVerification = () =>
            {
                context.Drain();
                duringVerification = (vm.ActiveOperationState, vm.DownloadQueue.Single().State);
            }
        };
        vm = Manager(staging, staging);
        await context.RunAsync(() => vm.StartBatchDownloadAsync([Selection("Alpha")], false, true));
        Assert.Equal((DriverQueueItemState.Verifying, DriverQueueItemState.Verifying), duringVerification);
        Assert.Equal(DriverQueueItemState.Completed, vm.ActiveOperationState);
        Assert.Equal(DriverQueueItemState.Completed, Assert.Single(vm.DownloadQueue).State);
    }

    [Fact]
    public async Task R09_PriorPackAndPriorBatchCannotOverwriteCurrentProgress()
    {
        using var context = new QueuedContext();
        var earlier = new List<IProgress<DriverDownloadProgress>>();
        var values = new List<double>();
        DriverManagerViewModel vm = null!;
        var staging = new Staging
        {
            OnDownload = current =>
            {
                current.Report(Halfway);
                foreach (var old in earlier) old.Report(Halfway with { BytesReceived = 19 });
                context.Drain();
                values.Add(vm.DownloadProgressPercent);
                earlier.Add(current);
            }
        };
        vm = Manager(staging, staging);
        await context.RunAsync(() => vm.StartBatchDownloadAsync([Selection("Alpha"), Selection("Beta")], false, true));
        await context.RunAsync(() => vm.StartBatchDownloadAsync([Selection("Gamma")], false, true));
        Assert.Equal(new[] { 50d, 50d, 50d }, values);
        Assert.Equal(DriverQueueItemState.Completed, vm.ActiveOperationState);
        Assert.Empty(vm.ReadyToInstallItems);
    }

    [Fact]
    public async Task R09_PeerVerificationDoesNotRegressToDownloading()
    {
        using var context = new QueuedContext();
        Directory.CreateDirectory(Cache);
        File.WriteAllBytes(Catalog, Fixture());
        _peers.ExpectPackage = true;
        var vm = Manager();
        DriverQueueItemState? during = null;
        _peers.BeforeReply = progress =>
        {
            var verifying = new SdiTorrentTransferProgress(SdiTorrentTransferState.Verifying, 20, 20, 100, 0, 0, null, 1, 1, 0, "verify");
            progress!.Report(verifying);
            progress.Report(verifying with { State = SdiTorrentTransferState.Downloading, PercentComplete = 50 });
            context.Drain();
            during = vm.ActiveOperationState;
        };
        await context.RunAsync(() => vm.StartBatchDownloadAsync([Selection("Alpha", true)], false, true));
        Assert.Equal(DriverQueueItemState.Verifying, during);
        Assert.Equal(DriverQueueItemState.Failed, vm.ActiveOperationState);
        Assert.Equal(100d, vm.DownloadProgressPercent);
        Assert.Empty(_transport.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R09_InFlightHeadlessProgressNeverOverwritesTerminalStates(bool peer)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var seen = new ConcurrentQueue<DriverQueueItemState>();
        bool callbackTimedOut = false;
        bool enteredInTime = false;
        var staging = new Staging
        {
            OnDownload = progress =>
            {
                progress.Report(Halfway);
                enteredInTime = entered.Wait(TimeoutLimit);
            }
        };
        if (peer)
        {
            Directory.CreateDirectory(Cache);
            File.WriteAllBytes(Catalog, Fixture());
            _peers.ExpectPackage = true;
            _peers.BeforeReply = progress =>
            {
                progress!.Report(new(SdiTorrentTransferState.Downloading, 10, 20, 50, 500, 0, null, 1, 1, 0, "half"));
                enteredInTime = entered.Wait(TimeoutLimit);
            };
        }
        var vm = Manager(staging, staging);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.DownloadProgressPercent) && vm.DownloadProgressPercent == 50)
            {
                entered.Set();
                callbackTimedOut = !release.Wait(TimeoutLimit);
            }
            if (args.PropertyName == nameof(vm.ActiveOperationState)) seen.Enqueue(vm.ActiveOperationState);
        };
        await Task.Run(async () =>
        {
            Assert.Null(SynchronizationContext.Current);
            Task batch;
            try
            {
                // The mock returns synchronously with progress still inside its setter.
                // Phase exit must yield until that callback has drained.
                batch = vm.StartBatchDownloadAsync([Selection("Alpha", peer)], false, true);
            }
            finally { release.Set(); }
            await batch.WaitAsync(TimeoutLimit);
        });
        Assert.True(enteredInTime);
        Assert.False(callbackTimedOut);
        Assert.Contains(DriverQueueItemState.Downloading, seen);
        var terminal = peer ? DriverQueueItemState.Failed : DriverQueueItemState.Completed;
        Assert.Equal(terminal, vm.ActiveOperationState);
        Assert.Equal(terminal, Assert.Single(vm.DownloadQueue).State);
        Assert.DoesNotContain(DriverQueueItemState.Downloading, seen.SkipWhile(s => s != terminal));
        Assert.False(vm.IsTransferActive);
        Assert.True(vm.CanStartBatchOperation);
        Assert.Empty(_transport.Requests);
    }

    [Fact]
    public async Task R10_PartialFailureKeepsVerifiedSelectionUntilExplicitDismissal()
    {
        var staging = new Staging { RefuseSecond = true };
        var vm = Manager(staging, staging);
        await vm.StartBatchDownloadAsync([Selection("Alpha"), Selection("Beta")], true, true);
        Assert.Equal(DriverQueueItemState.Failed, vm.ActiveOperationState);
        Assert.True(vm.ShowReadyToInstallPanel);
        var first = Assert.Single(vm.ReadyToInstallItems);
        var queue = Path.Combine(Cache, "driver_queue_state.json");
        Assert.Contains(DriverDownloadQueuePersistence.LoadQueue(queue), x => x.LastState == DriverQueueItemState.ReadyToInstall);
        vm.CancelReadyToInstallCommand.Execute(null);
        Assert.False(vm.ShowReadyToInstallPanel);
        Assert.Empty(vm.ReadyToInstallItems);
        Assert.Equal(DriverQueueItemState.Completed, first.State);
        Assert.True(File.Exists(first.StagedInfPath));
        Assert.Equal(DriverQueueItemState.Failed, Assert.Single(DriverDownloadQueuePersistence.LoadQueue(queue)).LastState);
    }

    [Fact]
    public async Task R10_MidBatchCancellationClearsReadyItemsAndPersistedConsent()
    {
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staging = new Staging
        {
            SecondRequest = token =>
            {
                second.SetResult();
                return Task.Delay(TimeoutLimit, token);
            }
        };
        var vm = Manager(staging, staging);
        var task = vm.StartBatchDownloadAsync([Selection("Alpha"), Selection("Beta")], true, true);
        await second.Task.WaitAsync(TimeoutLimit);
        var first = Assert.Single(vm.ReadyToInstallItems);
        vm.CancelActiveOperationCommand.Execute(null);
        await task.WaitAsync(TimeoutLimit);

        Assert.Equal(DriverQueueItemState.Cancelled, vm.ActiveOperationState);
        Assert.True(vm.CanStartBatchOperation);
        Assert.False(vm.ShowReadyToInstallPanel);
        Assert.Empty(vm.ReadyToInstallItems);
        Assert.Equal(DriverQueueItemState.Completed, first.State);
        Assert.True(File.Exists(first.StagedInfPath));
        Assert.Equal(vm.Text("Downloaded", "Fixture"), first.DetailMessage);
        Assert.Equal(DriverQueueItemState.Cancelled, vm.DownloadQueue[1].State);
        Assert.Equal(vm.Text("Queue.Cancelled"), vm.DownloadQueue[1].DetailMessage);
        string queue = Path.Combine(Cache, "driver_queue_state.json");
        using var snapshot = JsonDocument.Parse(File.ReadAllText(queue));
        Assert.Empty(snapshot.RootElement.GetProperty(nameof(PersistedDriverQueueState.Items)).EnumerateArray());
        Assert.Empty(DriverDownloadQueuePersistence.LoadQueue(queue));

        await vm.StartBatchDownloadAsync([Selection("Beta")], true, true);
        Assert.True(vm.ShowReadyToInstallPanel);
        Assert.Equal("Beta", Assert.Single(vm.ReadyToInstallItems).Evaluation.AvailablePackage!.PackageId);
        Assert.Empty(_transport.Requests);
    }
}
