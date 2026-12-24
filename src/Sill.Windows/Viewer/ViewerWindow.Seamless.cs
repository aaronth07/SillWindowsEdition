using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using SizeInt32 = global::Windows.Graphics.SizeInt32;

namespace Sill.Windows.Viewer;

internal static class ViewerModePolicy
{
    internal static bool CanEnterSeamless(bool connected, bool locked, SourceKind source)
        => connected && !locked && source == SourceKind.Window;

    internal static ViewerPictureSize PictureSize(bool seamless, int selected)
        => seamless ? ViewerPictureSize.Fill : selected is >= 0 and <= 2 ? (ViewerPictureSize)selected : ViewerPictureSize.Fit;

    internal static double? TextScale(bool seamless, double? selected)
        => selected ?? (seamless ? 1 : null);

    internal static bool ResizesVirtualDisplay(RemoteCatalog catalog, bool virtualWindow)
        => SourceChoice.Parse(catalog.Active)?.Kind switch
        {
            SourceKind.Window => virtualWindow,
            SourceKind.Desktop => catalog.DesktopVirtual is > 0 && catalog.DesktopDisplay == catalog.DesktopVirtual,
            _ => false
        };

    internal static ViewerViewportRoom Room(double width, double height, double captionHeight)
    {
        captionHeight = double.IsFinite(captionHeight) ? Math.Max(0, captionHeight) : 0;
        return new(Math.Clamp(double.IsFinite(width) && width > 0 ? width : 1280, 1, 16384),
            Math.Clamp(double.IsFinite(height) && height > 0 ? height - captionHeight : 720, 1, 16384));
    }
}

