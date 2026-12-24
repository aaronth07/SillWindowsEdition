using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Sill.Display;

internal static class DeviceRemoval
{
    private static readonly DeviceReceipt Receipt = new(DisplayContract.DirectoryPath);
    private const int NoSuchDevice = 13;

    internal static bool Prepare() => Receipt.Prepare(id => CM_Locate_DevNodeW(out _, id, 1) == NoSuchDevice);
    internal static bool Remember(string id) => Receipt.Remember(id);

    // SwDeviceClose unplugs the monitor and leaves a nonpresent PnP node. Only
    // explicit uninstall forgets it. Never remove an active or unrelated adapter.
    internal static bool Uninstall(out bool reboot)
    {
        reboot = false;
        if (!Receipt.TryRead(out var id)) return false;
        if (id == null) return true;
        for (int i = 0; i < 40 && CM_Locate_DevNodeW(out _, id, 0) == 0; i++) Thread.Sleep(100);
        if (CM_Locate_DevNodeW(out _, id, 0) != NoSuchDevice) return false;
        int result = CM_Locate_DevNodeW(out uint device, id, 1); // CM_LOCATE_DEVNODE_PHANTOM
        if (result != NoSuchDevice)
        {
            if (result != 0) return false;
            var list = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
            if (list == new IntPtr(-1)) return false;
            try
            {
                var data = new DevInfo { Size = Marshal.SizeOf<DevInfo>() };
                if (!SetupDiOpenDeviceInfoW(list, id, IntPtr.Zero, 0, ref data) || data.Device != device) return false;
                var ids = new byte[1024];
                if (!SetupDiGetDeviceRegistryPropertyW(list, ref data, 1, out int type, ids, ids.Length, out int length) ||
                    type != 7 || length <= 0 || length > ids.Length || (length & 1) != 0 ||
                    !Encoding.Unicode.GetString(ids, 0, length).TrimEnd('\0').Equals("MttVDD", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (CM_Locate_DevNodeW(out _, id, 0) != NoSuchDevice ||
                    !DiUninstallDevice(IntPtr.Zero, list, ref data, 0, out reboot)) return false;
            }
            finally { SetupDiDestroyDeviceInfoList(list); }
        }
        if (!reboot) Receipt.Forget();
        return !reboot;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevInfo { internal int Size; internal Guid Class; internal uint Device; internal IntPtr Reserved; }
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("setupapi.dll")] private static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr guid, IntPtr owner);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetupDiOpenDeviceInfoW(IntPtr list, string id, IntPtr window, uint flags, ref DevInfo data);
    [DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr list, ref DevInfo data, uint property, out int type,
        [Out] byte[] buffer, int length, out int required);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr list);
    [DllImport("newdev.dll", ExactSpelling = true)]
    private static extern bool DiUninstallDevice(IntPtr window, IntPtr list, ref DevInfo data, uint flags, out bool reboot);
}
