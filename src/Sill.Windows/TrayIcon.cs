using System.ComponentModel;
using System.Runtime.InteropServices;
using Sill.Windows.Host;

namespace Sill.Windows;

/// <summary>A native notification icon with a hidden message window and an Explorer restart handler.</summary>
internal sealed class TrayIcon : IDisposable
{
    private const uint CallbackMessage = 0x8001;
    private const uint IconId = 1;
    private readonly WindowProcedure procedure;
    private readonly string className = "Sill.Tray." + Guid.NewGuid().ToString("N");
    private readonly Action openViewer, openSettings, pairDevice, quit;
    private readonly uint taskbarCreated;
    private readonly nint module;
    private nint window, icon;
    private string tooltip = "Sill";
    private string? recordingStatus;
    private string? noticeTitle;
    private Action? noticeAction;
    private bool disposed, registered, ownsIcon;

    internal nint WindowHandle => window;

    internal TrayIcon(Action openViewer, Action openSettings, Action pairDevice, Action quit)
    {
        this.openViewer = openViewer; this.openSettings = openSettings; this.pairDevice = pairDevice; this.quit = quit;
        procedure = WindowMessage;
        module = GetModuleHandle(null);
        var windowClass = new WindowClass { Size = (uint)Marshal.SizeOf<WindowClass>(), Instance = module,
            Procedure = Marshal.GetFunctionPointerForDelegate(procedure), ClassName = className };
        if (RegisterClassEx(ref windowClass) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            taskbarCreated = RegisterWindowMessage("TaskbarCreated");
            if (taskbarCreated == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            window = CreateWindowEx(0, className, "Sill notification icon", 0, 0, 0, 0, 0, 0, 0, module, 0);
            if (window == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            icon = ExtractIcon(module, Environment.ProcessPath ?? "", 0);
            ownsIcon = icon != 0 && icon != 1;
            if (!ownsIcon) icon = LoadIcon(0, (nint)32512);
            Add();
        }
        catch { Dispose(); throw; }
    }

    internal void UpdateStatus(int devices, string? error, bool paused = false, IReadOnlyList<RecordingDevice>? recorders = null)
    {
        recordingStatus = recorders?.Count switch
        {
            1 => $"Recording on {recorders[0].Name}",
            > 1 => $"Recording on {recorders.Count} devices",
            _ => null
        };
        string next = recordingStatus is not null ? $"Sill: {recordingStatus}" : paused ? "Sill: sharing paused" : error is not null ? "Sill: sharing needs attention" : devices switch
        {
            0 => "Sill: ready to share", 1 => "Sill: sharing with 1 device", _ => $"Sill: sharing with {devices} devices"
        };
        if (tooltip == next && registered) return;
        tooltip = next;
        var data = Data();
        if (!ShellNotifyIcon(1, ref data))
        {
            registered = false;
            try { Add(); }
            catch (Win32Exception) { }
        }
    }

    internal void ShowNotice(string title, string message, Action? action = null)
    {
        noticeTitle = title;
        noticeAction = action;
        var data = Data();
        data.Flags = 0x10;
        data.InfoTitle = title.Length <= 63 ? title : title[..63];
        data.Info = message.Length <= 255 ? message : message[..255];
        data.InfoFlags = 1;
        ShellNotifyIcon(1, ref data);
    }

    internal void ClearNotice() { noticeTitle = null; noticeAction = null; }

    private NotificationIconData Data() => new()
    {
        Size = (uint)Marshal.SizeOf<NotificationIconData>(), Window = window, Id = IconId,
        Flags = 1 | 2 | 4 | 0x80, Callback = CallbackMessage, Icon = icon,
        Tooltip = tooltip, Info = "", InfoTitle = ""
    };

    private void Add()
    {
        if (window == 0 || disposed) return;
        var data = Data();
        if (!ShellNotifyIcon(0, ref data)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not add the Sill notification icon.");
        registered = true;
        data.Version = 4;
        ShellNotifyIcon(4, ref data);
    }

    private nint WindowMessage(nint handle, uint message, nuint wParam, nint lParam)
    {
        try
        {
            if (taskbarCreated != 0 && message == taskbarCreated) { registered = false; Add(); return 0; }
            if (message == CallbackMessage)
            {
                uint action = (uint)(lParam.ToInt64() & 0xffff);
                if (action is 0x400 or 0x401 or 0x203) openViewer();
                else if (action == 0x405 && noticeAction is { } selected) { ClearNotice(); selected(); }
                else if (action is 0x7b or 0x205) ShowMenu();
                return 0;
            }
        }
        catch (Exception error)
        {
            // A shell callback must never unwind through native code.
            Console.Error.WriteLine(Program.DescribeStartupError(error));
        }
        return DefWindowProc(handle, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            if (recordingStatus is not null)
            {
                AppendMenu(menu, 0x2, 0, recordingStatus.Replace("&", "&&"));
                AppendMenu(menu, 0x800, 0, null);
            }
            if (noticeTitle is not null)
            {
                AppendMenu(menu, 0x2, 0, noticeTitle);
                AppendMenu(menu, 0x800, 0, null);
            }
            AppendMenu(menu, 0, 1, "Open Sill");
            AppendMenu(menu, 0, 2, "Host settings");
            AppendMenu(menu, 0, 3, "Pair device");
            AppendMenu(menu, 0x800, 0, null);
            AppendMenu(menu, 0, 4, "Quit Sill");
            GetCursorPos(out var point);
            SetForegroundWindow(window);
            uint command = TrackPopupMenu(menu, 0x100 | 0x2, point.X, point.Y, 0, window, 0);
            PostMessage(window, 0, 0, 0);
            switch (command) { case 1: openViewer(); break; case 2: openSettings(); break; case 3: pairDevice(); break; case 4: quit(); break; }
        }
        finally { DestroyMenu(menu); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (window != 0)
        {
            var data = Data();
            ShellNotifyIcon(2, ref data);
            DestroyWindow(window);
            window = 0;
        }
        if (ownsIcon && icon != 0) DestroyIcon(icon);
        icon = 0;
        UnregisterClass(className, module);
        GC.KeepAlive(procedure);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint WindowProcedure(nint window, uint message, nuint wParam, nint lParam);
    [StructLayout(LayoutKind.Sequential)] private struct Point { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        internal uint Size, Style;
        internal nint Procedure;
        internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Background;
        internal string? MenuName, ClassName;
        internal nint SmallIcon;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotificationIconData
    {
        internal uint Size;
        internal nint Window;
        internal uint Id, Flags, Callback;
        internal nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Tooltip;
        internal uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Info;
        internal uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string InfoTitle;
        internal uint InfoFlags;
        internal Guid Guid;
        internal nint BalloonIcon;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WindowClass windowClass);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")] private static extern nint DefWindowProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string name, nint instance);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool ShellNotifyIcon(uint message, ref NotificationIconData data);
    [DllImport("shell32.dll", EntryPoint = "ExtractIconW", CharSet = CharSet.Unicode)] private static extern nint ExtractIcon(nint instance, string path, uint index);
    [DllImport("user32.dll", EntryPoint = "LoadIconW")] private static extern nint LoadIcon(nint instance, nint name);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(nint menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint window, nint rectangle);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
}
