namespace Sill.Windows.Viewer;

internal sealed class ViewerViewportSchedule
{
    internal const int IntervalMilliseconds = 80;
    internal long? DueAt { get; private set; }
    internal ViewerViewport? LastSent { get; private set; }

    // The host applies its own limit. The display's refresh rate remains separate
    // from this preference so changing it does not recreate a remote display.
    internal static int RequestedFps(int choice, int? refreshRate, bool remote, bool energySaver) => choice switch
    {
        1 => 60,
        2 => 120,
        3 => 30,
        _ => Math.Min(refreshRate is >= 24 and <= 1000 ? refreshRate.Value : 60, remote || energySaver ? 60 : 120)
    };

    internal bool Request(long now)
    {
        if (DueAt is not null) return false;
        DueAt = now + IntervalMilliseconds;
        return true;
    }

    internal void BeginDelivery() => DueAt = null;
    private bool sourceChanged;
    internal bool HasChanged(ViewerViewport viewport) => sourceChanged || viewport != LastSent;
    internal void Acknowledge(ViewerViewport viewport) { LastSent = viewport; sourceChanged = false; }
    internal void SourceChanged() => sourceChanged = true;
    internal void Reset() { DueAt = null; LastSent = null; sourceChanged = false; }
}
