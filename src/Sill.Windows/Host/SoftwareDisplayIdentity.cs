using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace Sill.Windows.Host;

// A new GDI name, a vendor string or a matching resolution cannot prove that a
// monitor is ours. Resolve the CCD adapter or monitor back to the exact PnP node
// returned by the service. This also handles an unrelated physical hot plug.
internal static class SoftwareDisplayIdentity
{
    internal static (long Adapter, uint Target)? Resolve(ReadOnlySpan<byte> paths, Func<byte[], int> query,
        Func<string, bool> belongsToDevice)
    {
        var target = FindTarget(paths, query, belongsToDevice, activeOnly: true);
        return target is { } t && DisplayBinding.Resolve(paths, t.Adapter, t.Target, query) is not null ? target : null;
    }

    // Count targets before checking their desktop sources. Two outputs on a
    // cloned desktop are still two monitors. QDC_ALL_PATHS, on the other hand,
    // can describe many possible sources for the exact same monitor.
    internal static (long Adapter, uint Target)? FindTarget(ReadOnlySpan<byte> paths, Func<byte[], int> query,
        Func<string, bool> belongsToDevice, bool activeOnly)
    {
        if (paths.Length % 72 != 0) return null;
        (long Adapter, uint Target)? match = null;
        HashSet<(long, uint)> seen = [];
        for (int offset = 0; offset < paths.Length; offset += 72)
        {
            var path = paths.Slice(offset, 72);
            if ((activeOnly && (BinaryPrimitives.ReadUInt32LittleEndian(path[68..]) & 1) == 0) ||
                BinaryPrimitives.ReadUInt32LittleEndian(path[60..]) == 0) continue;
            long adapter = BinaryPrimitives.ReadInt64LittleEndian(path[20..]);
            uint target = BinaryPrimitives.ReadUInt32LittleEndian(path[28..]);
            if (!seen.Add((adapter, target))) continue;
            byte[] info = new byte[276]; // DISPLAYCONFIG_ADAPTER_NAME
            BinaryPrimitives.WriteUInt32LittleEndian(info, 4);
            BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(4), info.Length);
            path.Slice(20, 8).CopyTo(info.AsSpan(8));
            string device = query(info) == 0 ? Encoding.Unicode.GetString(info, 20, 256).Split('\0')[0] : "";
            if (device.Length == 0 || !belongsToDevice(device))
            {
                var monitor = DisplayBinding.MonitorName(path, query);
                if (monitor.Length == 0 || !belongsToDevice(monitor)) continue;
            }
            if (match is not null) throw new IOException("The display driver supplied more than one monitor. Check its display count.");
            match = (adapter, target);
        }
        return match;
    }

    internal static bool BelongsTo(string path, string instance) =>
        InstanceIds(path).Contains(instance, StringComparer.OrdinalIgnoreCase);

    internal static IEnumerable<string> InstanceIds(string path)
    {
        nint list = SetupDiCreateDeviceInfoList(0, 0);
        if (list == -1) yield break;
        try
        {
            var item = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
            if (!SetupDiOpenDeviceInterfaceW(list, path, 0, ref item)) yield break;
            var node = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
            byte[] detail = new byte[1024];
            BinaryPrimitives.WriteInt32LittleEndian(detail, 8); // SP_DEVICE_INTERFACE_DETAIL_DATA_W, x64
            if (!SetupDiGetDeviceInterfaceDetailW(list, ref item, detail, detail.Length, out _, ref node)) yield break;
            uint current = node.Value;
            var id = new StringBuilder(201);
            for (int depth = 0; depth < 4; depth++)
            {
                if (CM_Get_Device_IDW(current, id, id.Capacity, 0) != 0) break;
                yield return id.ToString();
                if (CM_Get_Parent(out var parent, current, 0) != 0) break;
                current = parent;
            }
        }
        finally { SetupDiDestroyDeviceInfoList(list); }
    }

    // SP_DEVICE_INTERFACE_DATA and SP_DEVINFO_DATA share this layout. The
    // third field contains Flags in the former and DevInst in the latter.
    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo { internal int Size; internal Guid Class; internal uint Value; internal nint Reserved; }
    [DllImport("setupapi.dll")] private static extern nint SetupDiCreateDeviceInfoList(nint guid, nint owner);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetupDiOpenDeviceInterfaceW(nint list, string path, uint flags, ref DeviceInfo item);
    [DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(nint list, ref DeviceInfo item, [In, Out] byte[] data,
        int length, out int required, ref DeviceInfo node);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(nint list);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Get_Device_IDW(uint device, StringBuilder output, int length, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_Parent(out uint parent, uint device, uint flags);
}