internal sealed partial class ViewerWindow
{
    private readonly TitleBar nativeCaption = new() { Title = "Sill", Height = 32, MinHeight = 32, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button toolsButton = new() { Content = "Viewer settings", VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button seamlessMenuButton = new()
    {
        Content = new FontIcon { Glyph = "\uE712", FontSize = 16 }, HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 7, 7, 0), Visibility = Visibility.Collapsed
    };
    private readonly Button settingsButton = new() { Content = "Settings", VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button seamlessButton = new() { Content = "Seamless app", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Grid sourceArea = new() { ColumnSpacing = 4, Visibility = Visibility.Collapsed };
    private Border canvasBorder = null!;
    private Flyout? viewerToolsFlyout;
    private Dictionary<UIElement, Visibility>? seamlessControls;
    private readonly AccessibilitySettings accessibilitySettings = new();
    private readonly InfoBar localHostStatus = new() { Title = "Local sharing unavailable", IsOpen = false, IsClosable = true, Severity = InfoBarSeverity.Warning, Margin = new Thickness(12, 0, 12, 0) };
    private readonly InputNonClientPointerSource frameInput;
    private XamlRoot? observedViewerRoot;
    private double viewerRasterScale;
    private bool inNativeMoveSize, hostUsesVirtualWindow;
    private long lastWindowSizeChange;
    private bool isSeamless;
    private uint? suspendedSeamlessWindow;
    private uint? fittedSource;
    private (SizeInt32 Original, SizeInt32 Applied, SizeInt32? BeforeStrip)? seamlessSize;
    private global::Windows.UI.Color? seamlessCaptionColor;
    private ViewerPictureSize EffectivePictureSize => ViewerModePolicy.PictureSize(isSeamless, displayMode.SelectedIndex);

    private void ConfigureSeamlessButton(Grid footer)
    {
        var label = new TextBlock { Text = "Seamless app", VerticalAlignment = VerticalAlignment.Center };
        seamlessButton.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        seamlessButton.Padding = new Thickness(10, 4, 10, 4);
        seamlessButton.Margin = new Thickness(3, 0, 3, 0);
        seamlessButton.MinWidth = 36;
        seamlessButton.MinHeight = 32;
        seamlessButton.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7,
            Children = { new FontIcon { Glyph = "\uE8A7", FontSize = 15 }, label }
        };
        AutomationProperties.SetName(seamlessButton, label.Text);
        AutomationProperties.SetAcceleratorKey(seamlessButton, "Ctrl+Shift+F");
        AutomationProperties.SetHelpText(seamlessButton, "Hide the viewer controls. Press Ctrl+F6 to return.");
        ToolTipService.SetToolTip(seamlessButton, "Seamless app (Ctrl+Shift+F)\nPress Ctrl+F6 to return to the viewer.");
        footer.SizeChanged += (_, e) =>
        {
            // Reserve room for the host name, the recording timer and transfer actions.
            label.Visibility = e.NewSize.Width >= 590 * Math.Max(1, label.FontSize / 14)
                ? Visibility.Visible : Visibility.Collapsed;
        };
    }

    internal void ToggleSeamlessMode()
    {
        if (isSeamless) { ExitSeamlessMode(); toolsButton.Focus(FocusState.Keyboard); return; }
        bool connected = outbound is not null && currentCatalog is not null;
        SourceKind source = (sources.SelectedItem as SourceRow)?.Source.Kind ?? SourceKind.None;
        if (!ViewerModePolicy.CanEnterSeamless(connected, locked, source))
        {
            status.Text = "Select an app window to use seamless mode.";
            return;
        }
        ReleaseInput();
        HideViewerFlyouts();
        if (isFullScreen) ToggleFullScreen();
        ExitCompactView();
        isSeamless = true;
        UpdateTextSizeControls();
        seamlessControls = interfaceRoot.Children.Where(child => child != canvasBorder && child != fileCard && child != recordingStopOverlay)
            .ToDictionary(child => child, child => child.Visibility);
        foreach (var child in seamlessControls.Keys) child.Visibility = Visibility.Collapsed;
        interfaceRoot.Padding = new Thickness(0); interfaceRoot.RowSpacing = 0;
        seamlessCommandsSection.Visibility = Visibility.Visible;
        seamlessCommandsSection.IsExpanded = true;
        seamlessButton.Visibility = Visibility.Collapsed;
        seamlessMenuButton.Visibility = seamlessChrome.Visibility = Visibility.Visible;
        SetSeamlessCommandsVisible(false);
        ApplySeamlessAppearance();
        ApplyCanvasChrome();
        UpdatePictureLayout();
        UpdateViewerTitleBar();
        FitFixedWindow();
        stage.Focus(FocusState.Programmatic);
        ScheduleViewport();
    }

    private bool CanSizeSeamlessWindow => !windowClosed && AppWindow.IsVisible && !inNativeMoveSize &&
        AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored } &&
        !ViewerChromeNative.IsWindowArranged(WindowHandle);

    private int StripPixels => (int)Math.Round(Math.Max(seamlessTitleStrip.MinHeight, seamlessTitleStrip.ActualHeight)
        * (interfaceRoot.XamlRoot?.RasterizationScale ?? 1));

    // Fit a fixed Mac window once per selection. Reusing the initial size prevents a sequence of
    // portrait and landscape windows from shrinking the viewer on every switch.
    private void FitFixedWindow()
    {
        if (!isSeamless || imageWidth <= 0 || imageHeight <= 0 || currentCatalog is not { } catalog ||
            SourceChoice.Parse(catalog.Active) is not { Kind: SourceKind.Window } source || fittedSource == source.Id ||
            currentHostSettings is null || sourceRequest is not null) return;
        fittedSource = source.Id;
        if (currentHostSettings.Settings.VirtualDisplay || hostUsesVirtualWindow ||
            MacCompatibility.IsWindowsCatalog(catalog) || !CanSizeSeamlessWindow) return;
        var limit = seamlessSize is { } fit && fit.Applied == AppWindow.Size ? fit.Original : AppWindow.Size;
        SizeSeamlessPicture(limit, imageWidth, imageHeight, HasSeamlessTitleStrip ? StripPixels : 0);
    }

    private void ChangeSeamlessHeader()
    {
        bool wasVisible = seamlessTitleStrip.Visibility == Visibility.Visible;
        int previous = wasVisible ? StripPixels : 0;
        ApplySeamlessAppearance();
        if (isSeamless && wasVisible != HasSeamlessTitleStrip && CanSizeSeamlessWindow)
        {
            // The native title strip occupies its own row. Keep the existing picture area when
            // possible so a change of controls does not crop the last row or resize the host.
            int next = HasSeamlessTitleStrip ? StripPixels : 0;
            var outer = AppWindow.Size;
            var client = AppWindow.ClientSize;
            if (wasVisible && seamlessSize is { BeforeStrip: { } previousSize } fit && fit.Applied == outer)
                ApplySeamlessSize(LimitToWorkArea(previousSize));
            else
                SizeSeamlessPicture(new(outer.Width, outer.Height + next - previous), client.Width, client.Height - previous, next,
                    wasVisible ? null : outer);
        }
        ScheduleViewport();
    }

    private SizeInt32 LimitToWorkArea(SizeInt32 requested)
    {
        if (DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest) is not { } display)
            return AppWindow.Size;
        var area = display.WorkArea;
        var origin = AppWindow.Position;
        var size = AppWindow.Size;
        return new(Math.Min(requested.Width, Math.Max(size.Width, area.X + area.Width - origin.X)),
            Math.Min(requested.Height, Math.Max(size.Height, area.Y + area.Height - origin.Y)));
    }

