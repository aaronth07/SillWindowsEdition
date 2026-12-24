using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

internal readonly record struct ViewerPenReading(double X, double Y, float Pressure, float XTilt, float YTilt,
    ulong Timestamp, bool InContact);

internal sealed class ViewerPenRouting
{
    internal uint? SuppressedContact { get; private set; }
    private uint? legacyContact;

    internal bool UsePen(uint pointer, PenPhase phase, bool contact, bool enabled, bool supported)
    {
        if (SuppressedContact == pointer)
        {
            if (phase == PenPhase.Down) SuppressedContact = null;
            else
            {
                if (!contact || phase == PenPhase.Up) SuppressedContact = null;
                return true;
            }
        }
        if (legacyContact == pointer)
        {
            if (phase is PenPhase.Down or PenPhase.Up) legacyContact = null;
            if (phase != PenPhase.Down) return false;
        }
        if (enabled && supported) return true;
        if (phase == PenPhase.Down) legacyContact = pointer;
        return false;
    }

    internal void Suppress(uint? pointer) => SuppressedContact = pointer;
}

// This state belongs to one viewer session. Windows timestamps are microseconds;
// the stock pen protocol carries only milliseconds elapsed since the tip landed.
internal sealed class ViewerPen
{
    internal uint? PointerId { get; private set; }
    internal bool IsDown { get; private set; }
    private bool present;
    private ulong startedAt, lastTimestamp;
    private ViewerPenReading? lastReading;

    internal static bool Supported(RemoteCatalog? catalog) => catalog?.Pencil >= 1;

    internal static PenSample Sample(ViewerPenReading reading, ulong? start = null)
    {
        double? altitude = null, azimuth = null;
        if (float.IsFinite(reading.XTilt) && float.IsFinite(reading.YTilt))
        {
            double x = Math.Tan(Math.Clamp(reading.XTilt, -90, 90) * Math.PI / 180);
            double y = Math.Tan(Math.Clamp(reading.YTilt, -90, 90) * Math.PI / 180);
            altitude = Math.Atan2(1, Math.Sqrt(x * x + y * y));
            azimuth = (Math.Atan2(y, x) + 2 * Math.PI) % (2 * Math.PI);
        }
        return new(reading.X, reading.Y,
            reading.InContact && float.IsFinite(reading.Pressure) ? Math.Clamp((double)reading.Pressure, 0, 1) : null,
            altitude, azimuth, start is { } beginning ? (reading.Timestamp >= beginning ? (reading.Timestamp - beginning) / 1000d : 0) : null);
    }

    internal bool Down(uint pointer, ViewerPenReading reading, Func<PenInput, bool> send)
    {
        if (!reading.InContact || IsDown && PointerId == pointer) return false;
        if (PointerId is { } previous && previous != pointer) Reset(send);
        if (!send(new(PenPhase.Down, [Sample(reading)]))) return false;
        PointerId = pointer;
        startedAt = lastTimestamp = reading.Timestamp;
        lastReading = reading;
        IsDown = present = true;
        return true;
    }

    internal void Move(uint pointer, IEnumerable<ViewerPenReading> readings, Func<PenInput, bool> send)
    {
        if (!IsDown || PointerId != pointer) return;
        var batch = new List<PenSample>(PenInput.MaxSamples);
        foreach (var reading in readings.OrderBy(point => point.Timestamp))
        {
            if (!reading.InContact || reading.Timestamp < lastTimestamp || reading == lastReading) continue;
            batch.Add(Sample(reading, startedAt));
            lastReading = reading;
            lastTimestamp = reading.Timestamp;
            if (batch.Count < PenInput.MaxSamples) continue;
            if (!send(new(PenPhase.Move, batch.ToArray()))) return;
            batch.Clear();
        }
        if (batch.Count > 0) send(new(PenPhase.Move, batch.ToArray()));
    }

    internal void Hover(uint pointer, ViewerPenReading reading, Func<PenInput, bool> send)
    {
        if (IsDown || reading.InContact) return;
        if (PointerId is { } previous && previous != pointer) Reset(send);
        if (!send(new(PenPhase.Hover, [Sample(reading)]))) return;
        PointerId = pointer;
        present = true;
    }

    internal void Up(uint pointer, ViewerPenReading reading, Func<PenInput, bool> send)
    {
        if (PointerId != pointer || !IsDown) return;
        IsDown = false;
        reading = reading with { Timestamp = Math.Max(reading.Timestamp, lastTimestamp), InContact = false };
        send(new(PenPhase.Up, [Sample(reading, startedAt) with { Pressure = 0 }]));
        lastReading = null;
    }

    internal void Leave(uint pointer, Func<PenInput, bool> send)
    {
        // Captured contact can move outside the picture and still owns its release.
        if (PointerId == pointer && !IsDown) Reset(send);
    }

    internal void Reset(Func<PenInput, bool> send)
    {
        bool cancel = IsDown, leave = present;
        PointerId = null;
        IsDown = present = false;
        lastReading = null;
        if (cancel) send(new(PenPhase.Cancel, []));
        if (leave) send(new(PenPhase.Leave, []));
    }
}
