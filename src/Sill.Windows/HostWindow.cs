using Microsoft.UI.Dispatching;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Sill.Windows.Host;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Audio;
using Windows.Graphics;

namespace Sill.Windows;

internal sealed class HostWindow : Window
{
    private readonly StreamHost host;
    private readonly PairingManager pairing;
    private readonly int port;
    private readonly bool synthetic;
    private readonly MdnsAdvertiser? discovery;
    private readonly nint clipboardOwner;
    private readonly Func<(bool Active, string? Error)> discoveryStatus;
    private readonly NavigationView navigation;
    private readonly List<Border> appearanceCards = [];
    private bool quitting;
    private readonly DispatcherQueueTimer refresh;
    private readonly DispatcherQueueTimer resumeSharing;
    private readonly TextBlock network = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly TextBlock code = new() { FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private readonly TextBlock expiry = new();
    private readonly TextBlock pairingAddress = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly Image pairingImage = new() { HorizontalAlignment = HorizontalAlignment.Left, MaxHeight = 200, MaxWidth = 200 };
    private string? displayedPairLink;
    private double displayedPairScale;
    private readonly StackPanel offerPanel = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly Button pair = new() { Content = "Show pairing code" };
    private readonly Button cancel = new() { Content = "Close pairing", Visibility = Visibility.Collapsed };
    private static readonly int[] QualityBitrates = [4_000_000, 8_000_000, 15_000_000, 25_000_000, 40_000_000, 80_000_000, 150_000_000];
    private static readonly string[] QualityLabels = ["4 Mbps", "8 Mbps", "15 Mbps", "25 Mbps", "40 Mbps", "80 Mbps", "150 Mbps"];
    private readonly Slider quality = SettingsControls.Slider("Target bitrate at 60 fps", 0, QualityBitrates.Length - 1,
        help: "Higher values keep more detail in motion and need more bandwidth. Sill adjusts this target for the current frame rate.");
    private readonly Button applyQuality = new() { Content = "Apply target bitrate", IsEnabled = false };
    private int? activeBitrate;
    private readonly RadioButtons resolution = SettingsControls.Choices("Capture size limit", "Standard (up to 1920 pixels)", "High (up to 4096 pixels)");
    private readonly ToggleSwitch encodingSpeed = new() { Header = "Prioritize encoding speed", OffContent = "Off", OnContent = "On" };
    private readonly TextBlock runningStream = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock persistence = new() { TextWrapping = TextWrapping.Wrap };
    private readonly InfoBar settingsError = new() { IsClosable = false, Severity = InfoBarSeverity.Warning };
    private readonly InfoBar recordingNotice = new()
    {
        Title = "Recording this stream", IsClosable = false,
        IconSource = new FontIconSource { Glyph = "\uE7C8" },
        Margin = new Thickness(28, 0, 28, 8), Visibility = Visibility.Collapsed
    };
    private readonly TextBlock recordingHistory = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Expander recordingActivity = new()
    {
        Header = "Recent recording activity", Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
    private IReadOnlyList<RecordingActivity> shownActivity = [];
    private bool updatingSettings;
    private void RefreshAudioEndpoints()
    {
        bool wasUpdating = updatingSettings;
        updatingSettings = true;
        try
        {
            var choices = AudioEndpoints.Playback(host.AudioEndpoint, capture: true);
            audioCapture.ItemsSource = choices;
            audioCapture.SelectedItem = choices.First(choice => choice.Id == host.AudioEndpoint);
        }
        finally { updatingSettings = wasUpdating; }
    }
    private readonly ToggleSwitch clipboard = new() { Header = "Share clipboard", OffContent = "Off", OnContent = "On" };
    private readonly ToggleSwitch clipboardImages = new() { Header = "Include images" };
    private readonly ToggleSwitch shareFiles = new() { Header = "Share files with paired devices" };
    private readonly ComboBox pointerMode = SettingsControls.DropDown("Input mode", ["Mouse", "Touch"]);
    private readonly Slider pointerSpeed = SettingsControls.Slider("Pointer speed", .2, 3, .1,
        "Adjust how far the pointer travels during continuous remote movement. At 1.0× it follows the viewer exactly.");
    private readonly TextBlock pointerNote = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel pointerControls = new() { Spacing = 4 };
    private readonly ToggleSwitch fitWindows = new() { Header = "Fit shared windows to the viewer" };
    private readonly ToggleSwitch virtualScreen = new() { Header = "Offer a virtual desktop" };
    private readonly ToggleSwitch desktopApps = new() { Header = "Open apps on the virtual desktop" };
    private readonly ToggleSwitch stageWindow = new() { Header = "Move the shared app to a virtual display" };
    private readonly ToggleSwitch highResolution = new() { Header = "Allow high resolution and up to 120 Hz" };
    private readonly ToggleSwitch separateDisplays = new() { Header = "Require a gap between displays" };
    private readonly TextBlock virtualScreenNote = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel displayOptions = new() { Spacing = 6 };
    private readonly Button displaySetup = new() { Content = "Set up virtual display" };
    private readonly Button startDisplay = new() { Content = "Start display service", Visibility = Visibility.Collapsed };
    private readonly TextBlock displaySetupNote = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar displayProgress = new() { IsIndeterminate = true, Visibility = Visibility.Collapsed };
    private CancellationTokenSource? displayOperation;
    private bool managedDisplay;
    private string? displayFeedback;
    private readonly ToggleSwitch sendAudio = new() { Header = "Share sound" };
    private readonly ComboBox audioCodec = SettingsControls.DropDown("Default audio codec", ["Automatic", "AAC-ELD", "PCM 16-bit (Windows peers)"]);
    private readonly ComboBox audioChannels = SettingsControls.DropDown("Maximum audio channels", ["Mono (PCM)", "Stereo", "5.1 (PCM)", "7.1 (PCM)"]);
    private readonly ComboBox audioCapture = new() { Header = "Desktop audio output to capture", HorizontalAlignment = HorizontalAlignment.Stretch,
        DisplayMemberPath = nameof(AudioEndpointChoice.Name) };
    private readonly ToggleSwitch useHardware = new() { Header = "Use hardware video encoding" };
    private readonly ComboBox videoCodec = SettingsControls.DropDown("Default video codec", ["Automatic", "HEVC", "AV1 (experimental)"]);
    private readonly ComboBox videoDepth = SettingsControls.DropDown("SDR bit depth", ["8-bit", "10-bit when available"]);
    private readonly ToggleSwitch fullChroma = new() { Header = "Offer full color resolution (4:4:4)" };
    private readonly RadioButtons frameRateLimit = SettingsControls.Choices("Frame rate limit", "60 fps", "120 fps");
    private readonly TextBlock audioNote = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button pause = new();
    private readonly ListView devices = new()
    {
        SelectionMode = ListViewSelectionMode.Single, MaxHeight = 220, MinHeight = 48, Visibility = Visibility.Collapsed
    };
    private readonly TextBlock noDevices = new() { Text = "No paired devices", TextWrapping = TextWrapping.Wrap };
    private readonly Button forget = new() { Content = "Forget device", IsEnabled = false, Visibility = Visibility.Collapsed };
    private IReadOnlyList<PairedDevice> shownDevices = [];
    private string? discoveryFailure;
    private bool discoveryActive;
    private bool closed;

    internal HostWindow(StreamHost host, PairingManager pairing, int port, bool synthetic, MdnsAdvertiser? discovery, Action openViewer, nint clipboardOwner, Func<(bool Active, string? Error)> discoveryStatus, RemoteAccessPreferences? remotePreferences = null, Action<RemoteAccessSettings>? applyRemoteAccess = null, AppPreferencesStore? appPreferences = null, PairingRequirementPreferences? pairingRequirement = null, Action<bool>? applyPairingRequirement = null)
    {
        this.host = host;
        this.pairing = pairing;
        this.port = port;
        this.synthetic = synthetic;
        managedDisplay = !synthetic && DisplaySetup.Installed();
        this.discovery = discovery;
        this.clipboardOwner = clipboardOwner;
        this.discoveryStatus = discoveryStatus;
        AppWindow.IsShownInSwitchers = false;
        Title = "Sill for Windows";
        WindowChrome.SetInitialSize(this, 860, 720);
        try { if (appPreferences is null) SystemBackdrop = new MicaBackdrop(); }
        catch (Exception exception) when (exception is COMException or NotSupportedException) { }
        SetWindowDisplayAffinity(WinRT.Interop.WindowNative.GetWindowHandle(this), 0x11);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Content = root;
        root.Children.Add(WindowChrome.CreateTitleBar(this, "Sill for Windows"));
        var header = new Grid { Margin = new Thickness(24, 12, 24, 8), ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock { Text = "Host settings", FontSize = 29, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        header.Children.Add(title);
        var viewer = new Button { Content = "Open viewer", VerticalAlignment = VerticalAlignment.Center };
        viewer.Click += (_, _) => openViewer();
        Grid.SetColumn(viewer, 1);
        header.Children.Add(viewer);
        Grid.SetRow(header, 1);
        root.Children.Add(header);

        navigation = new NavigationView
        {
            PaneDisplayMode = NavigationViewPaneDisplayMode.Top,
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
            IsSettingsVisible = false, IsPaneToggleButtonVisible = false
        };
        AutomationProperties.SetName(navigation, "Host settings");
        Grid.SetRow(recordingNotice, 2);
        root.Children.Add(recordingNotice);
        Grid.SetRow(navigation, 3);
        root.Children.Add(navigation);
        var general = Page("Sharing", "");
        var connection = Section(pairing.DisplayName);
        connection.Children.Add(status);
        pause.Click += (_, _) => { host.SetSharingPaused(!host.SharingPaused); RefreshStatus(); };
        var pairShortcut = new Button { Content = "Pair a device" };
        pairShortcut.Click += (_, _) => ShowSettings(pairDevice: true);
        var hostActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 5, 0, 0) };
        pairShortcut.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        hostActions.Children.Add(pairShortcut);
        hostActions.Children.Add(pause);
        connection.Children.Add(hostActions);
        var summary = Card(connection);
        summary.Style = (Style)Application.Current.Resources["HostSummaryCard"];
        summary.CornerRadius = new CornerRadius(14);
        general.Children.Add(summary);
        var input = Section("Remote input");
        input.Children.Add(SettingsControls.Row("Input mode", pointerMode, "How this PC handles taps and drags from a viewer."));
        pointerSpeed.Value = host.PointerOptions.Speed / 10d;
        var speedControl = SettingsControls.WithValue(pointerSpeed, value => $"{value:0.0}×");
        var reset = new HyperlinkButton { Content = "Reset", Padding = new Thickness(5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center, MinHeight = 26 };
        AutomationProperties.SetName(reset, "Reset pointer speed");
        reset.Click += (_, _) => pointerSpeed.Value = 1;
        var speedRow = new Grid { ColumnSpacing = 12 };
        speedRow.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        speedRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        speedRow.Children.Add(speedControl);
        Grid.SetColumn(reset, 1);
        speedRow.Children.Add(reset);
        pointerControls.Children.Add(speedRow);
        input.Children.Add(pointerControls);
        pointerNote.Style = (Style)Application.Current.Resources["ViewerSecondaryText"];
        input.Children.Add(pointerNote);
        general.Children.Add(Card(input));
        pointerMode.SelectionChanged += (_, _) =>
        {
            if (updatingSettings || pointerMode.SelectedIndex < 0) return;
            host.SetPointerOptions((int)Math.Round(pointerSpeed.Value * 10), pointerMode.SelectedIndex == 1);
            UpdatePointerControls();
        };
        pointerSpeed.ValueChanged += (_, _) =>
        {
            if (!updatingSettings) host.SetPointerOptions((int)Math.Round(pointerSpeed.Value * 10), pointerMode.SelectedIndex == 1);
        };
        var sharing = new StackPanel { Spacing = 10 };
        clipboard.IsEnabled = !synthetic;
        sharing.Children.Add(SettingsControls.SwitchRow(clipboard, "Sync copied text with paired viewers that also allow clipboard sharing."));
        sharing.Children.Add(SettingsControls.SwitchRow(clipboardImages, "Let paired viewers send and receive copied pictures as well as text."));
        sharing.Children.Add(Note(synthetic ? "Clipboard sharing is unavailable in local test mode." :
            "Share copied text with paired devices that turn on clipboard sharing. Both devices must allow images to share a copied picture."));
        general.Children.Add(Card(sharing));
        var filesSection = new StackPanel { Spacing = 10 };
        filesSection.Children.Add(SettingsControls.SwitchRow(shareFiles, "Allow paired devices to send files and receive files you select on this PC."));
        filesSection.Children.Add(Note("Received files are saved in Downloads / Sill. You choose which files to send from this PC."));
        general.Children.Add(Card(filesSection));
        general.Children.Add(new Expander { Header = "Connection details", Content = network,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });

        if (remotePreferences is not null && applyRemoteAccess is not null)
            general.Children.Add(new RemoteAccessPanel(remotePreferences, applyRemoteAccess).Content);

        var devicePage = Page("Devices", "");
        var pairingSection = Section("Pair a device");
        pairingSection.Children.Add(Note("On iPhone or iPad, open Sill and tap Add a Mac to scan. Or select this PC under nearby computers and enter the code."));
        var actions = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accent) && accent is Style style) pair.Style = style;
        actions.Children.Add(pair);
        actions.Children.Add(cancel);
        AutomationProperties.SetName(code, "Pairing code");
        AutomationProperties.SetName(pairingImage, "Scan with Sill on your iPhone or iPad");
        var pairingDetails = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        pairingDetails.Children.Add(Note("Pairing code"));
        pairingDetails.Children.Add(code);
        pairingDetails.Children.Add(expiry);
        pairingDetails.Children.Add(pairingAddress);
        var pairLayout = new Grid { ColumnSpacing = 18 };
        pairLayout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        pairLayout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        pairLayout.Children.Add(pairingImage);
        pairLayout.Children.Add(pairingDetails);
        pairLayout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        pairLayout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        pairLayout.SizeChanged += (_, args) =>
        {
            bool narrow = args.NewSize.Width < 450;
            Grid.SetColumn(pairingDetails, narrow ? 0 : 1);
            Grid.SetRow(pairingImage, narrow ? 1 : 0);
            Grid.SetColumnSpan(pairingDetails, narrow ? 2 : 1);
        };
        offerPanel.Children.Add(pairLayout);
        pairingSection.Children.Add(offerPanel);
        pairingSection.Children.Add(message);
        pairingSection.Children.Add(actions);
        devicePage.Children.Add(Card(pairingSection));
        var devicesSection = Section("Paired devices");
        var requirePairing = new ToggleSwitch { Header = "Require pairing", IsOn = pairingRequirement?.Required ?? true, IsEnabled = applyPairingRequirement is not null };
        var pairingSettingNote = Note(pairingRequirement?.Error ?? "When off, anyone on the local network can view and control this PC. Use only on trusted networks. Host settings, files and clipboard still require pairing.");
        bool updatingPairing = false;
        requirePairing.Toggled += (_, _) =>
        {
            if (updatingPairing || applyPairingRequirement is null) return;
            try { applyPairingRequirement(requirePairing.IsOn); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                updatingPairing = true;
                requirePairing.IsOn = true;
                updatingPairing = false;
                pairingSettingNote.Text = "Pairing is required until Sill closes. The saved setting could not be updated.";
            }
        };
        devicesSection.Children.Add(SettingsControls.SwitchRow(requirePairing, "Require a code before a new device can view or control this PC on the local network."));
        devicesSection.Children.Add(pairingSettingNote);
        noDevices.Text = "No paired devices yet.";
        devicesSection.Children.Add(noDevices);
        AutomationProperties.SetName(devices, "Paired devices");
        devicesSection.Children.Add(devices);
        devicesSection.Children.Add(forget);
        devicePage.Children.Add(Card(devicesSection));
        recordingActivity.Content = recordingHistory;
        devicePage.Children.Add(recordingActivity);

        var streaming = Page("Streaming", "");
        var current = Section("Current stream");
        current.Children.Add(runningStream);
        persistence.Style = (Style)Application.Current.Resources["ViewerSecondaryText"];
        current.Children.Add(persistence);
        current.Children.Add(settingsError);
        streaming.Children.Add(Card(current));
        var videoSettings = Section("Stream limits");
        SettingsControls.Describe(frameRateLimit, "Cap the number of frames sent each second. A lower limit reduces encoding work and network use.");
        SettingsControls.Describe(resolution, "Limit the longest side of the captured picture. Larger frames keep more detail and take longer to encode.");
        videoSettings.Children.Add(frameRateLimit);
        videoSettings.Children.Add(SettingsControls.WithValue(quality, value => QualityLabels[(int)value]));
        videoSettings.Children.Add(applyQuality);
        videoSettings.Children.Add(resolution);
        videoSettings.Children.Add(Note("The frame rate and capture size are upper limits. Target bitrate is scaled with the current frame rate and can vary with the encoder. Changes briefly restart the picture."));
        streaming.Children.Add(Card(videoSettings));
        var sound = Section("Sound");
        sound.Children.Add(SettingsControls.SwitchRow(sendAudio, "Send sound from the shared app or desktop to compatible viewers."));
        SettingsControls.Describe(audioCapture, "Choose which Windows output supplies desktop sound. An individual app shares only its own audio.");
        sound.Children.Add(audioCapture);
        sound.Children.Add(audioNote);
        sound.Children.Add(Note("Apps share only their own sound. Desktop capture can use a physical or virtual output. Sill silences its playback on that output to prevent feedback."));
        streaming.Children.Add(Card(sound));
        var audioFormat = new StackPanel { Spacing = 10 };
        SettingsControls.Describe(audioCodec, "AAC-ELD compresses sound for low delay. PCM uses more bandwidth and supports surround with Windows viewers.");
        SettingsControls.Describe(audioChannels, "Limit the number of audio channels sent. Surround requires compatible outputs on both devices.");
        audioFormat.Children.Add(audioCodec);
        audioFormat.Children.Add(audioChannels);
        audioFormat.Children.Add(Note("Paired devices that support audio can play the sound of the shared source."));
        audioFormat.Children.Add(Note("Audio uses 48 kHz. Surround PCM requires a selected desktop output and a viewer output configured for 5.1 or 7.1. Apps, All outputs, and upstream Sill use stereo."));
        streaming.Children.Add(new Expander { Header = "Audio format", Content = audioFormat, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch });
        var encoder = new StackPanel { Spacing = 10 };
        encoder.Children.Add(SettingsControls.SwitchRow(useHardware, "Use a compatible graphics processor to encode the stream. Sill uses the CPU if the GPU cannot encode this format."));
        SettingsControls.Describe(videoCodec, "HEVC works with standard Sill. AV1 can use less bandwidth when the viewer supports it.");
        SettingsControls.Describe(videoDepth, "10-bit SDR can reduce visible bands in gradients. The host and viewer must both support it.");
        encoder.Children.Add(videoCodec);
        encoder.Children.Add(videoDepth);
        encoder.Children.Add(SettingsControls.SwitchRow(fullChroma, "Send color for every pixel to sharpen colored text. This uses more bandwidth and needs a compatible viewer."));
        encoder.Children.Add(SettingsControls.SwitchRow(encodingSpeed, "Spend less time encoding each frame. Fine detail may soften at the same bitrate."));
        encoder.Children.Add(Note("When hardware encoding is enabled, Sill tries a compatible graphics encoder and falls back to software."));
        encoder.Children.Add(Note("The host chooses the video format for the source and connected viewers. Each viewer can request its own frame rate."));
        streaming.Children.Add(new Expander { Header = "Encoder defaults", Content = encoder, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch });

        var displayPage = Page("Displays", "Choose how this PC fits apps to the viewer.");
        var windowSection = new StackPanel { Spacing = 6 };
        windowSection.Children.Add(SettingsControls.SwitchRow(fitWindows, "Resize the shared app to fit the viewer when its window changes size."));
        windowSection.Children.Add(Note("After sharing, Sill restores the original size unless you resized the window yourself."));
        displayPage.Children.Add(Card(windowSection));
        var virtualSection = Section("Virtual display");
        virtualScreenNote.Style = (Style)Application.Current.Resources["ViewerSecondaryText"];
        virtualSection.Children.Add(virtualScreenNote);
        displayOptions.Children.Add(SettingsControls.SwitchRow(virtualScreen, "Add a temporary screen to the desktop list when a viewer joins. It stays connected until the last viewer leaves."));
        displayOptions.Children.Add(SettingsControls.SwitchRow(desktopApps, "Place newly opened apps on the temporary desktop while it is selected."));
        displayOptions.Children.Add(SettingsControls.SwitchRow(stageWindow, "Move the selected app off your usual desktop and restore its position after sharing."));
        displayOptions.Children.Add(SettingsControls.SwitchRow(separateDisplays, "Prevent the pointer from crossing between screens. Most Windows layouts require a shared edge."));
        displayOptions.Children.Add(Note("If Windows closes the gap, Sill removes the temporary display."));
        displayOptions.Children.Add(SettingsControls.SwitchRow(highResolution, "Allow a larger or faster temporary display. This can increase GPU load, power use and bandwidth."));
        displayOptions.Children.Add(Note("The default is up to 1080p at 60 Hz. Layout and resolution changes apply next session."));
        virtualSection.Children.Add(displayOptions);
        displaySetupNote.Style = (Style)Application.Current.Resources["ViewerSecondaryText"];
        AutomationProperties.SetLiveSetting(displaySetupNote, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        AutomationProperties.SetName(displayProgress, "Updating virtual display support");
        displaySetup.Click += async (_, _) => await ChangeDisplaySupportAsync(managedDisplay ? DisplayAction.Remove : DisplayAction.Install);
        startDisplay.Click += async (_, _) => await ChangeDisplaySupportAsync(DisplayAction.Start);
        virtualSection.Children.Add(displayProgress);
        virtualSection.Children.Add(displaySetupNote);
        virtualSection.Children.Add(startDisplay);
        virtualSection.Children.Add(displaySetup);
        displayPage.Children.Add(Card(virtualSection));
        displayPage.Children.Add(Note("Sharing pauses while Windows is locked or the pairing code is visible."));

        foreach (var (label, page) in new[] { ("Sharing", general), ("Devices", devicePage), ("Streaming", streaming), ("Displays", displayPage) })
            navigation.MenuItems.Add(new NavigationViewItem { Content = label,
                Icon = new SymbolIcon(label switch { "Sharing" => Symbol.Home, "Devices" => Symbol.People, "Streaming" => Symbol.Video, _ => Symbol.View }),
                Tag = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } });
        navigation.ContentTransitions = new TransitionCollection { new EntranceThemeTransition { FromHorizontalOffset = 0, FromVerticalOffset = 6 } };
        navigation.SelectionChanged += (_, args) =>
        {
            if (args.SelectedItem is NavigationViewItem { Tag: ScrollViewer page })
                navigation.Content = page;
        };
        navigation.SelectedItem = navigation.MenuItems[0];
        navigation.Content = ((NavigationViewItem)navigation.MenuItems[0]).Tag;
        quality.ValueChanged += (_, _) => applyQuality.IsEnabled = QualityBitrates[(int)quality.Value] != activeBitrate;
        applyQuality.Click += (_, _) => host.ChangeSettings(new(null, null, QualityBitrates[(int)quality.Value], null, null));
        resolution.SelectionChanged += (_, _) =>
        {
            if (!updatingSettings && resolution.SelectedIndex >= 0)
                host.ChangeSettings(new(null, null, null, resolution.SelectedIndex == 0 ? 1d : 2d, null));
        };
        encodingSpeed.Toggled += (_, _) =>
        {
            if (!updatingSettings) host.ChangeSettings(new(null, null, null, null, encodingSpeed.IsOn));
        };
        fitWindows.Toggled += (_, _) => { if (!updatingSettings) host.SetFitSharedWindows(fitWindows.IsOn); };
        desktopApps.Toggled += (_, _) =>
        {
            if (!updatingSettings) host.ChangeSettings(new(null, null, null, null, null, VirtualDesktopApps: desktopApps.IsOn));
        };
        highResolution.Toggled += (_, _) => { if (!updatingSettings) host.SetHighResolutionDisplay(highResolution.IsOn); };
        separateDisplays.Toggled += (_, _) => { if (!updatingSettings) host.SetSeparateDisplays(separateDisplays.IsOn); };
        stageWindow.Toggled += (_, _) =>
        {
            if (updatingSettings) return;
            host.ChangeSettings(new(null, null, null, null, null, VirtualDisplay: stageWindow.IsOn));
            virtualScreenNote.Text = host.State.VirtualDesktopNote ?? "";
        };
        virtualScreen.Toggled += (_, _) =>
        {
            desktopApps.Visibility = virtualScreen.IsOn ? Visibility.Visible : Visibility.Collapsed;
            if (updatingSettings) return;
            host.ChangeSettings(new(null, null, null, null, null, VirtualDesktop: virtualScreen.IsOn));
            virtualScreenNote.Text = host.State.VirtualDesktopNote ?? "";
        };
        useHardware.Toggled += (_, _) => { if (!updatingSettings) host.SetHardwareEncoding(useHardware.IsOn); };
        videoCodec.SelectionChanged += (_, _) =>
        {
            if (!updatingSettings && videoCodec.SelectedIndex >= 0)
                host.ChangeSettings(new(null, null, null, null, null, VideoCodec: videoCodec.SelectedIndex switch { 1 => "hevc", 2 => "av1", _ => "auto" }));
        };
        videoDepth.SelectionChanged += (_, _) =>
        {
            if (!updatingSettings && videoDepth.SelectedIndex >= 0)
                host.ChangeSettings(new(null, null, null, null, null, VideoBitDepth: videoDepth.SelectedIndex == 1 ? 10 : 8));
        };
        fullChroma.Toggled += (_, _) => { if (!updatingSettings) host.ChangeSettings(new(null, null, null, null, null, Chroma444: fullChroma.IsOn)); };
        frameRateLimit.SelectionChanged += (_, _) =>
        {
            if (!updatingSettings && frameRateLimit.SelectedIndex >= 0)
                host.ChangeSettings(new(null, frameRateLimit.SelectedIndex == 0 ? 60 : 120, null, null, null));
        };
        sendAudio.Toggled += (_, _) => { if (!updatingSettings) host.ChangeSettings(new(null, null, null, null, null, sendAudio.IsOn)); };
        audioCodec.SelectionChanged += (_, _) =>
        {
            if (!updatingSettings && audioCodec.SelectedIndex >= 0)
                host.ChangeSettings(new(null, null, null, null, null, AudioCodec: audioCodec.SelectedIndex switch { 1 => "aac-eld", 2 => "pcm-s16le", _ => "auto" }));
        };
        audioChannels.SelectionChanged += (_, _) =>
        {
            if (!updatingSettings && audioChannels.SelectedIndex >= 0)
                host.ChangeSettings(new(null, null, null, null, null, AudioChannels: audioChannels.SelectedIndex switch { 0 => 1, 2 => 6, 3 => 8, _ => 2 }));
        };
        audioCapture.DropDownOpened += (_, _) => RefreshAudioEndpoints();
        audioCapture.SelectionChanged += (_, _) =>
        {
            if (!updatingSettings && audioCapture.SelectedItem is AudioEndpointChoice endpoint) host.SetAudioEndpoint(endpoint.Id);
        };
        RefreshAudioEndpoints();

        refresh = DispatcherQueue.CreateTimer();
        refresh.Interval = TimeSpan.FromMilliseconds(400);
        refresh.Tick += (_, _) => RefreshStatus();
        resumeSharing = DispatcherQueue.CreateTimer();
        resumeSharing.Interval = TimeSpan.FromMilliseconds(250);
        resumeSharing.IsRepeating = false;
        resumeSharing.Tick += (_, _) =>
        {
            if (!closed && pairing.CurrentOffer is null)
                host.SetPairingVisible(false);
        };

        pair.Click += (_, _) => OpenPairing();
        cancel.Click += (_, _) => RunPairingAction(() =>
        {
            pairing.CancelPairingWindow();
            RefreshStatus();
            pair.Focus(FocusState.Programmatic);
        });
        forget.Click += (_, _) =>
        {
            if (devices.SelectedItem is ListViewItem { Tag: string fingerprint })
                RunPairingAction(() => { pairing.RemovePairedDevice(fingerprint); RefreshStatus(); });
        };
        shareFiles.Toggled += (_, _) => { if (!updatingSettings) host.SetShareFiles(shareFiles.IsOn); };
        clipboard.Toggled += (_, _) =>
        {
            if (!updatingSettings) host.SetClipboard(clipboard.IsOn, clipboardOwner);
        };
        clipboardImages.Toggled += (_, _) => { if (!updatingSettings) host.SetClipboardImages(clipboardImages.IsOn); };
        devices.SelectionChanged += (_, _) => forget.IsEnabled = devices.SelectedItem is not null;
        Activated += OnActivated;
        AppWindow.Closing += (_, args) =>
        {
            if (quitting) return;
            args.Cancel = true;
            Dismiss();
        };
        Closed += OnClosed;
        if (appPreferences is not null)
        {
            void ApplyAppearance()
            {
                var preferences = appPreferences.Current;
                AppAppearance.ApplyBackdrop(this, root, preferences);
                foreach (var card in appearanceCards) AppAppearance.ApplySurface(card, preferences);
                AppAppearance.ApplyAccent(pair, preferences);
                AppAppearance.ApplyAccent(pairShortcut, preferences);
                AppAppearance.ApplyTypography(root, preferences);
            }
            appPreferences.Changed += ApplyAppearance;
            root.ActualThemeChanged += (_, _) => ApplyAppearance();
            root.Loaded += (_, _) => ApplyAppearance();
            navigation.SelectionChanged += (_, _) => AppAppearance.ApplyTypography(root, appPreferences.Current);
            Closed += (_, _) => appPreferences.Changed -= ApplyAppearance;
            ApplyAppearance();
        }
        RefreshStatus();
    }

    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap,
        Style = (Style)Application.Current.Resources["ViewerSecondaryText"] };

