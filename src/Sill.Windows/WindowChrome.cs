using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;

namespace Sill.Windows;

internal static class WindowChrome
{
    internal static void SetInitialSize(Window window, int logicalWidth, int logicalHeight)
    {
        var app = window.AppWindow;
        uint dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
        double scale = dpi == 0 ? 1 : dpi / 96d;
        int width = (int)Math.Round(logicalWidth * scale), height = (int)Math.Round(logicalHeight * scale);
        var display = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(app.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest);
        if (display is null)
        {
            app.Resize(new(width, height));
            return;
        }
        var area = display.WorkArea;
        width = Math.Min(width, area.Width);
        height = Math.Min(height, area.Height);
        app.MoveAndResize(new(Math.Clamp(app.Position.X, area.X, area.X + area.Width - width),
            Math.Clamp(app.Position.Y, area.Y, area.Y + area.Height - height), width, height));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    internal static TitleBar CreateTitleBar(Window window, string title)
    {
        window.ExtendsContentIntoTitleBar = true;
        var caption = new TitleBar { Title = title, Height = 32, Background = new SolidColorBrush(Colors.Transparent) };
        caption.Loaded += (_, _) =>
        {
            ApplySystemTheme(window, caption.ActualTheme);
            window.SetTitleBar(caption);
        };
        caption.ActualThemeChanged += (_, _) => ApplySystemTheme(window, caption.ActualTheme);
        return caption;
    }

    internal static void ApplySystemTheme(Window window, ElementTheme theme)
    {
        bool highContrast = new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        int dark = theme == ElementTheme.Dark && !highContrast ? 1 : 0;
        nint handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        _ = DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
        ApplyBorder(handle);
        var bar = window.AppWindow.TitleBar;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = highContrast ? null : Colors.Transparent;
        bar.ButtonForegroundColor = bar.ButtonInactiveForegroundColor =
            highContrast ? null : theme == ElementTheme.Dark ? Colors.White : Colors.Black;
        bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = bar.ButtonForegroundColor;
        bar.ButtonHoverBackgroundColor = bar.ButtonPressedBackgroundColor = null;
    }

    // DWM draws the native frame and expects a COLORREF in BGR byte order (#3E3E3F).
    internal const int NeutralBorderColor = 0x003f3e3e;

    internal static int ApplyBorder(nint handle, bool seamless = false)
    {
        bool highContrast = new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        int color = highContrast ? unchecked((int)0xffffffff) : seamless ? unchecked((int)0xfffffffe) : NeutralBorderColor;
        return DwmSetWindowAttribute(handle, 34, ref color, sizeof(int));
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
