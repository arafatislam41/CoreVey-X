using System.ComponentModel;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace CoreVeyX.Infrastructure.Drivers;

/// <summary>Apply a staged package to one devnode only, respecting Windows driver ranking.</summary>
internal static class WindowsDeviceInstallation
{
    public static Task<bool> CreateRestorePointAsync(CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        string description = $"CoreVey X driver {Guid.NewGuid():N}";
        using var service = new ManagementClass(@"\\.\root\default:SystemRestore");
        using var input = service.GetMethodParameters("CreateRestorePoint");
        input["Description"] = description;
        input["RestorePointType"] = 10u; // DEVICE_DRIVER_INSTALL
        input["EventType"] = 100u; // BEGIN_SYSTEM_CHANGE
        using var result = service.InvokeMethod("CreateRestorePoint", input, null);
        if (result?["ReturnValue"] is not uint code || code != 0) return false;

        // System Restore can report success even when throttling prevented creation.
        using var points = new ManagementObjectSearcher(@"root\default",
            $"SELECT SequenceNumber FROM SystemRestore WHERE Description = '{description}'");
        using var matches = points.Get();
        return matches.Count == 1;
    }, ct);

    public static Task<(int ExitCode, string Output)> ApplyAsync(string instance, string approvedInf, Action<string> publish, CancellationToken ct)
        => Task.Run(() => Apply(instance, approvedInf, publish, ct), ct);

    private static unsafe (int, string) Apply(string instance, string approvedInf, Action<string> publish, CancellationToken ct)
    {
        const uint compatible = 2, selectBestCompatible = 0x17;
        nint set = SetupDiCreateDeviceInfoList(0, 0);
        if (set == -1) return Error();
        try
        {
            var device = new DeviceInfo { Size = (uint)sizeof(DeviceInfo) };
            if (!SetupDiOpenDeviceInfoW(set, instance, 0, 0, ref device) ||
                !SetupDiBuildDriverInfoList(set, ref device, compatible) ||
                !SetupDiCallClassInstaller(selectBestCompatible, set, ref device)) return Error();

            var driver = new DriverInfo { Size = (uint)sizeof(DriverInfo) };
            if (!SetupDiGetSelectedDriverW(set, ref device, ref driver)) return Error();
            SetupDiGetDriverInfoDetailW(set, ref device, ref driver, null, 0, out uint bytes);
            if (bytes < sizeof(DriverDetail) || bytes > 1024 * 1024)
                return (-1, "Cannot identify the Windows-selected INF.");
            var storage = new byte[bytes];
            fixed (byte* buffer = storage)
            {
                var detail = (DriverDetail*)buffer;
                detail->Size = (uint)sizeof(DriverDetail);
                if (!SetupDiGetDriverInfoDetailW(set, ref device, ref driver, detail, bytes, out _)) return Error();
                string rankedInf = new string(detail->InfFileName, 0, 260).TrimEnd('\0');
                if (!File.ReadAllBytes(approvedInf).AsSpan().SequenceEqual(File.ReadAllBytes(rankedInf)))
                    return (259, "Windows selected another INF. This package was staged only.");
                string windowsInf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
                if (string.Equals(Path.GetDirectoryName(rankedInf), windowsInf, StringComparison.OrdinalIgnoreCase))
                    publish(Path.GetFileName(rankedInf));
                else
                {
                    var path = new global::System.Text.StringBuilder(32768);
                    if (!SetupGetInfPublishedNameW(rankedInf, path, (uint)path.Capacity, out _)) return Error();
                    publish(Path.GetFileName(path.ToString()));
                }
            }

            ct.ThrowIfCancellationRequested();
            // No CopyINF flag, force option, wildcard, or package-wide install.
            if (!DiInstallDevice(0, set, ref device, ref driver, 0, out bool restart)) return Error();
            return (restart ? 3010 : 0, "Device-specific installation completed.");
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    private static (int, string) Error()
    {
        int code = Marshal.GetLastWin32Error();
        return (code == 0 ? -1 : code, new Win32Exception(code).Message);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DevInst;
        public nuint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DriverInfo
    {
        public uint Size, DriverType;
        public nuint Reserved;
        public fixed char DescriptionManufacturerProvider[256 * 3];
        public FILETIME DriverDate;
        public ulong DriverVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DriverDetail
    {
        public uint Size;
        public FILETIME InfDate;
        public uint CompatibleIdsOffset, CompatibleIdsLength;
        public nuint Reserved;
        public fixed char SectionName[256];
        public fixed char InfFileName[260];
        public fixed char DriverDescription[256];
        public fixed char HardwareId[1];
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern nint SetupDiCreateDeviceInfoList(nint classGuid, nint parent);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetupDiOpenDeviceInfoW(nint set, string instance, nint parent, uint flags, ref DeviceInfo device);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiBuildDriverInfoList(nint set, ref DeviceInfo device, uint type);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(uint function, nint set, ref DeviceInfo device);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiGetSelectedDriverW(nint set, ref DeviceInfo device, ref DriverInfo driver);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern unsafe bool SetupDiGetDriverInfoDetailW(nint set, ref DeviceInfo device, ref DriverInfo driver,
        DriverDetail* buffer, uint size, out uint needed);
    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetupGetInfPublishedNameW(string location, global::System.Text.StringBuilder path,
        uint size, out uint needed);
    [DllImport("newdev.dll", SetLastError = true)]
    private static extern bool DiInstallDevice(nint parent, nint set, ref DeviceInfo device, ref DriverInfo driver,
        uint flags, out bool restart);
}
