namespace Sill.Windows.Viewer;

internal sealed class ViewerKeyframeRecovery
{
    private readonly object gate = new();
    private readonly double[] roundTrips = new double[4];
    private int roundTripIndex;
    private long nextRequest;
    private long lastRequest = -2_000;
    private int attempts;
    private bool waiting;
    private CancellationTokenSource? senderWait;

    internal long NextRequest
    {
        get { lock (gate) return waiting ? nextRequest : long.MaxValue; }
    }

    internal void ArmSender(CancellationTokenSource timer, long nextPing)
    {
        lock (gate)
        {
            senderWait = timer;
            long due = waiting ? Math.Min(nextRequest, nextPing) : nextPing;
            timer.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, due - Environment.TickCount64)));
        }
    }

    internal void DisarmSender()
    {
        lock (gate) senderWait = null;
    }

    internal void ReportDamage(long now)
    {
        lock (gate)
        {
            if (waiting) return;
            waiting = true;
            nextRequest = Math.Max(now, lastRequest + 2_000);
            senderWait?.CancelAfter(1);
        }
    }

    internal void AwaitKeyframe(long now)
    {
        lock (gate)
        {
            if (waiting) return;
            waiting = true;
            nextRequest = Math.Max(now + 1_000, lastRequest + 2_000);
            senderWait?.CancelAfter(1);
        }
    }

    internal void ReportKeyframe()
    {
        lock (gate) { waiting = false; attempts = 0; }
    }

    internal void ReportRoundTrip(double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds < 0) return;
        lock (gate)
        {
            roundTrips[roundTripIndex] = milliseconds;
            roundTripIndex = (roundTripIndex + 1) % roundTrips.Length;
        }
    }

    internal bool TryRequest(long now)
    {
        lock (gate)
        {
            if (!waiting || now < nextRequest) return false;
            lastRequest = now;
            double initialWait = Math.Max(4_000, 4 * roundTrips.Max());
            nextRequest = now + (long)Math.Min(32_000, initialWait * (1 << attempts));
            attempts = Math.Min(attempts + 1, 3);
            return true;
        }
    }
}
