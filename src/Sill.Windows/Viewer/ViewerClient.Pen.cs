namespace Sill.Windows.Viewer;

internal sealed partial class ViewerClient
{
    internal bool PenPressureEnabled(string address, int port)
        => pins.TryGetValue(Key(address, port), out var host) && host.PenPressure;

    internal void SetPenPressureEnabled(string address, int port, bool enabled)
    {
        lock (compatibilityGate)
        {
            if (!pins.TryGetValue(Key(address, port), out var host))
                throw new ArgumentException("Pair with this host before saving pen input preferences.");
            UpdatePeerPins(host.Fingerprint, pin => pin with { PenPressure = enabled });
        }
    }
}
