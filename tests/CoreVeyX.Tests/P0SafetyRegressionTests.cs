using System.IO;
using System.IO.Compression;
using System.Text.Json;
using CoreVeyX.Core.Diagnostics;
using CoreVeyX.Core.Drivers;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Services;
using CoreVeyX.Infrastructure.Drivers;
using CoreVeyX.Infrastructure.Persistence;
using CoreVeyX.Infrastructure.Suite;
using CoreVeyX.Setup;
using Xunit;

namespace CoreVeyX.Tests;

// Every filesystem target is unique to one case. No installers, device tools or workers run.
public sealed class P0SafetyRegressionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("CVX-P0-").FullName;
    private string Target => Path.Combine(root, "app");
    private string Manifest => Path.Combine(Target, InstallerEngine.InstallManifestFileName);
    private string Settings => Path.Combine(root, "settings.json");

    private static MemoryStream Payload(string version, string? extra = null)
    {
        var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            foreach (string? file in new[] { "CoreVeyX.exe", "LICENSE", "THIRD_PARTY_LICENSES.txt",
                "tools/smartmontools/smartctl.exe", "Data/SdiIndexes/test.bin", extra })
            {
                if (file is null) continue;
                using var writer = new StreamWriter(zip.CreateEntry(file).Open());
                writer.Write(version);
            }
        }
        buffer.Position = 0;
        return buffer;
    }

    private void Deploy(string version, string? extra = null, Action<string>? hook = null, bool repair = false)
    {
        using var stream = Payload(version, extra);
        InstallerEngine.DeployArchiveTransactional(stream, Target,
            selfExePath: repair ? Path.Combine(Target, "Uninstall-CoreVeyX.exe") : null, beforeCommitHook: hook);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F01_UpgradeAndSelfRepairPreserveUnknownFilesAndRemoveOnlyObsoleteOwnedFiles(bool repair)
    {
        Deploy("v1", "obsolete.dll");
        string note = Path.Combine(Target, "tools", "notes.txt");
        File.WriteAllText(note, "mine");
        Deploy("v2", repair: repair);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(Target, "CoreVeyX.exe")));
        Assert.False(File.Exists(Path.Combine(Target, "obsolete.dll")));
        Assert.Equal("mine", File.ReadAllText(note));
        Assert.DoesNotContain("notes.txt", File.ReadAllText(Manifest));
        await InstallerEngine.UninstallAsync(Target, false, false);
        Assert.Equal("mine", File.ReadAllText(note));
    }

    [Theory]
    [InlineData("portable.mode")]
    [InlineData("data/settings.json")]
    [InlineData("Data/history.db")]
    public async Task F01_PortableAndMixedProfilesRefuseDeploymentAndRemoval(string relative)
    {
        Deploy("original");
        string marker = Path.Combine(Target, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        File.WriteAllText(marker, "profile");
        Assert.Throws<InvalidOperationException>(() => Deploy("replacement"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => InstallerEngine.UninstallAsync(Target, false, false));
        Assert.Equal("profile", File.ReadAllText(marker));
        Assert.Equal("original", File.ReadAllText(Path.Combine(Target, "CoreVeyX.exe")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F01_PortableUpgradeAndRepairKeepTheEntireSeededProfile(bool repair)
    {
        Deploy("original");
        foreach (var relative in new[] { "portable.mode", "data/settings.json", "data/history.db", "data/history.db-wal", "notes.txt" })
            File.WriteAllText(Path.Combine(Target, relative), "seed:" + relative);
        var seeded = Directory.GetFiles(Target, "*", SearchOption.AllDirectories)
            .ToDictionary(file => file, File.ReadAllBytes);
        Assert.Throws<InvalidOperationException>(() => Deploy("replacement", repair: repair));
        Assert.Equal(seeded.Count, Directory.GetFiles(Target, "*", SearchOption.AllDirectories).Length);
        foreach (var (file, contents) in seeded) Assert.Equal(contents, File.ReadAllBytes(file));
    }

    [Fact]
    public void F01_CollisionAndPartialCommitFailureLeaveOldFilesAndManifestIntact()
    {
        Deploy("original");
        string note = Path.Combine(Target, "notes.txt");
        File.WriteAllText(note, "mine");
        var manifest = File.ReadAllBytes(Manifest);
        Assert.Throws<IOException>(() => Deploy("replacement", "notes.txt"));
        Assert.ThrowsAny<IOException>(() => Deploy("replacement", "zz-last.dll",
            dir => File.Delete(Path.Combine(dir, "zz-last.dll"))));
        Assert.Equal("mine", File.ReadAllText(note));
        Assert.Equal("original", File.ReadAllText(Path.Combine(Target, "CoreVeyX.exe")));
        Assert.Equal(manifest, File.ReadAllBytes(Manifest));
        Assert.Empty(Directory.GetDirectories(root, ".cvx_*"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"AppName":"CoreVey X","Version":"1","Files":[]}""")]
    [InlineData("""{"AppName":"Other","Version":"1","Files":["CoreVeyX.exe"]}""")]
    [InlineData("""{"AppName":"CoreVey X","Version":"1","Files":["CoreVeyX.exe","../notes"]}""")]
    [InlineData("""{"AppName":"CoreVey X","Version":"1","Files":["CoreVeyX.exe","Data/settings.json"]}""")]
    public async Task F02_RefuseBadOwnershipBeforeAnySideEffect(string? json)
    {
        Deploy("old");
        if (json is null) File.Delete(Manifest);
        else File.WriteAllText(Manifest, json);
        string note = Path.Combine(Target, "notes");
        File.WriteAllText(note, "protected");
        int calls = 0;
        var error = await Record.ExceptionAsync(() => InstallerEngine.UninstallAsync(Target, false, true,
            unregisterInstallation: _ => calls++));
        Assert.True(error is InvalidDataException or InvalidOperationException);
        Assert.Equal(0, calls);
        Assert.Equal("protected", File.ReadAllText(note));
        Assert.Equal("old", File.ReadAllText(Path.Combine(Target, "CoreVeyX.exe")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F02_ValidatedLegacyManifestOnlyOwnsListedFiles(bool upgrade)
    {
        Directory.CreateDirectory(Target);
        string old = Path.Combine(Target, LegacyProfile.Launcher);
        string note = Path.Combine(Target, "notes");
        File.WriteAllText(old, "old");
        File.WriteAllText(note, "mine");
        File.WriteAllText(Path.Combine(Target, InstallerEngine.LegacyInstallManifestFileName),
            JsonSerializer.Serialize(new { AppName = LegacyProfile.DisplayName, Version = "1.4.1", Files = new[] { LegacyProfile.Launcher } }));
        if (upgrade) Deploy("v2");
        await InstallerEngine.UninstallAsync(Target, false, false);
        Assert.False(File.Exists(old));
        Assert.Equal("mine", File.ReadAllText(note));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F03_ProfileCleanupIsOptInAndInjectable(bool unregister)
    {
        Deploy("version");
        var links = (from place in new[] { "Desktop", "Programs" }
                     from name in new[] { "CoreVey X.lnk", LegacyProfile.Shortcut }
                     select Path.Combine(root, place, name)).ToArray();
        foreach (var link in links)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            File.WriteAllText(link, "sentinel");
        }
        var calls = new List<string>();
        await InstallerEngine.UninstallAsync(Target, false, unregister, unregisterInstallation: directory =>
        {
            calls.Add(directory);
            foreach (string link in links)
                InstallerEngine.RemoveOwnedShortcut(link, directory, path => path == links[0]
                    ? Path.Combine(Target, "CoreVeyX.exe") : Path.Combine(root, "elsewhere", LegacyProfile.Launcher));
        });
        Assert.Equal(unregister ? [Target] : Array.Empty<string>(), calls.ToArray());
        Assert.Equal(!unregister, File.Exists(links[0]));
        Assert.All(links.Skip(unregister ? 1 : 0), link => Assert.Equal("sentinel", File.ReadAllText(link)));
    }

    [Theory]
    [InlineData(DiagnosticToolKind.CpuStressTest)]
    [InlineData(DiagnosticToolKind.GpuStressTest)]
    [InlineData(DiagnosticToolKind.VramTester)]
    [InlineData(DiagnosticToolKind.CpuBenchmark)]
    [InlineData(DiagnosticToolKind.GpuBenchmark)]
    [InlineData(DiagnosticToolKind.MemoryBenchmark)]
    [InlineData(DiagnosticToolKind.RamTester)]
    public void F04_FreshEnvelopeCannotHideALostRequiredTemperature(DiagnosticToolKind tool)
    {
        var policy = new SafetyPolicyConfig();
        var pre = SafetySupervisorEvaluator.EvaluatePreCheck(new SafetyPreCheckContext
        {
            Tool = tool, CurrentCpuTempC = 52, CurrentGpuTempC = 48, CurrentVramTempC = 50,
            RequestedDurationSeconds = 300, TotalSystemRamMb = 16384, AvailableSystemRamMb = 12000,
            DedicatedGpuVramMb = 8192
        }, policy);
        Assert.True(pre.IsAllowed);
        var good = new SafetyLiveTelemetry
        {
            Tool = tool, ElapsedSeconds = 40, EffectiveMaxDurationSeconds = 300,
            CpuTempC = 52, GpuTempC = 48, VramTempC = 50, RequiredTemperatures = pre.RequiredTemperatures
        };
        Assert.False(SafetySupervisorEvaluator.EvaluateLiveSafety(good, policy).ShouldAbort);
        bool cpu = tool is DiagnosticToolKind.CpuStressTest or DiagnosticToolKind.CpuBenchmark or
            DiagnosticToolKind.RamTester or DiagnosticToolKind.MemoryBenchmark;
        var lost = cpu ? good with { CpuTempC = null } : good with { GpuTempC = null };
        Assert.True(SafetySupervisorEvaluator.EvaluateLiveSafety(lost, policy).ShouldAbort);
        var invalid = cpu ? good with { CpuTempC = double.NaN } : good with { GpuTempC = double.NegativeInfinity };
        Assert.True(SafetySupervisorEvaluator.EvaluateLiveSafety(invalid, policy).ShouldAbort);
        if (!cpu)
            Assert.True(SafetySupervisorEvaluator.EvaluateLiveSafety(good with { VramTempC = null }, policy).ShouldAbort);
    }

    [Fact]
    public void F04_ExplicitRestrictedAdmissionIsDistinctFromLossDuringRun()
    {
        var policy = new SafetyPolicyConfig { AllowConservativeFallbackWithoutCpuTemp = true };
        var pre = SafetySupervisorEvaluator.EvaluatePreCheck(new SafetyPreCheckContext
            { Tool = DiagnosticToolKind.CpuStressTest, RequestedDurationSeconds = 90 }, policy);
        Assert.True(pre.IsAllowed);
        Assert.True(pre.EffectiveMaxDurationSeconds <= 30 && pre.EffectiveMaxIntensityPercent <= 50);
        var live = new SafetyLiveTelemetry { Tool = DiagnosticToolKind.CpuStressTest,
            RequiredTemperatures = pre.RequiredTemperatures, EffectiveMaxDurationSeconds = pre.EffectiveMaxDurationSeconds };
        Assert.False(SafetySupervisorEvaluator.EvaluateLiveSafety(live, policy).ShouldAbort);
        Assert.True(SafetySupervisorEvaluator.EvaluateLiveSafety(live with { RequiredTemperatures = null }, policy).ShouldAbort);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F04_WatchdogTerminatesSimulatedWorkerOnSensorLossOrProviderFailure(bool providerFailed)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int polls = 0;
        var stops = new List<string>();
        await SafetySupervisorService.RunWatchdogAsync(() => false, () =>
        {
            if (++polls == 2 && providerFailed) throw new IOException("Disconnected");
            return SafetySupervisorEvaluator.EvaluateLiveSafety(new SafetyLiveTelemetry
            {
                Tool = DiagnosticToolKind.CpuStressTest, RequiredTemperatures = ThermalChannels.Cpu,
                EffectiveMaxDurationSeconds = 300, ElapsedSeconds = 40, CpuTempC = polls == 1 ? 52 : null
            }, new());
        }, stops.Add, timeout.Token);
        Assert.Equal(2, polls);
        Assert.Contains(providerFailed ? "monitoring failed" : "temperature sensor lost", Assert.Single(stops));
    }

    [Fact]
    public async Task F04_MissingSensorStopsAnIdleContainedChildWithoutRunningAWorkload()
    {
        // No commands are written to this process. /d disables any Command Processor AutoRun.
        using var job = new Win32JobObject();
        using var idle = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = "/d /q", UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = root
        })!;
        try
        {
            Assert.True(job.TryAssignProcess(idle));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await SafetySupervisorService.RunWatchdogAsync(() => idle.HasExited, () =>
                SafetySupervisorEvaluator.EvaluateLiveSafety(new SafetyLiveTelemetry
                {
                    Tool = DiagnosticToolKind.GpuStressTest, RequiredTemperatures = ThermalChannels.Gpu,
                    EffectiveMaxDurationSeconds = 300, ElapsedSeconds = 40, GpuTempC = null
                }, new()), _ => job.TerminateAll(1), timeout.Token);
            await idle.WaitForExitAsync(timeout.Token);
            Assert.Equal(1, idle.ExitCode);
        }
        finally
        {
            idle.StandardInput.Close();
            if (!idle.HasExited) idle.Kill();
        }
    }

    [Fact]
    public void F05_AllGpuCommandsRetainTheAdmittedIdentityAcrossWorkerSerialization()
    {
        var card = new GpuAdapterDescriptor { Name = "Twin", AdapterIndex = 1, AdapterLuid = 0x123400005678L };
        var command = new DiagnosticWorkerCommand
        {
            GpuBenchmark = new() { AdapterIndex = 0 }, GpuStress = new() { AdapterIndex = 0 },
            VramTest = new() { AdapterIndex = 0 }
        };
        var bound = SafetySupervisorService.EnforceSafeCommandBounds(command,
            new SafetyPreCheckResult { EffectiveMaxDurationSeconds = 30, SafeVramAllocationLimitMb = 512 }, card);
        var received = JsonSerializer.Deserialize<DiagnosticWorkerCommand>(JsonSerializer.Serialize(bound))!;
        Assert.Equal((card.AdapterIndex, card.AdapterLuid), (received.GpuBenchmark!.AdapterIndex, received.GpuBenchmark.AdapterLuid));
        Assert.Equal((card.AdapterIndex, card.AdapterLuid), (received.GpuStress!.AdapterIndex, received.GpuStress.AdapterLuid));
        Assert.Equal((card.AdapterIndex, card.AdapterLuid), (received.VramTest!.AdapterIndex, received.VramTest.AdapterLuid));
    }

    [Fact]
    public void F05_OnlyTheSelectedAdapterCanProtectItsWorkload()
    {
        var card = new GpuAdapterDescriptor { Name = "Twin", AdapterIndex = 1, AdapterLuid = 43 };
        var cool = new GpuMetrics { Name = "Twin", Index = 0, AdapterLuid = 42, TemperatureC = 37 };
        var hot = cool with { Index = 1, TemperatureC = 94, AdapterLuid = 43 };
        var snapshot = new HardwareSnapshot { Gpus = [cool, hot] };
        var supervisor = new SafetySupervisorService(null!, null!);
        var admission = supervisor.EvaluatePreCheck(DiagnosticToolKind.GpuStressTest,
            snapshot with { TimestampUtc = DateTime.UtcNow }, 300, selectedGpu: card);
        Assert.False(admission.IsAllowed);
        Assert.Contains("94", admission.HardBlockReason);
        Assert.Same(hot, SafetySupervisorService.MatchGpuAdapterStrict(snapshot, card));
        Assert.Same(hot, SafetySupervisorService.MatchGpuAdapterStrict(snapshot with { Gpus = [hot, cool] }, card));
        Assert.Null(SafetySupervisorService.MatchGpuAdapterStrict(snapshot with { Gpus = [cool] }, card));
        Assert.Null(SafetySupervisorService.MatchGpuAdapterStrict(snapshot with { Gpus = [hot, hot] }, card));
        Assert.Null(SafetySupervisorService.MatchGpuAdapterStrict(snapshot, card with { AdapterLuid = null }));
        Assert.True(SafetySupervisorEvaluator.EvaluateLiveSafety(new SafetyLiveTelemetry
            { Tool = DiagnosticToolKind.GpuStressTest, GpuTempC = 37, SelectedAdapterLost = true }, new()).IsDeviceLost);
    }

    private sealed class DriverFakes(string mode) : IDriverInventoryService, IDriverSignatureVerifier, IDriverBackupService
    {
        internal readonly List<string> Calls = [];
        internal readonly InstalledDriverDevice Target = new()
        {
            DeviceInstanceId = @"PCI\Twin\1", HardwareIds = [@"PCI\Twin"], DeviceName = "Twin",
            DriverVersion = "1.0", InfFileName = "oem1.inf", DriverProvider = "Test",
            HasDriverInstalled = true, IsInboxMicrosoftDriver = false, IsPresent = true
        };
        internal DriverBackupRecord? Saved;
        private int scans;

        public Task<IReadOnlyList<InstalledDriverDevice>> EnumerateDevicesAsync(
            bool includeHiddenDevices = false, CancellationToken cancellationToken = default)
        {
            var target = mode switch
            {
                "removed" => Target with { IsPresent = false },
                "changed" when scans > 0 => Target with { DriverVersion = "1.5" },
                "afterStage" when scans > 1 => Target with { DriverVersion = "1.6" },
                _ => Target
            };
            scans++;
            return Task.FromResult<IReadOnlyList<InstalledDriverDevice>>(
                [mode == "duplicate" ? Target : Target with { DeviceInstanceId = @"PCI\Twin\2" }, target]);
        }

        public DriverSignatureVerificationResult VerifyStagedPackage(string stagedDirectory, string infRelativePath)
            => new(true, true, true, "Test", "OK");

        public Task<(bool Success, DriverBackupRecord? Record, string Message)> BackupDriverAsync(
            InstalledDriverDevice device, string backupRootDirectory, CancellationToken cancellationToken = default)
        {
            Calls.Add("backup:" + device.DeviceInstanceId);
            if (mode == "throw") throw new IOException("Test backup error");
            Directory.CreateDirectory(backupRootDirectory);
            File.WriteAllText(Path.Combine(backupRootDirectory, "original.inf"), "test");
            Saved = new DriverBackupRecord
            {
                DeviceInstanceId = mode == "other" ? "other" : device.DeviceInstanceId,
                InfFileName = device.InfFileName!, Version = device.DriverVersion!, Provider = device.DriverProvider!,
                SizeBytes = 4, BackupDirectory = backupRootDirectory, IsRestorable = mode != "unrestorable"
            };
            return Task.FromResult<(bool, DriverBackupRecord?, string)>((mode != "backup", Saved, "test"));
        }

        public Task<bool> VerifyBackupIntegrityAsync(DriverBackupRecord backup, CancellationToken cancellationToken = default)
        {
            Calls.Add("verify");
            return Task.FromResult(mode != "integrity");
        }

        public Task<bool> DeleteBackupAsync(DriverBackupRecord backup, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException();

        internal DriverInstallationService Service(string path)
        {
            File.WriteAllText(Path.Combine(path, "selected.inf"), "test");
            return new DriverInstallationService(this, this, this,
                new SqliteDriverHistoryService(Path.Combine(path, "history.db")),
                elevatedPnpUtilRunner: (args, _) =>
                {
                    Calls.Add("stage:" + args);
                    return Task.FromResult((0, "staged"));
                },
                backupRoot: Path.Combine(path, "backup"),
                createRestorePoint: _ =>
                {
                    Calls.Add("restore point");
                    return Task.FromResult(mode != "denied");
                },
                applyDevice: (instanceId, inf, _) =>
                {
                    Calls.Add("apply:" + instanceId);
                    return Task.FromResult((3010, "test"));
                });
        }

        internal DriverInstallRequest Request(string path) => new(new DriverEvaluationResult
        {
            Device = Target, Status = DriverStatus.RecommendedUpdate,
            AvailablePackage = new DriverIndexEntry { Version = "2.0", Provider = "Test", InfRelativePath = "selected.inf" }
        }, path, true, true, mode != "declined");
    }

    [Fact]
    public async Task F06_F07_OnlyApprovedTwinReceivesInstallAndRestoreAfterVerifiedRecovery()
    {
        var fakes = new DriverFakes("success");
        var service = fakes.Service(root);
        var result = await service.InstallDriverAsync(fakes.Request(root));
        Assert.True(result.BackupCreated && result.RestorePointCreated && result.RestartRequired);
        var id = fakes.Target.DeviceInstanceId;
        Assert.Equal(new[] { "backup:" + id, "verify", "restore point",
            $"stage:/add-driver \"{Path.Combine(root, "selected.inf")}\"", "apply:" + id }, fakes.Calls);

        fakes.Calls.Clear();
        var backup = fakes.Saved!;
        await service.RestoreBackupAsync(backup, false);
        Assert.Empty(fakes.Calls);
        await service.RestoreBackupAsync(backup, true);
        Assert.Equal(new[] { "verify", $"stage:/add-driver \"{Path.Combine(backup.BackupDirectory, "original.inf")}\"",
            "apply:" + id }, fakes.Calls);
        fakes.Calls.Clear();
        File.WriteAllText(Path.Combine(backup.BackupDirectory, "second.inf"), "test");
        var blocked = await service.RestoreBackupAsync(backup, true);
        Assert.Equal(DriverInstallOutcomeState.BlockedBySecurity, blocked.Outcome);
        Assert.Empty(fakes.Calls);
    }

    [Fact]
    public async Task F06_DeviceChangedDuringStagingNeverReceivesAnApply()
    {
        var fakes = new DriverFakes("afterStage");
        var result = await fakes.Service(root).InstallDriverAsync(fakes.Request(root));
        Assert.Equal(DriverInstallOutcomeState.Failed, result.Outcome);
        Assert.Single(fakes.Calls, c => c.StartsWith("stage:"));
        Assert.DoesNotContain(fakes.Calls, c => c.StartsWith("apply:"));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("denied")]
    public async Task F06_F07_BatchProtectionBelongsOnlyToApprovedDevicesAndOneOperation(string mode)
    {
        var fakes = new DriverFakes(mode);
        var service = fakes.Service(root);
        var first = fakes.Request(root);
        var other = fakes.Target with { DeviceInstanceId = @"PCI\Twin\2" };
        var second = first with { Evaluation = first.Evaluation with { Device = other } };
        var results = new List<DriverInstallHistoryRecord>();
        await foreach (var result in service.InstallBatchAsync([first, second with { UserExplicitlyConfirmed = false }, second]))
            results.Add(result);
        Assert.Equal(3, results.Count);
        Assert.Equal(DriverInstallOutcomeState.CancelledByUser, results[1].Outcome);
        Assert.Single(fakes.Calls, c => c == "restore point");
        Assert.Equal(new[] { "backup:" + fakes.Target.DeviceInstanceId, "backup:" + other.DeviceInstanceId },
            fakes.Calls.Where(c => c.StartsWith("backup:")));
        if (mode == "success")
        {
            Assert.True(results[0].RestorePointCreated && results[2].RestorePointCreated);
            Assert.Equal(new[] { "apply:" + fakes.Target.DeviceInstanceId, "apply:" + other.DeviceInstanceId },
                fakes.Calls.Where(c => c.StartsWith("apply:")));
        }
        else Assert.DoesNotContain(fakes.Calls, c => c.StartsWith("stage:") || c.StartsWith("apply:"));

        fakes.Calls.Clear();
        await foreach (var result in service.InstallBatchAsync([first])) Assert.Equal(first.Evaluation.Device.DeviceInstanceId, result.DeviceInstanceId);
        Assert.Single(fakes.Calls, c => c == "restore point");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task F07_BackupIntegrityRequiresOneUsableInfAndAccurateContents(int count)
    {
        for (int i = 0; i < count; i++) File.WriteAllText(Path.Combine(root, $"{i}.inf"), "[Version]");
        File.WriteAllText(Path.Combine(root, "data.bin"), "original");
        var hash = DriverBackupService.ComputeDirectorySha256(root, out var size);
        var backup = new DriverBackupRecord { BackupDirectory = root, SizeBytes = size, ManifestSha256 = hash };
        var service = new DriverBackupService();
        Assert.Equal(count == 1, await service.VerifyBackupIntegrityAsync(backup));
        File.WriteAllText(Path.Combine(root, "data.bin"), "modified");
        Assert.False(await service.VerifyBackupIntegrityAsync(backup));
    }

    [Theory]
    [InlineData("declined")]
    [InlineData("duplicate")]
    [InlineData("removed")]
    [InlineData("changed")]
    [InlineData("backup")]
    [InlineData("throw")]
    [InlineData("other")]
    [InlineData("integrity")]
    [InlineData("unrestorable")]
    [InlineData("denied")]
    public async Task F06_F07_NoStagingOrApplyingWithoutConsentStableDeviceAndRequestedRecovery(string mode)
    {
        var fakes = new DriverFakes(mode);
        var result = await fakes.Service(root).InstallDriverAsync(fakes.Request(root));
        Assert.DoesNotContain(fakes.Calls, c => c.StartsWith("stage:") || c.StartsWith("apply:"));
        Assert.Equal(mode is "denied" or "changed", result.BackupCreated);
        Assert.Equal(mode == "changed", result.RestorePointCreated);
        if (mode is "declined" or "removed" or "duplicate") Assert.Empty(fakes.Calls);
        else if (mode != "changed") Assert.Equal(DriverInstallOutcomeState.BlockedBySecurity, result.Outcome);
    }

    private static void AssertOffline(AppSettings settings)
    {
        Assert.False(settings.AutomaticUpdateChecksEnabled);
        Assert.False(settings.AutomaticDownloadEnabled);
        Assert.True(settings.NetworkReviewRequired && settings.MaskSerialNumbersInUi && settings.RedactSensitiveIdentifiersInExports);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("""{"LanguageCode":"bn","AutomaticUpdateChecksEnabled":""")]
    [InlineData("[]")]
    [InlineData("{}")]
    public async Task F08_DamagedSettingsSurviveLoadAndAutosaveByteForByte(string text)
    {
        File.WriteAllText(Settings, text);
        var original = File.ReadAllBytes(Settings);
        var service = new JsonSettingsService(Settings);
        var recovered = await service.LoadAsync();
        AssertOffline(recovered);
        Assert.Equal(original, File.ReadAllBytes(Settings));
        await service.SaveAsync(recovered);
        var saved = Assert.Single(Directory.GetFiles(root, "settings.json.corrupt-*"));
        Assert.Equal(original, File.ReadAllBytes(saved));
        AssertOffline(await new JsonSettingsService(Settings).LoadAsync());
    }

    [Fact]
    public async Task F08_LastKnownGoodPreferencesRecoverOfflineWithoutReplacingBackup()
    {
        var service = new JsonSettingsService(Settings);
        await service.SaveAsync(new AppSettings { LanguageCode = "bn", AutomaticUpdateChecksEnabled = true });
        var good = File.ReadAllBytes(Settings);
        await service.SaveAsync(new AppSettings { LanguageCode = "en" });
        File.WriteAllBytes(Settings, [0xff, 0x01]);
        var recovered = await service.LoadAsync();
        AssertOffline(recovered);
        Assert.Equal("bn", recovered.LanguageCode);
        await service.SaveAsync(recovered);
        Assert.Equal(good, File.ReadAllBytes(Settings + ".bak"));
    }

    [Fact]
    public async Task F08_PartialSettingsKeepAvailableValuesWithoutAssumingConsent()
    {
        File.WriteAllText(Settings, """{"LanguageCode":"bn","PollingIntervalMs":3100}""");
        var service = new JsonSettingsService(Settings);
        var settings = await service.LoadAsync();
        Assert.Equal("bn", settings.LanguageCode);
        Assert.Equal(3100, settings.PollingIntervalMs);
        AssertOffline(settings);
        settings.AutomaticUpdateChecksEnabled = true;
        await service.SaveAsync(settings);
        AssertOffline(await service.LoadAsync());
        settings.NetworkReviewRequired = false;
        settings.AutomaticUpdateChecksEnabled = true;
        await service.SaveAsync(settings);
        Assert.True((await service.LoadAsync()).AutomaticUpdateChecksEnabled);
    }

    [Fact]
    public async Task F08_LockedAndCancelledReadsNeverOverwriteTheOriginal()
    {
        var service = new JsonSettingsService(Settings);
        await service.SaveAsync(new AppSettings { LanguageCode = "bn" });
        var good = File.ReadAllBytes(Settings);
        using (File.Open(Settings, FileMode.Open, FileAccess.Read, FileShare.None))
            AssertOffline(await service.LoadAsync());
        await Assert.ThrowsAsync<IOException>(() => service.SaveAsync(service.Current));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.LoadAsync(new CancellationToken(true)));
        Assert.Equal(good, File.ReadAllBytes(Settings));
        Assert.Equal("bn", (await service.LoadAsync()).LanguageCode);
    }

    public void Dispose()
    {
        var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "history.db"), Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,
            Cache = Microsoft.Data.Sqlite.SqliteCacheMode.Shared
        };
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(builder.ToString()))
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
        Directory.Delete(root, true);
    }
}
