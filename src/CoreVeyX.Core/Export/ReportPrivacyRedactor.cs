using System.Text.RegularExpressions;
using CoreVeyX.Core.Diagnostics;
using CoreVeyX.Core.Models;

namespace CoreVeyX.Core.Export;

/// <summary>
/// Redacts machine names, hardware serial numbers, MAC addresses, and local Windows user profile paths
/// by default before sharing diagnostic, compatibility, HTML, or CSV reports.
/// </summary>
public static partial class ReportPrivacyRedactor
{
    private const string RedactedHostToken = "[REDACTED-HOST]";
    private const string RedactedSerialToken = "[REDACTED-SERIAL]";
    private const string RedactedMacToken = "[REDACTED-MAC]";
    private const string RedactedUserPathReplacement = @"$1[REDACTED]";

    [GeneratedRegex(@"([A-Za-z]:[\\/]Users[\\/])[^\\/""'\r\n<>|]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsUserPathRegex();

    [GeneratedRegex(@"\b(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b", RegexOptions.CultureInvariant)]
    private static partial Regex MacAddressRegex();

    [GeneratedRegex(@"\bGPU-[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GpuUuidRegex();

    [GeneratedRegex(@"\b(?<key>serial(?: number)?|s/n|sn|host(?:name)?|computer name)[ \t]*[:=][ \t]*(?:""(?<id>[^""\r\n]+)""|'(?<id>[^'\r\n]+)'|(?<id>[^\s,;""'<>|]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InlineIdentifierRegex();

    [GeneratedRegex(@"\b(?<key>SN|HOST)-[\p{L}\d][\w./-]*", RegexOptions.CultureInvariant)]
    private static partial Regex PrefixedIdentifierRegex();

    private static string IdentifierToken(string key) =>
        key.StartsWith("host", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("computer name", StringComparison.OrdinalIgnoreCase) ? RedactedHostToken : RedactedSerialToken;

    // A name labelled in one field can appear without its label in another.
    // Read the original values before individual cells are redacted or escaped.
    private static IEnumerable<string?> SnapshotFields(HardwareSnapshot snapshot)
    {
        yield return snapshot.Health.Headline;
        yield return snapshot.Cpu.Name;
        yield return snapshot.Battery.Name;
        foreach (var gpu in snapshot.Gpus) yield return gpu.Name;
        foreach (var drive in snapshot.StorageDrives)
        {
            yield return drive.Model;
            yield return drive.HealthSummary;
            foreach (var warning in drive.SmartWarnings) yield return warning;
        }
        foreach (var sensor in snapshot.SensorDiagnostics)
        {
            yield return sensor.MetricName;
            yield return sensor.CurrentValue;
            yield return sensor.ReasonDetail;
            yield return sensor.ActionableSolution;
        }
    }

    internal static Func<string, string> TextFilter(bool redact, HardwareSnapshot? snapshot = null,
        HardwareInventory? inventory = null, IEnumerable<string?>? context = null)
    {
        if (!redact) return value => value;
        var host = inventory?.ComputerName;
        var identifiers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        context ??= [];
        if (snapshot is not null) context = context.Concat(SnapshotFields(snapshot));
        if (inventory is not null) context = context.Concat(inventory.AllEntries.Select(e => e.Value));
        foreach (var field in context)
        {
            if (string.IsNullOrWhiteSpace(field)) continue;
            foreach (Match match in InlineIdentifierRegex().Matches(field))
            {
                string id = match.Groups["id"].Value;
                if (id.Length >= 3 && !id.StartsWith("[REDACTED", StringComparison.OrdinalIgnoreCase) &&
                    RedactSerial(id, true) == RedactedSerialToken)
                    identifiers[id] = IdentifierToken(match.Groups["key"].Value);
            }
        }
        var serials = (snapshot?.StorageDrives ?? []).Concat(snapshot?.UnassignedSmartSamples ?? [])
            .Select(d => d.SerialNumber)
            .Concat((inventory?.AllEntries ?? []).Where(e => e.Property.Contains("Serial", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Value))
            .Where(s => !string.IsNullOrWhiteSpace(s) && s.Length >= 3 && RedactSerial(s, true) == RedactedSerialToken)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var serial in serials) identifiers[serial] = RedactedSerialToken;
        var replacements = identifiers.OrderByDescending(pair => pair.Key.Length).ToArray();
        return value =>
        {
            var result = value ?? string.Empty;
            foreach (var (id, token) in replacements)
                result = result.Replace(id, token, StringComparison.OrdinalIgnoreCase);
            result = RedactFreeText(result, host, true);
            if (!string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                result = result.Replace(Environment.MachineName, RedactedHostToken, StringComparison.OrdinalIgnoreCase);
            return result;
        };
    }

    public static string RedactHost(string? hostName, bool redact)
    {
        if (!redact || string.IsNullOrWhiteSpace(hostName))
            return hostName ?? "N/A";
        return RedactedHostToken;
    }

    public static string RedactSerial(string? serial, bool redact)
    {
        if (!redact || string.IsNullOrWhiteSpace(serial) ||
            serial.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
            serial.Equals("None", StringComparison.OrdinalIgnoreCase) ||
            serial.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
        {
            return serial ?? "N/A";
        }

        return RedactedSerialToken;
    }

    public static string RedactPath(string? path, bool redact)
    {
        if (!redact || string.IsNullOrWhiteSpace(path))
            return path ?? "N/A";

        var result = WindowsUserPathRegex().Replace(path, RedactedUserPathReplacement);
        var currentUser = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(currentUser) && currentUser.Length >= 3)
        {
            result = result.Replace($@"\{currentUser}\", @"\[REDACTED]\", StringComparison.OrdinalIgnoreCase);
            if (result.EndsWith($@"\{currentUser}", StringComparison.OrdinalIgnoreCase))
                result = result[..^(currentUser.Length)] + "[REDACTED]";
        }

        return result;
    }

    public static string RedactFreeText(string? text, string? hostName, bool redact)
    {
        if (!redact || string.IsNullOrWhiteSpace(text))
            return text ?? string.Empty;

        var result = RedactPath(text, true);
        result = MacAddressRegex().Replace(result, RedactedMacToken);
        result = InlineIdentifierRegex().Replace(result, m =>
            m.Groups["key"].Value + "=" + IdentifierToken(m.Groups["key"].Value));
        // HOST-BUS is also a hardware term. Labelled and known host names are still masked.
        result = PrefixedIdentifierRegex().Replace(result, m =>
            m.Value == "HOST-BUS" ? m.Value : IdentifierToken(m.Groups["key"].Value));
        result = GpuUuidRegex().Replace(result, "[REDACTED-GPU]");

        if (!string.IsNullOrWhiteSpace(hostName) && hostName.Length >= 3)
            result = result.Replace(hostName, RedactedHostToken, StringComparison.OrdinalIgnoreCase);

        return result;
    }

    internal static (DiagnosticRunRecord Run, DiagnosticRunRecord? Previous) RedactRuns(
        DiagnosticRunRecord current, DiagnosticRunRecord? previous, bool redact)
    {
        if (!redact) return (current, previous);

        // Learn labelled identifiers once across both runs, then clean each field before
        // JSON escaping, CSV quoting or HTML encoding can split a sensitive value.
        static IEnumerable<string?> Fields(DiagnosticRunRecord r) =>
            new[] { r.Id, r.ToolDisplayName, r.EngineName, r.EngineVersion, r.UpstreamAttribution,
                r.CompletionReason, r.HardwareSummary, r.ParametersSummary, r.PrimaryScoreLabel,
                r.PrimaryScoreUnit, r.Notes }
                .Concat(r.Metrics.SelectMany(m => new[] { m.Name, m.Value, m.Unit, m.Category, m.ComparisonDelta }))
                .Concat(r.ErrorSamples);

        var clean = TextFilter(true, context: Fields(current).Concat(previous is null ? [] : Fields(previous)));
        DiagnosticRunRecord Copy(DiagnosticRunRecord r) => r with
        {
            Id = clean(r.Id), ToolDisplayName = clean(r.ToolDisplayName),
            EngineName = clean(r.EngineName), EngineVersion = clean(r.EngineVersion),
            UpstreamAttribution = clean(r.UpstreamAttribution), CompletionReason = clean(r.CompletionReason),
            HardwareSummary = clean(r.HardwareSummary), ParametersSummary = clean(r.ParametersSummary),
            PrimaryScoreLabel = clean(r.PrimaryScoreLabel), PrimaryScoreUnit = clean(r.PrimaryScoreUnit),
            Notes = clean(r.Notes),
            Metrics = r.Metrics.Select(m => m with
            {
                Name = clean(m.Name), Value = clean(m.Value), Unit = clean(m.Unit), Category = clean(m.Category),
                ComparisonDelta = m.ComparisonDelta is null ? null : clean(m.ComparisonDelta)
            }).ToArray(),
            ErrorSamples = r.ErrorSamples.Select(clean).ToArray()
        };
        return (Copy(current), previous is null ? null : Copy(previous));
    }

    public static HardwareSnapshot RedactSnapshot(HardwareSnapshot snapshot, bool redact)
    {
        if (!redact) return snapshot;

        var clean = TextFilter(true, snapshot);
        var redactedDrives = snapshot.StorageDrives.Select(d => d with
        {
            SerialNumber = RedactSerial(d.SerialNumber, true),
            HealthSummary = clean(d.HealthSummary),
            SmartWarnings = d.SmartWarnings.Select(clean).ToArray()
        }).ToList();

        var redactedDiags = snapshot.SensorDiagnostics.Select(e => e with
        {
            Domain = clean(e.Domain), MetricName = clean(e.MetricName), CurrentValue = clean(e.CurrentValue),
            ReasonDetail = clean(e.ReasonDetail), ActionableSolution = clean(e.ActionableSolution),
            ActionKey = e.ActionKey is null ? null : clean(e.ActionKey), DataSource = clean(e.DataSource)
        }).ToList();

        return snapshot with
        {
            StorageDrives = redactedDrives,
            UnassignedSmartSamples = [],
            SensorDiagnostics = redactedDiags
        };
    }

    public static HardwareInventory RedactInventory(HardwareInventory inventory, bool redact)
    {
        if (!redact) return inventory;

        var clean = TextFilter(true, inventory: inventory);
        var redactedEntries = inventory.AllEntries.Select(e =>
        {
            if (e.Property.Contains("Computer Name", StringComparison.OrdinalIgnoreCase))
                return e with { Value = RedactedHostToken };
            if (e.Property.Contains("Serial", StringComparison.OrdinalIgnoreCase))
                return e with { Value = RedactSerial(e.Value, true) };
            return e with { Value = clean(e.Value) };
        }).ToList();

        return inventory with
        {
            ComputerName = RedactedHostToken,
            AllEntries = redactedEntries
        };
    }

    public static EnvironmentDiagnosticStatus RedactEnvironment(EnvironmentDiagnosticStatus env, bool redact)
    {
        if (!redact) return env;

        return env with
        {
            SmartCtlPath = env.SmartCtlPath is null ? null : RedactPath(env.SmartCtlPath, true),
            DiskSpdPath = env.DiskSpdPath is null ? null : RedactPath(env.DiskSpdPath, true),
            DatabasePath = RedactPath(env.DatabasePath, true),
            SettingsPath = RedactPath(env.SettingsPath, true),
            PawnIoDiagnostics = env.PawnIoDiagnostics is null
                ? null
                : env.PawnIoDiagnostics with { DriverPath = env.PawnIoDiagnostics.DriverPath is null ? null : RedactPath(env.PawnIoDiagnostics.DriverPath, true) }
        };
    }
}
