using System.Drawing;
using System.Runtime.InteropServices;
using Sill.Windows.Protocol;

namespace Sill.Windows.Desktop;

internal interface ISharedWindowPlatform
{
    bool Available { get; }
    DesktopWindow? Resolve(uint id);
    DesktopWindow? ResolveForRestore(DesktopWindow saved) => Resolve(saved.Id);
    DesktopWindow? ResolveNormalForRestore(DesktopWindow saved) => null;
    bool RestoreNormalPlacement(DesktopWindow saved) => false;
    bool TryTrack(DesktopWindow window) => true;
    bool IsTracked(DesktopWindow window) => true;
    void Release(DesktopWindow window) { }
    bool CanResize(nint handle);
    uint Dpi(nint handle);
    Rectangle WorkArea(nint handle);
    bool Place(nint handle, Rectangle bounds, bool synchronous);
}

// One placement ledger for ordinary sizing and virtual staging. A local move ends our placement.
internal sealed class SharedWindowSize
{
    private readonly ISharedWindowPlatform platform;
    private DesktopWindow? original;
    private Rectangle requested;
    private Rectangle placed;
    private bool pending;
    private bool userChanged;
    internal bool HasStage { get; private set; }
    private (uint Window, double Width, double Height, double Scale, uint Dpi, Rectangle Area, bool Stage,
        (int Left, int Top, int Right, int Bottom) Insets)? last;
    internal SharedWindowSize(DesktopCatalog catalog) : this(new NativePlatform(catalog)) { }
    internal SharedWindowSize(ISharedWindowPlatform platform) => this.platform = platform;

    internal static Rectangle Fit(Rectangle window, Rectangle work, double width, double height, double scale, uint dpi)
    {
        int w = Math.Clamp((int)Math.Round(width / scale * dpi / 96), Math.Min(64, work.Width), work.Width);
        int h = Math.Clamp((int)Math.Round(height / scale * dpi / 96), Math.Min(64, work.Height), work.Height);
        return new(Math.Clamp(window.X, work.Left, work.Right - w), Math.Clamp(window.Y, work.Top, work.Bottom - h), w, h);
    }

    internal void Apply(uint id, Viewport? viewport) => Apply(id, viewport, null);
    internal uint StageDpi(uint id) => platform.Resolve(id) is { } selected ? platform.Dpi(selected.Handle) : 96;
    internal bool IsWithin(uint id, Rectangle area) => platform.Resolve(id) is { } current && area.Contains(current.CaptureBounds);
    internal void Apply(uint id, Viewport? viewport, Rectangle? stage)
    {
        if (!platform.Available) return;
        if (viewport is not { IsValid: true } || (stage is null && viewport.Scale is null)) { Restore(); return; }
        if (original is { } held && held.Id != id && !RestoreAfterSharing()) return;
        var window = platform.Resolve(id);
        if (window is null || !platform.CanResize(window.Handle)) return;
        if (original is { } saved)
        {
            if (window.Handle != saved.Handle || window.ProcessId != saved.ProcessId || !platform.IsTracked(saved))
            {
                Reset();
                return;
            }
            Observe(window.Bounds);
        }
        if (userChanged) return;
        var work = stage ?? platform.WorkArea(window.Handle);
        uint dpi = platform.Dpi(window.Handle);
        if (work.Width <= 0 || work.Height <= 0 || dpi == 0) return;
        double scale = viewport.Scale ?? 1;
        var visible = window.CaptureBounds;
        var insets = (Left: visible.Left - window.Bounds.Left, Top: visible.Top - window.Bounds.Top,
            Right: window.Bounds.Right - visible.Right, Bottom: window.Bounds.Bottom - visible.Bottom);
        var key = (id, viewport.Width, viewport.Height, scale, dpi, work, stage != null, insets);
        if (last == key) return;
        var bounds = stage is null ? visible : new Rectangle(work.Location, visible.Size);
        if (stage is not null)
        {
            // Constrain the two axes together on a fixed-size monitor. A client that
            // rotates should get a window with its new aspect ratio, even if it is tall.
            scale = Math.Max(scale, Math.Max(viewport.Width / work.Width, viewport.Height / work.Height) * dpi / 96);
        }
        var fitted = Fit(bounds, work, viewport.Width, viewport.Height, scale, dpi);
        var target = new Rectangle(fitted.Left - insets.Left, fitted.Top - insets.Top,
            fitted.Width + insets.Left + insets.Right, fitted.Height + insets.Top + insets.Bottom);
        if (target == window.Bounds) { last = key; return; }
        bool tracking = original is null;
        if (tracking && !platform.TryTrack(window)) return;
        if (!platform.Place(window.Handle, target, false))
        {
            if (tracking) platform.Release(window);
            return;
        }
        last = key;
        original ??= window;
        requested = target;
        var after = platform.Resolve(id);
        placed = after is not null && after.Handle == window.Handle && after.ProcessId == window.ProcessId
            ? after.Bounds : window.Bounds;
        pending = placed == window.Bounds && placed != requested;
        HasStage |= stage != null;
    }