    private void SizeSeamlessPicture(SizeInt32 limit, int width, int height, int strip, SizeInt32? beforeStrip = null)
    {
        if (width <= 0 || height <= 0) return;
        var outer = AppWindow.Size;
        var client = AppWindow.ClientSize;
        int frameX = outer.Width - client.Width, frameY = outer.Height - client.Height + strip;
        limit = LimitToWorkArea(limit);
        double scale = Math.Min((limit.Width - frameX) / (double)width, (limit.Height - frameY) / (double)height);
        if (scale <= 0) return;
        ApplySeamlessSize(new((int)Math.Round(width * scale) + frameX, (int)Math.Round(height * scale) + frameY), beforeStrip);
    }

    private void ApplySeamlessSize(SizeInt32 size, SizeInt32? beforeStrip = null)
    {
        var outer = AppWindow.Size;
        if (size == outer || AppWindow.Presenter is not OverlappedPresenter presenter ||
            size.Width < presenter.PreferredMinimumWidth || size.Height < presenter.PreferredMinimumHeight) return;
        var original = seamlessSize is { } fit && fit.Applied == outer ? fit.Original : outer;
        try
        {
            AppWindow.Resize(size);
            seamlessSize = (original, size, beforeStrip);
        }
        catch (COMException)
        {
            // A display or presenter can disappear during a source change. Keep playing at the current size.
            seamlessSize = null;
        }
    }

    private void UpdateSeamlessSource(SourceChoice previous, SourceChoice selected, RemoteCatalog catalog)
    {
        if (!isSeamless) return;
        if (locked || catalog.OffConsole == true) { ExitSeamlessMode(); return; }
        if (selected.Kind == SourceKind.Window)
        {
            suspendedSeamlessWindow = null;
            return;
        }
        // Capture recovery can take several seconds. Keep the viewer frame while
        // the window remains listed; its picture and input have already been cleared.
        uint windowId = suspendedSeamlessWindow ?? previous.Id;
        if (selected.Kind == SourceKind.None && windowId != 0 && sourceRequest is null &&
            catalog.Windows?.Any(window => window.Id == windowId) == true)
        {
            suspendedSeamlessWindow = windowId;
            return;
        }
        ExitSeamlessMode();
    }

