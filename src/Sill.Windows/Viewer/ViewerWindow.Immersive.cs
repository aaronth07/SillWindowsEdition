using Microsoft.UI.Windowing;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private readonly Grid seamlessChrome = new()
    {
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(2, 1, 2, 0), Visibility = Visibility.Collapsed
    };
    private static readonly string[] SeamlessHeaderLabels = ["Floating controls", "Match the streamed app", "Glass title strip", "Acrylic title strip"];
    private static readonly string[] SeamlessHeaderHelp = [
        "Reveal window controls over the app when you point to the top corner.",
        "Use the color at the top of the shared app for the title strip.",
        "Blur the app’s top edge behind the window controls.",
        "Use the Windows acrylic effect behind the window controls."
    ];
    private const string StreamingIconHelp = "Keep the Sill icon visible as a shortcut to the seamless window controls.";
    private readonly RadioButtons seamlessHeaderStyle = SettingsControls.Choices("Window controls", SeamlessHeaderLabels);
    private readonly ToggleSwitch showStreamingIcon = new() { Header = "Show Sill icon" };
    private bool HasSeamlessTitleStrip => seamlessHeaderStyle.SelectedIndex is >= 1 and <= 3;
    private readonly Border glassHighlight = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Border seamlessTitleStrip = new() { MinHeight = 28, BorderThickness = new Thickness(0), Visibility = Visibility.Collapsed };
    private readonly TextBlock seamlessTitle = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
        TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    private readonly Border leftRevealArea = CreateRevealArea();
    private readonly Border rightRevealArea = CreateRevealArea();
    private readonly Grid seamlessBackdrop = new() { Width = 224, Height = 88, IsHitTestVisible = false, Opacity = 0 };
    private readonly Canvas seamlessBackdropHost = new() { IsHitTestVisible = false };
    private readonly RectangleGeometry seamlessBackdropClip = new();
    private readonly Grid seamlessBlurHost = new();
    private readonly Border seamlessCommandSurface = new() { Opacity = 0, IsHitTestVisible = false };
    private readonly Border seamlessMenuSurface = new() { Opacity = 0 };
    private readonly Border seamlessMenuClip = new();
    private FrameworkElement? seamlessArtwork;
    private readonly StackPanel seamlessWindowCommands = new() { Orientation = Orientation.Horizontal, Spacing = 2,
        IsHitTestVisible = false };
    private readonly Button seamlessMaximize = new();
    private readonly Button seamlessMenuMaximize = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly DispatcherTimer seamlessChromeTimer = new() { Interval = TimeSpan.FromMilliseconds(380) };
    private bool seamlessChromeHovered, seamlessCommandsVisible, seamlessFlyoutOpen, seamlessBlurChecked;
    private bool? floatingRevealInside;
    private (uint Id, Point Position)? seamlessDragStart;
    private bool seamlessIconDragged;

    private void ConfigureSeamlessChrome()
    {
        seamlessChrome.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => floatingRevealInside = null);
        seamlessChrome.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        seamlessChrome.ColumnDefinitions.Add(new());
        seamlessChrome.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        // Keep the effect out of layout so it cannot enlarge the remote input exclusion area.
        Grid.SetColumnSpan(seamlessBackdropHost, 3);
        seamlessBackdropHost.Clip = seamlessBackdropClip;
        seamlessBackdropHost.Children.Add(seamlessBackdrop);
        seamlessBackdropHost.SizeChanged += (_, _) => PositionSeamlessBackdrop();
        seamlessTitleStrip.SizeChanged += (_, args) =>
        {
            // Keep the title centered while reserving space for the caption controls.
            double inset = Math.Min(108, args.NewSize.Width / 2);
            seamlessTitle.Margin = new Thickness(inset, 0, inset, 0);
            seamlessTitle.Width = Math.Max(0, args.NewSize.Width - 2 * inset);
            PositionSeamlessBackdrop();
        };
        interfaceRoot.SizeChanged += (_, _) => { if (isSeamless) PositionSeamlessBackdrop(); };
        seamlessChrome.Children.Add(seamlessBackdropHost);
        ConfigureSeamlessBackdrop();
        seamlessTitleStrip.Style = (Style)Application.Current.Resources["SeamlessTitleStyle"];
        var titleLayer = new Grid();
        glassHighlight.Background = CreateGlassHighlight();
        titleLayer.Children.Add(glassHighlight);
        titleLayer.Children.Add(seamlessTitle);
        seamlessTitleStrip.Child = titleLayer;
        seamlessChrome.Children.Add(leftRevealArea);
        Grid.SetColumn(rightRevealArea, 2);
        rightRevealArea.Width = 94;
        seamlessChrome.Children.Add(rightRevealArea);
        seamlessMenuButton.Margin = new Thickness(0);
        seamlessMenuButton.Style = (Style)Application.Current.Resources["SeamlessMenuStyle"];
        seamlessMenuButton.HorizontalAlignment = HorizontalAlignment.Left;
        seamlessArtwork = StreamArtwork(17);
        seamlessMenuButton.Padding = new Thickness(0);
        seamlessMenuButton.MinHeight = 0;
        seamlessMenuButton.CornerRadius = new CornerRadius(7);
        seamlessMenuButton.VerticalAlignment = VerticalAlignment.Center;
        seamlessMenuButton.HorizontalContentAlignment = HorizontalAlignment.Center;
        seamlessMenuButton.VerticalContentAlignment = VerticalAlignment.Center;
        ConfigureCaptionButtonFeedback(seamlessMenuButton);
        AutomationProperties.SetName(seamlessMenuButton, "Streaming controls");
        AutomationProperties.SetHelpText(seamlessMenuButton, "Click for viewer controls. Drag this icon to move the Windows viewer. Hover or tap to show window commands. Control+F6 restores the viewer.");
        var surfaceStyle = (Style)Application.Current.Resources["SeamlessControlSurfaceStyle"];
        seamlessMenuSurface.Style = seamlessCommandSurface.Style = surfaceStyle;
        seamlessMenuSurface.Child = seamlessMenuButton;
        seamlessCommandSurface.Child = seamlessWindowCommands;
        // WinUI reserves the element visual for OpacityTransition. Clip its parent instead.
        seamlessMenuClip.Child = seamlessMenuSurface;
        var commandClip = new Border { Child = seamlessCommandSurface };
        Grid.SetColumn(commandClip, 2);
        seamlessChrome.Children.Add(AppAppearance.RoundSurface(seamlessMenuClip, 9));
        seamlessChrome.Children.Add(AppAppearance.RoundSurface(commandClip, 9));
        AddSeamlessWindowCommand(new Button(), "\uE921", "Minimize viewer", MinimizeSeamlessViewer);
        AddSeamlessWindowCommand(seamlessMaximize, "\uE922", "Maximize viewer", ToggleSeamlessMaximize);
        AddSeamlessWindowCommand(new Button(), "\uE8BB", "Close viewer", Close);
        seamlessChrome.PointerEntered += (_, args) =>
        {
            if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) return;
            var properties = args.GetCurrentPoint(seamlessChrome).Properties;
            if (!CanRevealSeamlessOnHover(properties.IsLeftButtonPressed || properties.IsRightButtonPressed ||
                properties.IsMiddleButtonPressed || properties.IsXButton1Pressed || properties.IsXButton2Pressed)) return;
            seamlessChromeHovered = true;
            RevealSeamlessCommands();
        };
        foreach (var area in new[] { leftRevealArea, rightRevealArea })
            area.Tapped += (_, args) => { RevealSeamlessCommands(); args.Handled = true; };
        interfaceRoot.PointerExited += (_, args) =>
        {
            // A return directly through the top left corner is a new hover,
            // even when the last move inside the window was over that corner.
            if (args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse)
                floatingRevealInside = false;
        };
        // The floating reveal area observes stage hover without intercepting clicks or touch.
        stage.PointerMoved += (_, args) =>
        {
            if (!isSeamless || HasSeamlessTitleStrip || args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) return;
            var point = args.GetCurrentPoint(leftRevealArea);
            var properties = point.Properties;
            bool pressed = properties.IsLeftButtonPressed || properties.IsRightButtonPressed ||
                properties.IsMiddleButtonPressed || properties.IsXButton1Pressed || properties.IsXButton2Pressed;
            bool inside = point.Position.X >= 0 && point.Position.Y >= 0 &&
                point.Position.X < leftRevealArea.ActualWidth && point.Position.Y < leftRevealArea.ActualHeight;
            if (EnteredFloatingReveal(inside, pressed)) RevealSeamlessCommands();
        };
        seamlessChrome.PointerExited += (_, _) => { seamlessChromeHovered = false; seamlessChromeTimer.Start(); };
        seamlessChrome.GotFocus += (_, _) => RevealSeamlessCommands();
        seamlessChrome.LostFocus += (_, _) => seamlessChromeTimer.Start();
        // Opening the flyout explicitly prevents a window drag from opening it on release.
        seamlessMenuButton.Flyout = null;
        seamlessMenuButton.KeyDown += (_, _) => seamlessIconDragged = false;
        seamlessMenuButton.Click += (_, _) =>
        {
            seamlessDragStart = null;
            RevealSeamlessCommands();
            if (!seamlessIconDragged) viewerToolsFlyout?.ShowAt(seamlessMenuButton);
            seamlessIconDragged = false;
        };
        if (viewerToolsFlyout is { } tools)
        {
            tools.Opened += (_, _) => { if (isSeamless) { seamlessFlyoutOpen = true; RevealSeamlessCommands(); } };
            tools.Closed += (_, _) => { seamlessFlyoutOpen = false; seamlessChromeTimer.Start(); };
        }
        EnableCaptionDrag(seamlessMenuButton);
        EnableCaptionDrag(seamlessTitleStrip);
        seamlessChromeTimer.Tick += (_, _) =>
        {
            seamlessChromeTimer.Stop();
            if (seamlessFlyoutOpen || SeamlessChromeHasFocus(FocusState.Keyboard)) return;
            // Revealing a button under a stationary pointer does not always
            // deliver another PointerEntered. Keep the gap between groups open too.
            if (PointerOverFloatingControls()) { seamlessChromeTimer.Start(); return; }
            if (seamlessChromeHovered && HasSeamlessTitleStrip) return;
            seamlessChromeHovered = false;
            floatingRevealInside = false;
            if (isSeamless && SeamlessChromeHasFocus(FocusState.Pointer))
                stage.Focus(FocusState.Programmatic);
            SetSeamlessCommandsVisible(false);
        };
        seamlessChrome.KeyDown += (_, args) =>
        {
            if (args.Key != global::Windows.System.VirtualKey.Escape) return;
            viewerToolsFlyout?.Hide();
            stage.Focus(FocusState.Keyboard);
            SetSeamlessCommandsVisible(false);
            args.Handled = true;
        };
    }

    internal bool CanRevealSeamlessOnHover(bool mouseButtonPressed) =>
        HasSeamlessTitleStrip || (!mouseButtonPressed && heldButtons.Count == 0 && titlebarPress is null);

    private bool PointerOverFloatingControls()
    {
        if (windowClosed || !isSeamless || HasSeamlessTitleStrip || !seamlessCommandsVisible ||
            !GetCursorPos(out var point)) return false;
        nint hit = WindowFromPoint(point);
        if ((hit != WindowHandle && !IsChild(WindowHandle, hit)) || !ScreenToClient(WindowHandle, ref point)) return false;
        var scale = interfaceRoot.XamlRoot?.RasterizationScale ?? 1;
        var position = interfaceRoot.TransformToVisual(seamlessChrome).TransformPoint(new Point(point.X / scale, point.Y / scale));
        return position.X >= 0 && position.Y >= 0 && position.X < seamlessChrome.ActualWidth && position.Y < seamlessChrome.ActualHeight;
    }

    internal bool EnteredFloatingReveal(bool inside, bool mouseButtonPressed)
    {
        bool entered = floatingRevealInside == false && inside;
        floatingRevealInside = inside;
        return entered && CanRevealSeamlessOnHover(mouseButtonPressed);
    }

    private static Border CreateRevealArea() => new()
    {
        Width = 32, Height = 18, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
    };

    private void PositionSeamlessBackdrop()
    {
        bool strip = HasSeamlessTitleStrip;
        double stripHeight = Math.Max(seamlessTitleStrip.MinHeight, seamlessTitleStrip.ActualHeight);
        seamlessBackdrop.Height = strip ? stripHeight : 88;
        Canvas.SetLeft(seamlessBackdrop, strip
            ? seamlessBackdropHost.ActualWidth - (seamlessBackdrop.Width + seamlessCommandSurface.ActualWidth) / 2
            : (seamlessBackdropHost.ActualWidth - seamlessBackdrop.Width) / 2);
        double top = -seamlessChrome.Margin.Top;
        Canvas.SetTop(seamlessBackdrop, strip ? top : -24);
        seamlessBackdropClip.Rect = new Rect(-seamlessChrome.Margin.Left, top, interfaceRoot.ActualWidth,
            strip ? stripHeight : interfaceRoot.ActualHeight);
    }

    private void ConfigureSeamlessBackdrop()
    {
        var shade = new RadialGradientBrush { Center = new Point(.5, .46), GradientOrigin = new Point(.5, .46) };
        shade.GradientStops.Add(new() { Color = global::Windows.UI.Color.FromArgb(48, 0, 0, 0), Offset = 0 });
        shade.GradientStops.Add(new() { Color = global::Windows.UI.Color.FromArgb(34, 0, 0, 0), Offset = .48 });
        // Transparent white gives a bright ring on a dark title bar.
        shade.GradientStops.Add(new() { Color = global::Windows.UI.Color.FromArgb(0, 0, 0, 0), Offset = 1 });
        seamlessBackdrop.Children.Add(new Border { Background = shade });
        seamlessBackdrop.Children.Insert(0, seamlessBlurHost);
    }

    internal bool ProbeSeamlessBlur()
    {
        if (ElementCompositionPreview.GetElementChildVisual(seamlessBlurHost) is not null) return true;
        var compositor = ElementCompositionPreview.GetElementVisual(seamlessBlurHost).Compositor;
        try
        {
            using var blur = new GaussianBlurEffect
            {
                BlurAmount = 12, BorderMode = EffectBorderMode.Hard,
                Source = new CompositionEffectSourceParameter("Backdrop")
            };
            var effect = compositor.CreateEffectFactory(blur).CreateBrush();
            effect.SetSourceParameter("Backdrop", compositor.CreateBackdropBrush());
            var feather = compositor.CreateRadialGradientBrush();
            feather.EllipseCenter = new(.5f, .46f);
            feather.ColorStops.Add(compositor.CreateColorGradientStop(0, Microsoft.UI.Colors.White));
            feather.ColorStops.Add(compositor.CreateColorGradientStop(.57f, Microsoft.UI.Colors.White));
            feather.ColorStops.Add(compositor.CreateColorGradientStop(.80f, global::Windows.UI.Color.FromArgb(105, 255, 255, 255)));
            feather.ColorStops.Add(compositor.CreateColorGradientStop(1, Microsoft.UI.Colors.Transparent));
            var mask = compositor.CreateMaskBrush();
            mask.Source = effect;
            mask.Mask = feather;
            var visual = compositor.CreateSpriteVisual();
            visual.RelativeSizeAdjustment = System.Numerics.Vector2.One;
            visual.Brush = mask;
            ElementCompositionPreview.SetElementChildVisual(seamlessBlurHost, visual);
            return true;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or ArgumentException or NotSupportedException or TypeLoadException or DllNotFoundException)
        {
            // The feathered tint still works on devices without backdrop effects.
            return false;
        }
    }

    private void EnableCaptionDrag(UIElement handle)
    {
        handle.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) =>
        {
            seamlessIconDragged = false;
            var point = args.GetCurrentPoint(interfaceRoot);
            seamlessDragStart = args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
                point.Properties.IsLeftButtonPressed && !seamlessFlyoutOpen ? (args.Pointer.PointerId, point.Position) : null;
        }), true);
        handle.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, args) =>
        {
            if (seamlessDragStart is not { } start || start.Id != args.Pointer.PointerId || !isSeamless) return;
            var point = args.GetCurrentPoint(interfaceRoot);
            if (!point.Properties.IsLeftButtonPressed || seamlessFlyoutOpen || !ViewerChromeNative.PrimaryButtonDown)
            { seamlessDragStart = null; return; }
            if (Math.Abs(point.Position.X - start.Position.X) < 4 && Math.Abs(point.Position.Y - start.Position.Y) < 4) return;
            seamlessDragStart = null;
            seamlessIconDragged = true;
            ReleaseInput();
            handle.ReleasePointerCaptures();
            ViewerChromeNative.MoveWindowFromPointer(WinRT.Interop.WindowNative.GetWindowHandle(this));
            args.Handled = true;
        }), true);
        var cancel = new PointerEventHandler((_, args) =>
        {
            if (seamlessDragStart?.Id == args.Pointer.PointerId) seamlessDragStart = null;
        });
        // Button handles PointerReleased internally. Observe already handled
        // events as well, so a click can never arm a later pointer move.
        handle.AddHandler(UIElement.PointerReleasedEvent, cancel, true);
        handle.AddHandler(UIElement.PointerCanceledEvent, cancel, true);
        handle.AddHandler(UIElement.PointerCaptureLostEvent, cancel, true);
    }

    private readonly FontIcon seamlessMore = new() { Glyph = "\uE712", FontSize = 14 };

    private void ApplySeamlessAppearance()
    {
        if (!isSeamless) return;
        bool strip = HasSeamlessTitleStrip;
        if (strip) floatingRevealInside = null;
        seamlessTitleStrip.Visibility = strip ? Visibility.Visible : Visibility.Collapsed;
        bool maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        seamlessTitleStrip.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(8, 8, 0, 0);
        seamlessChrome.HorizontalAlignment = strip ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        seamlessChrome.Margin = strip ? new Thickness(8, 1, 8, 0) : new Thickness(8, 6, 0, 0);
        leftRevealArea.Height = rightRevealArea.Height = strip ? 26 : 27;
        Grid.SetRow(seamlessChrome, strip ? 1 : 5);
        Grid.SetRowSpan(seamlessChrome, strip ? 5 : 1);
        // The reveal target should always open the menu, even when the icon is hidden.
        seamlessMenuClip.Margin = strip ? new Thickness(0) : new Thickness(0, 0, 8, 0);
        seamlessMenuSurface.CornerRadius = seamlessCommandSurface.CornerRadius =
            new CornerRadius(accessibilitySettings.HighContrast ? 9 : 0);
        seamlessMenuSurface.BorderThickness = seamlessCommandSurface.BorderThickness = new Thickness(!strip && accessibilitySettings.HighContrast ? 1 : 0);
        seamlessMenuButton.Height = strip ? 24 : 25;
        seamlessMenuButton.MinWidth = 30;
        seamlessMore.FontSize = strip ? 14 : 15;
        if (seamlessArtwork is not null) seamlessArtwork.Width = seamlessArtwork.Height = strip ? 14 : 17;
        foreach (Button button in seamlessWindowCommands.Children)
        {
            button.MinWidth = strip ? 30 : 28;
            button.Height = strip ? 24 : 25;
            ((FontIcon)button.Content).FontSize = strip ? 10 : 12;
        }
        leftRevealArea.IsHitTestVisible = strip;
        rightRevealArea.HorizontalAlignment = HorizontalAlignment.Right;
        rightRevealArea.Visibility = strip ? Visibility.Visible : Visibility.Collapsed;
        PositionSeamlessBackdrop();
        seamlessMenuButton.Content = showStreamingIcon.IsOn ? seamlessArtwork : seamlessMore;
        UpdateSeamlessOverlayVisibility();
        ApplyCaptionColors();
    }

    private void UpdateSeamlessOverlayVisibility()
    {
        bool showMenu = HasSeamlessTitleStrip || showStreamingIcon.IsOn || seamlessCommandsVisible || accessibilitySettings.HighContrast;
        seamlessMenuSurface.Opacity = showMenu ? 1 : 0;
        seamlessMenuSurface.IsHitTestVisible = showMenu;
        seamlessBackdrop.Opacity = seamlessCommandsVisible && !accessibilitySettings.HighContrast
            ? HasSeamlessTitleStrip ? .24 : 1
            : 0;
    }

    private static LinearGradientBrush CreateGlassHighlight()
    {
        var sheen = new LinearGradientBrush { StartPoint = new Point(.15, 0), EndPoint = new Point(.85, 1) };
        sheen.GradientStops.Add(new() { Color = global::Windows.UI.Color.FromArgb(59, 255, 255, 255), Offset = 0 });
        sheen.GradientStops.Add(new() { Color = global::Windows.UI.Color.FromArgb(16, 255, 255, 255), Offset = .32 });
        sheen.GradientStops.Add(new() { Color = Microsoft.UI.Colors.Transparent, Offset = .78 });
        sheen.GradientStops.Add(new() { Color = global::Windows.UI.Color.FromArgb(22, 0, 0, 0), Offset = 1 });
        return sheen;
    }

    private void ClearTitleStripColor()
    {
        bool glass = isSeamless && seamlessHeaderStyle.SelectedIndex == 2 && !accessibilitySettings.HighContrast;
        bool acrylic = isSeamless && seamlessHeaderStyle.SelectedIndex == 3 && !accessibilitySettings.HighContrast
            && Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported();
        var style = (Style)Application.Current.Resources[glass ? "SeamlessGlassStyle" : "SeamlessTitleStyle"];
        seamlessTitleStrip.Style = style;
        seamlessTitleStrip.ClearValue(Border.BackgroundProperty);
        if (acrylic) seamlessTitleStrip.Background = null;
        if (acrylic)
        {
            interfaceRoot.Background = null;
            if (SystemBackdrop is not WindowMaterialBackdrop { Material: WindowMaterial.ThinAcrylic })
                SystemBackdrop = new WindowMaterialBackdrop(this, WindowMaterial.ThinAcrylic);
        }
        else RestoreAppBackdrop();
        glassHighlight.Visibility = glass ? Visibility.Visible : Visibility.Collapsed;
        UpdateTopCornerMaterial(glass, acrylic);
        seamlessTitle.ClearValue(TextBlock.ForegroundProperty);
        bool strip = isSeamless && HasSeamlessTitleStrip;
        foreach (var surface in new[] { seamlessCommandSurface, seamlessMenuSurface })
        {
            if (strip) surface.Background = null;
            else surface.ClearValue(Border.BackgroundProperty);
        }
        foreach (var button in seamlessWindowCommands.Children.OfType<Button>().Append(seamlessMenuButton))
            if (button.Content is FontIcon icon) icon.ClearValue(IconElement.ForegroundProperty);
        seamlessMore.ClearValue(IconElement.ForegroundProperty);
        if (!strip && !accessibilitySettings.HighContrast)
        {
            seamlessMore.Foreground = floatingInk;
            foreach (var button in seamlessWindowCommands.Children.OfType<Button>())
                if (button.Content is FontIcon icon) icon.Foreground = floatingInk;
            UpdateFloatingTint();
        }
    }

    // A single feathered blur covers both groups. A second acrylic material
    // inside each button changes with focus and with the video presenter.
    private readonly SolidColorBrush floatingInk = new(Microsoft.UI.Colors.White);
    private readonly SolidColorBrush floatingTint = new();
    private void UpdateFloatingTint()
    {
        if (!isSeamless || HasSeamlessTitleStrip || accessibilitySettings.HighContrast) return;
        var top = seamlessCaptionColor;
        bool dark = top is { } c && (c.R * 3 + c.G * 6 + c.B) < 1100;
        var tint = dark ? global::Windows.UI.Color.FromArgb(192, 67, 69, 76) :
            global::Windows.UI.Color.FromArgb(174, 53, 55, 62);
        if (tint != floatingTint.Color) floatingTint.Color = tint;
        if (!ReferenceEquals(seamlessMenuSurface.Background, floatingTint))
            seamlessMenuSurface.Background = seamlessCommandSurface.Background = floatingTint;
    }

    private void AddSeamlessWindowCommand(Button button, string glyph, string label, Action action)
    {
        button.Content = new FontIcon { Glyph = glyph, FontSize = 12 };
        button.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
        button.Padding = new Thickness(0);
        button.MinHeight = 0;
        button.IsTabStop = false;
        ConfigureCaptionButtonFeedback(button, glyph == "\uE8BB");
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        button.Click += (_, _) => action();
        seamlessWindowCommands.Children.Add(button);
    }

    private void ConfigureCaptionButtonFeedback(Button button, bool close = false)
    {
        button.BorderThickness = new Thickness(0);
        if (!accessibilitySettings.HighContrast)
        {
            var halo = new RadialGradientBrush { RadiusX = .52, RadiusY = .52 };
            var tint = close ? global::Windows.UI.Color.FromArgb(132, 218, 47, 63)
                : global::Windows.UI.Color.FromArgb(88, 130, 137, 150);
            halo.GradientStops.Add(new() { Color = tint, Offset = 0 });
            halo.GradientStops.Add(new() { Color = tint, Offset = .32 });
            tint.A = 0;
            halo.GradientStops.Add(new() { Color = tint, Offset = 1 });
            button.Resources["SubtleButtonBackgroundPointerOver"] = halo;
            button.Resources["SubtleButtonBackgroundPressed"] = halo;
        }
        bool hovered = false;
        void UpdateGlyph()
        {
            if (button.Content is not FrameworkElement glyph) return;
            glyph.Opacity = accessibilitySettings.HighContrast ? 1 : button.IsPressed ? .62 :
                hovered || button.FocusState == FocusState.Keyboard ? 1 : .86;
        }
        button.PointerEntered += (_, _) => { hovered = true; UpdateGlyph(); };
        button.PointerExited += (_, _) => { hovered = false; UpdateGlyph(); };
        button.GotFocus += (_, _) => UpdateGlyph();
        button.LostFocus += (_, _) => UpdateGlyph();
        button.RegisterPropertyChangedCallback(Button.IsPressedProperty, (_, _) => UpdateGlyph());
        button.RegisterPropertyChangedCallback(ContentControl.ContentProperty, (_, _) => UpdateGlyph());
        UpdateGlyph();
    }

    private bool SeamlessChromeHasFocus(FocusState state) => seamlessMenuButton.FocusState == state ||
        seamlessWindowCommands.Children.OfType<Button>().Any(button => button.FocusState == state);

    internal void RevealSeamlessCommands()
    {
        if (!isSeamless) return;
        SetSeamlessCommandsVisible(true);
        seamlessChromeTimer.Stop();
        seamlessChromeTimer.Interval = TimeSpan.FromMilliseconds(380);
        if (!seamlessChromeHovered) seamlessChromeTimer.Start();
    }

    internal void RevealFloatingTouchControls()
    {
        if (!isSeamless || HasSeamlessTitleStrip) return;
        // Offer a visible target after a touch gesture has finished in the remote app.
        RevealSeamlessCommands();
        seamlessChromeTimer.Interval = TimeSpan.FromSeconds(3);
    }

    private void SetSeamlessCommandsVisible(bool visible)
    {
        if (seamlessCommandsVisible == visible) return;
        var appearance = new UISettings();
        var transition = isSeamless && !accessibilitySettings.HighContrast && appearance.AnimationsEnabled
            ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) } : null;
        seamlessCommandSurface.OpacityTransition = seamlessMenuSurface.OpacityTransition = seamlessBackdrop.OpacityTransition = transition;
        seamlessCommandsVisible = visible;
        if (visible)
        {
            bool allowBlur = appearance.AdvancedEffectsEnabled && !accessibilitySettings.HighContrast;
            seamlessBlurHost.Visibility = allowBlur ? Visibility.Visible : Visibility.Collapsed;
            if (allowBlur && !seamlessBlurChecked)
            {
                seamlessBlurChecked = true;
                ProbeSeamlessBlur();
            }
        }
        UpdateSeamlessOverlayVisibility();
        seamlessWindowCommands.IsHitTestVisible = visible;
        seamlessCommandSurface.IsHitTestVisible = visible;
        foreach (Button button in seamlessWindowCommands.Children) button.IsTabStop = visible;
        seamlessCommandSurface.Opacity = visible ? 1 : 0;
    }

    private void MinimizeSeamlessViewer()
    {
        ReleaseInput();
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        presenter.IsMinimizable = true;
        // A flyout restores focus to its anchor when it closes. Minimize after that completes.
        if (seamlessFlyoutOpen && viewerToolsFlyout is { } tools)
        {
            void OnClosed(object? sender, object args)
            {
                tools.Closed -= OnClosed;
                DispatcherQueue.TryEnqueue(MinimizeSeamlessViewer);
            }
            tools.Closed += OnClosed;
            tools.Hide();
            return;
        }
        ViewerChromeNative.MinimizeWindow(WindowHandle);
    }

    private void ToggleSeamlessMaximize()
    {
        ReleaseInput();
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        if (presenter.State == OverlappedPresenterState.Maximized) presenter.Restore(); else presenter.Maximize();
        UpdateSeamlessMaximize();
    }

    private void UpdateSeamlessMaximize()
    {
        bool maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        string label = maximized ? "Restore viewer" : "Maximize viewer";
        if (AutomationProperties.GetName(seamlessMenuMaximize) == label) return;
        if (seamlessMaximize.Content is FontIcon icon) icon.Glyph = maximized ? "\uE923" : "\uE922";
        if (seamlessMenuMaximize.Content is FontIcon menuIcon) menuIcon.Glyph = maximized ? "\uE923" : "\uE922";
        AutomationProperties.SetName(seamlessMenuMaximize, label);
        ToolTipService.SetToolTip(seamlessMenuMaximize, label);
        AutomationProperties.SetName(seamlessMaximize, label);
        ToolTipService.SetToolTip(seamlessMaximize, label);
    }
}
