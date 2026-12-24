using Sill.Windows.Protocol;

namespace Sill.Windows.Host;

// The newest valid viewport controls sizing. Each connection retains its own
// text-scale history so a new viewer with sizing off cannot end another's fit.
internal sealed class HostViewports<TPeer> where TPeer : notnull
{
    private readonly Dictionary<TPeer, LinkedListNode<(TPeer Peer, Viewport Viewport)>> peers = [];
    private readonly LinkedList<(TPeer Peer, Viewport Viewport)> updates = [];
    internal Viewport? Latest => updates.Last?.Value.Viewport;
    internal TPeer? LatestPeer => updates.Last is { } last ? last.Value.Peer : default;

    internal bool TryUpdate(TPeer peer, Viewport viewport, bool available, out bool restore)
    {
        restore = false;
        if (!available || !viewport.IsValid) return false;
        if (peers.TryGetValue(peer, out var previous))
        {
            var old = previous.Value.Viewport;
            if (old.Width == viewport.Width && old.Height == viewport.Height && old.Scale == viewport.Scale)
            {
                // Cursor, input and frame-rate changes can resend the same window size.
                previous.Value = (peer, viewport);
                return true;
            }
            restore = previous.Value.Viewport.Scale is not null && viewport.Scale is null;
            updates.Remove(previous);
        }
        peers[peer] = updates.AddLast((peer, viewport));
        return true;
    }

    internal void Remove(TPeer peer)
    {
        if (peers.Remove(peer, out var node)) updates.Remove(node);
    }
    internal void Clear() { peers.Clear(); updates.Clear(); }
}