    private void ExitSeamlessMode()
    {
        if (!isSeamless) return;
        if (suspendedSeamlessWindow is not null) ShowSourcePicker();
        suspendedSeamlessWindow = null;
        ReleaseInput();
        HideViewerFlyouts();
        isSeamless = false;
        fittedSource = null;
        RefreshSeamlessSourcePicker();
        UpdateTextSizeControls();
        seamlessChromeTimer.Stop();
        seamlessChromeHovered = false;
        seamlessFlyoutOpen = false;
        seamlessChrome.Visibility = Visibility.Collapsed;
        seamlessTitleStrip.Visibility = Visibility.Collapsed;
        seamlessTitle.Text = "";
        ToolTipService.SetToolTip(seamlessTitleStrip, null);
        SetSeamlessCommandsVisible(false);
        if (seamlessControls is not null)
        {
            foreach (var (child, visibility) in seamlessControls) child.Visibility = visibility;
            seamlessControls = null;
        }
        seamlessButton.Visibility = Visibility.Visible;
        seamlessCommandsSection.Visibility = Visibility.Collapsed;
        ApplyCanvasChrome();
        UpdatePictureLayout();
        UpdateViewerTitleBar();
        if (CanSizeSeamlessWindow && AppWindow.Presenter is OverlappedPresenter presenter)
        {
            if (seamlessSize is { } fit && fit.Applied == AppWindow.Size)
                AppWindow.Resize(LimitToWorkArea(fit.Original));
            int minimumWidth = presenter.PreferredMinimumWidth ?? 760;
            int minimumHeight = presenter.PreferredMinimumHeight ?? 500;
            if (AppWindow.Size.Width < minimumWidth || AppWindow.Size.Height < minimumHeight)
                AppWindow.Resize(new global::Windows.Graphics.SizeInt32(Math.Max(AppWindow.Size.Width, minimumWidth), Math.Max(AppWindow.Size.Height, minimumHeight)));
        }
        seamlessSize = null;
        ScheduleViewport();
    }

    private void PrepareCompactView()
    {
        ExitSeamlessMode();
        if (isFullScreen) ToggleFullScreen();
        HideViewerFlyouts();
    }

    private void SetRegularControlVisibility(UIElement child, Visibility visibility)
    {
        if (seamlessControls is not null) seamlessControls[child] = visibility;
        else if (fullScreenControls is not null) fullScreenControls[child] = visibility;
        else if (regularControls is not null) regularControls[child] = visibility;
        else child.Visibility = visibility;
    }

    private void ApplyCanvasChrome()
    {
        if (canvasBorder is null) return;
        bool edgeToEdge = isSeamless || isFullScreen || regularControls is not null;
        canvasBorder.Margin = edgeToEdge ? new Thickness(0) : new Thickness(12, 0, 12, 0);
        canvasBorder.BorderThickness = edgeToEdge || sources.SelectedItem is SourceRow { Source.Kind: SourceKind.Window } ? new Thickness(0) : new Thickness(1);
        canvasBorder.CornerRadius = new CornerRadius(edgeToEdge ? 0 : 8);
    }

    private void HideViewerFlyouts()
    {
        viewerToolsFlyout?.Hide();
        hostCommandsButton.Flyout?.Hide();
        settingsButton.Flyout?.Hide();
        textSizeButton.Flyout?.Hide();
        HideSourceActions();
        foreach (var button in new[] { appsButton, keyboardButton, clipboardButton, filesButton }) button.Flyout?.Hide();
    }

