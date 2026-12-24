using System.Drawing;
using Sill.Windows.Desktop;
using Sill.Windows.Protocol;

namespace Sill.Windows.Host;

// Each app keeps its own original placement until this desktop stops being shared.
internal sealed class VirtualDesktopApps(Func<SharedWindowSize> create)
{
    private readonly Dictionary<uint, SharedWindowSize> moved = [];
    internal bool Restoring { get; private set; }

    internal bool Place(DesktopWindow window, Rectangle area)
    {
        if (Restoring || window.Minimized || area.Width <= 0 || area.Height <= 0) return false;
        if (area.Contains(window.CaptureBounds)) return true;
        if (!moved.TryGetValue(window.Id, out var ledger))
        {
            ledger = create();
            uint dpi = ledger.StageDpi(window.Id);
            if (dpi == 0) return false;
            // Preserve the visible size when possible. The ledger handles non-client insets.
            var bounds = window.CaptureBounds;
            var viewport = new Viewport(Math.Min(16384, Math.Min(bounds.Width, area.Width) * 96d / dpi),
                Math.Min(16384, Math.Min(bounds.Height, area.Height) * 96d / dpi), 1, null);
            ledger.Apply(window.Id, viewport, area);
            if (!ledger.HasStage) return false;
            moved.Add(window.Id, ledger);
        }
        // A queued SetWindowPos may complete on a later poll. Never move a window twice.
        return ledger.IsWithin(window.Id, area);
    }

    internal bool Restore()
    {
        foreach (var (id, ledger) in moved.ToArray())
            if (ledger.RestoreAfterSharing()) moved.Remove(id);
        Restoring = moved.Count > 0;
        return !Restoring;
    }

    internal void Release()
    {
        foreach (var ledger in moved.Values) ledger.Release();
        moved.Clear();
        Restoring = false;
    }
}
