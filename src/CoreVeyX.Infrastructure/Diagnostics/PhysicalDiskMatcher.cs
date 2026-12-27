using CoreVeyX.Core.Analytics;
using CoreVeyX.Core.Models;

namespace CoreVeyX.Infrastructure.Diagnostics;

/// <summary>Join two snapshots before consuming any match. Enumeration positions
/// and SMART parser DiskIndex values are not Windows physical disk identities.</summary>
internal static class PhysicalDiskMatcher
{
    internal sealed record Match(StorageDriveInfo Sample, StorageDriveInfo? Disk, ReadingState State);

    private static string Serial(StorageDriveInfo d) => DriveIdentityResolver.SerialKey(d.SerialNumber);

    private static int? PhysicalPath(string? path)
    {
        if (path == null) return null;
        foreach (var prefix in new[] { "/dev/pd", @"\\.\PhysicalDrive" })
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(path.AsSpan(prefix.Length), global::System.Globalization.NumberStyles.None,
                    global::System.Globalization.CultureInfo.InvariantCulture, out int index))
                return index;
        return null;
    }

    // Win32 can report geometry-derived capacity. Only an exact rounding down to
    // a 255-head, 63-sector, 512-byte cylinder with a matching serial is evidence.
    internal static bool CompatibleCapacity(string winSerial, long? winBytes, string probeSerial, long? probeBytes)
    {
        bool confirmed = winSerial != "" && probeSerial != "";
        if (confirmed && !SameSerial(winSerial, probeSerial)) return false;
        if (winBytes is null or <= 0 || probeBytes is null or <= 0) return true;
        const long cylinder = 255L * 63 * 512;
        return Math.Abs(winBytes.Value - probeBytes.Value) <= 1024 * 1024 ||
            (confirmed && probeBytes % 512 == 0 && winBytes == probeBytes - probeBytes % cylinder);
    }

    // Compare normalized keys. Some Windows providers return a hex dump of
    // the 20-byte ATA field. Never rewrite a serial on the strength of hex alone.
    internal static bool SameSerial(string a, string b) => a != "" && b != "" &&
        (a == b || IsAtaEncoding(a, b) || IsAtaEncoding(b, a));

    private static bool IsAtaEncoding(string encoded, string plain)
    {
        if (encoded.Length != 40 || plain.Length > 20) return false;
        Span<byte> bytes = stackalloc byte[20];
        if (Convert.FromHexString(encoded, bytes, out _, out _) != global::System.Buffers.OperationStatus.Done)
            return false;
        Span<char> serial = stackalloc char[20];
        for (int i = 0; i < bytes.Length; i++)
        {
            byte c = bytes[i ^ 1];
            if (c is < 0x20 or > 0x7e) return false;
            serial[i] = (char)c;
        }
        return serial.Trim().Equals(plain, StringComparison.OrdinalIgnoreCase);
    }

    internal static IReadOnlyList<Match> Resolve(IReadOnlyList<StorageDriveInfo> smart, IReadOnlyList<StorageDriveInfo> windows)
    {
        var result = new List<Match>();
        foreach (var s in smart)
        {
            var key = Serial(s);
            var explicitIndex = PhysicalPath(s.SmartCtlDevicePath);
            var candidates = windows.Where(w => SameSerial(Serial(w), key)).ToArray();
            var byPath = windows.Where(w => w.DiskIndex == explicitIndex).ToArray();
            if (s.IsIdentityUnresolved || candidates.Length > 1 || byPath.Length > 1 ||
                (key != "" && smart.Count(d => SameSerial(Serial(d), key)) != 1))
            {
                result.Add(new(s, null, ReadingState.Ambiguous));
                continue;
            }

            var w = candidates.SingleOrDefault() ?? byPath.SingleOrDefault();
            if (w is null)
            {
                result.Add(new(s, null, key == "" || windows.Count == 0 ? ReadingState.Ambiguous : ReadingState.Conflict));
                continue;
            }

            string other = Serial(w);
            bool pathOnly = key == "" || other == "";
            bool busConflict = (s.MediaKind == StorageMediaKind.NvmeSsd && w.InterfaceBus is "SATA" or "ATA") ||
                (w.MediaKind == StorageMediaKind.NvmeSsd && s.InterfaceBus is "SATA" or "ATA");
            if (w.IsIdentityUnresolved || w.DiskIndex < 0 || windows.Count(d => d.DiskIndex == w.DiskIndex) != 1 ||
                (explicitIndex.HasValue && explicitIndex != w.DiskIndex) ||
                (PhysicalPath(w.DeviceId) is int n && n != w.DiskIndex) ||
                busConflict || !CompatibleCapacity(other, w.CapacityBytes, key, s.CapacityBytes))
            {
                result.Add(new(s, null, ReadingState.Conflict));
                continue;
            }
            if ((other != "" && windows.Count(d => SameSerial(Serial(d), other)) != 1) ||
                (pathOnly && (explicitIndex != w.DiskIndex || s.CapacityBytes is not > 0 || w.CapacityBytes is not > 0 ||
                              !s.Model.Trim().Equals(w.Model.Trim(), StringComparison.OrdinalIgnoreCase) ||
                              s.Model is "" or "Unknown Drive")))
            {
                result.Add(new(s, null, ReadingState.Ambiguous));
                continue;
            }
            result.Add(new(s, w, ReadingState.Verified));
        }

        // A second probe claiming a disk invalidates the entire pairing, even if
        // its serial conflicted and the first probe looked valid.
        return result.Select(r => r.Disk is { } disk &&
            result.Count(x => x.Disk?.DiskIndex == disk.DiskIndex ||
                PhysicalPath(x.Sample.SmartCtlDevicePath) == disk.DiskIndex ||
                SameSerial(Serial(x.Sample), Serial(disk))) > 1
                ? new Match(r.Sample, null, ReadingState.Conflict) : r).ToArray();
    }
}
