using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using CoreVeyX.Core.Analytics;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Services;

namespace CoreVeyX.Infrastructure.System;

/// <summary>
/// Read-only native wevtapi.dll Windows Event Log &amp; Minidump metadata collector for Crash Analyzer.
/// Zero external NuGet dependencies, never uploads memory dumps, and degrades gracefully in Standard Mode.
/// </summary>
public sealed class WindowsCrashEventCorrelator : ICrashEventCorrelator
{
    private const uint EvtQueryChannelPath = 0x1;
    private const uint EvtQueryReverseDirection = 0x200;
    private const uint EvtRenderEventXml = 1;

    private const string SystemCrashXPath =
        "*[System[" +
        "(Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41) or " +
        "(Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001) or " +
        "(Provider[@Name='BugCheck'] and EventID=1001) or " +
        "(Provider[@Name='Microsoft-Windows-WHEA-Logger']) or " +
        "(Provider[@Name='Display'] and EventID=4101) or " +
        "((Provider[@Name='Disk'] or Provider[@Name='Ntfs'] or Provider[@Name='StorPort'] or Provider[@Name='stornvme']) and (EventID=7 or EventID=11 or EventID=51 or EventID=55 or EventID=129 or EventID=153))" +
        "]]";

    private const string ApplicationCrashXPath =
        "*[System[Provider[@Name='Application Error'] and EventID=1000]]";

    public IReadOnlyList<CrashIncidentRecord> CollectRecentIncidents(BlackBoxRecorderService blackBox,
        int lookbackDays = 14, int maxEvents = 40) => Scan(blackBox, lookbackDays, maxEvents).Incidents;

    public IncidentScan Scan(BlackBoxRecorderService blackBox, int lookbackDays = 14, int maxEvents = 40)
    {
        var dumps = ReadLocalMinidumpMetadata();
        return ScanChannels(blackBox, ReadChannel, lookbackDays, maxEvents, time =>
            dumps.FirstOrDefault(d => Math.Abs((d.LastWriteUtc - time).TotalMinutes) <= 5)?.Summary);
    }

    internal static IncidentScan ScanChannels(BlackBoxRecorderService blackBox,
        Func<string, IEnumerable<string>> read, int lookbackDays = 14, int maxEvents = 40,
        Func<DateTime, string?>? dump = null)
    {
        var cutoff = DateTime.UtcNow.AddDays(-Math.Clamp(lookbackDays, 1, 90));
        var incidents = new Dictionary<string, CrashIncidentRecord>();
        var status = new List<EventChannelStatus>();
        foreach (string channel in new[] { "System", "Application" })
        {
            int count = 0;
            string? error = null;
            try
            {
                foreach (string xml in read(channel))
                {
                    var parsed = ParseEventXml(xml);
                    if (parsed is not { } evt) { error = "partial data"; continue; }
                    if (evt.OccurredUtc < cutoff) break;
                    var item = blackBox.CorrelateEvent(evt.Provider, channel, evt.EventId, evt.OccurredUtc,
                        evt.RawText, channel == "System" ? dump?.Invoke(evt.OccurredUtc) : null);
                    if (item != null && incidents.TryAdd(item.Id, item) && ++count >= maxEvents)
                    {
                        error = "result limit reached";
                        break;
                    }
                }
            }
            catch (UnauthorizedAccessException) { error = "access denied"; }
            catch (Exception) { error = "query unavailable"; }
            status.Add(new(channel, count, error));
        }
        return new(incidents.Values.OrderByDescending(i => i.OccurredUtc).Take(maxEvents).ToArray(), status);
    }

    private static IEnumerable<string> ReadChannel(string channel)
    {
        static Exception Failure(int code) => code == 5 ? new UnauthorizedAccessException() : new IOException($"Event log error {code}");
        nint query = EvtQuery(0, channel, channel == "System" ? SystemCrashXPath : ApplicationCrashXPath,
            EvtQueryChannelPath | EvtQueryReverseDirection);
        if (query == 0) throw Failure(Marshal.GetLastWin32Error());
        try
        {
            var handles = new nint[16];
            while (true)
            {
                if (!EvtNext(query, (uint)handles.Length, handles, 1000, 0, out uint returned))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 259) yield break; // ERROR_NO_MORE_ITEMS
                    throw Failure(error);
                }
                if (returned == 0) yield break;
                try
                {
                    for (int i = 0; i < returned; i++) yield return RenderEventXml(handles[i]) ?? "";
                }
                finally
                {
                    for (int i = 0; i < returned; i++) EvtClose(handles[i]);
                }
            }
        }
        finally { EvtClose(query); }
    }

    private static (string Provider, int EventId, DateTime OccurredUtc, string RawText)? ParseEventXml(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;
            var sys = doc.Root?.Element(ns + "System");
            if (sys is null) return null;

            string provider = sys.Element(ns + "Provider")?.Attribute("Name")?.Value ?? string.Empty;
            int eventId = int.TryParse(sys.Element(ns + "EventID")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) ? id : 0;
            string? timeStr = sys.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value;
            if (provider.Length == 0 || eventId == 0 || !DateTime.TryParse(timeStr, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var ts)) return null;

            string rawData = string.Join(" ", doc.Root?.Element(ns + "EventData")?.Elements().Select(e => e.Value) ?? []);
            return (provider, eventId, ts, rawData);
        }
        catch
        {
            return null;
        }
    }

    private static string? RenderEventXml(nint hEvent)
    {
        EvtRender(0, hEvent, EvtRenderEventXml, 0, null, out uint bufferUsed, out _);
        if (bufferUsed == 0 || bufferUsed > 128 * 1024) return null;

        var buf = new byte[bufferUsed];
        if (!EvtRender(0, hEvent, EvtRenderEventXml, bufferUsed, buf, out uint actualUsed, out _))
            return null;

        int len = (int)Math.Min(actualUsed, bufferUsed);
        return Encoding.Unicode.GetString(buf, 0, len).TrimEnd('\0');
    }

    private sealed record MinidumpInfo(DateTime LastWriteUtc, string Summary);

    private static List<MinidumpInfo> ReadLocalMinidumpMetadata()
    {
        var list = new List<MinidumpInfo>();
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Minidump");
            if (!Directory.Exists(dir)) return list;
            foreach (var f in Directory.GetFiles(dir, "*.dmp").Take(20))
            {
                var fi = new FileInfo(f);
                list.Add(new MinidumpInfo(
                    fi.LastWriteTimeUtc,
                    $"{fi.Name} ({fi.Length / 1024.0:F0} KB, {fi.LastWriteTimeUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC)"));
            }
        }
        catch { }
        return list;
    }

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint EvtQuery(nint session, string path, string query, uint flags);

    [DllImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtNext(nint resultSet, uint eventsSize, [Out] nint[] events, uint timeout, uint flags, out uint returned);

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtRender(nint context, nint fragment, uint flags, uint bufferSize, [Out] byte[]? buffer, out uint bufferUsed, out uint propertyCount);

    [DllImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtClose(nint handle);
}
