using System.Drawing;
using System.Runtime.InteropServices;

namespace Sill.Windows.Desktop;

internal static class WindowCaptureBounds
{
    internal static Rectangle GetVisibleBounds(nint handle, Rectangle outerBounds)
    {
        if (handle == 0 || outerBounds.Width <= 0 || outerBounds.Height <= 0) return outerBounds;
        try
        {
            if (DwmGetWindowAttribute(handle, 9, out var frame, Marshal.SizeOf<Native.RECT>()) == 0)
                return Validate(outerBounds, frame.Left, frame.Top, frame.Right, frame.Bottom);
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return outerBounds;
    }

    internal static Rectangle Validate(Rectangle outer, int left, int top, int right, int bottom)
    {
        if (outer.Width <= 0 || outer.Height <= 0 || left < outer.Left || top < outer.Top ||
            (long)right > (long)outer.Left + outer.Width || (long)bottom > (long)outer.Top + outer.Height ||
            right <= left || bottom <= top) return outer;
        return new Rectangle(left, top, right - left, bottom - top);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out Native.RECT rect, int size);
}
