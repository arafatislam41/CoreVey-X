using System.Text.RegularExpressions;
using CoreVeyX.Core.Models;

namespace CoreVeyX.Core.Export;

public static partial class InspectionPrivacy
{
    [GeneratedRegex("""(?i)(?:[a-z]:[\\/]|\\\\|/home/|/Users/)[^\r\n<>"|;,]+""")]
    private static partial Regex PathPattern();

    [GeneratedRegex(@"(?i)\b(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}\b|\b(?:\d{1,3}\.){3}\d{1,3}\b|(?<!\w)(?=[0-9a-f:]*::|(?:[0-9a-f]{1,4}:){7})(?:[0-9a-f]{0,4}:){2,7}[0-9a-f]{0,4}(?:%[\w.-]+)?(?!\w)")]
    private static partial Regex AddressPattern();

    public static PcInspectionReport Apply(PcInspectionReport report, string? computer = null, IEnumerable<string>? serials = null)
    {
        var p = report.PrivacyApplied;
        var identifiers = new List<string>();
        if (p.HideComputerName) identifiers.AddRange([computer ?? "", Environment.MachineName]);
        if (p.HideUsernamesAndPaths) identifiers.Add(Environment.UserName);
        if (p.HideSerialNumbers && serials is not null) identifiers.AddRange(serials);
        var sensitive = identifiers.Where(v => !string.IsNullOrWhiteSpace(v) && v is not ("N/A" or "Unknown"))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(v => v.Length).ToArray();
        string Clean(string input)
        {
            string value = input ?? "";
            if (p.HideUsernamesAndPaths) value = PathPattern().Replace(value, "[REDACTED-PATH]");
            if (p.HideNetworkAddresses) value = AddressPattern().Replace(value, "[REDACTED-NETWORK]");
            foreach (var token in sensitive)
                value = value.Replace(token, "[REDACTED]", StringComparison.OrdinalIgnoreCase);
            return value;
        }
        return report with
        {
            InspectionId = Clean(report.InspectionId), AppVersion = Clean(report.AppVersion),
            OverallSummary = Clean(report.OverallSummary),
            SystemIdentitySummary = Clean(report.SystemIdentitySummary),
            CriticalProblems = report.CriticalProblems.Select(Clean).ToArray(),
            Caveats = report.Caveats.Select(Clean).ToArray(),
            RecommendedNextActions = report.RecommendedNextActions.Select(Clean).ToArray(),
            IncidentIds = report.IncidentIds.Select(Clean).ToArray(),
            ActiveWarnings = report.ActiveWarnings.Select(w => w with
            {
                Id = Clean(w.Id), DedupKey = Clean(w.DedupKey), ComponentName = Clean(w.ComponentName),
                WhatHappened = Clean(w.WhatHappened), Evidence = Clean(w.Evidence), PreviousValue = Clean(w.PreviousValue),
                CurrentValue = Clean(w.CurrentValue), Confidence = Clean(w.Confidence), RecommendedAction = Clean(w.RecommendedAction)
            }).ToArray(),
            Components = report.Components.Select(c => c with
            {
                Category = Clean(c.Category), ComponentName = Clean(c.ComponentName), Summary = Clean(c.Summary),
                Recommendation = Clean(c.Recommendation),
                Details = c.Details.Select(d => new KeyValueRow(Clean(d.Property), Clean(d.Value),
                    d.Detail is null ? null : Clean(d.Detail))).ToArray()
            }).ToArray()
        };
    }
}
