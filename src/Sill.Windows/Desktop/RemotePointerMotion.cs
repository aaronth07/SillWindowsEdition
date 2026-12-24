namespace Sill.Windows.Desktop;

/// <summary>Sill sends absolute frame coordinates, even for an iOS trackpad.</summary>
internal sealed class RemotePointerMotion
{
    private InputTarget? source;
    private double rawX, rawY, cursorX, cursorY;
    private long movedAt;
    private bool continuous, reported;
    internal bool Adjusted => source is not null && (cursorX != rawX || cursorY != rawY);

    internal void Reset()
    {
        source = null;
        continuous = reported = false;
    }

    internal void Reported() => reported = Adjusted;

    internal (double X, double Y) Map(InputTarget target, string action, double x, double y,
        bool held, int speed, long now)
    {
        if (speed == 10) return (x, y);
        if (source != target) Reset();

        // A tap and a wheel event carry their own location. Only reuse an adjusted
        // anchor if this is the same pointer, including after a pause before a click.
        if (source is not null && x == rawX && y == rawY)
        {
            // A tap on the picture starts with a single move at the pressed point.
            // Its following drag is in absolute coordinates too.
            if (action is "leftUp" or "rightUp" ||
                (action is "leftDown" or "rightDown" && !Adjusted)) continuous = false;
            return (cursorX, cursorY);
        }
        double nextX = x, nextY = y;
        if (source is not null && continuous && (action == "move" || held))
        {
            double dx = x - rawX, dy = y - rawY;
            // iOS re-seeds its local cursor on a fresh host report. Reports can also
            // be discarded as stale, so use the nearer of the two possible anchors.
            double rx = x - cursorX, ry = y - cursorY;
            if (reported && rx * rx + ry * ry < dx * dx + dy * dy) (dx, dy) = (rx, ry);
            // A new landing is an absolute address. Keep it exact, including the
            // move/down/up sent for a direct tap. Scale only a continuous stroke.
            if (held || (now - movedAt <= 160 && Math.Max(Math.Abs(dx), Math.Abs(dy)) <= .125))
            {
                nextX = Math.Clamp(cursorX + dx * speed / 10, 0, 1);
                nextY = Math.Clamp(cursorY + dy * speed / 10, 0, 1);
            }
        }
        source = target;
        (rawX, rawY, cursorX, cursorY) = (x, y, nextX, nextY);
        reported = false;
        movedAt = now;
        if (!held || action is "leftUp" or "rightUp") continuous = action == "move";
        return (nextX, nextY);
    }
}