    private void UpdateViewerCaption()
    {
        if (isSeamless && suspendedSeamlessWindow is not null) return;
        if (windowClosed) return;
        string title = "Sill";
        string subtitle = currentCatalog is { } catalog ? PairingManager.CleanLabel(catalog.MacName, "Connected host") : "Remote apps and desktops";
        if (isSeamless && currentCatalog is { } current && SourceChoice.Parse(current.Active) is { Kind: SourceKind.Window } selected)
        {
            var window = current.Windows.FirstOrDefault(window => window.Id == selected.Id);
            title = PairingManager.CleanLabel(window?.Title, "Remote app");
            subtitle = PairingManager.CleanLabel(window?.AppName, "App");
            string label = window is null && sources.SelectedItem is SourceRow row ? row.Title :
                title == subtitle ? title : $"{subtitle} · {title}";
            if (seamlessTitle.Text != label)
            {
                seamlessTitle.Text = label;
                ToolTipService.SetToolTip(seamlessTitleStrip, label);
            }
        }
        if (nativeCaption.Title != title) nativeCaption.Title = title;
        if (nativeCaption.Subtitle != subtitle) nativeCaption.Subtitle = subtitle;
        string windowTitle = isSeamless ? $"{title} - Sill" : "Sill Viewer for Windows";
        if (Title != windowTitle) Title = windowTitle;
        RefreshRemoteTitleIcon();
    }

