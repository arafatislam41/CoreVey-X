using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;
using CoreVeyX.Core.Models;

namespace CoreVeyX.Infrastructure.Hardware;

/// <summary>Resolve the provider's PnP instance to the same per-boot LUID exposed by DXGI.</summary>
internal static class DisplayAdapterIdentity
{
    public static long? Read(IHardware hardware) => Read(hardware, out _);

    public static long? Read(IHardware hardware, out bool? integrated) => Read(hardware, out integrated, out _);

    public static long? Read(IHardware hardware, out bool? integrated, out PciAddress? address)
    {
        try
        {
            // LHM exposes a PnP instance on supported concrete adapters.
            return FromInstance(hardware.GetType().GetProperty("DeviceId")?.GetValue(hardware) as string,
                out integrated, out address);
        }
        catch (global::System.Reflection.TargetInvocationException)
        {
            integrated = null;
            address = null;
            return null;
        }
    }

    public static long? FromInstance(string? id, out bool? integrated, out PciAddress? address)
    {
        integrated = null;
        address = null;
        try
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            // GUID_DISPLAY_DEVICE_ARRIVAL supplies the graphics interface accepted by D3DKMT.
            var display = new Guid("1CA05180-A699-450A-9A0C-DE4FBE3DDD89");
            if (CM_Get_Device_Interface_List_SizeW(out uint length, ref display, id, 0) != 0 ||
                length is < 2 or > 65536) return null;
            var buffer = new char[length];
            if (CM_Get_Device_Interface_ListW(ref display, id, buffer, length, 0) != 0) return null;
            var paths = new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (paths.Length != 1) return null;
            var data = new OpenAdapter { DeviceName = paths[0] };
            if (D3DKMTOpenAdapterFromDeviceName(ref data) != 0) return null;
            try
            {
                integrated = HybridRole(data.Handle);
                address = ReadAddress(data.Handle);
                return data.Luid.Value != 0 ? data.Luid.Value : null;
            }
            finally { D3DKMTCloseAdapter(ref data.Handle); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or
            global::System.Reflection.TargetInvocationException or ArgumentException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Query { public uint Handle, Type; public nint Buffer; public uint Size; }

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryAdapterInfo(ref Query query);

    private static unsafe PciAddress? ReadAddress(uint handle)
    {
        // KMTQAITYPE_ADAPTERADDRESS returns three UINTs: bus, device, function.
        uint* fields = stackalloc uint[3];
        var query = new Query { Handle = handle, Type = 6, Buffer = (nint)fields, Size = sizeof(uint) * 3 };
        if (D3DKMTQueryAdapterInfo(ref query) != 0) return null;
        var value = new PciAddress(fields[0], fields[1], fields[2]);
        return value.IsValid ? value : null;
    }

    private static unsafe bool? HybridRole(uint handle)
    {
        uint flags = 0;
        var query = new Query { Handle = handle, Type = 15, Buffer = (nint)(&flags), Size = sizeof(uint) };
        if (D3DKMTQueryAdapterInfo(ref query) != 0) return null;
        return (flags & 0x30) switch { 0x20 => true, 0x10 => false, _ => null };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeLuid
    {
        public uint LowPart;
        public int HighPart;
        public readonly long Value => ((long)HighPart << 32) | LowPart;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenAdapter
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string DeviceName;
        public uint Handle;
        public NativeLuid Luid;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_Interface_List_SizeW(out uint size, ref Guid guid, string id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_Interface_ListW(ref Guid guid, string id, [Out] char[] buffer, uint length, uint flags);
    [DllImport("gdi32.dll")]
    private static extern int D3DKMTOpenAdapterFromDeviceName(ref OpenAdapter data);
    [DllImport("gdi32.dll")]
    private static extern int D3DKMTCloseAdapter(ref uint handle);
}
