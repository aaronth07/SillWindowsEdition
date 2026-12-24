using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Sill.Windows.Desktop;

public sealed record DesktopMenuItem(string Id, string Title, bool Enabled, bool Separator, bool Checked, string? Key, IReadOnlyList<DesktopMenuItem>? Children, uint Command);
public sealed record DesktopMenuSnapshot(int Version, uint WindowId, IReadOnlyList<DesktopMenuItem> Items);

/// <summary>Reads Win32 menus and accessible application menus for the selected foreground window.</summary>
public sealed class DesktopMenus(DesktopCatalog catalog)
{
    private readonly object gate = new();
    private string fingerprint = "";
    private int version;
    private AccessibleMenuRequest? accessibleRequest;
    private AccessibleMenuResponse? accessibleSnapshot;
    private long nextAccessibleRead;
    private long accessibleHandle;
    private int accessiblePid;
    private bool accessibleReadPending;
    private bool accessibleActionPending;
    private int accessibleGeneration;
    public DesktopMenuSnapshot? Snapshot(uint windowId)
    {
        lock (gate)
        {
            var window = catalog.ResolveWindow(windowId);
            if (window is null || Native.GetAncestor(Native.GetForegroundWindow(), 2) != window.Handle) return null;
            nint menu = Native.GetMenu(window.Handle);
            int remaining = 500;
            IReadOnlyList<DesktopMenuItem> items;
            if (menu != 0)
            {
                accessibleRequest = null;
                accessibleSnapshot = null;
                items = Read(menu, "", 0, ref remaining);
            }
            else
            {
                if (accessibleHandle != (long)window.Handle || accessiblePid != window.ProcessId)
                {
                    accessibleHandle = (long)window.Handle;
                    accessiblePid = window.ProcessId;
                    accessibleRequest = null;
                    accessibleSnapshot = null;
                    nextAccessibleRead = 0;
                }
                if (!accessibleReadPending && !accessibleActionPending && Environment.TickCount64 >= nextAccessibleRead)
                {
                    var request = MakeRequest(window);
                    nextAccessibleRead = Environment.TickCount64 + 2000;
                    if (request is not null)
                    {
                        accessibleReadPending = true;
                        int generation = accessibleGeneration;
                        _ = Task.Run(() =>
                        {
                            var response = AccessibleMenuWorker.Query(request);
                            lock (gate)
                            {
                                if (accessibleHandle == request.Handle && accessiblePid == request.ProcessId && generation == accessibleGeneration)
                                {
                                    accessibleRequest = request;
                                    accessibleSnapshot = response;
                                }
                                accessibleReadPending = false;
                            }
                        });
                    }
                }
                items = accessibleSnapshot?.Items ?? [];
            }
            string state = windowId + ":" + JsonSerializer.Serialize(items);
            if (state != fingerprint) { fingerprint = state; version = version == int.MaxValue ? 1 : version + 1; }
            return new(version, windowId, items);
        }
    }
    public bool Press(uint windowId, int expectedVersion, string id, string title) =>
        PressWithResult(windowId, expectedVersion, id, title) == DesktopMenuActionResult.Invoked;

    public DesktopMenuActionResult PressWithResult(uint windowId, int expectedVersion, string id, string title, Func<bool>? authorize = null)
    {
        if (authorize is not null && !authorize()) return DesktopMenuActionResult.Rejected;
        AccessibleMenuRequest? action = null;
        lock (gate)
        {
            var snapshot = Snapshot(windowId);
            if (snapshot is null || snapshot.Version != expectedVersion || string.IsNullOrEmpty(id) || string.IsNullOrEmpty(title)) return DesktopMenuActionResult.Rejected;
            var item = Find(snapshot.Items, id);
            if (item is null || item.Title != title || !item.Enabled || item.Separator) return DesktopMenuActionResult.Rejected;
            var window = catalog.ResolveWindow(windowId);
            if (window is null || Native.GetAncestor(Native.GetForegroundWindow(), 2) != window.Handle) return DesktopMenuActionResult.Rejected;
            if (accessibleRequest is { } request && accessibleSnapshot is { } accessible)
            {
                if ((long)window.Handle != request.Handle || window.ProcessId != request.ProcessId) return DesktopMenuActionResult.Rejected;
                action = request with { ExpectedHash = accessible.Hash, Id = id, Title = title };
                // Consume the snapshot before crossing the process boundary. It cannot be used twice.
                accessibleSnapshot = null;
                accessibleActionPending = true;
                accessibleGeneration++;
                nextAccessibleRead = 0;
            }
            else
            {
                if (item.Children is not null || item.Command is 0 or > 65535) return DesktopMenuActionResult.Rejected;
                return Native.PostMessage(window.Handle, 0x111, (nint)item.Command, 0) ? DesktopMenuActionResult.Invoked : DesktopMenuActionResult.Rejected;
            }
        }
        try
        {
            var response = AccessibleMenuWorker.Query(action, authorize);
            return response?.Result ?? DesktopMenuActionResult.Unknown;
        }
        finally
        {
            lock (gate) accessibleActionPending = false;
        }
    }

    private static AccessibleMenuRequest? MakeRequest(DesktopWindow window)
    {
        try
        {
            using var process = Process.GetProcessById(window.ProcessId);
            var title = new StringBuilder(4096);
            Native.GetWindowText(window.Handle, title, title.Capacity);
            return new((long)window.Handle, window.ProcessId, process.StartTime.ToUniversalTime().Ticks, title.ToString());
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException) { return null; }
    }
    private static DesktopMenuItem? Find(IReadOnlyList<DesktopMenuItem> items, string id)
    {
        foreach (var item in items)
        {
            if (item.Id == id) return item;
            if (item.Children is not null && Find(item.Children, id) is { } child) return child;
        }
        return null;
    }
    private static List<DesktopMenuItem> Read(nint menu, string prefix, int depth, ref int remaining)
    {
        var result = new List<DesktopMenuItem>();
        if (depth >= 8) return result;
        int count = Math.Min(Native.GetMenuItemCount(menu), remaining);
        for (int i = 0; i < count && remaining > 0; i++)
        {
            remaining--;
            uint state = Native.GetMenuState(menu, (uint)i, 0x400);
            if (state == uint.MaxValue) continue;
            var text = new StringBuilder(1024);
            Native.GetMenuString(menu, (uint)i, text, text.Capacity, 0x400);
            string[] parts = text.ToString().Split('\t', 2);
            string title = parts[0].Replace("&&", "\u0001").Replace("&", "").Replace("\u0001", "&");
            string id = prefix.Length == 0 ? i.ToString() : prefix + "." + i;
            nint submenu = Native.GetSubMenu(menu, i);
            IReadOnlyList<DesktopMenuItem>? children = submenu == 0 ? null : Read(submenu, id, depth + 1, ref remaining);
            result.Add(new(id, title, (state & 3) == 0, (state & 0x800) != 0, (state & 8) != 0, parts.Length > 1 ? parts[1] : null, children, Native.GetMenuItemID(menu, i)));
        }
        return result;
    }
}

internal static partial class Native
{
    [DllImport("user32.dll")] internal static extern nint GetMenu(nint hwnd);
    [DllImport("user32.dll")] internal static extern int GetMenuItemCount(nint menu);
    [DllImport("user32.dll")] internal static extern uint GetMenuState(nint menu, uint item, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetMenuString(nint menu, uint item, StringBuilder value, int max, uint flags);
    [DllImport("user32.dll")] internal static extern nint GetSubMenu(nint menu, int position);
    [DllImport("user32.dll")] internal static extern uint GetMenuItemID(nint menu, int position);
}