    private void UpdateViewerTitleBar()
    {
        if (windowClosed) return;
        UpdateViewerCaption();
        viewerSettings.Visibility = isSeamless ? Visibility.Visible : Visibility.Collapsed;
        if (!nativeCaption.IsLoaded) return;
        if (AppWindow.Presenter.Kind != AppWindowPresenterKind.Overlapped)
        {
            SetTitleBar(null);
            return;
        }
        ExtendsContentIntoTitleBar = true;
        if (AppWindow.Presenter is OverlappedPresenter chromePresenter && (!chromePresenter.HasBorder || chromePresenter.HasTitleBar != !isSeamless))
            chromePresenter.SetBorderAndTitleBar(true, !isSeamless);
        SetTitleBar(isSeamless ? null : nativeCaption);
        UpdateViewerInputRegions(reset: true);
        nativeCaption.Visibility = isSeamless ? Visibility.Collapsed : Visibility.Visible;
        UpdateSeamlessMaximize();
        if (isSeamless) ApplySeamlessAppearance();
        AutomationProperties.SetHelpText(toolsButton, "Control+Shift+F toggles seamless mode. Control+F6 returns to the viewer.");
        ApplyCaptionColors();
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            double dpi = nativeCaption.XamlRoot?.RasterizationScale ?? 1;
            presenter.PreferredMinimumWidth = checked((int)Math.Ceiling((isSeamless ? 320 : 760) * dpi));
            presenter.PreferredMinimumHeight = checked((int)Math.Ceiling((isSeamless ? 180 : 500) * dpi));
        }
        nint handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        int corners = 2;
        _ = ViewerChromeNative.DwmSetWindowAttribute(handle, 33, ref corners, sizeof(int));
        WindowChrome.ApplyBorder(handle);
        if (!isSeamless && nativeCaption.IsLoaded) nativeCaption.RecomputeDragRegions();
    }

    private void UpdateViewerInputRegions(bool reset = false)
    {
        var input = frameInput;
        if (!isSeamless)
        {
            input.ClearRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough);
            input.ClearRegionRects(Microsoft.UI.Input.NonClientRegionKind.TopBorder);
            return;
        }
        if (reset) input.ClearAllRegionRects();
        // Clearing custom rectangles restores the default caption. Pass the interior
        // to XAML and retain the system-sized border for native window resizing.
        int inset = ViewerChromeNative.ResizeBorder(WindowHandle);
        var client = AppWindow.ClientSize;
        if (client.Width > inset * 2 && client.Height > inset * 2)
        {
            input.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.TopBorder,
                [new(inset, 0, client.Width - inset * 2, inset)]);
            input.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough,
                [new(inset, inset, client.Width - inset * 2, client.Height - inset * 2)]);
        }
        else
        {
            input.ClearRegionRects(Microsoft.UI.Input.NonClientRegionKind.TopBorder);
            input.ClearRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough);
        }
    }

    private void SetSeamlessCaptionColor(global::Windows.UI.Color? color)
    {
        seamlessCaptionColor = color;
        if (!windowClosed && isSeamless && seamlessHeaderStyle.SelectedIndex == 1) ApplyCaptionColors();
        else if (!windowClosed) UpdateFloatingTint();
    }

    private void ApplyCaptionColors()
    {
        if (!isSeamless)
        {
            ClearTitleStripColor();
            WindowChrome.ApplySystemTheme(this, interfaceRoot.ActualTheme);
            return;
        }
        if (accessibilitySettings.HighContrast || seamlessHeaderStyle.SelectedIndex != 1 || seamlessCaptionColor is not { } background)
        {
            ClearTitleStripColor();
            return;
        }
        if (glassCorners || acrylicCorners || SystemBackdrop is WindowMaterialBackdrop { Material: WindowMaterial.ThinAcrylic })
            ClearTitleStripColor();
        static double Linear(byte value) => value / 255d <= .04045 ? value / 255d / 12.92 : Math.Pow((value / 255d + .055) / 1.055, 2.4);
        double luminance = .2126 * Linear(background.R) + .7152 * Linear(background.G) + .0722 * Linear(background.B);
        var foreground = luminance > .179 ? Colors.Black : Colors.White;
        if (seamlessTitleStrip.Background is SolidColorBrush fill && ReferenceEquals(fill, sampledCaptionBrush))
            fill.Color = background;
        else
        {
            sampledCaptionBrush.Color = background;
            seamlessTitleStrip.Background = sampledCaptionBrush;
        }
        if (seamlessTitle.Foreground is not SolidColorBrush ink || ink.Color != foreground)
            seamlessTitle.Foreground = new SolidColorBrush(foreground);
        foreach (var surface in new[] { seamlessCommandSurface, seamlessMenuSurface })
            surface.Background = null;
        foreach (var button in seamlessWindowCommands.Children.OfType<Button>().Append(seamlessMenuButton))
            if (button.Content is FontIcon icon) icon.Foreground = seamlessTitle.Foreground;
    }

    private void UpdateRemoteTitleIcon(ImageSource? source)
    {
        var icon = (isSeamless ? source : null) ?? LoadSillArtwork();
        if (nativeCaption.IconSource is not ImageIconSource previous || previous.ImageSource != icon)
            nativeCaption.IconSource = new ImageIconSource { ImageSource = icon };
    }

    private ViewerViewport BuildViewport(double width, double height, int fps, double? scale, int? hz)
    {
        bool? requestHitTest = currentCatalog?.EffectiveMacFeatures?.TitlebarHitTest == true &&
            (isSeamless && !HasSeamlessTitleStrip || currentCatalog.FilesDrag >= 1) && controlHost.IsOn && !locked ? true : null;
        if (regularControls is not null && viewportSchedule.LastSent is { } held)
            return held with { Fps = fps, TitlebarHitTest = requestHitTest };
        double captionHeight = nativeCaption.Visibility == Visibility.Visible ? nativeCaption.ActualHeight > 0 ? nativeCaption.ActualHeight : nativeCaption.Height : 0;
        if (seamlessTitleStrip.Visibility == Visibility.Visible) captionHeight += seamlessTitleStrip.ActualHeight;
        var room = ViewerModePolicy.Room(interfaceRoot.ActualWidth, interfaceRoot.ActualHeight, captionHeight);
        double dpi = interfaceRoot.XamlRoot?.RasterizationScale ?? 1;
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var screen = display is not null
            ? new ViewerViewportScreen(display.OuterBounds.Width, display.OuterBounds.Height, dpi, Hz: hz) : null;
        return new(width, height, fps, true, ViewerModePolicy.TextScale(isSeamless, scale), room, screen, requestHitTest);
    }

    private void OnEnteredMoveSize(InputNonClientPointerSource sender, EnteredMoveSizeEventArgs args) => inNativeMoveSize = true;

    private void OnExitedMoveSize(InputNonClientPointerSource sender, ExitedMoveSizeEventArgs args)
    {
        inNativeMoveSize = false;
        ScheduleViewport();
    }

    private void OnViewerRootChanged(XamlRoot root, XamlRootChangedEventArgs args)
    {
        if (windowClosed || viewerRasterScale == root.RasterizationScale) return;
        viewerRasterScale = root.RasterizationScale;
        UpdateViewerTitleBar();
        UpdatePictureLayout();
        ScheduleViewport();
    }

    private void OnViewerWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (windowClosed) return;
        if (args.DidSizeChange) lastWindowSizeChange = Environment.TickCount64;
        if (args.DidPresenterChange)
        {
            UpdateViewerTitleBar();
            UpdateWindowCornerMasks();
        }
        else if (isSeamless && args.DidSizeChange)
        {
            UpdateViewerInputRegions();
            UpdateSeamlessMaximize();
        }
        if (args.DidSizeChange || args.DidPositionChange || args.DidPresenterChange) ScheduleViewport();
    }

    private bool TryWatchHighContrast()
    {
        try
        {
            accessibilitySettings.HighContrastChanged += OnViewerHighContrastChanged;
            return true;
        }
        catch (COMException error) when (error.HResult == unchecked((int)0x80070490))
        {
            // Some Windows environments expose the current setting but lack the change event.
            // ActualThemeChanged and window activation still refresh the caption.
            return false;
        }
    }

    private void OnViewerHighContrastChanged(AccessibilitySettings sender, object args)
        => DispatcherQueue.TryEnqueue(() =>
        {
            if (windowClosed) return;
            WindowChrome.ApplyBorder(WindowHandle);
            RefreshAppAppearance();
            UpdateRecordingOverlayAppearance();
            if (isSeamless) ApplySeamlessAppearance(); else ApplyCaptionColors();
        });

    internal void SetLocalHostStatus(string? message)
    {
        if (windowClosed) return;
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(() => SetLocalHostStatus(message)); return; }
        localHostStatus.Message = message ?? "";
        localHostStatus.IsOpen = !string.IsNullOrWhiteSpace(message);
    }

    internal void RestoreAndActivate()
    {
        if (windowClosed || closing) return;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized)
            presenter.Restore();
        Activate();
    }
}

