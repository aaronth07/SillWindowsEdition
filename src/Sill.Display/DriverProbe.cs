using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Sill.Display;

internal static class DriverProbe
{
    internal static bool SingleMonitor()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\MikeTheTech\VirtualDisplayDriver");
            object? path = key?.GetValue("VDDPATH", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            // The upstream fallback is on drive C even if Windows is on a different volume.
            var root = path == null ? Path.Combine(new DriveInfo("C").RootDirectory.FullName, "VirtualDisplayDriver") : path as string;
            if (root == null || root.Length < 3 || root.Length >= 260 || root[1] != ':' || root[2] != '\\' ||
                root.IndexOf(':', 2) != -1 || new DriveInfo(root.Substring(0, 1)).DriveType != DriveType.Fixed)
                return false;
            for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
                if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return DriverPolicy.SingleMonitor(name => OpenSettings(Path.Combine(root, name)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException or System.Xml.XmlException) { return false; }
    }

    private static Stream? OpenSettings(string file)
    {
        try
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 || new FileInfo(file).Length > 1048576)
                throw new IOException();
            return File.OpenRead(file);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static DriverState Inspect(string id)
    {
        if (CM_Locate_DevNodeW(out uint node, id, 0) != 0 ||
            CM_Get_DevNode_Status(out uint flags, out _, node, 0) != 0) return DriverState.Starting;
        try { return DriverPolicy.Check(flags, () => ReadInf(node), Program.IsOurPackage); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return DriverState.Rejected; }
    }

    private static string? ReadInf(uint node)
    {
        // DEVPKEY_Device_DriverInfPath. Staging an INF does not guarantee Windows selected it.
        var key = new PropertyKey { Format = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), Id = 5 };
        var data = new byte[520];
        int bytes = data.Length;
        if (CM_Get_DevNode_PropertyW(node, ref key, out uint type, data, ref bytes, 0) != 0 ||
            type != 0x12 || bytes < 4 || bytes > data.Length || (bytes & 1) != 0 ||
            data[bytes - 1] != 0 || data[bytes - 2] != 0) return null;
        return Encoding.Unicode.GetString(data, 0, bytes - 2);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { internal Guid Format; internal uint Id; }
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern int CM_Get_DevNode_PropertyW(uint node, ref PropertyKey key, out uint type,
        [Out] byte[] data, ref int bytes, uint flags);
}
