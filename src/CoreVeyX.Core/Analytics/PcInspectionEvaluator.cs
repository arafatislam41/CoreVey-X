using System.Globalization;
using CoreVeyX.Core.Export;
using CoreVeyX.Core.Models;

namespace CoreVeyX.Core.Analytics;

/// <summary>
/// Read-only Used PC &amp; Laptop Inspection evaluator.
/// Never auto-runs stress tests or disk write benchmarks; never infers dual-channel solely from DIMM count;
/// never marks untested manual components as Pass; never reports a healthy overall verdict when critical storage failures exist.
/// </summary>
public static class PcInspectionEvaluator
{
    public static PcInspectionReport Evaluate(
        HardwareSnapshot snapshot,
        HardwareInventory inventory,
        IReadOnlyList<HardwareEarlyWarning>? activeWarnings = null,
        IReadOnlyList<CrashIncidentRecord>? recentIncidents = null,
        ManualHardwareCheckState? manualChecks = null,
        InspectionMode mode = InspectionMode.QuickReadOnly,
        InspectionPrivacyOptions? privacy = null,
        DateTime? nowUtc = null,
        SystemPlatformSecurityInfo? securityInfo = null, IncidentScan? scan = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(inventory);

        var priv = privacy ?? new InspectionPrivacyOptions();
        var manual = manualChecks ?? new ManualHardwareCheckState();
        var warnings = activeWarnings ?? [];
        var incidents = recentIncidents ?? [];
        DateTime now = nowUtc ?? DateTime.UtcNow;

        var components = new List<InspectionComponentResult>();
        var criticalProblems = new List<string>();
        var actions = new List<string>();

        // 1. Computer Identity & Age (never present estimated age as exact purchase date)
        string hostDisplay = priv.HideComputerName ? "[REDACTED]" : inventory.ComputerName;
        var age = snapshot.ComputerAge;
        components.Add(new InspectionComponentResult(
            "System Identity",
            $"{inventory.Manufacturer} {inventory.Model}".Trim(),
            InspectionComponentStatus.Pass,
            $"OS: {inventory.OsName} ({inventory.OsBuild}) · Firmware: {inventory.FirmwareBootMode}",
            [
                new("Computer Name", hostDisplay),
                new("Manufacturer / Model", $"{inventory.Manufacturer} {inventory.Model}".Trim()),
                new("Motherboard", $"{inventory.MotherboardManufacturer} {inventory.MotherboardProduct}".Trim()),
                new("BIOS Version / Date", $"{inventory.BiosVersion} ({inventory.BiosReleaseDate})"),
                new("Estimated Age (Not Purchase Date)", age.EstimatedAgeDisplay ?? "Unavailable", age.EvidenceSourceSummary)
            ],
            "Verify physical chassis condition and serial labels match seller disclosures."));

        // 1b. Platform Security (Windows Activation, TPM, Secure Boot)
        var sec = securityInfo ?? new SystemPlatformSecurityInfo();
        bool allSecUnavailable = sec.WindowsActivationStatus == "Unavailable" && sec.TpmStatus == "Unavailable" && sec.SecureBootStatus == "Unavailable";
        bool activationNeedsAttention = sec.WindowsActivationStatus.Contains("Unlicensed", StringComparison.OrdinalIgnoreCase)
                                     || sec.WindowsActivationStatus.Contains("Non-Genuine", StringComparison.OrdinalIgnoreCase)
                                     || sec.WindowsActivationStatus.Contains("Notification", StringComparison.OrdinalIgnoreCase);
        var secStatus = allSecUnavailable
            ? InspectionComponentStatus.NotAvailable
            : (activationNeedsAttention ? InspectionComponentStatus.Attention : InspectionComponentStatus.Pass);
        components.Add(new InspectionComponentResult(
            "Platform & Security",
            "Windows Activation, TPM & Secure Boot",
            secStatus,
            $"Activation: {sec.WindowsActivationStatus} · TPM: {sec.TpmStatus} · Secure Boot: {sec.SecureBootStatus}",
            [
                new("Windows Activation", sec.WindowsActivationStatus),
                new("TPM Status", sec.TpmStatus),
                new("UEFI Secure Boot", sec.SecureBootStatus)
            ],
            activationNeedsAttention
                ? "Verify genuine Windows license transfer before purchase."
                : "Confirm Secure Boot and TPM meet Windows 11 upgrade requirements if needed."));

        // 2. CPU Inspection
        bool cpuCrit = snapshot.Cpu.PackageTemperatureC is >= 95.0;
        bool cpuWarn = snapshot.Cpu.IsThermalThrottling == true || snapshot.Cpu.PackageTemperatureC is >= 85.0;
        var cpuStatus = cpuCrit ? InspectionComponentStatus.Critical : cpuWarn ? InspectionComponentStatus.Warning
            : snapshot.Cpu.PackageTemperatureC is > 0 and < 200 && !snapshot.IsSnapshotStale &&
              !string.IsNullOrWhiteSpace(snapshot.Cpu.Name) && !snapshot.Cpu.Name.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase)
                ? InspectionComponentStatus.Pass : InspectionComponentStatus.NotAvailable;
        components.Add(new InspectionComponentResult(
            "Processor (CPU)",
            snapshot.Cpu.Name,
            cpuStatus,
            $"Cores/Threads: {snapshot.Cpu.PhysicalCores}/{snapshot.Cpu.LogicalProcessors} · Temp: {(snapshot.Cpu.PackageTemperatureC.HasValue ? $"{snapshot.Cpu.PackageTemperatureC:F1}°C" : "N/A")} · Load: {(snapshot.Cpu.TotalLoadPercent.HasValue ? $"{snapshot.Cpu.TotalLoadPercent:F0}%" : "N/A")}",
            [
                new("Model", snapshot.Cpu.Name),
                new("Physical / Logical Cores", $"{snapshot.Cpu.PhysicalCores} / {snapshot.Cpu.LogicalProcessors}"),
                new("Package Temperature", snapshot.Cpu.PackageTemperatureC.HasValue ? $"{snapshot.Cpu.PackageTemperatureC:F1} °C" : "N/A (Standard Mode / Sensor Restricted)"),
                new("Thermal Throttling", snapshot.Cpu.ThermalThrottlingDisplay ?? "N/A")
            ],
            cpuWarn ? "Inspect CPU cooler and thermal paste." : cpuStatus == InspectionComponentStatus.Pass
                ? "CPU telemetry within normal read-only bounds." : "CPU thermal evidence is incomplete."));

