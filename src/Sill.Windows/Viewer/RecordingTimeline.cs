namespace Sill.Windows.Viewer;

// Host capture timestamps keep sound and picture together. Arrival time bridges host clock changes.
internal sealed class RecordingTimeline
{
    private readonly (long Second, double Offset, bool Present)[] offsets = new (long, double, bool)[10];
    private readonly Queue<double> recentStamps = new(8);
    private double minimumOffset;
    private double lastArrival, lastTime, anchor;
    private int lateFrames;
    internal bool Started { get; private set; }
    internal const double Tick = 1d / 90000;

    internal void Start(double stamp, double arrival, double startArrival)
    {
        stamp = ValidStamp(stamp) ? stamp : arrival;
        minimumOffset = arrival - stamp;
        anchor = startArrival - minimumOffset;
        NewPictureChain();
        lastArrival = startArrival;
        lastTime = -Tick;
        Started = true;
    }

    internal double? Video(double stamp, double arrival)
    {
        stamp = ValidStamp(stamp) ? stamp : arrival;
        if (recentStamps.Contains(stamp)) return null;
        if (recentStamps.Count == 8) recentStamps.Dequeue();
        recentStamps.Enqueue(stamp);
        double offset = arrival - stamp;
        double delta = offset - minimumOffset;
        lateFrames = delta > 1 ? lateFrames + 1 : 0;
        if (delta < -1 || lateFrames >= 3)
        {
            anchor = stamp - (lastTime + Math.Max(0, arrival - lastArrival));
            Array.Clear(offsets);
            lateFrames = 0;
            minimumOffset = offset;
        }
        long second = (long)Math.Floor(arrival);
        ref var bucket = ref offsets[(int)((second % 10 + 10) % 10)];
        bucket = (second, bucket.Present && bucket.Second == second ? Math.Min(bucket.Offset, offset) : offset, true);
        minimumOffset = offset;
        foreach (var reading in offsets)
            if (reading.Present && second - reading.Second < 10) minimumOffset = Math.Min(minimumOffset, reading.Offset);
        lastArrival = arrival;
        return lastTime = Math.Max(lastTime + Tick, stamp - anchor);
    }

    internal double Audio(double stamp, double arrival)
    {
        // An audio packet cannot have been captured after it arrived. A drifting host
        // audio clock must not extend the recording past Stop or a video format change.
        double received = arrival - minimumOffset;
        if (ValidStamp(stamp) && Math.Abs(received - stamp) < 1) return Math.Min(stamp, received) - anchor;
        return received - anchor;
    }

    internal double End(double arrival) => Math.Max(lastTime + Tick, arrival - minimumOffset - anchor);
    internal void NewPictureChain() => recentStamps.Clear();
    private static bool ValidStamp(double stamp) => stamp > 0 && stamp < 1e11;
}
