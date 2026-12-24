namespace Sill.Windows.Audio;

// Endpoint loopback includes local playback. Silence Sill's player on that output
// while capture runs so it cannot retransmit its received stream.
internal static class AudioCaptureGuard
{
    private static readonly object gate = new();
    private static readonly Dictionary<string, int> captures = new(StringComparer.Ordinal);
    internal static bool IsCaptured(string? endpoint)
    {
        lock (gate) return endpoint is not null && captures.ContainsKey(endpoint);
    }
    internal static IDisposable Acquire(string endpoint)
    {
        lock (gate) captures[endpoint] = captures.GetValueOrDefault(endpoint) + 1;
        return new Lease(endpoint);
    }
    private sealed class Lease(string endpoint) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                if (captures[endpoint] == 1) captures.Remove(endpoint);
                else captures[endpoint]--;
            }
        }
    }
}
