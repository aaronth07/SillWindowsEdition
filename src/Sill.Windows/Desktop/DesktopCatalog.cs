using Microsoft.Win32.SafeHandles;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace Sill.Windows.Desktop;

public sealed record DesktopWindow(uint Id, string Title, string AppName, string BundleID, Rectangle Bounds, nint Handle, int ProcessId)
{
    internal Rectangle? VisibleBounds { get; init; }
    internal bool Minimized { get; init; }
    internal string? Executable { get; init; }
    internal Rectangle CaptureBounds => VisibleBounds ?? Bounds;
}
public sealed record DesktopDisplay(string Id, string Name, Rectangle Bounds, bool Primary, nint Handle);

/// <summary>Snapshots visible top-level windows and displays in physical screen coordinates.</summary>
public sealed class DesktopCatalog
{
    private readonly object gate = new();
    private readonly Dictionary<nint, (uint Id, int Pid, long Start)> identities = new();
    private uint nextId = 1;
    private List<DesktopWindow> windows = [];

    public IReadOnlyList<DesktopWindow> RefreshWindows() => RefreshWindows(null);

    internal IReadOnlyList<DesktopWindow> RefreshWindows(DesktopApps.Snapshot? apps)
    {
        lock (gate)
        {
            if (!DesktopSession.IsAvailable) { identities.Clear(); windows = []; return []; }
            var found = new List<DesktopWindow>();
            var processes = new Dictionary<uint, ProcessInfo>();
            Native.EnumWindows((handle, _) =>
            {
                if (!Native.IsWindowVisible(handle) || Native.IsCloaked(handle) ||
                    !IncludeWindow(Native.GetWindowLongPtr(handle, -20).ToInt64(), Native.GetWindow(handle, 4) != 0)) return true;
                Native.GetWindowThreadProcessId(handle, out uint pid);
                if (pid == 0 || pid == Environment.ProcessId) return true;
                int length = Native.GetWindowTextLength(handle);
                if (length <= 0) return true;
                bool minimized = Native.IsIconic(handle);
                Native.RECT rect;
                if (minimized)
                {
                    var placement = new Placement { Length = (uint)Marshal.SizeOf<Placement>() };
                    if (!GetWindowPlacement(handle, ref placement)) return true;
                    rect = placement.Normal;
                }
                else if (!Native.GetWindowRect(handle, out rect)) return true;
                var width = rect.Right - rect.Left; var height = rect.Bottom - rect.Top;
                if (width <= 0 || height <= 0) return true;
                var title = new StringBuilder(Math.Min(length, 512) + 1);
                if (Native.GetWindowText(handle, title, title.Capacity) <= 0) return true;
                if (!processes.TryGetValue(pid, out var process))
                {
                    if (ReadProcess(pid) is not { } info) return true;
                    processes.Add(pid, process = info);
                }
                var start = process.Start;
                if (!identities.TryGetValue(handle, out var entry) || entry.Pid != pid || entry.Start != start)
                {
                    if (nextId == 0) return true;
                    entry = (nextId++, (int)pid, start); identities[handle] = entry;
                }
                var bounds = new Rectangle(rect.Left, rect.Top, width, height);
                // Older packaged apps share ApplicationFrameHost. Use the content process
                // only for app identity and icons. Capture and input still verify the frame.
                var content = process;
                if (Path.GetFileName(process.Path).Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase) &&
                    FindWindowEx(handle, 0, "Windows.UI.Core.CoreWindow", null) is var child && child != 0)
                {
                    Native.GetWindowThreadProcessId(child, out uint childPid);
                    if (childPid != pid && ReadProcess(childPid) is { PackageId: not null } hosted) content = hosted;
                }
                var app = apps?.Match(content.PackageId, content.Path);
                found.Add(new(entry.Id, title.ToString(), app?.Name ?? Path.GetFileNameWithoutExtension(content.Path),
                    app?.BundleID ?? content.PackageId ?? DesktopApps.Id("process:", content.Path), bounds, handle, (int)pid)
                    { Minimized = minimized, Executable = content.Path,
                      VisibleBounds = minimized ? null : WindowCaptureBounds.GetVisibleBounds(handle, bounds) });
                return true;
            }, 0);
            var handles = found.Select(w => w.Handle).ToHashSet();
            foreach (var stale in identities.Keys.Where(h => !handles.Contains(h)).ToArray()) identities.Remove(stale);
            windows = found;
            return windows.ToArray();
        }
    }

    internal static IReadOnlyList<DesktopWindow> ForSharing(IReadOnlyList<DesktopWindow> openWindows, uint? focused, uint? streamed)
    {
        const int limit = 256;
        // EnumWindows gives front-to-back order. Keep the selected window even on a crowded desktop.
        var ordered = openWindows.OrderByDescending(w => w.Id == focused).ThenBy(w => w.Minimized).Take(limit).ToArray();
        if (openWindows.Count > limit && streamed.HasValue && ordered.All(w => w.Id != streamed) &&
            openWindows.FirstOrDefault(w => w.Id == streamed) is { } selected) ordered[^1] = selected;
        return ordered;
    }

    internal static bool IncludeWindow(long style, bool owned) =>
        (style & 0x80) == 0 && (!owned || (style & 0x40000) != 0); // WS_EX_TOOLWINDOW, WS_EX_APPWINDOW

    private sealed record ProcessInfo(long Start, string Path, string? PackageId);
    private static ProcessInfo? ReadProcess(uint pid)
    {
        using var handle = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (handle.IsInvalid || !GetProcessTimes(handle, out long start, out _, out _, out _)) return null;
        int length = 1024;
        var path = new StringBuilder(length);
        if (!QueryFullProcessImageName(handle, 0, path, ref length)) return null;
        length = 256;
        var app = new StringBuilder(length);
        return new(start, path.ToString(), GetApplicationUserModelId(handle, ref length, app) == 0 && app.Length > 0
            ? DesktopApps.Id("package:", app.ToString()) : null);
    }

    internal void RestoreIfMinimized(uint id)
    {
        lock (gate)
        {
            var w = windows.FirstOrDefault(window => window.Id == id);
            if (w is null || !DesktopSession.IsAvailable || !Native.IsIconic(w.Handle) ||
                !Native.IsWindowVisible(w.Handle) || Native.IsCloaked(w.Handle)) return;
            Native.GetWindowThreadProcessId(w.Handle, out uint pid);
            if (pid == w.ProcessId && identities.TryGetValue(w.Handle, out var identity) &&
                ReadProcess(pid)?.Start == identity.Start) Native.ShowWindowAsync(w.Handle, 9);
        }
    }

    internal void RaiseOnDisplay(DesktopWindow window, Rectangle area)
    {
        if (ResolveWindow(window.Id) is not { } current || current.Handle != window.Handle ||
            current.ProcessId != window.ProcessId || !area.Contains(current.CaptureBounds)) return;
        // HWND_TOP without activation, resizing, moving, or changing an owner's position.
        SetWindowPos(current.Handle, 0, 0, 0, 0, 0, 0x4000 | 0x0200 | 0x0010 | 0x0002 | 0x0001);
    }

    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [StructLayout(LayoutKind.Sequential)] private struct Placement
    {
        internal uint Length, Flags, ShowCommand;
        internal Native.POINT Minimum, Maximum;
        internal Native.RECT Normal;
    }
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint hwnd, ref Placement placement);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string className, string? title);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref int length, StringBuilder id);

    public IReadOnlyList<DesktopDisplay> Displays()
    {
        if (!DesktopSession.IsAvailable)
            return [];
        var displays = new List<DesktopDisplay>();
        Native.EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new Native.MONITORINFOEX { Size = (uint)Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (Native.GetMonitorInfo(monitor, ref info) && !string.IsNullOrEmpty(info.Device))
            {
                var rect = info.Monitor;
                displays.Add(new(info.Device, info.Device, Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom),
                    (info.Flags & 1) != 0, monitor));
            }
            return true;
        }, 0);
        return displays.OrderByDescending(display => display.Primary).ThenBy(display => display.Bounds.Left)
            .ThenBy(display => display.Bounds.Top).ToArray();
    }

    public DesktopWindow? ResolveWindow(uint id)
    {
        lock (gate)
        {
            if (!DesktopSession.IsAvailable) return null;
            var w = windows.FirstOrDefault(item => item.Id == id);
            if (w is null || !Native.IsWindow(w.Handle) || !Native.IsWindowVisible(w.Handle) || Native.IsIconic(w.Handle) || Native.IsCloaked(w.Handle) || !Native.GetWindowRect(w.Handle, out var rect)) return null;
            Native.GetWindowThreadProcessId(w.Handle, out var pid);
            if (pid != w.ProcessId || rect.Right <= rect.Left || rect.Bottom <= rect.Top) return null;
            var bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            return w with { Bounds = bounds, VisibleBounds = WindowCaptureBounds.GetVisibleBounds(w.Handle, bounds) };
        }
    }
    public DesktopDisplay? ResolveDisplay(string id) => Displays().FirstOrDefault(d => d.Id == id);

    public bool Command(uint id, string action)
    {
        var w = ResolveWindow(id);
        if (w is null || !DesktopSession.IsAvailable || !Native.IsWindow(w.Handle)) return false;
        Native.GetWindowThreadProcessId(w.Handle, out var pid);
        if (pid != w.ProcessId) return false;
        return action switch
        {
            "close" => Native.PostMessage(w.Handle, 0x0010, 0, 0),
            "minimize" => Native.ShowWindowAsync(w.Handle, 6),
            "fullScreen" => Native.ShowWindowAsync(w.Handle, Native.IsZoomed(w.Handle) ? 9 : 3),
            _ => false
        };
    }
}

