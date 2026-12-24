using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media.Animation;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Windows.ApplicationModel.DataTransfer;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private readonly ToggleSwitch muteAudio = new() { Header = "Mute sound on this PC" };
    private readonly ToggleSwitch requestHdr = new() { Header = "Request HDR", IsOn = true };
    private readonly TextBlock hdrStatus = SettingsNote("");
    private readonly ToggleSwitch useAppIcons = new() { Header = "Use app icons in window switcher" };
    private readonly TextBox appSearch = new() { PlaceholderText = "Search installed apps" };
    private readonly ListView appList = new() { IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None };
    private readonly TextBlock noApps = new() { HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly TextBlock appsNote = new() { Text = "Waiting for the host's app list.", TextWrapping = TextWrapping.Wrap, MaxWidth = 340 };
    private readonly TextBox outgoingClipboard = new() { Header = "Text to send to host clipboard", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 130, MaxLength = 262144 };
    private readonly ToggleSwitch receiveClipboard = new() { Header = "Share clipboard automatically", IsOn = false };
    private readonly ToggleSwitch includeClipboardImages = new() { Header = "Include images", Visibility = Visibility.Collapsed };
    private readonly TextBlock clipboardNote = new() { Text = "Turn on sharing to copy text between Windows and the connected host.", TextWrapping = TextWrapping.Wrap, MaxWidth = 340 };
    private readonly Button copyReceivedClipboard = new() { Content = "Copy received text to Windows", IsEnabled = false };
    private readonly ListView remoteMenuList = new() { MaxHeight = 368, IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None };
    private readonly TextBlock remoteMenuTitle = new() { Text = "Host menus", FontSize = 17, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock remoteMenuNote = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button remoteMenuBack = new() { Visibility = Visibility.Collapsed };
    private readonly Stack<(RemoteMenuItem[] Items, string Title)> menuParents = new();
    private RemoteMenuItem[] visibleMenu = [];
    private RemoteApp[] availableApps = [];
    private string? receivedClipboard;
    private RemoteMenu? menuState;
    private (long Token, string Title)? pendingMenu;
    private long commandToken;
    private long clipboardGeneration;
    private ViewerClipboardSync? clipboardSync;
    private (string Address, int Port)? clipboardHost;
    private bool restoringClipboardPreference;
    private bool clipboardWindowActive = true;
    private bool remoteRoute = true;
    private sealed record MenuRow(RemoteMenuItem Item, long? Version, bool Divider, bool MarkColumn);

    internal ViewerCallbacks CreateCallbacks()
    {
        var owner = session;
        void Dispatch(Action action) => DispatcherQueue.TryEnqueue(() => { if (!windowClosed && owner is not null && ReferenceEquals(owner, session) && !owner.IsCancellationRequested) action(); });
        return new ViewerCallbacks(
            SendingInput: () =>
            {
                if (owner is not null && ReferenceEquals(owner, Volatile.Read(ref session)))
                    Interlocked.Increment(ref sentInputCount);
            },
            Settings: settings => Dispatch(() => UpdateHostSettings(settings)),
            Apps: apps => Dispatch(() =>
            {
                if (!availableApps.SequenceEqual(apps)) { availableApps = apps; FilterApps(); }
                UpdateSessionControls();
            }),
            Menu: menu => Dispatch(() => UpdateRemoteMenu(menu)),
            Clipboard: clipboard =>
            {
                if (owner is not { IsCancellationRequested: false } || !ReferenceEquals(owner, Volatile.Read(ref session))) return;
                long generation = Volatile.Read(ref clipboardGeneration);
                bool isImage = clipboard.Image is not null;
                string? text = isImage ? null : clipboard.Text;
                var sync = Volatile.Read(ref clipboardSync);
                // Keep the image in the bounded worker queue while the UI thread is busy.
                if (clipboard.Image is { } bytes) sync?.Receive(bytes);
                else if (text is not null) sync?.Receive(text);
                Dispatch(() =>
                {
                    var pending = Volatile.Read(ref latestCatalog);
                    if (generation != clipboardGeneration || !CanShareClipboard || !receiveClipboard.IsOn ||
                        pending is { } next && (next.Locked == true || next.Clipboard is null or < 1)) return;
                    if (isImage)
                    {
                        if (!includeClipboardImages.IsOn || !HostAllowsClipboardImages) return;
                        receivedClipboard = null;
                        copyReceivedClipboard.IsEnabled = false;
                        clipboardNote.Text = "Copying the host image to the Windows clipboard.";
                    }
                    else if (text is not null)
                    {
                        receivedClipboard = text;
                        copyReceivedClipboard.IsEnabled = text.Length > 0;
                        clipboardNote.Text = "Copying host text to the Windows clipboard.";
                    }
                });
            },
            Goodbye: goodbye => Dispatch(() => goodbyeMessage = PairingManager.CleanLabel(goodbye.Message, "The host closed the session.")),
            Pong: milliseconds => Dispatch(() => { roundTripMilliseconds = milliseconds; UpdateDiagnostics(); }),
            PongPayload: payload => { if (ReferenceEquals(owner, Volatile.Read(ref session))) Volatile.Read(ref clipboardSync)?.ReceivePong(payload); },
            Cursor: cursor =>
            {
                if (ReferenceEquals(owner, Volatile.Read(ref session)) && owner is { IsCancellationRequested: false })
                    Interlocked.Exchange(ref latestRemoteCursor, cursor);
            },
            Pointer: pointer =>
            {
                if (ReferenceEquals(owner, Volatile.Read(ref session)) && owner is { IsCancellationRequested: false })
                    Interlocked.Exchange(ref latestRemotePointer, pointer);
            },
            Thumbnail: image => Dispatch(() => AcceptWindowPreview(image)),
            AppIcon: image => Dispatch(() => AcceptRemoteIcon(image)),
            RemoteRoute: away => Dispatch(() =>
            {
                remoteRoute = away;
                ConfigureClipboardService();
                ScheduleViewport();
            }));
    }

    private Grid SettingsHeading(string name)
    {
        var title = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, FontSize = 21, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        var heading = new Grid { ColumnSpacing = 10 };
        heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        heading.Children.Add(StreamArtwork(36));
        Grid.SetColumn(title, 1);
        heading.Children.Add(title);
        return heading;
    }

    private Flyout BuildClientSettingsFlyout()
    {
        var content = new StackPanel { Spacing = 12, Width = 460 };
        content.Children.Add(SettingsHeading("Client settings"));
        var streamOptions = BuildConnectionSettings();
        muteAudio.Toggled += (_, _) => client.AudioMuted = muteAudio.IsOn;
        var page = new ContentControl { Content = streamOptions, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ContentTransitions = new TransitionCollection { new EntranceThemeTransition { FromHorizontalOffset = 0, FromVerticalOffset = 6 } } };
        var scroll = new ScrollViewer { Content = page, MaxHeight = 540, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        scroll.SizeChanged += (_, args) => page.Width = Math.Max(0, args.NewSize.Width);
        content.Children.Add(scroll);
        var localSettings = new Button { Content = "App settings", HorizontalAlignment = HorizontalAlignment.Stretch };
        localSettings.Click += (_, _) => { settingsButton.Flyout.Hide(); ShowAppSettings(); };
        content.Children.Add(localSettings);
        SettingsControls.OnChoiceChanged(frameRate, ScheduleViewport);
        textScale.ValueChanged += (_, _) => ScheduleViewport();
        var flyout = ViewerFlyout(content);
        flyout.Opening += (_, _) =>
        {
            if (Content is FrameworkElement root && root.ActualWidth > 0)
            {
                content.Width = Math.Clamp(root.ActualWidth - 66, 160, 460);
                // Keep the heading and App settings action outside the scrollable area.
                scroll.MaxHeight = Math.Clamp(root.ActualHeight - 151, 80, 540);
            }
        };
        return flyout;
    }

    private StackPanel BuildViewerPictureSettings()
    {
        var pictureOptions = new StackPanel { Spacing = 10 };
        string[] compactLabels = ["Fit", "Fill", "1:1"];
        string[] fullLabels = ["Fit to window", "Fill window", "Actual pixels"];
        void UpdatePictureChoices(double width)
        {
            double scale = Math.Max(1, displayMode.FontSize / 14);
            bool horizontal = width >= 300 * scale;
            displayMode.MaxColumns = horizontal ? 3 : 1;
            for (int i = 0; i < compactLabels.Length; i++)
            {
                var choice = (RadioButton)displayMode.Items[i];
                SettingsControls.Describe(choice, i switch
                {
                    1 => "Fill the window, cropping the edges if needed.",
                    2 => "Show one picture pixel per screen pixel. Scroll to see areas outside the window.",
                    _ => "Show the whole picture, leaving space around it if needed."
                });
                choice.MinWidth = 0;
                choice.Width = horizontal ? 90 * scale : double.NaN;
                ((TextBlock)choice.Content).Text = horizontal ? compactLabels[i] : fullLabels[i];
            }
        }
        displayMode.SizeChanged += (_, e) => UpdatePictureChoices(e.NewSize.Width);
        UpdatePictureChoices(0);
        var pictureHint = SettingsNote("");
        void UpdatePictureHint() => pictureHint.Text = isSeamless ? "The picture fills the seamless window." : displayMode.SelectedIndex switch
        {
            1 => "Fills the window and may crop the edges.",
            2 => "Shows actual pixels. Scroll to see more of a large picture.",
            _ => "Shows the whole picture without cropping."
        };
        SettingsControls.OnChoiceChanged(displayMode, UpdatePictureHint);
        pictureOptions.Children.Add(displayMode);
        pictureOptions.Children.Add(pictureHint);
        pictureOptions.Children.Add(scalingFilter);
        pictureOptions.Children.Add(scalingStatus);
        for (int i = 0; i < seamlessHeaderStyle.Items.Count; i++)
            SettingsControls.Describe((RadioButton)seamlessHeaderStyle.Items[i], SeamlessHeaderHelp[i]);
        var appearance = new StackPanel { Spacing = 8, Children = { seamlessHeaderStyle,
            SettingsControls.SwitchRow(showStreamingIcon, StreamingIconHelp),
            SettingsControls.SwitchRow(useAppIcons, "Show app icons instead of live window thumbnails in the switcher.") } };
        var windowAppearance = SettingsGroup("Window appearance", appearance);
        pictureOptions.Children.Add(windowAppearance);
        pictureOptions.Children.Add(SettingsGroup("Current playback", diagnostics));
        void UpdateOptions()
        {
            // Seamless mode always fills the window and has its own appearance controls.
            displayMode.Visibility = windowAppearance.Visibility = isSeamless ? Visibility.Collapsed : Visibility.Visible;
            UpdatePictureHint();
        }
        seamlessCommandsSection.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => UpdateOptions());
        UpdateOptions();
        return pictureOptions;
    }

    private static TextBlock SettingsNote(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap,
        Style = (Style)Application.Current.Resources["ViewerSecondaryText"]
    };

    private static Expander SettingsGroup(string title, FrameworkElement content, bool expanded = false, string? headerTemplate = null) =>
        new() { Header = title, Content = content, IsExpanded = expanded, HorizontalAlignment = HorizontalAlignment.Stretch,
            HeaderTemplate = headerTemplate is null ? null : (DataTemplate)Application.Current.Resources[headerTemplate],
            HorizontalContentAlignment = HorizontalAlignment.Stretch };

    private Flyout ViewerFlyout(FrameworkElement content)
    {
        var flyout = new Flyout { Content = content, FlyoutPresenterStyle = (Style)Application.Current.Resources["ViewerFlyoutStyle"] };
        flyout.Opened += (_, _) => ApplyFlyoutAppearance(content);
        return flyout;
    }

    private MenuFlyout ViewerMenuFlyout()
    {
        var flyout = new MenuFlyout { MenuFlyoutPresenterStyle = (Style)Application.Current.Resources["ViewerMenuFlyoutStyle"] };
        flyout.Opened += (_, _) => ApplyFlyoutAppearance(interfaceRoot);
        return flyout;
    }

    // Reserve the presenter's padding and a small gap to the window on both sides.
    internal static double ViewerFlyoutMaxHeight(double height) => Math.Clamp(height - 48, 80, 620);

    private Flyout ScrollableViewerFlyout(FrameworkElement content, double width)
    {
        content.Width = width;
        var scroll = new ScrollViewer { Content = content, MaxHeight = 620, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var flyout = ViewerFlyout(scroll);
        flyout.Opening += (_, _) =>
        {
            if (interfaceRoot.ActualWidth <= 0 || interfaceRoot.ActualHeight <= 0) return;
            content.Width = Math.Clamp(interfaceRoot.ActualWidth - 64, 160, width);
            scroll.MaxHeight = ViewerFlyoutMaxHeight(interfaceRoot.ActualHeight);
        };
        return flyout;
    }

    private void UpdateHostSettings(RemoteHostSettings state)
    {
        currentHostSettings = state;
        hostUsesVirtualWindow = state.Stream?.OnVirtualDisplay ?? (state.VirtualDisplayAvailable && state.Settings.VirtualDisplay);
        if (isSeamless && fittedSource is null) FitFixedWindow();
        UpdateViewerStreamStatus();
        refreshStreamControls?.Invoke();
        ApplyViewerStreamRequests();
    }

    private void UpdateViewerStreamStatus()
    {
        if (currentHostSettings is not { } state)
        {
            viewerStreamStatus.Text = "Connect and choose a source to see the current stream.";
            viewerStreamStatus.Visibility = Visibility.Collapsed;
            return;
        }
        viewerStreamStatus.Visibility = Visibility.Visible;
        string limits = $"Host limits   {state.Settings.MaxFPS} fps  ·  {state.Settings.CaptureScale:0.##}×  ·  {state.Settings.Bitrate / 1_000_000d:0.##} Mbps";
        viewerStreamStatus.Text = state.Stream is { } stream
            ? $"Playing   {stream.Width} × {stream.Height}  ·  {stream.Fps} fps  ·  {stream.Mbps} Mbps  ·  {stream.FormatLabel(encodedPicture)}\n{limits}"
            : limits;
    }
    private Flyout BuildAppsFlyout()
    {
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(PlaybackHeading("Open an app"));
        appsNote.Style = (Style)Application.Current.Resources["ViewerSecondaryText"];
        AutomationProperties.SetLiveSetting(appsNote, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        AutomationProperties.SetName(appSearch, "Search installed apps on the host");
        content.Children.Add(appSearch);
        // Keep the search field in place as the flyout switches between results and an empty list.
        var results = new Grid { Height = 290, Children = { appList, noApps } };
        content.Children.Add(results);
        content.Children.Add(appsNote);
        appSearch.TextChanged += (_, _) => FilterApps();
        appList.ItemTemplate = (DataTemplate)Application.Current.Resources["AppDrawerRow"];
        appList.ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue || args.Item is not RemoteApp app ||
                args.ItemContainer.ContentTemplateRoot is not Grid row) return;
            string title = PairingManager.CleanLabel(app.Name, "App");
            SetAppIcon(row, remoteIcons.GetValueOrDefault(app.BundleID));
            ((TextBlock)row.Children[1]).Text = title;
            AutomationProperties.SetName(args.ItemContainer, title);
            args.Handled = true;
        };
        appList.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is RemoteApp app && controlHost.IsOn && !locked && outbound is not null)
            {
                ReleaseInput(); Send(MessageKind.LaunchApp, new { bundleID = app.BundleID });
                appsButton.Flyout.Hide();
            }
        };
        var flyout = ScrollableViewerFlyout(content, 340);
        flyout.Opening += (_, _) =>
        {
            double rowHeight = Math.Max(40, appSearch.FontSize * 2 + 12);
            results.Height = Math.Clamp(availableApps.Length * rowHeight, 72, Math.Clamp(interfaceRoot.ActualHeight - 190, 72, 290));
        };
        flyout.Opened += (_, _) => appSearch.Focus(FocusState.Programmatic);
        return flyout;
    }

    private static void SetAppIcon(Grid row, Microsoft.UI.Xaml.Media.ImageSource? icon)
    {
        ((Image)row.Children[0]).Source = icon;
        var fallback = (PathIcon)row.Children[2];
        if (icon is null) fallback.Data ??= WindowOutline();
        fallback.Visibility = icon is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FilterApps()
    {
        string query = appSearch.Text.Trim();
        var filtered = query.Length == 0 ? availableApps :
            availableApps.Where(app => app.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        appList.ItemsSource = filtered;
        appList.Visibility = filtered.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        noApps.Text = availableApps.Length == 0 ? "The host has no apps available." : "No matching apps";
        noApps.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        appsNote.Text = filtered.Length == 1 ? "1 app" : $"{filtered.Length} apps";
    }

    private Flyout BuildClipboardFlyout()
    {
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(PlaybackHeading("Clipboard"));
        content.Children.Add(SettingsControls.SwitchRow(receiveClipboard, "Sync copied text between this PC and the connected host when both allow it."));
        content.Children.Add(SettingsControls.SwitchRow(includeClipboardImages, "Also sync copied pictures when both devices allow image sharing."));
        content.Children.Add(SettingsNote("Sill remembers your choice for each paired computer."));
        var useWindowsClipboard = new Button { Content = "Read text from Windows clipboard" };
        var sendClipboard = new Button { Content = "Send text to host clipboard" };
        var manual = new StackPanel { Spacing = 8 };
        manual.Children.Add(outgoingClipboard); manual.Children.Add(useWindowsClipboard); manual.Children.Add(sendClipboard); manual.Children.Add(copyReceivedClipboard);
        content.Children.Add(clipboardNote);
        content.Children.Add(SettingsGroup("Manual text transfer", manual));
        receiveClipboard.Toggled += (_, _) =>
        {
            if (!receiveClipboard.IsOn) ClearClipboardData(false);
            ClipboardPreferenceChanged();
        };
        includeClipboardImages.Toggled += (_, _) => { clipboardGeneration++; ClipboardPreferenceChanged(); };
        useWindowsClipboard.Click += async (_, _) =>
        {
            var owner = session;
            long generation = clipboardGeneration;
            if (!CanShareClipboard || !controlHost.IsOn) return;
            try
            {
                var data = Clipboard.GetContent();
                if (!data.Contains(StandardDataFormats.Text)) { clipboardNote.Text = "The Windows clipboard has no text."; return; }
                string text = await data.GetTextAsync();
                if (!CanShareClipboard || !ReferenceEquals(owner, session) || generation != clipboardGeneration) return;
                if (Encoding.UTF8.GetByteCount(text) > 256 * 1024) { clipboardNote.Text = "Clipboard text exceeds the 256 KB limit."; return; }
                outgoingClipboard.Text = text; clipboardNote.Text = "Choose Send text to copy this text to the host.";
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { clipboardNote.Text = "Windows clipboard text could not be read. Try again."; }
        };
        sendClipboard.Click += (_, _) =>
        {
            if (!CanShareClipboard || !controlHost.IsOn) return;
            string text = outgoingClipboard.Text;
            if (string.IsNullOrEmpty(text)) { clipboardNote.Text = "Enter text to send."; return; }
            if (Encoding.UTF8.GetByteCount(text) > 256 * 1024) { clipboardNote.Text = "Clipboard text exceeds the 256 KB limit."; return; }
            var payload = Wire.Encode(new { text });
            if (payload.Length > Wire.MaxClientPayload) { clipboardNote.Text = "This text exceeds the clipboard message limit."; return; }
            if (Queue(MessageKind.Clipboard, payload, false, manualClipboard: true))
            {
                clipboardNote.Text = "Text sent to the host clipboard. Use the host's Paste command to paste it.";
                if (!receiveClipboard.IsOn) Queue(MessageKind.Clipboard, Wire.Encode(new { stop = true }), false, manualClipboard: true);
            }
        };
        copyReceivedClipboard.Click += (_, _) =>
        {
            if (receivedClipboard is not { } text || !CanShareClipboard || !receiveClipboard.IsOn) return;
            try { var package = new DataPackage(); package.SetText(text); Clipboard.SetContent(package); clipboardNote.Text = "Host text copied to the Windows clipboard."; }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { clipboardNote.Text = "The Windows clipboard could not be updated. Try again."; }
        };
        return ScrollableViewerFlyout(content, 340);
    }

    private bool CanShareClipboard => !windowClosed && outbound is not null && session is { IsCancellationRequested: false } &&
        currentCatalog is { Locked: not true, Clipboard: >= 1 } &&
        Volatile.Read(ref latestCatalog) is not { Locked: true } &&
        (Volatile.Read(ref latestCatalog) is not { } pending || pending.Clipboard >= 1);

    private void UpdateClipboardSubscription() => ConfigureClipboardService();

    private bool HostAllowsClipboardImages => currentCatalog is { Locked: not true, Clipboard: >= 2 } &&
        (Volatile.Read(ref latestCatalog) is not { } pending || pending is { Locked: not true, Clipboard: >= 2 });

    private void ClipboardPreferenceChanged()
    {
        if (restoringClipboardPreference) return;
        if (clipboardHost is { } host && client.IsPaired(host.Address, host.Port))
        {
            try { client.SetClipboardEnabled(host.Address, host.Port, receiveClipboard.IsOn, includeClipboardImages.IsOn); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                clipboardNote.Text = "Clipboard sharing changed for this session, but the preference could not be saved.";
            }
        }
        else if (clipboardHost is not null)
            clipboardNote.Text = "Clipboard sharing applies until you disconnect. Pair this computer to save the preference.";
        UpdateClipboardSubscription();
    }

    private void EnsureClipboardService()
    {
        if (clipboardSync is not null || outbound is not { } channel || session is not { } owner) return;
        clipboardHost = (address.Text, checked((int)port.Value));
        restoringClipboardPreference = true;
        try
        {
            receiveClipboard.IsOn = client.ClipboardEnabled(clipboardHost.Value.Address, clipboardHost.Value.Port);
            includeClipboardImages.IsOn = client.ClipboardImagesEnabled(clipboardHost.Value.Address, clipboardHost.Value.Port);
        }
        finally { restoringClipboardPreference = false; }
        var native = new WindowsViewerClipboard(WinRT.Interop.WindowNative.GetWindowHandle(this));
        clipboardSync = new(native, message =>
        {
            if (!ReferenceEquals(owner, Volatile.Read(ref session)) || owner.IsCancellationRequested) return false;
            if (channel.Writer.TryWrite(message)) return true;
            owner.Cancel();
            return false;
        },
            message => DispatcherQueue.TryEnqueue(() =>
            {
                if (ReferenceEquals(owner, session) && !windowClosed) clipboardNote.Text = message;
            }));
        ConfigureClipboardService();
    }

    private void ConfigureClipboardService()
    {
        bool imagesAvailable = receiveClipboard.IsOn && CanShareClipboard && HostAllowsClipboardImages;
        includeClipboardImages.Visibility = imagesAvailable ? Visibility.Visible : Visibility.Collapsed;
        clipboardSync?.Configure(receiveClipboard.IsOn, CanShareClipboard, controlHost.IsOn && !locked && clipboardWindowActive,
            imagesAvailable && includeClipboardImages.IsOn, remoteRoute);
    }

    private void ClipboardHostStateChanged(RemoteCatalog value)
        => Volatile.Read(ref clipboardSync)?.SetHostAvailable(value.Locked != true && value.Clipboard >= 1, value.Locked != true && value.Clipboard >= 2);

    private bool? TryQueueClipboardOrdered(WireMessage message, bool mayDrop)
        => clipboardSync?.TryQueue(message, mayDrop);

    private void ClipboardWindowActivated()
    {
        clipboardWindowActive = true;
        ConfigureClipboardService();
        if (clipboardSync is { } current) _ = current.FlushAsync();
    }

    private void ClipboardWindowDeactivated()
    {
        clipboardWindowActive = false;
        ConfigureClipboardService();
    }

    private void StopClipboardService()
    {
        var previous = Interlocked.Exchange(ref clipboardSync, null);
        clipboardHost = null;
        remoteRoute = true;
        if (previous is not null) _ = previous.DisposeAsync().AsTask();
    }

    private void ClearClipboardData(bool clearOutgoing)
    {
        clipboardGeneration++;
        receivedClipboard = null;
        copyReceivedClipboard.IsEnabled = false;
        if (clearOutgoing) outgoingClipboard.Text = "";
    }

    private void UpdatePrivacyControls(RemoteCatalog catalog)
    {
        bool available = catalog.Locked != true && catalog.Clipboard >= 1;
        receiveClipboard.IsEnabled = available && !catalog.OpenConnection;
        if (available && catalog.OpenConnection)
            clipboardNote.Text = "Pair with this computer to sync clipboards. You can still send text manually.";
        outgoingClipboard.IsEnabled = available;
        if (!available)
        {
            ClearClipboardData(true);
            clipboardButton.Flyout?.Hide();
            clipboardNote.Text = catalog.Locked == true ? "Clipboard sharing is paused while the host is locked." : "The host has clipboard sharing turned off.";
        }
        if (catalog.Locked == true)
        {
            ResetHostMenus();
        }
        UpdateClipboardSubscription();
    }

    private void ResetRemoteControls()
    {
        ClearClipboardData(true);
        StopClipboardService();
        receiveClipboard.IsOn = false;
        includeClipboardImages.IsOn = false;
        includeClipboardImages.Visibility = Visibility.Collapsed;
        receiveClipboard.IsEnabled = false;
        outgoingClipboard.IsEnabled = false;
        currentHostSettings = null;
        refreshStreamControls?.Invoke();
        streamRequestsSent = false;
        UpdateViewerStreamStatus();
        ResetHostMenus();
        appSearch.Text = "";
        availableApps = [];
        FilterApps();
        clipboardNote.Text = "Turn on sharing to copy text between Windows and the connected host.";
    }

    private void ResetHostMenus()
    {
        hostCommandsButton.Flyout?.Hide();
        menuState = null;
        pendingMenu = null;
        menuParents.Clear();
        visibleMenu = [];
        remoteMenuList.ItemsSource = null;
        remoteMenuList.IsEnabled = false;
        remoteMenuTitle.Text = "Host menus";
        ShowMenuNote("");
    }

    private void ShowMenuNote(string text)
    {
        remoteMenuNote.Text = text;
        remoteMenuNote.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool CanUseHostMenu => controlHost.IsOn && !locked && outbound is not null &&
        currentCatalog is { AllowsInput: true } && Volatile.Read(ref latestCatalog)?.AllowsInput != false;

    private void RefreshHostMenu()
    {
        if (!CanUseHostMenu) return;
        menuParents.Clear();
        pendingMenu = null;
        ShowMenuItems(menuState?.Menus, menuState?.App ?? "Host menus");
        long token = ++commandToken;
        if (menuState?.Menus == null || menuState.Stale == true)
        {
            pendingMenu = (token, "");
            remoteMenuList.IsEnabled = false;
            ShowMenuNote("Loading menus…");
            _ = MenuRequestTimeoutAsync(token, session);
        }
        Send(MessageKind.FetchMenu, new { token });
    }

    private Flyout BuildMenusFlyout()
    {
        var panel = new StackPanel { Spacing = 6 };
        var heading = new Grid { ColumnSpacing = 4 };
        heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new());
        heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var refresh = new Button();
        SetToolbarIcon(refresh, "\uE72C", "Refresh host menus");
        refresh.Click += (_, _) => RefreshHostMenu();
        SetToolbarIcon(remoteMenuBack, "\uE72B", "Back to previous menu");
        remoteMenuBack.Click += (_, _) =>
        {
            if (!CanUseHostMenu || !menuParents.TryPop(out var parent)) return;
            pendingMenu = null;
            ShowMenuItems(parent.Items, parent.Title);
        };
        Grid.SetColumn(remoteMenuTitle, 1);
        Grid.SetColumn(refresh, 2);
        heading.Children.Add(remoteMenuBack);
        heading.Children.Add(remoteMenuTitle);
        heading.Children.Add(refresh);
        panel.Children.Add(heading);
        panel.Children.Add(remoteMenuList);
        panel.Children.Add(remoteMenuNote);
        AutomationProperties.SetLiveSetting(remoteMenuNote, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        remoteMenuList.ItemTemplate = (DataTemplate)Application.Current.Resources["HostMenuRow"];
        remoteMenuList.ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue || args.Item is not MenuRow row ||
                args.ItemContainer.ContentTemplateRoot is not Grid grid) return;
            var item = row.Item;
            string title = PairingManager.CleanLabel(item.Title, "Untitled");
            string key = string.IsNullOrWhiteSpace(item.Key) ? "" : PairingManager.CleanLabel(item.Key);
            bool marked = !string.IsNullOrEmpty(item.Mark);
            grid.BorderThickness = new Thickness(0, row.Divider ? 1 : 0, 0, 0);
            grid.Children[0].Visibility = row.MarkColumn ? Visibility.Visible : Visibility.Collapsed;
            grid.Children[0].Opacity = marked ? 1 : 0;
            ((TextBlock)grid.Children[1]).Text = title;
            ((TextBlock)grid.Children[2]).Text = key;
            grid.Children[2].Visibility = key.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            grid.Children[3].Visibility = item.Submenu == true ? Visibility.Visible : Visibility.Collapsed;
            args.ItemContainer.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            args.ItemContainer.IsEnabled = item.Enabled != false && item.Id != null && item.Title != null;
            AutomationProperties.SetName(args.ItemContainer, (marked ? "Selected, " : "") + title +
                (item.Submenu == true ? ", submenu" : ""));
            AutomationProperties.SetAcceleratorKey(args.ItemContainer, key);
            args.Handled = true;
        };
        remoteMenuList.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is not MenuRow row || !CanUseHostMenu || row.Item.Enabled == false ||
                row.Item.Id is null || row.Item.Title is null || pendingMenu is not null ||
                menuState?.Version is not { } version || row.Version != version || menuState.Stale == true) return;
            long token = ++commandToken;
            if (row.Item.Submenu == true)
            {
                pendingMenu = (token, row.Item.Title);
                remoteMenuList.IsEnabled = false;
                Send(MessageKind.FetchMenu, new { token, version, id = row.Item.Id, title = row.Item.Title });
                ShowMenuNote("Loading menu…");
                _ = MenuRequestTimeoutAsync(token, session);
            }
            else
            {
                Send(MessageKind.PressMenuItem, new { token, version, id = row.Item.Id, title = row.Item.Title });
                hostCommandsButton.Flyout.Hide();
            }
        };
        var flyout = ScrollableViewerFlyout(panel, 280);
        flyout.Opening += (_, _) =>
        {
            remoteMenuList.MaxHeight = Math.Clamp(interfaceRoot.ActualHeight - 132, 88, 368);
            RefreshHostMenu();
        };
        flyout.Closed += (_, _) => { pendingMenu = null; menuParents.Clear(); };
        return flyout;
    }

    private void UpdateRemoteMenu(RemoteMenu menu)
    {
        if (locked || currentCatalog?.Locked == true || outbound is null || Volatile.Read(ref latestCatalog)?.Locked == true) return;
        if (menu.Menus is not null)
        {
            bool same = menu.Version == menuState?.Version && menu.BundleID == menuState?.BundleID && menu.App == menuState?.App;
            menuState = menu;
            if (!same || menuParents.Count == 0 && pendingMenu?.Title is null or "")
            {
                pendingMenu = null;
                menuParents.Clear();
                ShowMenuItems(menu.Menus, menu.App ?? "Host menus");
            }
            if (currentCatalog is { FocusedWindowID: null } catalog && SourceChoice.Parse(catalog.Active)?.Kind == SourceKind.Desktop)
                UpdateWindowPreviews(catalog);
        }
        else if (menu.Items is not null && pendingMenu is { } pending && pending.Title.Length > 0 &&
            menu.Answering == pending.Token && menu.Version == menuState?.Version)
        {
            if (menuParents.Count >= 32) { RefreshHostMenu(); return; }
            menuParents.Push((visibleMenu, remoteMenuTitle.Text));
            pendingMenu = null;
            ShowMenuItems(menu.Items, pending.Title);
        }
        if (!string.IsNullOrWhiteSpace(menu.Note)) ShowMenuNote(PairingManager.CleanLabel(menu.Note));
        if (menu.Stale == true)
        {
            pendingMenu = null;
            if (menuState is not null) menuState = menuState with { Stale = true };
            remoteMenuList.IsEnabled = false;
            ShowMenuNote("The app isn’t responding. Refresh to retry.");
        }
    }

    private async Task MenuRequestTimeoutAsync(long token, CancellationTokenSource? owner)
    {
        await Task.Delay(TimeSpan.FromSeconds(4));
        if (windowClosed || !ReferenceEquals(owner, session) || pendingMenu?.Token != token) return;
        pendingMenu = null;
        remoteMenuList.IsEnabled = false;
        ShowMenuNote("The host didn’t respond. Refresh to retry.");
    }

    private void ShowMenuItems(RemoteMenuItem[]? items, string title)
    {
        visibleMenu = items ?? [];
        remoteMenuBack.Visibility = menuParents.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        remoteMenuTitle.Text = PairingManager.CleanLabel(title, "Host menus");
        AutomationProperties.SetName(remoteMenuList, remoteMenuTitle.Text);
        bool marks = visibleMenu.Any(item => !string.IsNullOrEmpty(item.Mark));
        bool divider = false;
        var rows = new List<MenuRow>();
        foreach (var item in visibleMenu)
        {
            if (item.Separator == true) { divider = rows.Count > 0; continue; }
            rows.Add(new(item, menuState?.Version, divider, marks));
            divider = false;
        }
        remoteMenuList.ItemsSource = rows;
        remoteMenuList.IsEnabled = menuState?.Stale != true;
        ShowMenuNote(items is null ? "Loading menus…" : rows.Count == 0 ? "No menus available." : "");
    }
}