internal static class ViewerChromeNative
{
    internal static bool IsClientPoint(nint window, int x, int y)
        => SendMessageW(window, 0x0084, 0, unchecked((nint)((y << 16) | (x & 0xffff)))) == 1; // WM_NCHITTEST, HTCLIENT

    internal static int ResizeBorder(nint window)
    {
        uint dpi = GetDpiForWindow(window);
        return Math.Max(1, GetSystemMetricsForDpi(32, dpi) + GetSystemMetricsForDpi(92, dpi));
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindowArranged(nint window);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    internal static void MinimizeWindow(nint window) => _ = ShowWindowAsync(window, 6); // SW_MINIMIZE

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(nint window, int command);

    // Pointer events can be queued while a XAML button opens or dismisses a
    // flyout. DefWindowProc must not enter its modal move loop after button-up.
    internal static bool PrimaryButtonDown => GetAsyncKeyState(GetSystemMetrics(23) != 0 ? 2 : 1) < 0;

    internal static void MoveWindowFromPointer(nint window)
    {
        if (!PrimaryButtonDown || !GetCursorPos(out var point)) return;
        _ = ReleaseCapture();
        if (!PrimaryButtonDown) return;
        // DefWindowProc handles the standard caption drag, including Windows snap behavior.
        nint packedPoint = unchecked((nint)((point.Y << 16) | (point.X & 0xffff)));
        _ = SendMessageW(window, 0x00a1, 2, packedPoint);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X; public int Y; }
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("dwmapi.dll", ExactSpelling = true)]
    internal static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