    private static StackPanel Page(string title, string description)
    {
        var page = new StackPanel { Spacing = 12, MaxWidth = 740, HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(24, 16, 24, 24) };
        var heading = new StackPanel { Spacing = 6 };
        var label = new TextBlock { Text = title, FontSize = 21, TextWrapping = TextWrapping.Wrap,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(label, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        heading.Children.Add(label);
        if (description.Length != 0) heading.Children.Add(Note(description));
        page.Children.Add(heading);
        return page;
    }

    private static StackPanel Section(string title)
    {
        var section = new StackPanel { Spacing = 10 };
        section.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        return section;
    }
    private Border Card(UIElement child)
    {
        var card = new Border { Child = child, Padding = new Thickness(20), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
        card.Style = (Style)Application.Current.Resources["HostSettingsCard"];
        appearanceCards.Add(card);
        return card;
    }
    internal void ShowSettings(bool pairDevice)
    {
        AppWindow.Show();
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        Activate();
        refresh.Start();
        SelectPageForAction(pairDevice);
    }

    internal void SelectPageForAction(bool pairDevice)
    {
        var item = (NavigationViewItem)navigation.MenuItems[pairDevice ? 1 : 0];
        var page = (ScrollViewer)item.Tag;
        navigation.SelectedItem = item;
        navigation.Content = page;
        page.ChangeView(null, 0, null, true);
        if (pairDevice)
        {
            if (pairing.CurrentOffer is null) OpenPairing();
        }
        RefreshStatus();
    }

    internal void PrepareToQuit() => quitting = true;

    private void OpenPairing() => RunPairingAction(() =>
    {
        resumeSharing.Stop();
        host.SetPairingVisible(true);
        try
        {
            IPAddress[] addresses = (!synthetic || discovery is not null) ? PairingAddresses() : [];
            pairingAddress.Text = addresses.Length == 0 ? "" : $"Manual address   {addresses[0]}:{port}";
            pairing.OpenPairingWindow(port, addresses);
        }
        catch { host.SetPairingVisible(false); throw; }
        RefreshStatus();
    });

    private static IPAddress[] PairingAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                    adapter.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet)
                .OrderByDescending(adapter => adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(entry => entry.Address)
                .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                .Distinct().Take(5).ToArray();
        }
        catch (NetworkInformationException) { return []; }
    }

    private void Dismiss()
    {
        refresh.Stop();
        resumeSharing.Stop();
        RunPairingAction(pairing.CancelPairingWindow);
        AppWindow.Hide();
        host.SetPairingVisible(false);
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (!closed && args.WindowActivationState != WindowActivationState.Deactivated)
        { refresh.Start(); RefreshStatus(); }
    }
    private void OnClosed(object sender, WindowEventArgs args)
    {
        closed = true;
        displayOperation?.Cancel();
        refresh.Stop();
        resumeSharing.Stop();
        try { pairing.CancelPairingWindow(); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { }
        host.SetPairingVisible(false);
    }
    private void RunPairingAction(Action action)
    {
        try { action(); message.Visibility = Visibility.Collapsed; }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            message.Text = exception is InvalidOperationException && pairing.IsHostLocked()
                ? "Unlock this PC at its local Windows desktop, then choose Show pairing code."
                : "Sill could not update pairing. Check that Sill can write its settings, then try again.";
            message.Visibility = Visibility.Visible;
        }
    }
    internal void UpdateRecordingNotice(IReadOnlyList<string> names)
    {
        string message = string.Join(", ", names);
        if (recordingNotice.Message != message) recordingNotice.Message = message;
        recordingNotice.IsOpen = names.Count > 0;
        recordingNotice.Visibility = names.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ChangeDisplaySupportAsync(DisplayAction action)
    {
        if (synthetic || displayOperation != null || closed) return;
        if (action == DisplayAction.Remove)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot, Title = "Remove virtual display support?",
                Content = "This removes the Sill display service and its driver if Windows can release it. You can still share existing screens and apps.",
                PrimaryButtonText = "Remove", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed) return;
        }
        if (!host.TryBeginDisplaySetup())
        {
            displayFeedback = "Wait for Sill to finish sharing and remove its temporary screen.";
            DisplayMessage(displayFeedback);
            return;
        }
        using var cancel = displayOperation = new CancellationTokenSource();
        displayProgress.Visibility = Visibility.Visible;
        displaySetup.IsEnabled = false;
        startDisplay.IsEnabled = false;
        displayOptions.Visibility = Visibility.Collapsed;
        displayFeedback = action switch
        {
            DisplayAction.Install => "Verifying the driver and setting up the display service…",
            DisplayAction.Start => "Starting the display service…",
            _ => "Removing display support…"
        };
        DisplayMessage(displayFeedback);
        bool completed = false;
        string message;
        try
        {
            await Task.Run(() => DisplaySetup.RunAsync(action, cancel.Token));
            completed = true;
            message = action == DisplayAction.Remove ? "Virtual display support removed." : "";
        }
        catch (OperationCanceledException) { message = "Display setup canceled."; }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or System.Security.SecurityException)
        {
            message = error switch
            {
                HttpRequestException => "Couldn’t download the driver. Check your connection and try again.",
                IOException when error.GetType() == typeof(IOException) => error.Message,
                InvalidDataException => "The driver download didn’t match the verified package. Setup stopped.",
                _ => "Windows couldn’t finish display setup. Check your permissions and try again."
            };
        }
        finally
        {
            managedDisplay = DisplaySetup.Installed();
            host.FinishDisplaySetup(completed && action != DisplayAction.Remove);
            displayOperation = null;
        }
        if (closed) return;
        displayProgress.Visibility = Visibility.Collapsed;
        displayFeedback = message;
        RefreshStatus();
    }

    private void DisplayMessage(string text)
    {
        displaySetupNote.Text = text;
        displaySetupNote.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void ShowDisplaySupport(bool available, bool managed, bool allowSetup, int connected, string? note)
    {
        displayOptions.Visibility = available && displayOperation == null ? Visibility.Visible : Visibility.Collapsed;
        bool offerSetup = allowSetup;
        bool usingSudo = available && !managed;
        displaySetup.Visibility = offerSetup ? Visibility.Visible : Visibility.Collapsed;
        displaySetup.IsEnabled = offerSetup && displayOperation is null && connected == 0;
        startDisplay.Visibility = managed && !available && allowSetup ? Visibility.Visible : Visibility.Collapsed;
        startDisplay.IsEnabled = displaySetup.IsEnabled;
        displaySetup.Content = managed ? "Remove display support" :
            usingSudo ? "Set up Sill display service" : "Set up virtual display";
        virtualScreenNote.Text = note ?? "The display keeps its size while viewers are connected.";
        DisplayMessage(!offerSetup ? "" : connected != 0 ? "End sharing before changing display support." :
            displayFeedback ?? (managed ? "" : usingSudo ?
                "Optional. Install the Sill display service and driver instead of using SudoVDA. SudoVDA stays installed." :
                "Windows will ask for permission to install the signed VirtualDrivers driver and the Sill display service."));
    }

    private void UpdatePointerControls()
    {
        var options = host.PointerOptions;
        pointerMode.SelectedIndex = options.Touch ? 1 : 0;
        if ((int)Math.Round(pointerSpeed.Value * 10) != options.Speed) pointerSpeed.Value = options.Speed / 10d;
        pointerControls.Visibility = options.Touch ? Visibility.Collapsed : Visibility.Visible;
        pointerNote.Text = options.Failed ? "Windows couldn’t send touch input to this app. Switch to Mouse to continue." :
            options.Touch ? "Tap or drag with one finger. Right clicks and scrolling still use the mouse." :
            "For direct pointing, leave the speed at 1.0×.";
    }

    private void RefreshStatus()
    {
        if (closed) return;
        (discoveryActive, discoveryFailure) = discoveryStatus();
        network.Text = synthetic ? $"Local test mode. Port {port}." :
            $"Port {port}. {discoveryFailure ?? (discovery is null ? "Network discovery is off." : discoveryActive ? "Network discovery is on." : "Starting network discovery.")}";
        var state = host.State;
        UpdateRecordingNotice(state.RecordingDevices?.Select(device => device.Name).ToArray() ?? []);
        var history = state.RecordingActivity ?? [];
        if (!shownActivity.SequenceEqual(history))
        {
            shownActivity = history;
            recordingHistory.Text = string.Join(Environment.NewLine, history.Select(item => $"{item.At.ToLocalTime():g}   {item.Description}"));
            recordingActivity.Visibility = history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        int count = state.ConnectedDevices;
        status.Text = host.SharingPaused ? "Sharing is paused on this PC." : state.VideoError ??
            (count == 0 ? "Ready for a paired device to connect." : count == 1 ? "1 device connected" : $"{count} devices connected");
        string action = host.SharingPaused ? "Resume sharing" : "Pause sharing";
        if (!Equals(pause.Content, action)) pause.Content = action;
        updatingSettings = true;
        try
        {
            UpdatePointerControls();
            clipboard.IsOn = state.ShareClipboard;
            shareFiles.IsOn = host.ShareFiles;
            clipboardImages.IsOn = state.ClipboardImages;
            clipboardImages.Visibility = !synthetic && state.ShareClipboard ? Visibility.Visible : Visibility.Collapsed;
            fitWindows.IsOn = host.FitSharedWindows;
            ShowDisplaySupport(state.VirtualDesktopAvailable, managedDisplay, !synthetic, count, state.VirtualDesktopNote);
            separateDisplays.IsOn = host.SeparateDisplays;
            virtualScreen.IsEnabled = state.VirtualDesktopAvailable;
            virtualScreen.IsOn = state.Settings.VirtualDesktop;
            desktopApps.Visibility = virtualScreen.IsOn ? Visibility.Visible : Visibility.Collapsed;
            desktopApps.IsOn = state.Settings.VirtualDesktopApps;
            stageWindow.IsEnabled = state.VirtualDesktopAvailable;
            stageWindow.IsOn = state.Settings.VirtualDisplay;
            highResolution.IsEnabled = state.VirtualDesktopAvailable;
            highResolution.IsOn = host.HighResolutionDisplay;
            sendAudio.IsOn = state.Settings.SendAudio;
            sendAudio.IsEnabled = state.AudioAvailable;
            audioCodec.SelectedIndex = state.Settings.AudioCodec switch { "aac-eld" => 1, "pcm-s16le" => 2, _ => 0 };
            audioChannels.SelectedIndex = state.Settings.AudioChannels switch { 1 => 0, 6 => 2, 8 => 3, _ => 1 };
            audioNote.Text = state.AudioError ?? "";
            audioNote.Visibility = state.AudioError is null ? Visibility.Collapsed : Visibility.Visible;
            useHardware.IsOn = host.HardwareEncoding;
            videoCodec.SelectedIndex = state.Settings.VideoCodec switch { "hevc" => 1, "av1" => 2, _ => 0 };
            videoDepth.SelectedIndex = state.Settings.VideoBitDepth == 10 ? 1 : 0;
            fullChroma.IsOn = state.Settings.Chroma444;
            frameRateLimit.SelectedIndex = state.Settings.MaxFPS == 120 ? 1 : 0;
            encodingSpeed.IsOn = state.Settings.PrioritizeSpeed;
            if (activeBitrate != state.Settings.Bitrate)
            {
                activeBitrate = state.Settings.Bitrate;
                quality.Value = Math.Max(0, Array.IndexOf(QualityBitrates, state.Settings.Bitrate));
                applyQuality.IsEnabled = QualityBitrates[(int)quality.Value] != activeBitrate;
            }
            resolution.SelectedIndex = state.Settings.CaptureScale == 2 ? 1 : 0;
        }
        finally { updatingSettings = false; }
        runningStream.Text = state.Stream is { } stream
            ? $"{stream.Width} × {stream.Height} · {stream.Fps} fps · {stream.Mbps} Mbps\n{stream.Codec} · {stream.BitDepth}-bit {stream.Chroma} · {(stream.Hdr ? "HDR (HLG)" : "SDR")} · {stream.EncoderName(host.HardwareEncoding)}"
            : "Choose a source from a connected device to start streaming.";
        persistence.Text = state.Persistent ? "Sharing settings are saved for your next session." : "Sharing settings apply to this session.";
        settingsError.IsOpen = state.SettingsError is not null;
        settingsError.Message = state.SettingsError ?? "";
        var offer = pairing.CurrentOffer;
        if (offer is null)
        {
            pairingImage.Source = null;
            displayedPairLink = null;
            bool wasShowing = offerPanel.Visibility == Visibility.Visible;
            code.Text = "";
            offerPanel.Visibility = Visibility.Collapsed;
            if (wasShowing)
                resumeSharing.Start();
        }
        else
        {
            code.Text = offer.Code;
            offerPanel.Visibility = Visibility.Visible;
            double rasterScale = pairingImage.XamlRoot?.RasterizationScale ?? 1;
            if (displayedPairLink != offer.Link || displayedPairScale != rasterScale)
            {
                displayedPairLink = offer.Link;
                displayedPairScale = rasterScale;
                try
                {
                    var bitmap = PairingCodeImage.Create(offer.Link, rasterScale);
                    pairingImage.Width = pairingImage.Height = bitmap.PixelWidth / rasterScale;
                    pairingImage.Source = bitmap;
                }
                catch (Exception exception) when (exception is COMException or InvalidOperationException)
                {
                    pairingImage.Source = null;
                    displayedPairLink = null;
                }
                pairingImage.Visibility = pairingImage.Source is null ? Visibility.Collapsed : Visibility.Visible;
            }
            expiry.Text = $"Expires in {Math.Max(0, (int)Math.Ceiling((offer.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds))} seconds";
        }
        pair.Visibility = offer is null ? Visibility.Visible : Visibility.Collapsed;
        cancel.Visibility = offer is not null ? Visibility.Visible : Visibility.Collapsed;

        var paired = pairing.PairedDevices;
        if (paired.SequenceEqual(shownDevices)) return;
        string? selected = (devices.SelectedItem as ListViewItem)?.Tag as string;
        devices.Items.Clear();
        foreach (var device in paired)
        {
            var item = new ListViewItem { Content = device.Name, Tag = device.Fingerprint };
            devices.Items.Add(item);
            if (device.Fingerprint == selected) devices.SelectedItem = item;
        }
        shownDevices = paired.ToArray();
        noDevices.Visibility = paired.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        devices.Visibility = paired.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        forget.Visibility = devices.Visibility;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
}

