using System.Drawing;

namespace Sill.Windows.Desktop;

internal readonly record struct DesktopCursorSnapshot(nint Handle, Point Position);

internal static class DesktopCursorScope
{
    internal static bool ShouldRead(nint previous, DesktopCursorSnapshot cursor, Func<DesktopCursorSnapshot, bool> canRead) =>
        canRead(cursor) && cursor.Handle != previous;

    internal static bool Matches(InputTarget expectedTarget, nint expectedHandle, InputTarget? currentTarget,
        DesktopCursorSnapshot? cursor, Func<Point, nint>? rootWindowAtPoint = null, Func<nint, bool>? visible = null) =>
        currentTarget == expectedTarget && cursor is { } current && current.Handle == expectedHandle &&
        Allows(expectedTarget, current, rootWindowAtPoint, visible);

    internal static bool Allows(InputTarget target, DesktopCursorSnapshot cursor,
        Func<Point, nint>? rootWindowAtPoint = null, Func<nint, bool>? visible = null)
    {
        if (cursor.Handle == 0 || target.Bounds.Width <= 0 || target.Bounds.Height <= 0 ||
            cursor.Position.X < target.Bounds.Left || cursor.Position.Y < target.Bounds.Top ||
            cursor.Position.X >= (long)target.Bounds.Left + target.Bounds.Width ||
            cursor.Position.Y >= (long)target.Bounds.Top + target.Bounds.Height) return false;
        if (target.WindowHandle == 0) return true;
        bool shown = visible is null
            ? Native.IsWindowVisible(target.WindowHandle) && !Native.IsIconic(target.WindowHandle) && !Native.IsCloaked(target.WindowHandle)
            : visible(target.WindowHandle);
        if (!shown) return false;
        nint root = rootWindowAtPoint is null
            ? Native.GetAncestor(Native.WindowFromPoint(new Native.POINT { X = cursor.Position.X, Y = cursor.Position.Y }), 2)
            : rootWindowAtPoint(cursor.Position);
        return root == target.WindowHandle;
    }
}