    // SetWindowPos can be queued to the owning thread. Keep both the read-back and
    // requested frame until it runs, including a size constrained by the application.
    private void Observe(Rectangle bounds)
    {
        if (pending && bounds != placed && bounds.Location == requested.Location)
        {
            placed = bounds;
            pending = false;
        }
        if (bounds != placed && bounds != requested) userChanged = true;
    }

    private void Reset()
    {
        if (original is { } saved) platform.Release(saved);
        original = null; last = null; userChanged = false; HasStage = false; pending = false;
    }

    // Restoration is verified before the virtual output can be removed. Final
    // cleanup can also update a minimized or maximized window's normal position.
    internal bool Restore() => Restore(false);
    internal bool RestoreAfterSharing() => Restore(true);
    internal void Release() => Reset();
    private bool Restore(bool final)
    {
        if (original is not { } saved) { Reset(); return true; }
        if (!platform.Available) return false;
        DesktopWindow? current;
        try { current = platform.ResolveForRestore(saved); }
        catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception) { return false; }
        bool ours = current is not null && current.Handle == saved.Handle && current.ProcessId == saved.ProcessId && platform.IsTracked(saved);
        if (ours && !platform.CanResize(current!.Handle))
        {
            if (!final || platform.ResolveNormalForRestore(saved) is not { } normal) return false;
            Observe(normal.Bounds);
            if (!userChanged && !platform.RestoreNormalPlacement(saved)) return false;
            Reset();
            return true;
        }
        if (ours) Observe(current!.Bounds);
        if (ours && !userChanged && current is not null)
        {
            if (!platform.CanResize(current.Handle)) return false;
            if (!platform.Place(current.Handle, saved.Bounds, true)) return false;
        }
        Reset();
        return true;
    }

    private sealed class NativePlatform(DesktopCatalog catalog) : ISharedWindowPlatform
    {
        private readonly string placementProperty = "Sill.SharedWindowPlacement." + Guid.NewGuid().ToString("N");
        private WindowPlacement? originalPlacement;
        public bool Available => DesktopSession.IsAvailable;
        public DesktopWindow? Resolve(uint id) => catalog.ResolveWindow(id);
        public bool TryTrack(DesktopWindow window)
        {
            if (!Native.IsWindow(window.Handle)) return false;
            Native.GetWindowThreadProcessId(window.Handle, out uint pid);
            // Window properties belong to the window lifetime, unlike HWND and PID
            // values, which Windows can reuse after a window or process exits.
            var placement = new WindowPlacement { Length = (uint)Marshal.SizeOf<WindowPlacement>() };
            if (pid != window.ProcessId || !GetWindowPlacement(window.Handle, ref placement) ||
                !SetProp(window.Handle, placementProperty, 1)) return false;
            originalPlacement = placement;
            return true;
        }
        public bool IsTracked(DesktopWindow window) => GetProp(window.Handle, placementProperty) == 1;
        public void Release(DesktopWindow window)
        {
            if (IsTracked(window)) RemoveProp(window.Handle, placementProperty);
            originalPlacement = null;
        }
        public DesktopWindow? ResolveNormalForRestore(DesktopWindow saved)
        {
            if (!IsTracked(saved) || (!Native.IsIconic(saved.Handle) && !Native.IsZoomed(saved.Handle))) return null;
            var placement = new WindowPlacement { Length = (uint)Marshal.SizeOf<WindowPlacement>() };
            var info = new Native.MONITORINFOEX { Size = (uint)Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (!GetWindowPlacement(saved.Handle, ref placement) || !Native.GetMonitorInfo(MonitorFromWindow(saved.Handle, 2), ref info)) return null;
            var bounds = Rectangle.FromLTRB(placement.Normal.Left, placement.Normal.Top, placement.Normal.Right, placement.Normal.Bottom);
            bool tool = (Native.GetWindowLongPtr(saved.Handle, -20).ToInt64() & 0x80) != 0;
            return saved with { Bounds = NormalPlacementBounds(bounds, Rectangle.FromLTRB(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom),
                Rectangle.FromLTRB(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom), tool) };
        }
        public bool RestoreNormalPlacement(DesktopWindow saved)
        {
            if (!IsTracked(saved) || originalPlacement is not { } original || IsHungAppWindow(saved.Handle)) return false;
            bool minimized = Native.IsIconic(saved.Handle), maximized = Native.IsZoomed(saved.Handle);
            if (!minimized && !maximized) return false;
            var placement = new WindowPlacement { Length = (uint)Marshal.SizeOf<WindowPlacement>() };
            if (!GetWindowPlacement(saved.Handle, ref placement)) return false;
            // Reuse the original workspace rectangle exactly. Converting the saved
            // screen rectangle would lose taskbar offsets and DPI context.
            placement.Normal = original.Normal;
            placement.ShowCommand = 8; // SW_SHOWNA preserves the current state without activation.
            placement.Flags |= 4; // WPF_ASYNCWINDOWPLACEMENT keeps shutdown bounded for a busy owner.
            if (!SetWindowPlacement(saved.Handle, ref placement)) return false;
            var after = new WindowPlacement { Length = (uint)Marshal.SizeOf<WindowPlacement>() };
            return GetWindowPlacement(saved.Handle, ref after) && after.Normal.Equals(original.Normal) &&
                Native.IsIconic(saved.Handle) == minimized && Native.IsZoomed(saved.Handle) == maximized;
        }
        public DesktopWindow? ResolveForRestore(DesktopWindow saved)
        {
            // Hidden and minimized windows leave the selectable catalog, but their
            // placement must remain recoverable while their process still owns them.
            if (!Native.IsWindow(saved.Handle) || !IsTracked(saved)) return null;
            Native.GetWindowThreadProcessId(saved.Handle, out var pid);
            if (pid == 0) throw new IOException("The shared window owner could not be read.");
            if (pid != saved.ProcessId) return null;
            if (!Native.GetWindowRect(saved.Handle, out var bounds))
                throw new IOException("The shared window position could not be read.");
            return saved with { Bounds = Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom) };
        }
        public bool CanResize(nint handle) => !Native.IsZoomed(handle) && !Native.IsIconic(handle) &&
            (Native.GetWindowLongPtr(handle, -16).ToInt64() & 0x00040000) != 0;
        public uint Dpi(nint handle) => GetDpiForWindow(handle);
        public Rectangle WorkArea(nint handle)
        {
            var info = new Native.MONITORINFOEX { Size = (uint)Marshal.SizeOf<Native.MONITORINFOEX>() };
            return Native.GetMonitorInfo(MonitorFromWindow(handle, 2), ref info)
                ? Rectangle.FromLTRB(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom) : Rectangle.Empty;
        }
        public bool Place(nint handle, Rectangle rect, bool synchronous)
        {
            if ((synchronous && IsHungAppWindow(handle)) ||
                !SetWindowPos(handle, 0, rect.X, rect.Y, rect.Width, rect.Height, 0x4000 | 0x0010 | 0x0200 | 0x0004)) return false;
            if (!synchronous) return true;
            // Verify the complete frame after an asynchronous request. A matching
            // location alone can still contain the previous fitted size.
            if (!Native.GetWindowRect(handle, out var actual)) return false;
            if (Matches(actual, rect)) return true;
            // A new application minimum or maximum can prevent the saved size.
            // Query its declared limits with a bounded timeout, then read back the
            // constrained frame. A busy owner is retried without blocking the host.
            var limits = new MinMaxInfo();
            if (SendMessageTimeout(handle, 0x0024, 0, ref limits, 3, 25, out _) == 0) return false;
            int minWidth = Math.Max(1, limits.Minimum.X), minHeight = Math.Max(1, limits.Minimum.Y);
            int maxWidth = limits.MaximumTrack.X > 0 ? Math.Max(minWidth, limits.MaximumTrack.X) : int.MaxValue;
            int maxHeight = limits.MaximumTrack.Y > 0 ? Math.Max(minHeight, limits.MaximumTrack.Y) : int.MaxValue;
            var constrained = new Rectangle(rect.Location, new Size(Math.Clamp(rect.Width, minWidth, maxWidth),
                Math.Clamp(rect.Height, minHeight, maxHeight)));
            return Native.GetWindowRect(handle, out actual) && Matches(actual, constrained);
        }
        private static bool Matches(Native.RECT actual, Rectangle expected) =>
            Math.Abs((long)actual.Left - expected.Left) <= 2 && Math.Abs((long)actual.Top - expected.Top) <= 2 &&
            Math.Abs((long)actual.Right - expected.Right) <= 2 && Math.Abs((long)actual.Bottom - expected.Bottom) <= 2;
    }

    internal static Rectangle NormalPlacementBounds(Rectangle normal, Rectangle monitor, Rectangle work, bool toolWindow)
    {
        if (!toolWindow) normal.Offset(work.Left - monitor.Left, work.Top - monitor.Top);
        return normal;
    }

    [StructLayout(LayoutKind.Sequential)] private struct WindowPlacement
    {
        internal uint Length, Flags, ShowCommand;
        internal Native.POINT Minimum, Maximum;
        internal Native.RECT Normal;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MinMaxInfo
    {
        internal Native.POINT Reserved, Maximum, MaximumPosition, Minimum, MaximumTrack;
    }

    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "SetPropW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetProp(nint window, string name, nint value);
    [DllImport("user32.dll", EntryPoint = "GetPropW", CharSet = CharSet.Unicode)] private static extern nint GetProp(nint window, string name);
    [DllImport("user32.dll", EntryPoint = "RemovePropW", CharSet = CharSet.Unicode)] private static extern nint RemoveProp(nint window, string name);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowPlacement(nint window, ref WindowPlacement placement);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPlacement(nint window, ref WindowPlacement placement);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)] private static extern nint SendMessageTimeout(
        nint window, uint message, nuint parameter, ref MinMaxInfo limits, uint flags, uint timeout, out nuint result);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsHungAppWindow(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}