        // 3. GPU Inspection (supports multiple GPUs)
        if (snapshot.Gpus.Count == 0)
        {
            components.Add(new InspectionComponentResult(
                "Graphics (GPU)", "No GPU Telemetry", InspectionComponentStatus.NotAvailable,
                "No GPU telemetry exposed.", [], "Verify Display Adapters in Device Manager."));
        }
        else
        {
            foreach (var gpu in snapshot.Gpus)
            {
                bool gWarn = gpu.TemperatureC is >= 88.0 || gpu.HotSpotTemperatureC is >= 105;
                bool gKnown = !snapshot.IsSnapshotStale && (gpu.TemperatureC is > 0 and < 200 || gpu.HotSpotTemperatureC is > 0 and < 200)
                    && !string.IsNullOrWhiteSpace(gpu.Name) && !gpu.Name.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase);
                components.Add(new InspectionComponentResult(
                    "Graphics (GPU)",
                    gpu.Name,
                    gWarn ? InspectionComponentStatus.Warning : gKnown ? InspectionComponentStatus.Pass : InspectionComponentStatus.NotAvailable,
                    $"Temp: {(gpu.TemperatureC.HasValue ? $"{gpu.TemperatureC:F1}°C" : "N/A")} · VRAM: {(gpu.VramTotalMb.HasValue ? $"{gpu.VramTotalMb:F0} MB" : "N/A")} · PCIe: {gpu.PcieLinkDisplay ?? "N/A"}",
                    [
                        new("Adapter", gpu.Name),
                        new("Dedicated VRAM", gpu.VramTotalMb.HasValue ? $"{gpu.VramTotalMb:F0} MB" : "N/A"),
                        new("Temperature", gpu.TemperatureC.HasValue ? $"{gpu.TemperatureC:F1} °C" : "N/A"),
                        new("PCIe Link", gpu.PcieLinkDisplay ?? "N/A"),
                        new("Driver / Source", gpu.TelemetrySource)
                    ],
                    gWarn ? "Check GPU fan and airflow." : gKnown ? "GPU detected cleanly." : "GPU thermal evidence is incomplete."));
            }
        }

        // 4. Memory Inspection (mixed RAM is informational only; never infer dual-channel solely from DIMM count)
        var dimms = inventory.MemoryModules ?? [];
        var distinctMfg = dimms.Select(m => m.Manufacturer).Where(x => !string.IsNullOrWhiteSpace(x) && x != "N/A").Distinct(StringComparer.OrdinalIgnoreCase).Count();
        bool mixedDimms = distinctMfg > 1;
        var ramStatus = snapshot.Ram.TotalPhysicalGb <= 0
            ? InspectionComponentStatus.NotAvailable
            : (mixedDimms ? InspectionComponentStatus.Attention : InspectionComponentStatus.Pass);
        components.Add(new InspectionComponentResult(
            "Memory (RAM)",
            $"{snapshot.Ram.TotalPhysicalGb:F1} GB Physical RAM",
            ramStatus,
            $"{dimms.Count} DIMM(s) detected · Used: {snapshot.Ram.UsedPhysicalGb:F1}/{snapshot.Ram.TotalPhysicalGb:F1} GB ({snapshot.Ram.UsagePercent:F0}%)" +
            (mixedDimms ? " · Mixed DIMM manufacturers (informational)" : ""),
            [
                new("Total Capacity", $"{snapshot.Ram.TotalPhysicalGb:F2} GB"),
                new("Detected Modules", dimms.Count > 0 ? $"{dimms.Count} module(s)" : "N/A"),
                new("Mixed Module Note", mixedDimms ? "Informational: mixed manufacturers detected (not a fault by itself)." : "Uniform or single module detected."),
                new("Channel Configuration", "Not inferred solely from DIMM count (verify in BIOS / Topology).")
            ],
            "Optional: run RAM Integrity Tester if stability concerns exist."));

        // 5. Storage Inspection (critical storage failure strictly prevents Pass overall verdict!)
        if (snapshot.StorageDrives.Count == 0)
        {
            components.Add(new InspectionComponentResult(
                "Storage", "No Drives Detected", InspectionComponentStatus.NotAvailable,
                "No physical drive SMART data available.", [], "Check storage controller / SMART access."));
        }
        else
        {
            foreach (var d in snapshot.StorageDrives)
            {
                var st = d.IsIdentityUnresolved ? InspectionComponentStatus.NotAvailable : d.HealthState switch
                {
                    HealthState.Critical => InspectionComponentStatus.Critical,
                    HealthState.Warning => InspectionComponentStatus.Warning,
                    HealthState.Healthy => InspectionComponentStatus.Pass,
                    _ => InspectionComponentStatus.NotAvailable
                };

                string serialVal = priv.HideSerialNumbers ? "[REDACTED]" : d.SerialNumber;
                string enduranceStr = d.MediaKind == StorageMediaKind.Hdd
                    ? "N/A (mechanical HDD)"
                    : (d.HealthRemainingPercent.HasValue ? $"{d.HealthRemainingPercent:F0}% remaining" : "N/A");

                if (st == InspectionComponentStatus.Critical)
                {
                    criticalProblems.Add($"Critical storage failure on {d.Model} (Reallocated: {d.ReallocatedSectors?.ToString() ?? "N/A"}, Pending: {d.PendingSectors?.ToString() ?? "N/A"}).");
                    actions.Add($"Back up data and plan replacement for {d.Model}; do NOT run write benchmarks on it.");
                }

                components.Add(new InspectionComponentResult(
                    "Storage Drive",
                    d.Model,
                    st,
                    $"{d.MediaKindLabel} · SMART: {d.HealthState} · Temp: {(d.TemperatureC.HasValue ? $"{d.TemperatureC:F0}°C" : "N/A")} · POH: {(d.PowerOnHours.HasValue ? $"{d.PowerOnHours:N0}h" : "N/A")}",
                    [
                        new("Model", d.Model),
                        new("Serial Number", serialVal),
                        new("Physical identity", d.IdentityState.ToString()),
                        new("SMART Status", d.HealthState.ToString()),
                        new("Power-On Hours / Cycles", $"{(d.PowerOnHours.HasValue ? d.PowerOnHours.Value.ToString("N0", CultureInfo.InvariantCulture) : "N/A")} h / {(d.PowerCycleCount.HasValue ? d.PowerCycleCount.Value.ToString("N0", CultureInfo.InvariantCulture) : "N/A")}"),
                        new("Endurance (SSD Only)", enduranceStr),
                        new("Bad Sectors (Realloc / Pending / Uncorr)", $"{d.ReallocatedSectors?.ToString() ?? "N/A"} / {d.PendingSectors?.ToString() ?? "N/A"} / {d.UncorrectableSectors?.ToString() ?? "N/A"}"),
                        new("Partition Style", d.PartitionStyleDisplay ?? "N/A")
                    ],
                    st == InspectionComponentStatus.Critical
                        ? "CRITICAL: Drive shows confirmed SMART degradation. Factor replacement cost before purchase."
                        : st == InspectionComponentStatus.Pass ? "Storage SMART metrics within normal bounds." : d.HealthSummary));
            }
        }

        // 6. Battery Inspection (Desktop without battery = NotApplicable, NEVER penalized!)
        if (!snapshot.Battery.HasBattery)
        {
            components.Add(new InspectionComponentResult(
                "Battery", "No Internal Battery (Desktop / AC System)", InspectionComponentStatus.NotApplicable,
                "Not applicable — no internal laptop battery detected.", [], "No action required."));
        }
        else
        {
            double? wear = snapshot.Battery.WearLevelPercent;
            double? health = snapshot.Battery.HealthPercent ?? (wear.HasValue ? Math.Clamp(100.0 - wear.Value, 0, 100) : null);
            var bStatus = !health.HasValue
                ? InspectionComponentStatus.NotAvailable
                : (health.Value < 50 ? InspectionComponentStatus.Warning : (health.Value < 75 ? InspectionComponentStatus.Attention : InspectionComponentStatus.Pass));
            components.Add(new InspectionComponentResult(
                "Battery",
                snapshot.Battery.Name,
                bStatus,
                $"Health: {(health.HasValue ? $"{health:F1}%" : "N/A")} · Wear: {(wear.HasValue ? $"{wear:F1}%" : "N/A")} · Charge: {(snapshot.Battery.ChargePercent.HasValue ? $"{snapshot.Battery.ChargePercent:F0}%" : "N/A")}",
                [
                    new("Design Capacity", snapshot.Battery.DesignCapacityMwh.HasValue ? $"{snapshot.Battery.DesignCapacityMwh:F0} mWh" : "N/A"),
                    new("Full Charge Capacity", snapshot.Battery.FullChargeCapacityMwh.HasValue ? $"{snapshot.Battery.FullChargeCapacityMwh:F0} mWh" : "N/A"),
                    new("Calculated Health / Wear", $"{(health.HasValue ? $"{health:F1}%" : "N/A")} / {(wear.HasValue ? $"{wear:F1}%" : "N/A")}"),
                    new("Status", snapshot.Battery.StatusText)
                ],
                bStatus == InspectionComponentStatus.Warning ? "Battery shows heavy wear; expect short unplugged runtime." : "Battery capacity within acceptable range."));
        }

        // 7. Recent Crash / WHEA History
        int wheaCount = incidents.Count(i => i.ProviderName.Contains("WHEA", StringComparison.OrdinalIgnoreCase));
        int bsodCount = incidents.Count(i => i.IncidentKind.Contains("BugCheck", StringComparison.OrdinalIgnoreCase));
        var stabilityStatus = incidents.Count > 0 ? InspectionComponentStatus.Warning
            : scan?.Complete == true ? InspectionComponentStatus.Pass : InspectionComponentStatus.Incomplete;
        components.Add(new InspectionComponentResult(
            "OS & Hardware Stability",
            "Windows Event Log Summary",
            stabilityStatus,
            $"Correlated incidents: {incidents.Count} (BugChecks: {bsodCount}, WHEA: {wheaCount})",
            [
                new("Log coverage", scan?.Coverage ?? "Coverage unavailable"),
                new("Recent Correlated Incidents", incidents.Count.ToString(CultureInfo.InvariantCulture)),
                new("BugChecks (BSOD)", bsodCount.ToString(CultureInfo.InvariantCulture)),
                new("WHEA Hardware Errors", wheaCount.ToString(CultureInfo.InvariantCulture))
            ],
            stabilityStatus == InspectionComponentStatus.Pass ? "No matching incidents in the queried logs." : "Review Crash Analyzer and event log coverage."));

        // 8. Interactive / Manual Hardware Checks (NEVER auto-marked Pass!)
        components.Add(new InspectionComponentResult("Interactive Check", "Display & Pixel Inspection", manual.DisplayPixels, manual.DisplayNotes, [], "Use full-screen color check to visually inspect for dead pixels or backlight bleed.", RequiresManualConfirmation: true));
        components.Add(new InspectionComponentResult("Interactive Check", "Keyboard Test", manual.Keyboard, manual.KeyboardNotes, [], "Press keys in focused keyboard test window to confirm physical switches.", RequiresManualConfirmation: true));
        components.Add(new InspectionComponentResult("Interactive Check", "Mouse / Trackpad Test", manual.Mouse, manual.MouseNotes, [], "Verify left/right/middle buttons and scroll wheel.", RequiresManualConfirmation: true));
        components.Add(new InspectionComponentResult("Interactive Check", "Audio Output", manual.AudioOutput, manual.AudioNotes, [], "Verify both speaker channels at low volume.", RequiresManualConfirmation: true));
        components.Add(new InspectionComponentResult("Interactive Check", "Microphone", manual.Microphone, manual.MicrophoneNotes, [], "Check input only with explicit consent.", RequiresManualConfirmation: true));
        components.Add(new InspectionComponentResult("Interactive Check", "Webcam Preview", manual.Webcam, manual.WebcamNotes, [], "Optional local camera preview (explicit consent required, zero recording).", RequiresManualConfirmation: true));
        components.Add(new InspectionComponentResult("Interactive Check", "USB Ports & Connectivity", manual.UsbPorts, manual.UsbNotes, [], "Physically plug a USB device into each port to confirm port integrity.", RequiresManualConfirmation: true));

        bool detailed = mode == InspectionMode.DetailedReadOnlyAndInteractive;
        if (detailed)
        {
            var pending = components.Where(c => c.RequiresManualConfirmation &&
                c.Status is InspectionComponentStatus.NotTested or InspectionComponentStatus.Incomplete
                    or InspectionComponentStatus.NotApplicable or InspectionComponentStatus.NotAvailable).ToList();
            components.Add(new("Coverage", "Interactive evidence", pending.Count > 0
                ? InspectionComponentStatus.Incomplete : InspectionComponentStatus.Pass,
                $"{7 - pending.Count} of 7 interactive checks recorded.",
                pending.Select(c => new KeyValueRow(c.ComponentName, c.Status.ToString())).ToArray(),
                "Confirm each available peripheral. Declined checks stay incomplete."));
            if (pending.Count > 0) actions.Add("Interactive checks outstanding: " + string.Join(", ", pending.Select(c => c.ComponentName)));
        }

        // Aggregate overall status strictly
        InspectionComponentStatus overall;
        if (components.Any(c => c.Status == InspectionComponentStatus.Critical) || criticalProblems.Count > 0)
            overall = InspectionComponentStatus.Critical;
        else if (components.Any(c => c.Status == InspectionComponentStatus.Warning))
            overall = InspectionComponentStatus.Warning;
        else if (components.Any(c => (detailed || !c.RequiresManualConfirmation) &&
            c.Status is InspectionComponentStatus.NotAvailable or InspectionComponentStatus.NotTested or InspectionComponentStatus.Incomplete))
            overall = InspectionComponentStatus.Incomplete;
        else if (components.Any(c => c.Status == InspectionComponentStatus.Attention ||
            (c.RequiresManualConfirmation && c.Status != InspectionComponentStatus.Pass)))
            overall = InspectionComponentStatus.Attention;
        else
            overall = InspectionComponentStatus.Pass;

        int completed = components.Count(c => c.Status is InspectionComponentStatus.Pass or InspectionComponentStatus.Attention or InspectionComponentStatus.Warning or InspectionComponentStatus.Critical);
        int unavailable = components.Count(c => c.Status == InspectionComponentStatus.NotAvailable);
        int manualPending = components.Count(c => c.RequiresManualConfirmation && c.Status is
            InspectionComponentStatus.NotTested or InspectionComponentStatus.Incomplete or InspectionComponentStatus.NotApplicable);

        if (actions.Count == 0)
            actions.Add("Complete any remaining optional interactive checks (display, keyboard, audio, USB) before finalizing used-PC evaluation.");

        string overallSummary = overall switch
        {
            InspectionComponentStatus.Critical => $"CRITICAL ISSUE DETECTED ({criticalProblems.Count} critical problem(s)). Do not treat this system as healthy until resolved.",
            InspectionComponentStatus.Warning => "Warnings detected in hardware telemetry or stability logs. Review affected components below.",
            InspectionComponentStatus.Incomplete => "Inspection incomplete. Missing evidence or skipped checks prevent a full pass.",
            InspectionComponentStatus.Attention when !detailed => "Read-only checks complete. Review flagged or untested items before relying on this result.",
            InspectionComponentStatus.Attention => "Review the items marked for attention.",
            _ => "All completed automated read-only checks passed. Manual interactive checks remain user-confirmed."
        };

        var report = new PcInspectionReport
        {
            GeneratedUtc = now,
            Mode = mode,
            OverallStatus = overall,
            OverallSummary = ReportPrivacyRedactor.RedactFreeText(overallSummary, inventory.ComputerName, priv.HideUsernamesAndPaths),
            SystemIdentitySummary = $"{inventory.Manufacturer} {inventory.Model} · {snapshot.Cpu.Name} · {snapshot.Ram.TotalPhysicalGb:F0} GB RAM",
            Components = components,
            ActiveWarnings = warnings,
            IncidentIds = incidents.Select(i => i.Id).ToArray(),
            ChecksCompleted = completed,
            ChecksUnavailable = unavailable,
            ChecksRequiringManualConfirmation = manualPending,
            CriticalProblems = criticalProblems,
            RecommendedNextActions = actions,
            Caveats =
            [
                "Read-only hardware inspection report generated by CoreVey X — NOT an official manufacturer certification or hardware warranty.",
                "Estimated computer age is derived from hardware/OS signals and is NOT an exact purchase date.",
                "Untested interactive peripherals remain marked NOT TESTED and are never assumed functional."
            ],
            PrivacyApplied = priv
        };
        return InspectionPrivacy.Apply(report, inventory.ComputerName, snapshot.StorageDrives.Select(d => d.SerialNumber));
    }
}
