using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private ViewerHostPicker hostPicker = null!;
    private ScrollViewer connectionPanel = null!;
    private Button? pairThisPc;
    private readonly Grid sharingActions = new() { ColumnSpacing = 8, RowSpacing = 8, Margin = new Thickness(0, 22, 0, 0) };
    private readonly StackPanel endpointSection = new() { Spacing = 10, Margin = new Thickness(0, 16, 0, 0), Visibility = Visibility.Collapsed };
    private readonly StackPanel connectionActions = new() { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly StackPanel manualFields = new() { Spacing = 10, Visibility = Visibility.Collapsed };
    private readonly Button manualConnection = new() { Content = "Connect manually", HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button landingClientSettings = new();
    private readonly Button backToComputers = new() { Content = "Back to computers", Visibility = Visibility.Collapsed };
    private readonly TextBlock endpointHeading = new() { TextWrapping = TextWrapping.Wrap, FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private Border landingBanner = null!;
    private Border landingBannerMaterial = null!;
    private TextBlock landingBannerHeading = null!, landingBannerDetail = null!;

    private ScrollViewer BuildLanding(bool discoveryEnabled)
    {
        hostPicker = new ViewerHostPicker(() => client.KnownHosts, SelectHost, discoveryEnabled, localServiceName,
            appPreferences, ComputerMenu, computerPreviews, CurrentComputerPreview);
        var logo = StreamArtwork(60);
        var copy = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        var heading = landingBannerHeading = new TextBlock { Text = "Your computers", FontSize = 31, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Colors.White) };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        copy.Children.Add(heading);
        landingBannerDetail = new TextBlock { Text = "Open an app or desktop from another computer.", TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 211, 230, 250)) };
        copy.Children.Add(landingBannerDetail);
        var banner = new Grid { ColumnSpacing = 16, Padding = new Thickness(20, 22, 62, 22) };
        banner.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        banner.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        banner.Children.Add(logo);
        Grid.SetColumn(copy, 1);
        banner.Children.Add(copy);
        banner.SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < 360 + 4 * heading.FontSize;
            logo.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            banner.ColumnSpacing = compact ? 0 : 16;
        };
        landingBanner = new Border { Background = AppAppearance.BannerGradient(), Child = banner };
        AutomationProperties.SetAutomationId(landingBanner, "ComputersBanner");
        landingBannerMaterial = new Border();
        var hero = AppAppearance.RoundSurface(new Grid { Children = { landingBannerMaterial, landingBanner } }, 17);

        SettingsControls.Describe(port, "Use the port shown in the other computer’s Sill settings. The default is 7455.");
        manualFields.Children.Add(address);
        manualFields.Children.Add(new Expander { Header = "Connection options", Content = port,
            HorizontalAlignment = HorizontalAlignment.Stretch });
        backToComputers.HorizontalAlignment = HorizontalAlignment.Left;
        endpointSection.Children.Add(endpointHeading);
        endpointSection.Children.Add(manualFields);
        endpointSection.Children.Add(code);
        endpointSection.Children.Add(connectionHint);
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accent) && accent is Style accentStyle)
            connect.Style = accentStyle;
        connectionActions.Children.Add(connect);
        connectionActions.Children.Add(forget);
        connectionActions.Children.Add(cancelConnection);
        endpointSection.Transitions = new TransitionCollection { new EntranceThemeTransition { FromHorizontalOffset = 8, FromVerticalOffset = 0 } };

        manualConnection.Click += (_, _) =>
        {
            if (session is not null) return;
            endpointHeading.Text = "Connect manually";
            manualFields.Visibility = Visibility.Visible;
            ShowEndpoint();
            address.Focus(FocusState.Programmatic);
        };
        backToComputers.Click += (_, _) => ShowComputers(refresh: true);
        cancelConnection.Click += (_, _) => CancelSession();

        landingClientSettings.Flyout = settingsButton.Flyout;
        AutomationProperties.SetName(landingClientSettings, "Client settings");
        ToolTipService.SetToolTip(landingClientSettings, "Request quality, frame rate and HDR from the host");
        var links = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        links.RowDefinitions.Add(new() { Height = GridLength.Auto });
        links.RowDefinitions.Add(new() { Height = GridLength.Auto });
        links.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        links.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        links.Children.Add(manualConnection);
        links.Children.Add(connectionActions);
        var subtle = (Style)Application.Current.Resources["SubtleButtonStyle"];
        var viewerOptions = new Button { Content = SettingsLink("\uE9E9", "Viewer settings"), Flyout = viewerToolsFlyout, Style = subtle };
        AutomationProperties.SetName(viewerOptions, "Viewer settings");
        ToolTipService.SetToolTip(viewerOptions, "Adjust the picture, input and recording on this PC");
        landingClientSettings.Style = subtle;
        landingClientSettings.Content = SettingsLink("\uE713", "Client settings");
        var preferencesLinks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { viewerOptions, landingClientSettings } };
        links.SizeChanged += (_, args) =>
        {
            double scale = Math.Max(1, viewerOptions.FontSize / 14);
            bool stacked = args.NewSize.Width < 544 * scale;
            preferencesLinks.Orientation = args.NewSize.Width < 308 * scale ? Orientation.Vertical : Orientation.Horizontal;
            connectionActions.Orientation = args.NewSize.Width < 310 * scale ? Orientation.Vertical : Orientation.Horizontal;
            preferencesLinks.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            Grid.SetRow(preferencesLinks, stacked ? 1 : 0);
            Grid.SetColumn(preferencesLinks, stacked ? 0 : 1);
            links.RowSpacing = stacked ? 8 : 0;
        };
        Grid.SetColumn(preferencesLinks, 1);
        links.Children.Add(preferencesLinks);
        var content = new StackPanel { MaxWidth = 650, Padding = new Thickness(24, 16, 24, 20) };
        var appSettings = appSettingsButton = new Button { Content = new FontIcon { Glyph = "\uE713", FontSize = 18 },
            Style = subtle, Padding = new Thickness(0), Width = 36, Height = 36, CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        AutomationProperties.SetName(appSettings, "App settings");
        ToolTipService.SetToolTip(appSettings, "App settings");
        appSettings.Click += (_, _) => ShowAppSettings();
        var navigation = new Grid { Children = { hero, backToComputers, appSettings } };
        backToComputers.Margin = new Thickness(0, 0, 42, 0);
        content.Children.Add(navigation);
        connectionError.Margin = new Thickness(0, 12, 0, 0);
        content.Children.Add(connectionError);
        hostPicker.Margin = new Thickness(0, 20, 0, 0);
        content.Children.Add(hostPicker);
        content.Children.Add(endpointSection);
        content.Children.Add(links);
        sharingActions.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        sharingActions.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        sharingActions.RowDefinitions.Add(new() { Height = GridLength.Auto });
        sharingActions.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var shareTitle = new TextBlock { Text = "Share this PC", FontSize = 19,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetHeadingLevel(shareTitle, AutomationHeadingLevel.Level2);
        sharingActions.Children.Add(shareTitle);
        if (pairDevice is not null)
        {
            var details = new StackPanel { Spacing = 3 };
            details.Children.Add(new TextBlock { Text = "Pair a device", FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            details.Children.Add(new TextBlock { Text = "Connect an iPhone, iPad or another computer to this PC.",
                TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["ViewerSecondaryText"] });
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(ViewerHostPicker.DeviceIcon(new SymbolIcon(Symbol.CellPhone)));
            Grid.SetColumn(details, 1);
            row.Children.Add(details);
            var chevron = new FontIcon { Glyph = "\uE76C", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(chevron, 2);
            row.Children.Add(chevron);
            var pair = pairThisPc = new Button { Content = row, Padding = new Thickness(12, 10, 14, 10), HorizontalContentAlignment = HorizontalAlignment.Stretch,
                HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(11) };
            AutomationProperties.SetName(pair, "Pair a device to share this PC");
            pair.Click += (_, _) => pairDevice();
            Grid.SetRow(pair, 1);
            Grid.SetColumnSpan(pair, 2);
            sharingActions.Children.Add(pair);
        }
        if (openHostSettings is not null)
        {
            var settings = new Button { Content = SettingsLink("\uE7F4", "Host settings"), Style = subtle, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(settings, "Host settings");
            ToolTipService.SetToolTip(settings, "Manage sharing from this PC");
            settings.Click += (_, _) => openHostSettings();
            Grid.SetColumn(settings, 1);
            sharingActions.Children.Add(settings);
        }
        if (pairDevice is not null || openHostSettings is not null) content.Children.Add(sharingActions);
        var viewport = new Grid();
        viewport.Children.Add(content);
        return new ScrollViewer { Content = viewport, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
    }

    private static StackPanel SettingsLink(string glyph, string text) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 7,
        Children =
        {
            new FontIcon { Glyph = glyph, FontSize = 15, VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center }
        }
    };

    private BitmapImage? sillArtwork;

    private BitmapImage? LoadSillArtwork()
    {
        if (sillArtwork is not null) return sillArtwork;
        using var png = typeof(ViewerWindow).Assembly.GetManifestResourceStream("Sill.Windows.BrandMark.png");
        if (png is null) return null;
        using var stream = png.AsRandomAccessStream();
        var bitmap = new BitmapImage();
        bitmap.SetSource(stream);
        return sillArtwork = bitmap;
    }

    private FrameworkElement StreamArtwork(double size)
    {
        var fill = new ImageBrush { Stretch = Stretch.UniformToFill };
        var mark = new Microsoft.UI.Xaml.Shapes.Rectangle { Width = size, Height = size, RadiusX = size * .23,
            RadiusY = size * .23, Fill = fill, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(mark, AccessibilityView.Raw);
        mark.Loaded += (_, _) => fill.ImageSource ??= LoadSillArtwork();
        return mark;
    }

    internal void SelectHost(ViewerHost host)
    {
        if (session is not null || closing || windowClosed) return;
        address.Text = host.Address;
        port.Value = host.Port;
        code.Password = "";
        endpointHeading.Text = host.Name;
        manualFields.Visibility = Visibility.Collapsed;
        ShowEndpoint();
        if (host.IsSaved) activeSession = StartSessionAsync();
        else code.Focus(FocusState.Programmatic);
    }

    private void ShowEndpoint()
    {
        hostPicker.StopSearch();
        hostPicker.Visibility = manualConnection.Visibility = Visibility.Collapsed;
        sharingActions.Visibility = landingBanner.Visibility = landingBannerMaterial.Visibility = Visibility.Collapsed;
        UpdateLandingSettingsButton();
        connectionActions.Visibility = backToComputers.Visibility = endpointSection.Visibility = Visibility.Visible;
        connectionPanel.ChangeView(null, 0, null, disableAnimation: true);
        connectionError.IsOpen = false;
        UpdateConnectionForm();
    }

    private void ShowComputers(bool refresh)
    {
        if (windowClosed || closing || session is not null) return;
        code.Password = "";
        connectionError.IsOpen = false;
        connectionActions.Visibility = backToComputers.Visibility = endpointSection.Visibility = Visibility.Collapsed;
        hostPicker.Visibility = manualConnection.Visibility = Visibility.Visible;
        sharingActions.Visibility = landingBanner.Visibility = landingBannerMaterial.Visibility = Visibility.Visible;
        UpdateLandingSettingsButton();
        connectionPanel.ChangeView(null, 0, null, disableAnimation: true);
        if (refresh) hostPicker.StartDiscovery();
        else hostPicker.UpdateHosts();
        manualConnection.Focus(FocusState.Programmatic);
    }
}
