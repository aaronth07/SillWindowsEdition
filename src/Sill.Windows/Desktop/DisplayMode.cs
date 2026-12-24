using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Sill.Windows.Desktop;

internal static partial class Native
{
    // DEVMODEW, including the fixed-size device and form names.
    internal static byte[]? ReadDisplayMode(string device, int mode)
    {
        byte[] settings = new byte[220];
        BinaryPrimitives.WriteUInt16LittleEndian(settings.AsSpan(68), 220);
        return EnumDisplaySettingsExW(device, mode, settings, 0) ? settings : null;
    }

    internal static int? WindowRefreshRate(nint window)
    {
        var info = new MONITORINFOEX { Size = (uint)Marshal.SizeOf<MONITORINFOEX>() };
        if (window == 0 || !GetMonitorInfo(MonitorFromWindow(window, 2), ref info) || string.IsNullOrEmpty(info.Device) ||
            ReadDisplayMode(info.Device, -1) is not { } mode ||
            (BinaryPrimitives.ReadUInt32LittleEndian(mode.AsSpan(72)) & 0x00400000) == 0) return null;
        int hz = BinaryPrimitives.ReadInt32LittleEndian(mode.AsSpan(184));
        return hz switch { 59 or 119 => hz + 1, >= 24 and <= 1000 => hz, _ => null };
    }

    internal static bool EnergySaverActive => GetSystemPowerStatus(out var power) && power.SystemStatusFlag == 1;

    [StructLayout(LayoutKind.Explicit, Size = 12)]
    private struct SystemPowerStatus
    {
        [FieldOffset(3)] internal byte SystemStatusFlag;
    }

    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsExW(string device, int mode, [In, Out] byte[] settings, uint flags);
}
