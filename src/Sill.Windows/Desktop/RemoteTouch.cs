using System.Drawing;
using static Sill.Windows.Desktop.PenPointerFlags;

namespace Sill.Windows.Desktop;

/// <summary>One Sill primary button sequence becomes one Windows touch contact.</summary>
internal sealed class RemoteTouch(ISyntheticPointerApi api) : SyntheticPointerDevice<RemoteTouch.Contact>(api)
{
    internal readonly record struct Contact(Point Position, uint Flags);
    private InputTarget? active;
    private Point last;

    internal bool InContact => active is not null;
    internal bool Matches(InputTarget? current) => active == current;

    internal bool Press(InputTarget target, Point point)
    {
        if (InContact || !Send(new(point, Down | InRange | InContactFlag), point)) return false;
        active = target;
        last = point;
        return true;
    }

    internal bool Move(Point point)
    {
        if (!InContact) return false;
        if (point == last) return true;
        if (!Send(new(point, Update | InRange | InContactFlag), point))
        {
            active = null;
            return false;
        }
        last = point;
        return true;
    }

    internal bool Lift(Point point)
    {
        // Windows requires UP to use the coordinates of the previous frame.
        if (!Move(point)) return false;
        active = null;
        return Send(new(point, Up), point);
    }

    internal void Cancel()
    {
        if (!InContact) return;
        active = null;
        Send(new(last, Canceled | Up), last);
    }

    private const uint InContactFlag = PenPointerFlags.InContact;

    protected override PointerNative.PointerTypeInfo Packet(Contact sample, Point origin)
    {
        var location = new Native.POINT { X = sample.Position.X - origin.X, Y = sample.Position.Y - origin.Y };
        return new()
        {
            Type = PointerNative.Touch,
            Data = new()
            {
                Touch = new()
                {
                    Pointer = new()
                    {
                        Type = PointerNative.Touch, Id = 1, Flags = sample.Flags,
                        PixelLocation = location, PixelLocationRaw = location
                    }
                }
            }
        };
    }
}
