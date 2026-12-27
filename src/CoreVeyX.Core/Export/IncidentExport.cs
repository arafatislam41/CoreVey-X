using System.Text.Json;
using CoreVeyX.Core.Models;

namespace CoreVeyX.Core.Export;

public static class IncidentExport
{
    // Free-form event text, IDs, workload names and dump metadata can contain paths and usernames.
    public static string Serialize(CrashIncidentRecord incident, bool redact = true)
    {
        object payload = redact ? new
        {
            incident.OccurredUtc, incident.EventId, incident.Confidence,
            ChannelName = incident.ChannelName is "Application" or "System" ? incident.ChannelName : "Other",
            ProviderName = incident.ProviderName switch
            {
                "Microsoft-Windows-WHEA-Logger" or "Display" or "Microsoft-Windows-Kernel-Power" or
                "Microsoft-Windows-WER-SystemErrorReporting" or "BugCheck" or "Application Error" or
                "Disk" or "Ntfs" or "StorPort" or "stornvme" => incident.ProviderName,
                _ => "Other"
            },
            HasDump = !string.IsNullOrWhiteSpace(incident.MinidumpMetadata),
            PreIncidentFrames = incident.PreIncidentFrames.Select(frame => frame with { ActiveWorkload = null }),
            Redacted = true
        } : incident;
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }
}
