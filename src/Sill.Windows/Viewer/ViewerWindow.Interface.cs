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
    private readonly Button fullscreen = new() { Content = "Full screen", VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button hostCommandsButton = new() { VerticalAlignment = VerticalAlignment.Bottom };
    private readonly StackPanel statusActions = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly ScrollViewer statusActionsScroll = new() { HorizontalScrollMode = ScrollMode.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Right };
    private readonly Button stopSource = new() { Content = "Stop viewing", IsEnabled = false, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button appsButton = new() { Content = "Apps", IsEnabled = false, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button desktopButton = new() { IsEnabled = false, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button menusButton = new() { Content = "Host menus", IsEnabled = false };
    private readonly Button windowButton = new() { Content = "Window", IsEnabled = false };
    private readonly Button displaysButton = new() { Content = "Displays", IsEnabled = false };
    private readonly Button gesturesButton = new() { Content = "Desktop actions", IsEnabled = false };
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
        sourceArea.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        sourceArea.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        sourceArea.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        sourceArea.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        SetToolbarIcon(hostCommandsButton, "\uEDE3", "Host menus and window actions");
        hostCommandsButton.Content = CreateHostMenuIcon();
        hostCommandsButton.Flyout = BuildHostCommandsFlyout();
        sourceArea.Children.Add(sources);
        Grid.SetColumn(previewToggle, 1); sourceArea.Children.Add(previewToggle);
        Grid.SetColumn(appsButton, 2); sourceArea.Children.Add(appsButton);
        Grid.SetColumn(desktopButton, 3); sourceArea.Children.Add(desktopButton);
        SetToolbarIcon(appsButton, "\uE8A9", "Apps");
        SetToolbarIcon(desktopButton, "\uE7F4", "Show desktop");
        desktopButton.Click += (_, _) => SwitchDesktop();
        desktopButton.ContextFlyout = BuildDisplaysFlyout();
        SetToolbarIcon(toolsButton, "\uE9E9", "Viewer settings");
        SetToolbarIcon(settingsButton, "\uE713", "Client settings");
        SetToolbarIcon(endSession, "\uF3B1", "Disconnect");
        endSession.Style = (Style)Application.Current.Resources["DisconnectButtonStyle"];
        viewingToolbar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 5; i++) viewingToolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        viewingToolbar.Children.Add(sourceArea);
        Grid.SetColumn(toolsButton, 1); viewingToolbar.Children.Add(toolsButton);
        Grid.SetColumn(settingsButton, 2); viewingToolbar.Children.Add(settingsButton);
        var divider = new Border { Width = 1, Height = 20, Margin = new Thickness(2, 0, 2, 6),
            VerticalAlignment = VerticalAlignment.Bottom, Style = (Style)Application.Current.Resources["ToolbarDividerStyle"] };
        Grid.SetColumn(divider, 3); viewingToolbar.Children.Add(divider);
        Grid.SetColumn(hostCommandsButton, 4); viewingToolbar.Children.Add(hostCommandsButton);
        Grid.SetColumn(endSession, 5); viewingToolbar.Children.Add(endSession);
        viewingToolbar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        viewingToolbar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        viewingToolbar.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 436;
            if ((Grid.GetRow(endSession) == 1) == stacked) return;
            Grid.SetColumnSpan(sourceArea, stacked ? 6 : 1);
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
        video.Children.Add(picture);
        seamlessPicture.Background = seamlessPictureBrush;
        video.Children.Add(seamlessPicture);
        video.Children.Add(hdrPanel);
        video.Children.Add(scaledPicturePanel);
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
        var footer = new Grid { ColumnSpacing = 8, Margin = new Thickness(12, 3, 12, 5) };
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
        foreach (var action in new[] { BuildTextSizeButton(), filesButton, clipboardButton, seamlessButton, compact, fullscreen }) statusActions.Children.Add(action);
        statusActionsScroll.Content = statusActions;
        Grid.SetColumn(statusActionsScroll, 2); footer.Children.Add(statusActionsScroll);
        footer.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 540 * Math.Max(1, status.FontSize / 14);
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
        stopSource.Click += (_, _) => RequestSource(new(SourceKind.None));
        displaysButton.Flyout = BuildDisplaysFlyout();
        gesturesButton.Flyout = BuildGesturesFlyout();
        windowButton.Flyout = BuildWindowFlyout();
        keyboardButton.Flyout = BuildKeyboardFlyout();
        clipboardButton.Flyout = BuildClipboardFlyout();
        appsButton.Flyout = BuildAppsFlyout();
        openFirstApp.Flyout = appsButton.Flyout;
        menusButton.Flyout = BuildMenusFlyout();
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

    private static void SetToolbarIcon(Button button, string glyph, string label)
    {
        button.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
        button.Content = new FontIcon { Glyph = glyph, FontSize = 16 };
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
        var controlRow = SettingsControls.SwitchRow(controlHost);
        AutomationProperties.SetHelpText(controlHost, "Turn off to view the stream without sending input.");
        ToolTipService.SetToolTip(controlHost, "Turn off to view without sending input");
        content.Children.Add(controlRow);
        content.Children.Add(SettingsGroup("Picture", BuildViewerPictureSettings(), headerTemplate: "PictureSectionHeader"));
        content.Children.Add(SettingsGroup("Input and sound", new StackPanel { Spacing = 8, Children = {
            SettingsControls.SwitchRow(reverseScroll), SettingsControls.SwitchRow(penPressure), SettingsControls.SwitchRow(muteAudio),
            SettingsNote("On a Mac, Ctrl sends Command and Alt sends Option.") } }, headerTemplate: "InputSectionHeader"));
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

    private Flyout BuildHostCommandsFlyout()
    {
        var commands = new StackPanel { Spacing = 4 };
        foreach (var button in new[] { menusButton, windowButton, gesturesButton, keyboardButton, displaysButton, stopSource })
        {
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            commands.Children.Add(button);
        }
        return ScrollableViewerFlyout(commands, 245);
    }

    private void ToggleFullScreen()
    {
        ReleaseInput();
        ExitSeamlessMode();
        ExitCompactView();
        HideViewerFlyouts();
        bool entering = !isFullScreen;
        try
        {
            if (entering) { fullScreenPreviousPresenter = AppWindow.Presenter; AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen); }
            else if (fullScreenPreviousPresenter is not null) AppWindow.SetPresenter(fullScreenPreviousPresenter);
            else AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
        { status.Text = "Windows could not change the full screen mode."; return; }
        isFullScreen = entering;
        if (!entering) fullScreenPreviousPresenter = null;
        if (isFullScreen && pictureScroll.Parent is Border pictureBorder)
        {
            fullScreenControls = interfaceRoot.Children.Where(child => child != pictureBorder && child != exitFullScreen && child != fileCard && child != recordingStopOverlay).ToDictionary(child => child, child => child.Visibility);
            foreach (var child in fullScreenControls.Keys) child.Visibility = Visibility.Collapsed;
            interfaceRoot.Padding = new Thickness(0); interfaceRoot.RowSpacing = 0;
            canvasBorder.Margin = new Thickness(0); canvasBorder.BorderThickness = new Thickness(0); canvasBorder.CornerRadius = new CornerRadius(0);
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
        UpdateViewerTitleBar();
        ScheduleViewport();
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
        UpdateFileControls();
        UpdateWindowCornerMasks();
        UpdateRemoteCursorPosition();
        bool available = outbound is not null && currentCatalog is not null && !locked;
        stopSource.IsEnabled = available && (suspendedSeamlessWindow is not null || sources.SelectedItem is SourceRow { Source.Kind: not SourceKind.None });
        appsButton.IsEnabled = available && controlHost.IsOn && availableApps.Length > 0;
        menusButton.IsEnabled = available && controlHost.IsOn;
        displaysButton.IsEnabled = available && displayCount > 1;
        UpdateDesktopButton(available);
        openFirstApp.Visibility = appsButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        viewDesktop.IsEnabled = desktopButton.IsEnabled;
        gesturesButton.IsEnabled = available && controlHost.IsOn && currentCatalog?.Gestures >= 1;
        windowButton.IsEnabled = available && controlHost.IsOn && sources.SelectedItem is SourceRow { Source.Kind: SourceKind.Window };
        keyboardButton.IsEnabled = available && controlHost.IsOn;
        clipboardButton.IsEnabled = available && currentCatalog?.Clipboard >= 1;
        hostCommandsButton.IsEnabled = available;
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
        availableApps = []; receivedClipboard = null; menuState = null; pendingMenu = null;
        ResetRemoteControls();
        outgoingClipboard.Text = ""; copyReceivedClipboard.IsEnabled = false;
        foreach (var button in new[] { appsButton, menusButton, windowButton, keyboardButton, gesturesButton, displaysButton, clipboardButton, filesButton }) button.Flyout?.Hide();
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

    private MenuFlyout BuildGesturesFlyout()
    {
        var flyout = ViewerMenuFlyout();
        foreach (var (title, gesture) in new[] { ("Mission Control", "swipeUp"), ("App windows", "swipeDown"), ("Previous desktop", "swipeRight"), ("Next desktop", "swipeLeft"), ("Show desktop", "spread"), ("Launchpad", "pinch") })
        {
            var item = new MenuFlyoutItem { Text = title };
            flyout.Opening += (_, _) =>
            {
                bool windows = currentCatalog?.EffectiveMacFeatures is { IsWindowsHost: true };
                item.Text = windows ? gesture switch { "swipeUp" => "Task view", "pinch" => "Start menu", _ => title } : title;
                item.Visibility = windows && gesture == "swipeDown" ? Visibility.Collapsed : Visibility.Visible;
            };
            item.Click += (_, _) => { if (locked || outbound is null || !controlHost.IsOn || (currentCatalog?.Gestures ?? 0) < 1) return; ReleaseInput(); Send(MessageKind.Gesture, new { gesture, fingers = 3 }); };
            flyout.Items.Add(item);
        }
        return flyout;
    }

    private MenuFlyout BuildWindowFlyout()
    {
        var flyout = ViewerMenuFlyout();
        foreach (var (title, action) in new[] { ("Minimize", "minimize"), ("Toggle host window full screen", "fullScreen"), ("Close window", "close") })
        {
            var item = new MenuFlyoutItem { Text = title };
            item.Click += (_, _) => { if (!locked && controlHost.IsOn && outbound is not null && sources.SelectedItem is SourceRow { Source.Kind: SourceKind.Window } row) { ReleaseInput(); Send(MessageKind.WindowCommand, new { id = row.Source.Id, action }); } };
            flyout.Items.Add(item);
        }
        return flyout;
    }

    private MenuFlyout BuildKeyboardFlyout()
    {
        var flyout = ViewerMenuFlyout();
        foreach (var (title, usage, modifiers) in new (string, ushort, ulong)[] { ("Escape", 41, 0), ("Tab", 43, 0), ("Enter", 40, 0), ("Command+C (Copy)", 6, 0x100000), ("Command+V (Paste)", 25, 0x100000), ("Command+X (Cut)", 27, 0x100000), ("Command+Z (Undo)", 29, 0x100000), ("Command+A (Select all)", 4, 0x100000), ("Command+Tab (Switch app)", 43, 0x100000), ("Control+Up (Mission Control)", 82, 0x40000) })
        {
            var item = new MenuFlyoutItem { Text = title };
            item.Click += (_, _) => { if (controlHost.IsOn && !locked && outbound is not null) { ReleaseInput(); SendKey(usage, true, modifiers); SendKey(usage, false, 0); } };
            flyout.Items.Add(item);
        }
        return flyout;
    }
}
