using System.Drawing;
using Sill.Windows.Protocol;

namespace Sill.Windows.Desktop;

internal interface IRemotePenSink : IDisposable
{
    bool IsSupported { get; }
    bool Inject(RemotePenEvent sample);
    /// <summary>Retires the device and its pointers without injecting a location.</summary>
    void Reset();
}

internal readonly record struct RemotePenEvent(Point Position, uint Flags, uint Mask, uint Pressure, int TiltX, int TiltY);

internal static class PenPointerFlags
{
    internal const uint InRange = 0x2, InContact = 0x4, FirstButton = 0x10;
    internal const uint Canceled = 0x8000, Down = 0x10000, Update = 0x20000, Up = 0x40000;
    internal const uint Pressure = 0x1, TiltX = 0x4, TiltY = 0x8;
}

/// <summary>Maintains one synthetic pen, checking the selected source before every sample.</summary>
internal sealed class RemotePen : IDisposable
{
    private readonly Func<InputTarget?> target;
    private readonly IRemotePenSink sink;
    private readonly IInputSink guard;
    private readonly object gate = new();
    private InputTarget? activeTarget;
    private RemotePenEvent last;
    private bool contact, inRange, disposed;

    internal RemotePen(Func<InputTarget?> target, IRemotePenSink? sink = null, IInputSink? guard = null)
    {
        this.target = target;
        this.sink = sink ?? new WindowsRemotePenSink();
        this.guard = guard ?? new WindowsInputSink();
    }

    internal bool IsSupported { get { lock (gate) return !disposed && sink.IsSupported; } }
    internal bool HasContact { get { lock (gate) return contact; } }
    internal bool IsInRange { get { lock (gate) return inRange; } }

    internal bool TargetAcceptsInput()
    {
        lock (gate)
        {
            var current = target();
            return !disposed && sink.IsSupported && current is not null &&
                (!inRange || current == activeTarget) && guard.Available(current, inRange ? last.Position : null);
        }
    }

    internal bool Input(PenInput input)
    {
        lock (gate)
        {
            if (disposed || !sink.IsSupported) return false;
            if (!Valid(input)) { ReleaseCore(); return false; }
            if (input.Phase == PenPhase.Leave) { ReleaseCore(false); return true; }
            if (input.Phase == PenPhase.Cancel && input.Samples.Count == 0) { ReleaseCore(); return true; }
            if ((input.Phase is PenPhase.Hover or PenPhase.Down) && contact ||
                (input.Phase is PenPhase.Move or PenPhase.Up) && !contact)
            {
                ReleaseCore();
                return false;
            }
            foreach (var sample in input.Samples)
            {
                var current = target();
                if (current is null || inRange && current != activeTarget ||
                    !TryPoint(current, sample.X, sample.Y, out var position) || !guard.Available(current, position))
                {
                    ReleaseCore();
                    return false;
                }
                if (input.Phase == PenPhase.Cancel)
                {
                    // Cancellation can finish only an existing pointer. A supplied location is
                    // accepted only after the same source and hit-test checks as a move.
                    if (inRange) last = last with { Position = position };
                    ReleaseCore();
                    return true;
                }
                uint flags = input.Phase switch
                {
                    PenPhase.Down => PenPointerFlags.InRange | PenPointerFlags.InContact | PenPointerFlags.FirstButton | PenPointerFlags.Down,
                    PenPhase.Move => PenPointerFlags.InRange | PenPointerFlags.InContact | PenPointerFlags.FirstButton | PenPointerFlags.Update,
                    PenPhase.Up => PenPointerFlags.InRange | PenPointerFlags.Up,
                    _ => PenPointerFlags.InRange | PenPointerFlags.Update
                };
                var reading = Convert(sample, position, flags);
                if (!sink.Inject(reading))
                {
                    if (inRange) ReleaseCore(); else sink.Reset();
                    return false;
                }
                last = reading;
                activeTarget = current;
                inRange = true;
                contact = input.Phase is PenPhase.Down or PenPhase.Move;
            }
            return true;
        }
    }

    internal void ReleaseAll() { lock (gate) ReleaseCore(); }

    private void ReleaseCore(bool canceled = true)
    {
        if (inRange)
        {
            // A new window may now cover the last accepted point. Retiring the device clears
            // its contact without posting a pointer packet at an unauthorized location.
            var current = target();
            if (sink.IsSupported && current is not null && current == activeTarget && guard.Available(current, last.Position))
            {
                uint flags = (contact ? PenPointerFlags.Up : PenPointerFlags.Update) | (canceled ? PenPointerFlags.Canceled : 0);
                if (!sink.Inject(last with { Flags = flags, Mask = last.Mask | PenPointerFlags.Pressure, Pressure = 0 })) sink.Reset();
            }
            else sink.Reset();
        }
        contact = inRange = false;
        activeTarget = null;
        last = default;
    }

    private static bool TryPoint(InputTarget current, double x, double y, out Point point)
    {
        point = default;
        if (current.Bounds.Width <= 0 || current.Bounds.Height <= 0 || x < 0 || x > 1 || y < 0 || y > 1) return false;
        long px = (long)current.Bounds.Left + (long)Math.Round(x * (current.Bounds.Width - 1));
        long py = (long)current.Bounds.Top + (long)Math.Round(y * (current.Bounds.Height - 1));
        if (px < int.MinValue || px > int.MaxValue || py < int.MinValue || py > int.MaxValue) return false;
        point = new((int)px, (int)py);
        return true;
    }

    private static bool Valid(PenInput input)
    {
        int count = input.Samples.Count;
        if (count > PenInput.MaxSamples || (input.Phase switch
        {
            PenPhase.Hover or PenPhase.Down or PenPhase.Up => count != 1,
            PenPhase.Move => count < 1,
            PenPhase.Cancel => count > 1,
            PenPhase.Leave => false,
            _ => true
        })) return false;
        return input.Phase == PenPhase.Leave || input.Samples.All(sample =>
            double.IsFinite(sample.X) && double.IsFinite(sample.Y) &&
            Finite(sample.Pressure) && Finite(sample.Altitude) && Finite(sample.Azimuth) && Finite(sample.Time));
    }

    private static bool Finite(double? value) => value is null || double.IsFinite(value.Value);

    internal static RemotePenEvent Convert(PenSample sample, Point position, uint flags)
    {
        uint mask = 0, pressure = 0;
        int tiltX = 0, tiltY = 0;
        if (sample.Pressure is { } force)
        {
            mask |= PenPointerFlags.Pressure;
            pressure = (flags & PenPointerFlags.InContact) != 0 ? (uint)Math.Round(Math.Clamp(force, 0, 1) * 1024) : 0;
        }
        if (sample.Altitude is { } altitude && sample.Azimuth is { } azimuth)
        {
            mask |= PenPointerFlags.TiltX | PenPointerFlags.TiltY;
            altitude = Math.Clamp(altitude, 0, Math.PI / 2);
            double z = Math.Sin(altitude), radius = Math.Cos(altitude);
            // Windows uses the angle projected onto each axis. Frame +Y points down,
            // matching positive Windows tiltY (toward the user).
            tiltX = AxisTilt(radius * Math.Cos(azimuth), z);
            tiltY = AxisTilt(radius * Math.Sin(azimuth), z);
        }
        return new(position, flags, mask, pressure, tiltX, tiltY);
    }

    private static int AxisTilt(double component, double z) =>
        Math.Abs(component) < 1e-12 ? 0 : (int)Math.Round(Math.Atan2(component, z) * 180 / Math.PI);

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            ReleaseCore();
            disposed = true;
            sink.Dispose();
        }
    }
}
