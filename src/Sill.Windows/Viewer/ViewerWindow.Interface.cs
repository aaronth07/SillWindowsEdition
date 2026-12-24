using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Sill.Windows.Protocol;
using Windows.System;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private Grid interfaceRoot = null!;
    private readonly Grid viewingToolbar = new() { ColumnSpacing = 4, Margin = new Thickness(12, 6, 12, 8), Visibility = Visibility.Collapsed };
    private readonly Button cancelConnection = new() { Content = "Cancel", Visibility = Visibility.Collapsed };
    private readonly Button viewerSettings = new() { Content = "Settings", HorizontalAlignment = HorizontalAlignment.Stretch };
    private Expander seamlessCommandsSection = null!;
    private readonly RadioButtons displayMode = SettingsControls.Choices("Picture size", "Fit to window", "Fill window", "Actual pixels");
    private readonly ComboBox frameRate = SettingsControls.DropDown("Requested frame rate", ["Automatic", "60 fps", "120 fps", "30 fps"]);
    private static readonly string[] TextScaleLabels = ["Use the app’s size", "75%", "100%", "125%", "150%", "200%"];
    private readonly Slider textScale = SettingsControls.Slider("Host window text size", 0, TextScaleLabels.Length - 1);
    private StackPanel textScaleRow = null!;
    private readonly ToggleSwitch controlHost = new() { Header = "Control host", IsOn = true, OnContent = "On", OffContent = "View only", MinWidth = 130 };
    private readonly ToggleSwitch reverseScroll = new() { Header = "Reverse scrolling", IsOn = false };
    private readonly ToggleSwitch ctrlCommand = new() { Header = "Ctrl sends Command", IsOn = true };
    private readonly ToggleSwitch ctrlWordDelete = new() { Header = "Ctrl+Backspace deletes a word", IsOn = true };
    private readonly StackPanel macShortcuts = new() { Spacing = 8 };
    private readonly Button fullscreen = new() { Content = "Full screen", VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button hostCommandsButton = new() { VerticalAlignment = VerticalAlignment.Bottom };
    private readonly StackPanel statusActions = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly ScrollViewer statusActionsScroll = new() { HorizontalScrollMode = ScrollMode.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Right };
    private readonly Button sourceCommands = new() { VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button appsButton = new() { Content = "Apps", IsEnabled = false, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button desktopButton = new() { IsEnabled = false, VerticalAlignment = VerticalAlignment.Bottom };
    private AppWindowPresenter? fullScreenPreviousPresenter;
    private readonly Button keyboardButton = new() { Content = "Send keys", IsEnabled = false };
    private readonly Button clipboardButton = new() { Content = "Clipboard", IsEnabled = false };
    private double? roundTripMilliseconds;
    private readonly TextBlock diagnostics = new() { Text = "Choose a source to see playback details.", FontSize = 13, TextWrapping = TextWrapping.Wrap };
    private readonly ScrollViewer pictureScroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly DispatcherTimer viewportTimer = new() { Interval = TimeSpan.FromMilliseconds(ViewerViewportSchedule.IntervalMilliseconds) };
    private readonly ViewerViewportSchedule viewportSchedule = new();
    private RemoteCatalog? currentCatalog;
    private bool isFullScreen, catalogReceived;
    private Dictionary<UIElement, Visibility>? fullScreenControls;
    private readonly Button exitFullScreen = new() { Content = "Exit full screen", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8) };
    private bool CanControl => controlHost.IsOn && !locked && outbound is not null && imageWidth > 0 && imageHeight > 0;

    private Grid BuildInterface(bool discoveryEnabled)
    {
        interfaceRoot = new Grid();
        for (int i = 0; i < 5; i++) interfaceRoot.RowDefinitions.Add(new() { Height = GridLength.Auto });
        interfaceRoot.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        interfaceRoot.RowDefinitions.Add(new() { Height = GridLength.Auto });
        settingsButton.Flyout = BuildClientSettingsFlyout();
        viewerToolsFlyout = BuildViewerToolsFlyout();
        toolsButton.Flyout = viewerToolsFlyout;
        seamlessMenuButton.Flyout = viewerToolsFlyout;
        interfaceRoot.Children.Add(nativeCaption);
        ExtendsContentIntoTitleBar = true;
        nativeCaption.Background = new SolidColorBrush(Colors.Transparent);
        nativeCaption.Loaded += (_, _) => UpdateViewerTitleBar();
        interfaceRoot.ActualThemeChanged += (_, _) =>
        {
            RefreshAppAppearance();
            if (nativeCaption.IsLoaded) ApplyCaptionColors();
        };

        connectionPanel = BuildLanding(discoveryEnabled);
        Grid.SetRow(connectionPanel, 5);
        interfaceRoot.Children.Add(connectionPanel);

        Grid.SetRow(localHostStatus, 3); interfaceRoot.Children.Add(localHostStatus);
        sourceArea.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        sourceArea.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        sourceArea.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        sourceArea.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        sourceArea.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        SetToolbarIcon(hostCommandsButton, CreateHostMenuIcon(), "Host menus");
        hostCommandsButton.Flyout = BuildMenusFlyout();
        SetToolbarIcon(sourceCommands, "\uE712", "Window actions");
        sourceCommands.Flyout = BuildSourceActionsFlyout();
        sources.ContextFlyout = BuildSourceActionsFlyout();
        sourceArea.Children.Add(previewToggle);
        Grid.SetColumn(sources, 1); sourceArea.Children.Add(sources);
        Grid.SetColumn(sourceCommands, 2); sourceArea.Children.Add(sourceCommands);
        Grid.SetColumn(appsButton, 3); sourceArea.Children.Add(appsButton);
        Grid.SetColumn(desktopButton, 4); sourceArea.Children.Add(desktopButton);
        SetToolbarIcon(appsButton, "\uE8A9", "Apps");
        SetToolbarIcon(desktopButton, "\uE7F4", "Show desktop");
        desktopButton.Click += (_, _) => SwitchDesktop();
        desktopButton.ContextFlyout = BuildDisplaysFlyout();
        SetToolbarIcon(toolsButton, "\uE9E9", "Viewer settings");
        SetToolbarIcon(settingsButton, "\uE713", "Client settings");
        SetToolbarIcon(endSession, "\uF3B1", "Disconnect");
        endSession.Style = (Style)Application.Current.Resources["DisconnectButtonStyle"];
        viewingToolbar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 4; i++) viewingToolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        viewingToolbar.Children.Add(sourceArea);
        Grid.SetColumn(settingsButton, 1); viewingToolbar.Children.Add(settingsButton);
        var divider = new Border { Width = 1, Height = 20, Margin = new Thickness(2, 0, 2, 6),
            VerticalAlignment = VerticalAlignment.Bottom, Style = (Style)Application.Current.Resources["ToolbarDividerStyle"] };
        Grid.SetColumn(divider, 2); viewingToolbar.Children.Add(divider);
        Grid.SetColumn(hostCommandsButton, 3); viewingToolbar.Children.Add(hostCommandsButton);
        Grid.SetColumn(endSession, 4); viewingToolbar.Children.Add(endSession);
        viewingToolbar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        viewingToolbar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        viewingToolbar.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 436;
            if ((Grid.GetRow(endSession) == 1) == stacked) return;
            Grid.SetColumnSpan(sourceArea, stacked ? 5 : 1);
            viewingToolbar.RowSpacing = stacked ? 4 : 0;
            foreach (FrameworkElement child in viewingToolbar.Children)
                if (child != sourceArea) Grid.SetRow(child, stacked ? 1 : 0);
        };
        Grid.SetRow(viewingToolbar, 2); interfaceRoot.Children.Add(viewingToolbar);
        sources.PlaceholderText = "Select a desktop or window";
        ToolTipService.SetToolTip(sources, "Switch to another window or desktop");

        var previews = BuildWindowPreviews();
        previews.Margin = new Thickness(12, 0, 12, 8);
        Grid.SetRow(previews, 4); interfaceRoot.Children.Add(previews);
        var video = new Grid { Style = (Style)Application.Current.Resources["ViewerCanvasStyle"] };
        emptyTitle.Style = (Style)Application.Current.Resources["ViewerPrimaryText"];
        emptyDetail.Style = (Style)Application.Current.Resources["ViewerSecondaryText"];
        seamlessPicture.Background = seamlessPictureBrush;
        pictureLayer.Children.Add(picture);
        pictureLayer.Children.Add(seamlessPicture);
        pictureLayer.Children.Add(hdrPanel);
        pictureLayer.Children.Add(scaledPicturePanel);
        video.Children.Add(pictureLayer);
        scaledPicturePanel.CompositionScaleChanged += (_, _) =>
        {
            if (windowClosed || !UsesCustomScaling || presenting) return;
            if (hdrPanel.Visibility == Visibility.Visible) RedrawHdrPicture(); else DrawScaledSdr();
        };
        returnFromPause.Click += (_, _) => ExitSeamlessMode();
        returnFromPause.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        ToolTipService.SetToolTip(returnFromPause, "Return to viewer (Ctrl+F6)");
        openFirstApp.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        viewDesktop.Click += (_, _) => SwitchDesktop();
        sourceActions.Children.Add(openFirstApp);
        sourceActions.Children.Add(viewDesktop);
        video.SizeChanged += (_, args) => sourceActions.Orientation = args.NewSize.Width < 48 + 20 * openFirstApp.FontSize
            ? Orientation.Vertical : Orientation.Horizontal;
        empty.Children.Add(emptyTitle); empty.Children.Add(emptyDetail); empty.Children.Add(sourceActions); empty.Children.Add(returnFromPause); video.Children.Add(empty);
        ConfigureRemoteCursor(video);
        ConfigureVideoCornerMask(video);
        stage.Content = video;
        pictureScroll.Content = stage;
        canvasBorder = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Margin = new Thickness(12, 0, 12, 0), Child = pictureScroll };
        stage.GotFocus += (_, _) => canvasBorder.BorderBrush = stage.FocusState == FocusState.Keyboard ? ThemeBrush("TextFillColorSecondaryBrush") : null;
        stage.LostFocus += (_, _) => { canvasBorder.BorderBrush = null; ReleaseInput(); };
        pictureScroll.SizeChanged += (_, _) => { UpdatePictureLayout(); ScheduleViewport(); };
        AutomationProperties.SetName(stage, "Remote picture");
        AutomationProperties.SetHelpText(stage, "Click to control the host. Control+F6 restores viewer controls. Control+Shift+F toggles seamless mode. F11 toggles full screen.");
        Grid.SetRow(canvasBorder, 5); interfaceRoot.Children.Add(canvasBorder);
        ConfigureFiles();
        ConfigureSeamlessChrome();
        Grid.SetRow(seamlessTitleStrip, 1); interfaceRoot.Children.Add(seamlessTitleStrip);
        Grid.SetRow(seamlessChrome, 5); interfaceRoot.Children.Add(seamlessChrome);
        Grid.SetRow(exitFullScreen, 5); interfaceRoot.Children.Add(exitFullScreen);
        Grid.SetRow(recordingStopOverlay, 5); interfaceRoot.Children.Add(recordingStopOverlay);
        exitFullScreen.Click += (_, _) => ToggleFullScreen();
        var footer = new Grid { ColumnSpacing = 8, Margin = new Thickness(12, 8, 12, 8) };
        footer.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
        footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        status.VerticalAlignment = VerticalAlignment.Center;
        status.Style = diagnostics.Style = (Style)Application.Current.Resources["ViewerSecondaryText"];
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        footer.Children.Add(status);
        SetToolbarIcon(clipboardButton, "\uE77F", "Clipboard");
        ConfigureSeamlessButton(footer);
        SetToolbarIcon(BuildCompactButton(), "\uEE49", "Picture in picture");
        SetToolbarIcon(fullscreen, "\uE740", "Full screen");
        // The stop button stays reachable while the viewer's settings page is open.
        Grid.SetColumn(recordingStopStatus, 1); footer.Children.Add(recordingStopStatus);
        foreach (var action in new[] { BuildTextSizeButton(), filesButton, clipboardButton, seamlessButton, toolsButton, compact, fullscreen }) statusActions.Children.Add(action);
        statusActionsScroll.Content = statusActions;
        Grid.SetColumn(statusActionsScroll, 2); footer.Children.Add(statusActionsScroll);
        Button[] footerIcons = [filesButton, clipboardButton, toolsButton, compact, fullscreen];
        footer.SizeChanged += (_, e) =>
        {
            // At the minimum window width keep every command in view, including
            // transfer and full screen. Preserve a 32 DIP target for each icon.
            bool tight = e.NewSize.Width < 356 * Math.Max(1, status.FontSize / 14);
            foreach (var button in footerIcons)
            {
                button.MinWidth = tight ? 32 : 38;
                button.Padding = tight ? new Thickness(5, 0, 5, 0) : new Thickness(8, 0, 8, 0);
            }
            textSizeButton.Padding = tight ? new Thickness(3, 0, 3, 0) : new Thickness(8, 0, 8, 0);
            bool stacked = e.NewSize.Width < 580 * Math.Max(1, status.FontSize / 14);
            Grid.SetRow(statusActionsScroll, stacked ? 1 : 0);
            Grid.SetColumn(statusActionsScroll, stacked ? 0 : 2);
            Grid.SetColumnSpan(statusActionsScroll, stacked ? 3 : 1);
            Grid.SetColumn(recordingStopStatus, stacked ? 2 : 1);
            footer.RowSpacing = stacked ? 4 : 0;
        };
        Grid.SetRow(footer, 6); interfaceRoot.Children.Add(footer);
        Content = interfaceRoot;
        controlHost.Toggled += (_, _) => { ReleaseInput(); ConfigureClipboardService(); UpdateSessionControls(); ScheduleViewport(); };
        SettingsControls.OnChoiceChanged(displayMode, UpdatePictureLayout);
        fullscreen.Click += (_, _) => ToggleFullScreen();
        seamlessButton.Click += (_, _) => ToggleSeamlessMode();
        keyboardButton.Flyout = BuildKeyboardFlyout();
        clipboardButton.Flyout = BuildClipboardFlyout();
        appsButton.Flyout = BuildAppsFlyout();
        openFirstApp.Flyout = appsButton.Flyout;
        viewportTimer.Tick += (_, _) => SendPendingViewport();
        interfaceRoot.PreviewKeyDown += HandleViewerShortcut;
        UpdateViewerTitleBar();
        UpdateSessionControls();
        return interfaceRoot;
    }

    private void HandleViewerShortcut(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.F11 && (catalogReceived || isFullScreen))
        {
            if (!args.KeyStatus.WasKeyDown) ToggleFullScreen();
        }
        else if (args.Key == VirtualKey.F && KeyDown(VirtualKey.Control) && KeyDown(VirtualKey.Shift))
        {
            if (!args.KeyStatus.WasKeyDown) ToggleSeamlessMode();
        }
        else if (args.Key == VirtualKey.F6 && KeyDown(VirtualKey.Control))
        {
            ReleaseInput();
            HideViewerFlyouts();
            RestoreRegularView();
            if (sources.IsEnabled) sources.Focus(FocusState.Keyboard);
            else if (manualFields.Visibility == Visibility.Visible) address.Focus(FocusState.Keyboard);
            else manualConnection.Focus(FocusState.Keyboard);
        }
        else return;
        args.Handled = true;
    }

    private static void SetToolbarIcon(Button button, string glyph, string label) =>
        SetToolbarIcon(button, new FontIcon { Glyph = glyph, FontSize = 16 }, label);

    private static void SetToolbarIcon(Button button, IconElement icon, string label)
    {
        button.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
        button.Content = icon;
        button.MinWidth = 38;
        button.Height = 32;
        button.Padding = new Thickness(8, 0, 8, 0);
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
    }

    private Flyout BuildViewerToolsFlyout()
    {
        var content = new StackPanel { Spacing = 6 };
        var heading = SettingsHeading("Viewer settings");
        heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        SetToolbarIcon(viewerSettings, "\uE713", "Client settings");
        Grid.SetColumn(viewerSettings, 2);
        heading.Children.Add(viewerSettings);
        content.Children.Add(heading);
        seamlessCommandsSection = SettingsGroup("Seamless window", BuildSeamlessActions(), true, "SeamlessSectionHeader");
        seamlessCommandsSection.Visibility = Visibility.Collapsed;
        content.Children.Add(seamlessCommandsSection);
        var controlRow = SettingsControls.SwitchRow(controlHost, "Turn off to view the stream without sending input.");
        content.Children.Add(controlRow);
        content.Children.Add(SettingsGroup("Picture", BuildViewerPictureSettings(), headerTemplate: "PictureSectionHeader"));
        macShortcuts.Children.Add(SettingsControls.SwitchRow(ctrlCommand,
            "Use Ctrl for Mac Command shortcuts. Turn off to send Control. Alt always sends Option."));
        macShortcuts.Children.Add(SettingsControls.SwitchRow(ctrlWordDelete,
            "Send Option+Backspace on a Mac, regardless of the Ctrl setting."));
        keyboardButton.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = {
            new FontIcon { Glyph = "\uE765", FontSize = 16 },
            new TextBlock { Text = "Send keys" },
            new FontIcon { Glyph = "\uE70D", FontSize = 10 } } };
        AutomationProperties.SetName(keyboardButton, "Send keys");
        ToolTipService.SetToolTip(keyboardButton, "Send a key or shortcut to the remote app.");
        content.Children.Add(SettingsGroup("Input and sound", new StackPanel { Spacing = 8, Children = {
            macShortcuts,
            SettingsControls.SwitchRow(reverseScroll, "Reverse the direction of scrolling sent to the host."),
            SettingsControls.SwitchRow(penPressure, "Send pressure and tilt from a compatible pen to supported apps on the host."),
            SettingsControls.SwitchRow(muteAudio, "Silence this viewer while other viewers keep playing sound."),
            keyboardButton } }, headerTemplate: "InputSectionHeader"));
        content.Children.Add(BuildRecordingControls());
        viewerSettings.Click += (_, _) =>
        {
            viewerToolsFlyout?.Hide();
            var anchor = isSeamless ? seamlessMenuButton : viewingToolbar.Visibility == Visibility.Visible
                ? settingsButton : landingClientSettings;
            settingsButton.Flyout?.ShowAt(anchor);
        };
        var flyout = ScrollableViewerFlyout(content, 380);
        // Flyout content lives in a separate visual tree from the streamed picture.
        content.PreviewKeyDown += HandleViewerShortcut;
        flyout.Opening += (_, _) =>
        {
            RefreshSeamlessSourcePicker();
            if (flyout.Content is ScrollViewer scroll) scroll.ChangeView(null, 0, null, true);
        };
        return flyout;
    }

    private void ToggleFullScreen()
    {
        ReleaseInput();
        ExitSeamlessMode();
        ExitCompactView();
        HideViewerFlyouts();
        bool animate = PrepareFullScreenTransition();
        bool entering = !isFullScreen;
        try
        {
            if (entering) { fullScreenPreviousPresenter = AppWindow.Presenter; AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen); }
            else if (fullScreenPreviousPresenter is not null) AppWindow.SetPresenter(fullScreenPreviousPresenter);
            else AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
        { status.Text = "Windows could not change the full screen mode."; return; }
        if (!entering) fullScreenPreviousPresenter = null;
        ApplyFullScreenLayout(entering);
        UpdateViewerTitleBar();
        ScheduleViewport();
        if (animate) PlayFullScreenTransition();
    }

    private void ApplyFullScreenLayout(bool entering)
    {
        isFullScreen = entering;
        if (isFullScreen && pictureScroll.Parent is Border pictureBorder)
        {
            fullScreenControls = interfaceRoot.Children.Where(child => child != pictureBorder && child != exitFullScreen && child != fileCard && child != recordingStopOverlay).ToDictionary(child => child, child => child.Visibility);
            foreach (var child in fullScreenControls.Keys) child.Visibility = Visibility.Collapsed;
            interfaceRoot.Padding = new Thickness(0); interfaceRoot.RowSpacing = 0;
            ApplyCanvasChrome();
            exitFullScreen.Visibility = Visibility.Visible;
            stage.Focus(FocusState.Programmatic);
        }
        else if (fullScreenControls is not null)
        {
            exitFullScreen.Visibility = Visibility.Collapsed;
            foreach (var (child, visibility) in fullScreenControls) child.Visibility = visibility;
            fullScreenControls = null;
            interfaceRoot.Padding = new Thickness(0); interfaceRoot.RowSpacing = 0;
            ApplyCanvasChrome();
            toolsButton.Focus(FocusState.Programmatic);
        }
        UpdateRecordingControls();
    }

    private void UpdateDiagnostics()
    {
        UpdateHdrStatus();
        if (imageWidth <= 0 || imageHeight <= 0) { diagnostics.Text = "Choose a source to see playback details."; return; }
        string size = $"{imageWidth} × {imageHeight} pixels";
        if (encodedPicture is { } source && (source.Width != imageWidth || source.Height != imageHeight))
            size = $"{source.Width} × {source.Height} received · {imageWidth} × {imageHeight} decoded";
        string line = roundTripMilliseconds is { } rtt ? $"{size} · {rtt:0} ms round trip" : size;
        line += " \u00b7 " + HdrDiagnostics;
        if (videoDecodeMode.Length > 0)
            line += $" \u00b7 {videoDecodeMode} \u00b7 {decodingFps:0} decoded / {presentationFps:0} displayed fps";
        if (diagnostics.Text != line) diagnostics.Text = line;
    }

    private void UpdatePictureLayout()
    {
        ApplyCanvasChrome();
        UpdateRecordingControls();
        seamlessPicture.Visibility = isSeamless ? Visibility.Visible : Visibility.Collapsed;
        picture.Visibility = isSeamless ? Visibility.Collapsed : Visibility.Visible;
        if (EffectivePictureSize == ViewerPictureSize.ActualPixels && imageWidth > 0 && imageHeight > 0)
        {
            double scale = stage.XamlRoot?.RasterizationScale ?? 1;
            stage.Width = Math.Max(imageWidth / scale, pictureScroll.ViewportWidth);
            stage.Height = Math.Max(imageHeight / scale, pictureScroll.ViewportHeight);
            picture.Width = imageWidth / scale; picture.Height = imageHeight / scale;
            picture.HorizontalAlignment = HorizontalAlignment.Center; picture.VerticalAlignment = VerticalAlignment.Center;
            picture.Stretch = Stretch.Fill;
            pictureScroll.HorizontalScrollMode = pictureScroll.VerticalScrollMode = ScrollMode.Enabled;
            pictureScroll.HorizontalScrollBarVisibility = pictureScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        else
        {
            pictureScroll.HorizontalScrollMode = pictureScroll.VerticalScrollMode = ScrollMode.Disabled;
            pictureScroll.HorizontalScrollBarVisibility = pictureScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            stage.Width = stage.Height = picture.Width = picture.Height = double.NaN;
            picture.HorizontalAlignment = HorizontalAlignment.Stretch; picture.VerticalAlignment = VerticalAlignment.Stretch;
            picture.Stretch = EffectivePictureSize == ViewerPictureSize.Fill ? Stretch.UniformToFill : Stretch.Uniform;
        }
        LayoutHdrPanel();
        UpdateWindowCornerMasks();
        UpdateRemoteCursorPosition();
    }

    private void UpdateSessionControls()
    {
        UpdateRecordingControls();
        RefreshPenControls();
        UpdateTextSizeControls();
        refreshStreamControls?.Invoke();
        macShortcuts.Visibility = WindowsHost ? Visibility.Collapsed : Visibility.Visible;
        UpdateFileControls();
        UpdateWindowCornerMasks();
        UpdateRemoteCursorPosition();
        bool available = outbound is not null && currentCatalog is not null && !locked;
        UpdateSourceActions(available);
        appsButton.IsEnabled = available && controlHost.IsOn && availableApps.Length > 0;
        UpdateDesktopButton(available);
        openFirstApp.Visibility = appsButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        viewDesktop.IsEnabled = desktopButton.IsEnabled;
        keyboardButton.IsEnabled = available && controlHost.IsOn;
        keyboardButton.Visibility = keyboardButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        clipboardButton.IsEnabled = available && currentCatalog?.Clipboard >= 1;
        hostCommandsButton.IsEnabled = available && controlHost.IsOn;
        if (!hostCommandsButton.IsEnabled) hostCommandsButton.Flyout?.Hide();
        textScale.IsEnabled = available && sources.SelectedItem is SourceRow { Source.Kind: SourceKind.Window };
        textSizeButton.IsEnabled = textScale.IsEnabled;
        if (!textSizeButton.IsEnabled) textSizeButton.Flyout?.Hide();
        seamlessButton.IsEnabled = ViewerModePolicy.CanEnterSeamless(available, locked, (sources.SelectedItem as SourceRow)?.Source.Kind ?? SourceKind.None);
        bool viewing = catalogReceived || available;
        bool settingsOpen = appSettingsPage?.Visibility == Visibility.Visible;
        var controls = viewing && !settingsOpen ? Visibility.Visible : Visibility.Collapsed;
        statusActions.Visibility = controls;
        statusActionsScroll.Visibility = controls;
        SetRegularControlVisibility(connectionPanel, viewing || settingsOpen ? Visibility.Collapsed : Visibility.Visible);
        SetRegularControlVisibility(canvasBorder, controls);
        SetRegularControlVisibility(viewingToolbar, controls);
        cancelConnection.Visibility = session is not null && !catalogReceived ? Visibility.Visible : Visibility.Collapsed;
        sourceArea.Visibility = controls;
        backToComputers.IsEnabled = session is null;
        UpdateViewerCaption();
        if (available && !catalogReceived) { catalogReceived = true; ScheduleViewport(); }
        if (available) ApplyViewerStreamRequests();
    }

    private void SelectPreviewSource(SourceChoice source)
    {
        var selected = (sources.SelectedItem as SourceRow)?.Source;
        if (locked || outbound is null || !NeedsPreviewSourceChange(selected, source)) return;
        RequestSource(source);
    }

    internal static bool NeedsPreviewSourceChange(SourceChoice? selected, SourceChoice requested) => selected != requested;

    private void ResetSessionControls()
    {
        RestoreRegularView(); ClearWindowPreviews();
        currentCatalog = null; catalogReceived = false; viewportTimer.Stop(); viewportSchedule.Reset(); hostUsesVirtualWindow = false;
        availableApps = []; receivedClipboard = null;
        ResetRemoteControls();
        outgoingClipboard.Text = ""; copyReceivedClipboard.IsEnabled = false;
        HideSourceActions();
        foreach (var button in new[] { appsButton, hostCommandsButton, keyboardButton, clipboardButton, filesButton }) button.Flyout?.Hide();
        roundTripMilliseconds = null;
        UpdateDiagnostics();
        UpdatePictureLayout(); UpdateSessionControls();
    }

    private void ScheduleViewport()
    {
        if (!windowClosed && viewportSchedule.Request(Environment.TickCount64)) viewportTimer.Start();
    }

    private void SendPendingViewport()
    {
        viewportTimer.Stop();
        viewportSchedule.BeginDelivery();
        if (!catalogReceived || locked || suspendedSeamlessWindow is not null || session is null || canvasBorder.Visibility != Visibility.Visible ||
            pictureScroll.ActualWidth <= 0 || pictureScroll.ActualHeight <= 0 ||
            (regularControls is not null && viewportSchedule.LastSent is null) ||
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;
        if (sourceRequest?.Target.Kind == SourceKind.None) return;
        // SelectSource is already in the queue. Until the catalog catches up, avoid
        // intermediate sizes but let the host receive the settled viewport.
        bool waitForFinalSize = sourceRequest is not null ||
            (currentCatalog is { } catalog && catalog.EffectiveMacFeatures is not { IsWindowsHost: true } &&
             ViewerModePolicy.ResizesVirtualDisplay(catalog, hostUsesVirtualWindow));
        if (waitForFinalSize)
        {
            if (inNativeMoveSize) return;
            // Snap and keyboard resizing can change the frame outside the native move-size loop.
            if (Environment.TickCount64 - lastWindowSizeChange < ViewerViewportSchedule.IntervalMilliseconds)
            {
                ScheduleViewport();
                return;
            }
        }
        var viewport = CurrentViewport();
        if (!viewportSchedule.HasChanged(viewport)) return;
        if (Queue(MessageKind.Viewport, Wire.Encode(viewport), true)) viewportSchedule.Acknowledge(viewport);
        else ScheduleViewport();
    }

    private ViewerViewport CurrentViewport()
    {
        double width = Math.Clamp(pictureScroll.ActualWidth, 1, 16384);
        double height = Math.Clamp(pictureScroll.ActualHeight, 1, 16384);
        int? hz = Desktop.Native.WindowRefreshRate(WindowHandle);
        int fps = ViewerViewportSchedule.RequestedFps(frameRate.SelectedIndex, hz, remoteRoute, Desktop.Native.EnergySaverActive);
        double? scale = (int)textScale.Value switch { 1 => 0.75, 2 => 1, 3 => 1.25, 4 => 1.5, 5 => 2, _ => null };
        return BuildViewport(width, height, fps, scale, hz);
    }

    private MenuFlyout BuildDisplaysFlyout()
    {
        var flyout = ViewerMenuFlyout();
        flyout.Opening += (_, _) =>
        {
            flyout.Items.Clear();
            if (currentCatalog is not { } catalog || locked) return;
            if (!SupportsDirectDisplaySelection(catalog))
            {
                var next = new MenuFlyoutItem { Text = DesktopActionLabel(catalog), IsEnabled = desktopButton.IsEnabled };
                next.Click += (_, _) => SwitchDesktop();
                flyout.Items.Add(next);
                return;
            }
            for (int number = 1; number <= Math.Clamp(catalog.DesktopDisplays ?? 1, 1, 64); number++)
            {
                int target = number;
                string name = DisplayName(catalog, number);
                var item = new ToggleMenuFlyoutItem { Text = $"{number}: {name}", IsChecked = catalog.DesktopDisplay == number };
                item.Click += (_, _) =>
                {
                    if (locked || outbound is null || currentCatalog is not { } current ||
                        !SupportsDirectDisplaySelection(current) || (current.DesktopDisplays ?? 0) < target) return;
                    ReleaseInput(); ResetPicture();
                    Send(MessageKind.NextDisplay, new { number = target });
                    ShowEmpty("Opening display", "Waiting for the host to stream the selected display.");
                };
                flyout.Items.Add(item);
            }
        };
        return flyout;
    }

    private readonly Button seamlessSourceCommands = new();
    private SourceChoice? openActionSource;
    private bool CanStopViewing => suspendedSeamlessWindow is not null ||
        sources.SelectedItem is SourceRow { Source.Kind: not SourceKind.None };

    private void StopViewing()
    {
        if (locked || outbound is null || !CanStopViewing) return;
        viewerToolsFlyout?.Hide();
        RequestSource(new(SourceKind.None));
    }

    private void HideSourceActions()
    {
        sourceCommands.Flyout?.Hide();
        seamlessSourceCommands.Flyout?.Hide();
        sources.ContextFlyout?.Hide();
        desktopButton.ContextFlyout?.Hide();
        openActionSource = null;
    }

    private void UpdateSourceActions(bool available)
    {
        var active = currentCatalog is { } current ? SourceChoice.Parse(current.Active) : null;
        if (!available || openActionSource is { } previous && previous != active) HideSourceActions();
        bool enabled = available && (CanStopViewing || (controlHost.IsOn && currentCatalog?.Gestures >= 1));
        string label = active?.Kind == SourceKind.Window || suspendedSeamlessWindow is not null
            ? "Window actions" : "Desktop actions";
        Update(sourceCommands);
        Update(seamlessSourceCommands);
        void Update(Button button)
        {
            button.IsEnabled = enabled;
            button.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            if (AutomationProperties.GetName(button) == label) return;
            AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, label);
        }
    }

    private MenuFlyout BuildSourceActionsFlyout()
    {
        var menu = ViewerMenuFlyout();
        menu.Opening += (_, _) => PopulateSourceActions(menu);
        return menu;
    }

    private static MenuFlyoutItem CommandItem(string title, Action command, string? icon = null)
    {
        var item = new MenuFlyoutItem { Text = title };
        if (icon != null) item.Icon = new FontIcon { Glyph = icon };
        item.Click += (_, _) => command();
        return item;
    }

    private void PopulateSourceActions(MenuFlyout menu)
    {
        menu.Items.Clear();
        if (locked || outbound is null || currentCatalog is not { } catalog) return;
        var selected = SourceChoice.Parse(catalog.Active) ?? default;
        var paused = suspendedSeamlessWindow;
        openActionSource = selected;
        var connection = outbound;
        // A host can change its active window while a flyout is open. A delayed
        // command must never be applied to the newly selected app.
        bool StillCurrent()
        {
            var next = Volatile.Read(ref latestCatalog);
            return !locked && ReferenceEquals(connection, outbound) && paused == suspendedSeamlessWindow &&
                currentCatalog is { AllowsInput: true } c && (SourceChoice.Parse(c.Active) ?? default) == selected &&
                (next is null || (next.AllowsInput && (SourceChoice.Parse(next.Active) ?? default) == selected));
        }

        bool window = selected.Kind == SourceKind.Window && controlHost.IsOn &&
            sources.SelectedItem is SourceRow current && current.Source == selected;
        if (window)
        {
            foreach (var (text, action, glyph) in new[] { ("Minimize on host", "minimize", "\uE921"),
                ("Full screen on host", "fullScreen", "\uE740"), ("Close window on host", "close", "\uE8BB") })
            {
                menu.Items.Add(CommandItem(text, () =>
                {
                    if (!StillCurrent() || !controlHost.IsOn || sources.SelectedItem is not SourceRow row ||
                        row.Source != selected || currentCatalog?.Windows?.Any(w => w.Id == selected.Id) != true) return;
                    ReleaseInput();
                    Send(MessageKind.WindowCommand, new { id = selected.Id, action });
                }, glyph));
            }
        }
        if (controlHost.IsOn && catalog.Gestures >= 1)
        {
            var items = menu.Items;
            if (window)
            {
                var desktop = new MenuFlyoutSubItem { Text = "Desktop actions", Icon = new FontIcon { Glyph = "\uE7F4" } };
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(desktop);
                items = desktop.Items;
            }
            foreach (var (title, gesture) in new[] { (WindowsHost ? "Task view" : "Mission Control", "swipeUp"),
                ("App windows", "swipeDown"), ("Previous desktop", "swipeRight"), ("Next desktop", "swipeLeft"),
                ("Show desktop", "spread"), (WindowsHost ? "Start menu" : "Launchpad", "pinch") })
            {
                if (WindowsHost && gesture == "swipeDown") continue;
                items.Add(CommandItem(title, () =>
                {
                    if (!StillCurrent() || !controlHost.IsOn || currentCatalog?.Gestures is not >= 1) return;
                    ReleaseInput();
                    Send(MessageKind.Gesture, new { gesture, fingers = 3 });
                }));
            }
        }
        if (CanStopViewing)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(CommandItem("Stop viewing", () => { if (StillCurrent()) StopViewing(); }, "\uE71A"));
        }
    }

    private MenuFlyout BuildKeyboardFlyout()
    {
        var flyout = ViewerMenuFlyout();
        flyout.Opening += (_, _) =>
        {
            flyout.Items.Clear();
            if (!controlHost.IsOn || locked || outbound is null) return;
            void Key(string label, ushort usage, ulong flags = 0, string? hint = null)
            {
                var item = CommandItem(label, () =>
                {
                    if (!controlHost.IsOn || locked || outbound is null) return;
                    ReleaseInput();
                    SendKey(usage, true, flags);
                    SendKey(usage, false, 0);
                });
                if (hint is not null) item.KeyboardAcceleratorTextOverride = hint;
                flyout.Items.Add(item);
            }
            Key("Escape", 41);
            Key("Tab", 43);
            Key("Enter", 40);
            flyout.Items.Add(new MenuFlyoutSeparator());
            string modifier = WindowsHost ? "Ctrl+" : "Command+";
            Key("Copy", 6, ViewerKeyboard.Command, modifier + "C");
            Key("Paste", 25, ViewerKeyboard.Command, modifier + "V");
            Key("Cut", 27, ViewerKeyboard.Command, modifier + "X");
            Key("Undo", 29, ViewerKeyboard.Command, modifier + "Z");
            Key("Select all", 4, ViewerKeyboard.Command, modifier + "A");
            flyout.Items.Add(new MenuFlyoutSeparator());
            Key("Switch app", 43, WindowsHost ? ViewerKeyboard.Option : ViewerKeyboard.Command, WindowsHost ? "Alt+Tab" : "Command+Tab");
            if (!WindowsHost) Key("Mission Control", 82, ViewerKeyboard.Control, "Control+Up");
        };
        return flyout;
    }
}