public static class DesktopSession
{
    internal static Point? CursorPosition()
    {
        return Native.GetCursorPos(out var position) ? new Point(position.X, position.Y) : null;
    }

    public static bool IsAvailable
    {
        get
        {
            if (!Native.ProcessIdToSessionId((uint)Environment.ProcessId, out uint session) || session != Native.WTSGetActiveConsoleSessionId()) return false;
            var desktop = Native.OpenInputDesktop(0, false, 0x0001);
            if (desktop == 0) return false;
            try
            {
                var name = new StringBuilder(256);
                return Native.GetUserObjectInformation(desktop, 2, name, name.Capacity * 2, out _) && name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
            }
            finally { Native.CloseDesktop(desktop); }
        }
    }
}

internal static partial class Native
{
    [DllImport("user32.dll")] internal static extern nint MonitorFromWindow(nint window, uint flags);
    [StructLayout(LayoutKind.Sequential)] internal struct POINT { public int X, Y; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetCursorPos(out POINT point);
    internal delegate bool MonitorEnumProc(nint monitor, nint dc, nint rect, nint data);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct MONITORINFOEX
    {
        public uint Size;
        public RECT Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string? Device;
    }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool EnumDisplayMonitors(nint dc, nint clipRect, MonitorEnumProc callback, nint data);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetMonitorInfo(nint monitor, ref MONITORINFOEX info);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
    internal static bool IsCloaked(nint hwnd) => DwmGetWindowAttribute(hwnd, 14, out int value, sizeof(int)) == 0 && value != 0;
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindow(nint hwnd);
    internal delegate bool EnumWindowsProc(nint hwnd, nint lparam);
    [StructLayout(LayoutKind.Sequential)] internal struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool EnumWindows(EnumWindowsProc proc, nint param);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] internal static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] internal static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetWindowText(nint hwnd, StringBuilder text, int count);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool PostMessage(nint hwnd, uint message, nint wparam, nint lparam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool ProcessIdToSessionId(uint process, out uint session);
    [DllImport("kernel32.dll")] internal static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32.dll", SetLastError = true)] internal static extern nint OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetUserObjectInformation(nint obj, int index, StringBuilder information, int length, out int needed);
}



