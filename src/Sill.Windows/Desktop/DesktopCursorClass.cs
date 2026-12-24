using System.Runtime.InteropServices;

namespace Sill.Windows.Desktop;

internal static class DesktopCursorClass
{
    // The documented shared Windows cursor resources, including the crosshair and resize
    // cursors. An application cursor with an unrecognized handle remains custom.
    internal static ReadOnlySpan<int> StandardIds => [32512, 32513, 32514, 32515, 32516,
        32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651, 32671, 32672];

    internal static bool IsStandard(nint cursor, Func<int, nint>? load = null)
    {
        if (cursor == 0) return false;
        foreach (int id in StandardIds)
        {
            nint standard = load is null ? LoadCursor(0, id) : load(id);
            if (standard != 0 && standard == cursor) return true;
        }
        return false;
    }

    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern nint LoadCursor(nint instance, nint name);
}
