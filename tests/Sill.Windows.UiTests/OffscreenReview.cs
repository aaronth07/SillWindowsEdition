using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sill.Windows.Host;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    private static async Task CheckOversizedPreferencesStartupAsync(string state)
    {
        string isolatedState = Path.Combine(state, "oversized-preferences-startup");
        Directory.CreateDirectory(isolatedState);
        File.WriteAllBytes(Path.Combine(isolatedState, "preferences.dpapi"), new byte[16_385]);
        using var identity = HostIdentity.CreateEphemeral();
        var viewer = new ViewerWindow(new ViewerClient(identity, Path.Combine(isolatedState, "hosts.dpapi"), ""), false, isolatedState);
        try
        {
            string startupStatus = GetPrivateField<TextBlock>(viewer, "status").Text;
            if (!startupStatus.Contains("Default settings are active.", StringComparison.Ordinal) ||
                GetPrivateField<ComboBox>(viewer, "scalingFilter").SelectedIndex != 0 ||
                GetPrivateField<ToggleSwitch>(viewer, "useAppIcons").IsOn)
                throw new InvalidOperationException("Oversized saved preferences did not leave the viewer in its default startup state.");
            Console.WriteLine("PASS hidden viewer startup recovers from oversized preferences and keeps icon-first defaults.");
        }
        finally
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewer.Closed += (_, _) => closed.TrySetResult();
            viewer.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(12));
        }
    }

    private static async Task CheckHomeHostActionsAsync(string state, string output)
    {
        using var hostIdentity = HostIdentity.CreateEphemeral();
        using var viewerIdentity = HostIdentity.CreateEphemeral();
        using var pairing = new PairingManager(hostIdentity, null, "Test host");
        await using var host = new StreamHost("Test host", "", true,
            () => hostIdentity.CreateSignedHostInfo("Test host", 7455));
        var hostWindow = new HostWindow(host, pairing, 7455, true, null, () => { }, 0, () => (false, null));
        int settingsRequests = 0;
        var viewer = new ViewerWindow(new ViewerClient(viewerIdentity, Path.Combine(state, "home-hosts.dpapi"), ""),
            false, state, openHostSettings: () => { settingsRequests++; hostWindow.SelectPageForAction(false); },
            pairDevice: () => hostWindow.SelectPageForAction(true));
        try
        {
            var viewerRoot = (Grid)viewer.Content;
            var hostRoot = (Grid)hostWindow.Content;
            var nav = hostRoot.Children.OfType<NavigationView>().Single();
            var settings = Children<Button>(viewerRoot).Single(button => AutomationProperties.GetName(button) == "Host settings");
            var pairAction = Children<Button>(viewerRoot).Single(button => AutomationProperties.GetName(button) == "Pair a device to share this PC");
            Directory.CreateDirectory(output);
            viewerRoot.RequestedTheme = ElementTheme.Dark;
            GetPrivateField<ViewerHostPicker>(viewer, "hostPicker").StartDiscovery();
            await RenderAsync(viewerRoot, 800, 540, Path.Combine(output, "computers-empty.png"));
            if (pairAction.ActualWidth <= 0 || settings.ActualWidth <= 0 ||
                GetPrivateField<Button>(viewer, "manualConnection").ActualWidth <= 0)
                throw new InvalidOperationException("The first visit must offer both connection and sharing actions.");
            InvokeButton(settings);
            if (settingsRequests != 1) throw new InvalidOperationException("Home host settings did not invoke its action.");
            // Capture the inactive Devices page before creating a pairing offer.
            foreach (var page in nav.MenuItems.Cast<NavigationViewItem>())
            {
                nav.SelectedItem = page;
                if (pairing.CurrentOffer is not null)
                    throw new InvalidOperationException("Browsing host settings started pairing without a request.");
                hostRoot.RequestedTheme = ElementTheme.Dark;
                await RenderWithThemeBackgroundAsync(hostRoot, 810, 680, Path.Combine(output, $"host-{page.Content}.png"));
                hostRoot.RequestedTheme = ElementTheme.Light;
                await RenderWithThemeBackgroundAsync(hostRoot, 480, 640, Path.Combine(output, $"host-{page.Content}-compact.png"));
            }
            InvokeButton(pairAction);
            await CheckHomePairingOfferAsync(hostWindow, hostRoot, nav, pairing);

            nav.SelectedItem = nav.MenuItems.Cast<NavigationViewItem>().Single(item => Equals(item.Content, "Streaming"));
            InvokeButton(pairAction);
            await CheckHomePairingOfferAsync(hostWindow, hostRoot, nav, pairing);

            InvokeButton(GetPrivateField<Button>(hostWindow, "cancel"));
            pairing.IsHostLocked = () => true;
            InvokeButton(pairAction);
            var message = GetPrivateField<TextBlock>(hostWindow, "message");
            if (pairing.CurrentOffer is not null || message.Visibility != Visibility.Visible ||
                !message.Text.Contains("unlock", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Locked host pairing did not provide an actionable error.");
            pairing.IsHostLocked = () => false;
            InvokeButton(pairAction);
            await CheckHomePairingOfferAsync(hostWindow, hostRoot, nav, pairing);
            if (message.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("A successful pairing retry did not clear the error.");
            if (hostWindow.AppWindow.IsVisible || viewer.AppWindow.IsVisible)
                throw new InvalidOperationException("The offscreen home action test activated a window.");
            Console.WriteLine("PASS offscreen home host settings, pairing navigation, locked host and retry.");
        }
        finally
        {
            viewer.Close();
            hostWindow.PrepareToQuit();
            hostWindow.Close();
        }
    }

    private static async Task CheckHomePairingOfferAsync(HostWindow hostWindow, Grid root, NavigationView nav, PairingManager pairing)
    {
        var deviceItem = nav.MenuItems.Cast<NavigationViewItem>().Single(item => Equals(item.Content, "Devices"));
        if (!ReferenceEquals(nav.SelectedItem, deviceItem) || !ReferenceEquals(nav.Content, deviceItem.Tag))
            throw new InvalidOperationException("The pairing action did not show the Devices page.");
        var offer = pairing.CurrentOffer ?? throw new InvalidOperationException("The pairing action did not create an offer.");
        var code = GetPrivateField<TextBlock>(hostWindow, "code");
        var panel = GetPrivateField<StackPanel>(hostWindow, "offerPanel");
        var image = GetPrivateField<Image>(hostWindow, "pairingImage");
        if (panel.Visibility != Visibility.Visible || code.Text != offer.Code ||
            code.Text.Split(' ') is not [var first, var second, var third] ||
            new[] { first, second, third }.Any(group => group.Length != 4 || !group.All(char.IsAsciiDigit)))
            throw new InvalidOperationException("The Devices page did not show the 12-digit pairing code.");
        if (image.Source is not WriteableBitmap bitmap)
            throw new InvalidOperationException("The Devices page did not show the pairing QR code.");
        var decoded = PureQrReader().Decode(bitmap.PixelBuffer.ToArray(), bitmap.PixelWidth, bitmap.PixelHeight,
            ZXing.RGBLuminanceSource.BitmapFormat.BGRA32);
        if (decoded?.Text != offer.Link) throw new InvalidOperationException("The pairing QR code does not match the active offer.");
        root.Width = 445;
        root.Height = 590;
        root.Measure(new Size(445, 590));
        root.Arrange(new Rect(0, 0, 445, 590));
        root.UpdateLayout();
        await Task.Yield();
        if (!ReferenceEquals(nav.Content, deviceItem.Tag) || panel.Visibility != Visibility.Visible)
            throw new InvalidOperationException("The Devices page or pairing details disappeared after layout.");
        var bounds = code.TransformToVisual(root).TransformBounds(new Rect(0, 0, code.ActualWidth, code.ActualHeight));
        if (code.ActualWidth <= 0 || code.ActualHeight <= 0 || bounds.Top < 0 || bounds.Bottom > root.ActualHeight)
            throw new InvalidOperationException("The pairing code is outside the initial narrow host viewport.");
    }

    private static ZXing.BarcodeReaderGeneric PureQrReader() => new()
    {
        Options = new ZXing.Common.DecodingOptions { PureBarcode = true }
    };

    private static string PairingFixtureLink(int index)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(BitConverter.GetBytes(index));
        return $"sill://pair?v=1&m=0000000000000000&k={Base64Url.Encode(bytes)}&s={Base64Url.Encode(bytes.AsSpan(0, 16))}&n=Test%20host&p=7455";
    }

    private static async Task CheckPairingQrPatternsAsync(string state)
    {
        int detectorFailures = 0;
        for (int index = 0; index < 300; index++)
        {
            string link = PairingFixtureLink(index);
            var bitmap = PairingCodeImage.Create(link);
            byte[] pixels = bitmap.PixelBuffer.ToArray();
            using var matrix = QRCoder.QRCodeGenerator.GenerateQrCode(link, QRCoder.QRCodeGenerator.ECCLevel.M);
            int modules = matrix.ModuleMatrix.Count;
            if (bitmap.PixelWidth != bitmap.PixelHeight || bitmap.PixelWidth % modules != 0 || bitmap.PixelWidth / modules < 2)
                throw new InvalidOperationException("The source QR does not use integral module sizes.");
            int quiet = 4 * (bitmap.PixelWidth / modules), side = bitmap.PixelWidth;
            for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
                if ((x < quiet || y < quiet || x >= side - quiet || y >= side - quiet) &&
                    (pixels[(y * side + x) * 4] != 255 || pixels[(y * side + x) * 4 + 1] != 255 || pixels[(y * side + x) * 4 + 2] != 255))
                    throw new InvalidOperationException("The source QR quiet zone is incomplete.");
            var pure = PureQrReader().Decode(pixels, side, side, ZXing.RGBLuminanceSource.BitmapFormat.BGRA32);
            if (pure?.Text != link) throw new InvalidOperationException("A generated pairing QR did not match its offer.");
            if (new ZXing.BarcodeReaderGeneric().Decode(pixels, side, side, ZXing.RGBLuminanceSource.BitmapFormat.BGRA32) is null)
                detectorFailures++;
        }
        foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
        {
            string link = PairingFixtureLink(1);
            var bitmap = PairingCodeImage.Create(link, scale);
            if (bitmap.PixelWidth / scale > 200 || PureQrReader().Decode(bitmap.PixelBuffer.ToArray(), bitmap.PixelWidth,
                bitmap.PixelHeight, ZXing.RGBLuminanceSource.BitmapFormat.BGRA32)?.Text != link)
                throw new InvalidOperationException("The pairing QR failed at a supported display scale.");
        }
        using var identity = HostIdentity.CreateEphemeral();
        using var pairing = new PairingManager(identity, null, "Test host");
        await using var host = new StreamHost("Test host", "", true, () => identity.CreateSignedHostInfo("Test host", 7455));
        var window = new HostWindow(host, pairing, 7455, true, null, () => { }, 0, () => (false, null));
        try
        {
            window.SelectPageForAction(true);
            await CheckRenderedPairingPatternsAsync((Grid)window.Content, GetPrivateField<Image>(window, "pairingImage"), state);
            if (window.AppWindow.IsVisible) throw new InvalidOperationException("The QR fixture exposed its host window.");
        }
        finally { window.PrepareToQuit(); window.Close(); }
        Console.WriteLine($"PASS 300 source QR patterns with quiet zones; default ZXing detection missed {detectorFailures} source patterns.");
    }

    private static async Task CheckRenderedPairingPatternsAsync(Grid root, Image image, string state)
    {
        var original = image.Source as WriteableBitmap ?? throw new InvalidOperationException("The active QR bitmap is missing.");
        var active = PureQrReader().Decode(original.PixelBuffer.ToArray(), original.PixelWidth, original.PixelHeight,
            ZXing.RGBLuminanceSource.BitmapFormat.BGRA32)?.Text ?? throw new InvalidOperationException("The active QR bitmap is unreadable.");
        int[] misses = new int[2];
        try
        {
            foreach (int index in Enumerable.Range(-1, 7))
            {
                string link = index < 0 ? active : PairingFixtureLink(index);
                double scale = image.XamlRoot?.RasterizationScale ?? 1;
                image.Source = index < 0 ? original : PairingCodeImage.Create(link, scale);
                image.Width = image.Height = ((WriteableBitmap)image.Source).PixelWidth / scale;
                foreach (int width in new[] { 445, 760 })
                {
                    string capture = Path.Combine(state, $"pairing-pattern-{index}-{width}.png");
                    await RenderAsync(root, width, 760, capture);
                    var bounds = image.TransformToVisual(root).TransformBounds(new Rect(0, 0, image.ActualWidth, image.ActualHeight));
                    if (bounds.Width < 120 || bounds.Height < 120 || bounds.Left < 0 || bounds.Top < 0 || bounds.Right > width || bounds.Bottom > 760)
                        throw new InvalidOperationException($"Pairing QR layout is clipped or too small at {width} effective pixels.");
                    using var file = File.OpenRead(capture);
                    using var stream = file.AsRandomAccessStream();
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    var pixelData = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                        new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                    byte[] pixels = pixelData.DetachPixelData();
                    int pixelWidth = (int)decoder.PixelWidth, pixelHeight = (int)decoder.PixelHeight;
                    double scaleX = (double)pixelWidth / width, scaleY = (double)pixelHeight / 760;
                    int left = (int)Math.Floor(bounds.Left * scaleX), top = (int)Math.Floor(bounds.Top * scaleY);
                    int right = (int)Math.Ceiling(bounds.Right * scaleX), bottom = (int)Math.Ceiling(bounds.Bottom * scaleY);
                    int cropWidth = right - left, cropHeight = bottom - top;
                    if (left < 0 || top < 0 || right > pixelWidth || bottom > pixelHeight || cropWidth <= 0 || cropHeight <= 0)
                        throw new InvalidOperationException("The pairing QR lies outside the rendered image.");
                    var crop = new byte[checked(cropWidth * cropHeight * 4)];
                    for (int row = 0; row < cropHeight; row++)
                        System.Buffer.BlockCopy(pixels, ((top + row) * pixelWidth + left) * 4, crop, row * cropWidth * 4, cropWidth * 4);
                    var cropped = PureQrReader().Decode(crop, cropWidth, cropHeight, ZXing.RGBLuminanceSource.BitmapFormat.BGRA32);
                    if (cropped?.Text != link) throw new InvalidOperationException($"The rendered pairing QR is clipped or unreadable at {width} effective pixels.");
                    if (index >= 0)
                    {
                        var reader = new ZXing.BarcodeReaderGeneric { AutoRotate = true,
                            Options = new ZXing.Common.DecodingOptions { TryHarder = true } };
                        var visible = reader.Decode(pixels, pixelWidth, pixelHeight, ZXing.RGBLuminanceSource.BitmapFormat.BGRA32);
                        if (visible is null) misses[width == 445 ? 0 : 1]++;
                        else if (visible.Text != link) throw new InvalidOperationException("The page QR detector returned the wrong offer.");
                    }
                }
            }
            // General-purpose detection occasionally misses valid, directly decodable codes.
            if (misses.Any(count => count > 1))
                throw new InvalidOperationException($"The page QR detector missed too many patterns ({misses[0]} narrow, {misses[1]} wide).");
        }
        finally
        {
            image.Source = original;
            image.Width = image.Height = original.PixelWidth / (image.XamlRoot?.RasterizationScale ?? 1);
        }
    }

    // Render only our XAML tree. The test never activates a window or reads the desktop.
    private static async Task RenderViewerAsync(string output, string state)
    {
        Directory.CreateDirectory(output);
        using var identity = HostIdentity.CreateEphemeral();
        string pins = Path.Combine(state, "hosts.dpapi");
        SecretFile.Write(pins, Wire.Encode(new[] { new SavedHost("example.invalid", 7455, new byte[32], Name: "Studio Mac") }));
        int pairingRequests = 0;
        var preferences = new AppPreferencesStore(state);
        var viewer = new ViewerWindow(new ViewerClient(identity, pins, ""), false, state,
            openHostSettings: () => { }, pairDevice: () => pairingRequests++, appPreferences: preferences);
        try
        {
            var root = (Grid)viewer.Content;
            var pairAction = Children<Button>(root).Single(b => AutomationProperties.GetName(b) == "Pair a device to share this PC");
            ((IInvokeProvider)new ButtonAutomationPeer(pairAction)).Invoke();
            await UntilAsync(() => pairingRequests == 1, "home screen pairing action");
            var picker = root.Children.OfType<ScrollViewer>().SelectMany(Children<ViewerHostPicker>).Single();
            picker.StartDiscovery();
            var landingSettings = Children<Button>(GetPrivateField<ScrollViewer>(viewer, "connectionPanel"))
                .Single(b => AutomationProperties.GetName(b) == "Client settings");
            var flyout = (Flyout)landingSettings.Flyout;
            var settings = (FrameworkElement)flyout.Content;
            preferences.Update(preferences.Current with { Panels = new(SurfaceBlend.ColorOverlay, 65) });
            if (preferences.Current.MenuStyle.Blend != SurfaceBlend.Original)
                throw new InvalidOperationException("A card color preference changed the default flyout material.");
            preferences.Update(preferences.Current with { Menus = new(SurfaceBlend.ColorOverlay, 65) });
            if (preferences.Current.MenuStyle.Blend != SurfaceBlend.ColorOverlay)
                throw new InvalidOperationException("A custom menu material was not selected.");
            if (!AppAppearance.HighContrast)
            {
                var gradient = GetPrivateField<Border>(viewer, "landingBanner").Background;
                var material = GetPrivateField<Border>(viewer, "landingBannerMaterial");
                foreach (var blend in new[] { SurfaceBlend.Acrylic, SurfaceBlend.ThinAcrylic, SurfaceBlend.LuminousAcrylic })
                    foreach (int amount in new[] { 0, 50, 70, 100 })
                    {
                        preferences.Update(preferences.Current with { Banner = new(blend, amount) });
                        if (Math.Abs(gradient.Opacity - (1 - amount / 100d)) > .0001 ||
                            (amount == 0 ? material.Background is not null : material.Background is not AcrylicBrush { Opacity: 1 }))
                            throw new InvalidOperationException("The banner must blend its original gradient with the selected acrylic.");
                    }
            }
            preferences.Update(new AppPreferences());
            InvokeButton(Children<Button>(root).Single(button => AutomationProperties.GetName(button) == "App settings"));
            var appPage = GetPrivateField<AppSettingsPage>(viewer, "appSettingsPage");
            if (appPage.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Home App settings did not open the settings page.");
            root.RequestedTheme = ElementTheme.Dark;
            await RenderAsync(root, 800, 720, Path.Combine(output, "app-settings-general-default.png"));
            var appNav = GetPrivateField<NavigationView>(appPage, "navigation");
            var trayClose = Children<ToggleSwitch>((Grid)((ScrollViewer)appNav.Content).Content)
                .Single(toggle => AutomationProperties.GetName(toggle) == "Keep Sill in the tray when I close the viewer");
            trayClose.IsOn = false;
            await UntilAsync(() => !new AppPreferencesStore(state).Current.CloseToTray, "saved close-to-tray preference");
            trayClose.IsOn = true;
            appPage.SelectTab(2);
            var playbackRenderer = Children<ComboBox>(appPage).Single(box => Equals(box.Header, "SDR renderer"));
            var presentation = Children<ComboBox>(appPage).Single(box => Equals(box.Header, "DirectX presentation"));
            foreach (var choice in new[] { playbackRenderer, presentation })
            {
                Require(ToolTipService.GetToolTip(choice) is string { Length: > 25 } &&
                    choice.Items.OfType<ComboBoxItem>().Count(item => ToolTipService.GetToolTip(item) is string { Length: > 25 } &&
                    !string.IsNullOrWhiteSpace(AutomationProperties.GetHelpText(item))) == 3, "Playback option descriptions");
            }
            playbackRenderer.SelectedIndex = 1;
            var hardwareDecoder = Children<ToggleSwitch>(appPage).Single(toggle => AutomationProperties.GetName(toggle) == "Use hardware video decoding");
            hardwareDecoder.IsOn = false;
            if (Children<ComboBox>(appPage).Any(box => Equals(box.Header, "Preferred video codec")) ||
                Children<ToggleSwitch>(appPage).Any(toggle => Equals(toggle.Header, "Request HDR") || AutomationProperties.GetName(toggle) == "Request HDR"))
                throw new InvalidOperationException("App settings contain remote stream preferences.");
            if (ViewerPreferences.Load(Path.Combine(state, "preferences.dpapi")).Media is not { Renderer: 1, HardwareDecoding: false })
                throw new InvalidOperationException("Local playback preferences were lost when saved from App settings.");
            playbackRenderer.SelectedIndex = 0;
            hardwareDecoder.IsOn = true;
            await RenderWithThemeBackgroundAsync(root, 900, 700, Path.Combine(output, "app-settings-playback.png"));
            presentation.SelectedIndex = 1;
            playbackRenderer.SelectedIndex = 2;
            await RenderWithThemeBackgroundAsync(root, 480, 780, Path.Combine(output, "app-settings-playback-narrow.png"));
            Require(Children<TextBlock>(appPage).Any(t => t.Text.Contains("steadier motion", StringComparison.Ordinal)) &&
                AutomationProperties.GetHelpText(hardwareDecoder).Contains("software", StringComparison.Ordinal), "Playback advice follows the active choice");
            playbackRenderer.SelectedIndex = presentation.SelectedIndex = 0;
            appPage.SelectTab(3);
            var about = Children<TextBlock>((Grid)((ScrollViewer)appNav.Content).Content).Select(text => text.Text);
            if (!about.Contains($"Version {AppInstance.DisplayVersion}"))
                throw new InvalidOperationException("About did not show the running version.");
            await RenderAsync(root, 800, 600, Path.Combine(output, "app-settings-about.png"));
            appPage.SelectTab(1);
            await RenderAsync(root, 800, 720, Path.Combine(output, "app-settings-appearance-default.png"));
            var appearancePage = (ScrollViewer)appNav.Content;
            var appearance = Children<StackPanel>((Grid)appearancePage.Content).First();
            ComboBox Choice(string header) => Children<ComboBox>(appearance).Single(item => Equals(item.Header, header));
            var defaultBackground = Choice("Background");
            var defaultBounds = defaultBackground.TransformToVisual(root).TransformBounds(new Rect(0, 0, defaultBackground.ActualWidth, defaultBackground.ActualHeight));
            if (defaultBackground.ActualWidth <= 0 || defaultBounds.Left < 0 || defaultBounds.Right > root.ActualWidth + 1)
                throw new InvalidOperationException("The default appearance controls extend beyond the window.");
            appearancePage.ChangeView(null, appearancePage.ScrollableHeight, null, true);
            await Task.Delay(100);
            await RenderAsync(root, 800, 720, Path.Combine(output, "app-settings-appearance-default-bottom.png"));
            appearancePage.ChangeView(null, 0, null, true);
            await Task.Delay(100);
            Choice("Background").SelectedIndex = (int)WindowMaterial.ThinAcrylic;
            if (!AppAppearance.HighContrast && Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported() &&
                viewer.SystemBackdrop is not WindowMaterialBackdrop { Material: WindowMaterial.ThinAcrylic })
                throw new InvalidOperationException("Thin acrylic was not applied to the window.");
            Choice("Background").SelectedIndex = (int)WindowMaterial.MicaAlt;
            Children<Slider>(appearance).Single(item => AutomationProperties.GetName(item) == "Window tint opacity").Value = 45;
            foreach (var (name, blend, amount) in new[]
            {
                ("Home banner", SurfaceBlend.Backdrop, 35),
                ("Cards", SurfaceBlend.ColorOverlay, 65),
                ("Menus and flyouts", SurfaceBlend.ThinAcrylic, 75),
                ("Accent buttons", SurfaceBlend.Acrylic, 45)
            })
            {
                var group = Children<Expander>(appearance).Single(item => Equals(item.Header, name));
                group.IsExpanded = true;
                var blendChoices = Children<ComboBox>(group).Single();
                await UntilAsync(() => blendChoices.IsLoaded && blendChoices.ActualWidth > 0, $"{name} surface choices loaded");
                blendChoices.SelectedIndex = (int)blend;
                Children<Slider>(group).Single().Value = amount;
            }
            CheckInstalledFont(Choice("Font"), appPage, preferences);
            Choice("Font").SelectedIndex = (int)InterfaceFont.Segoe;
            Children<Slider>(appearance).Single(item => AutomationProperties.GetName(item) == "Text size").Value = 150;
            await UntilAsync(() => preferences.Current.TextSize == 150, "appearance slider preferences saved");
            var savedAppearance = new AppPreferencesStore(state).Current;
            if (savedAppearance.Material != WindowMaterial.MicaAlt || savedAppearance.WindowOpacity != 45 ||
                savedAppearance.BannerStyle != new SurfaceAppearance(SurfaceBlend.Backdrop, 35) ||
                savedAppearance.PanelStyle != new SurfaceAppearance(SurfaceBlend.ColorOverlay, 65) ||
                savedAppearance.MenuStyle != new SurfaceAppearance(SurfaceBlend.ThinAcrylic, 75) ||
                savedAppearance.AccentStyle != new SurfaceAppearance(SurfaceBlend.Acrylic, 45) ||
                savedAppearance.InstalledFont is not null || savedAppearance.Font != InterfaceFont.Segoe || savedAppearance.TextSize != 150)
                throw new InvalidOperationException($"Appearance choices were not persisted: {savedAppearance}.");
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                root.RequestedTheme = theme;
                await RenderAsync(root, 800, 720, Path.Combine(output, $"app-settings-appearance-{theme}.png"));
                await RenderAsync(root, 445, 590, Path.Combine(output, $"app-settings-appearance-narrow-{theme}.png"));
            }
            var heading = Children<TextBlock>(appPage).Single(text => text.Text == "App settings");
            if (Math.Abs(heading.FontSize - 43.5) > .01 || heading.FontFamily.Source != "Segoe UI")
                throw new InvalidOperationException($"Selected font and 150 percent text size were not applied: {heading.FontSize}, {heading.FontFamily.Source}.");
            if (!AppAppearance.HighContrast && (viewer.SystemBackdrop is not WindowMaterialBackdrop { Material: WindowMaterial.MicaAlt } ||
                root.Background is not SolidColorBrush { Color.A: 115 }))
                throw new InvalidOperationException("The selected window material and foreground opacity were not applied.");
            preferences.Update(new AppPreferences());
            appPage.Refresh();
            root.RequestedTheme = ElementTheme.Dark;
            foreach (var group in Children<Expander>(appearance)) group.IsExpanded = false;
            appPage.SelectTab(0);
            await RenderAsync(root, 800, 720, Path.Combine(output, "app-settings-general-default.png"));
            appPage.SelectTab(1);
            appearancePage.ChangeView(null, 0, null, true);
            await RenderAsync(root, 800, 720, Path.Combine(output, "app-settings-appearance-default.png"));
            appearancePage.ChangeView(null, appearancePage.ScrollableHeight, null, true);
            await Task.Delay(100);
            await RenderAsync(root, 800, 720, Path.Combine(output, "app-settings-appearance-default-bottom.png"));
            InvokeButton(Children<Button>(appPage).Single(button => AutomationProperties.GetName(button) == "Back"));
            if (appPage.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("App settings did not return to the home screen.");
            SetPrivateField(viewer, "catalogReceived", true);
            InvokePrivate(viewer, "ShowAppSettings");
            InvokePrivate(viewer, "UpdateSessionControls");
            if (appPage.Visibility != Visibility.Visible || GetPrivateField<Border>(viewer, "canvasBorder").Visibility != Visibility.Collapsed ||
                GetPrivateField<Grid>(viewer, "viewingToolbar").Visibility != Visibility.Collapsed ||
                GetPrivateField<StackPanel>(viewer, "statusActions").Visibility != Visibility.Collapsed ||
                GetPrivateField<ScrollViewer>(viewer, "previewStrip").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("A connected viewer update closed App settings or left the picture visible behind them.");
            InvokePrivate(viewer, "CloseAppSettings");
            if (GetPrivateField<Border>(viewer, "canvasBorder").Visibility != Visibility.Visible ||
                GetPrivateField<Grid>(viewer, "viewingToolbar").Visibility != Visibility.Visible ||
                GetPrivateField<StackPanel>(viewer, "statusActions").Visibility != Visibility.Visible)
                throw new InvalidOperationException("Closing App settings failed to restore the connected picture area.");
            SetPrivateField(viewer, "catalogReceived", false);
            InvokePrivate(viewer, "UpdateSessionControls");
            preferences.Update(new AppPreferences());
            Console.WriteLine("PASS home App settings, persisted appearance controls and 150 percent text in both themes and narrow layouts.");
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                root.RequestedTheme = theme;
                await RenderAsync(root, 800, 540, Path.Combine(output, $"computers-{theme}.png"));
                CheckOpeningLayout(root, theme);
                if (theme == ElementTheme.Dark)
                    await RenderWithThemeBackgroundAsync(root, 800, 540, Path.Combine(output, "computers.png"));
                if (picker.TransformToVisual(root).TransformPoint(default).Y >= pairAction.TransformToVisual(root).TransformPoint(default).Y)
                    throw new InvalidOperationException("The computer list must appear before local sharing actions.");
            }
            await CheckComputerCardsAsync(viewer, picker, root, preferences, state, output);

            preferences.Update(new AppPreferences { TextSize = 150 });
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                root.RequestedTheme = theme;
                await RenderAsync(root, 420, 820, Path.Combine(output, $"computers-narrow-{theme}.png"));
            }
            var gear = GetPrivateField<Button>(viewer, "appSettingsButton");
            var headingBounds = GetPrivateField<TextBlock>(viewer, "landingBannerHeading");
            if (headingBounds.TransformToVisual(root).TransformPoint(default).X + headingBounds.ActualWidth >
                gear.TransformToVisual(root).TransformPoint(default).X + 1)
                throw new InvalidOperationException("The home heading overlaps App settings with large text.");
            preferences.Update(new AppPreferences());
            root.RequestedTheme = ElementTheme.Dark;
            var manual = Children<Button>(root).Single(button => ButtonLabel(button) == "Connect manually");
            InvokeButton(manual);
            await RenderAsync(root, 800, 540, Path.Combine(output, "manual-connection-empty.png"));
            var manualAddress = GetPrivateField<TextBox>(viewer, "address");
            manualAddress.Text = "studio.example";
            await RenderAsync(root, 445, 590, Path.Combine(output, "manual-connection-optional.png"));
            var optionalCode = GetPrivateField<PasswordBox>(viewer, "code");
            if (optionalCode.Visibility != Visibility.Visible || optionalCode.Password.Length != 0 ||
                Math.Abs(optionalCode.TransformToVisual(root).TransformPoint(default).X -
                    manualAddress.TransformToVisual(root).TransformPoint(default).X) > 1 ||
                !GetPrivateField<Button>(viewer, "connect").IsEnabled ||
                GetPrivateField<FrameworkElement>(viewer, "sharingActions").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Manual access should allow an empty pairing code and hide sharing actions.");
            InvokePrivate(viewer, "ShowConnectionError", "Check the host address and pairing code, then try again.");
            await RenderAsync(root, 800, 540, Path.Combine(output, "manual-connection-error.png"));
            var retry = GetPrivateField<Button>(viewer, "connect");
            if (retry.ActualHeight < 1 || retry.TransformToVisual(root).TransformPoint(default).Y + retry.ActualHeight > root.ActualHeight)
                throw new InvalidOperationException("A connection error pushed the retry action out of the window.");
            var preferencesLink = Children<Button>(root).First(button => ButtonLabel(button) == "Client settings" && button.ActualHeight > 0);
            if (preferencesLink.TransformToVisual(root).TransformPoint(default).Y + preferencesLink.ActualHeight > root.ActualHeight)
                throw new InvalidOperationException("A connection error hid the client settings action.");
            InvokeButton(GetPrivateField<Button>(viewer, "backToComputers"));
            if (GetPrivateField<InfoBar>(viewer, "connectionError").IsOpen)
                throw new InvalidOperationException("The manual connection error remained on the computer list.");
            Console.WriteLine("PASS centered landing layout, neutral opening border, and manual connection empty and error states.");

            // Popup content lives in a separate composition tree. Place its real content in
            // this hidden window so RenderTargetBitmap can measure and draw it directly.
            flyout.Content = null;
            var surface = new FlyoutPresenter { Content = settings, Style = flyout.FlyoutPresenterStyle,
                Padding = new Thickness(16), HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top };
            if (surface.Background is not AcrylicBrush && !AppAppearance.HighContrast)
                throw new InvalidOperationException("The viewer flyout does not use the system acrylic brush.");
            viewer.Content = surface;
            if (surface.IsDefaultShadowEnabled || surface.CornerRadius != new CornerRadius(12))
                throw new InvalidOperationException("Viewer popups must use rounded corners without the stock shadow.");
            var remoteSettings = new RemoteStreamSettings(120, 15_000_000, 1, true, false,
                DirectWireless: true, SendAudio: false, VirtualDesktop: false, VirtualDesktopApps: false,
                ChromaBoost: false, ShareClipboard: false);
            InvokePrivate(viewer, "UpdateHostSettings", new RemoteHostSettings(remoteSettings, true, false, true,
                SessionPaired: true, SupportedMaxFPS: [60, 120], SupportedBitrates: [8_000_000, 15_000_000],
                SupportedCaptureScales: [1, 2]));
            var sections = new[] { "Stream" };
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                surface.RequestedTheme = theme;
                foreach (var section in sections)
                {
                    await RenderAsync(surface, 500, 622, Path.Combine(output, $"settings-{section}-{theme}.png"));
                    if (settings.ActualWidth + surface.Padding.Left + surface.Padding.Right > surface.ActualWidth + 1)
                        throw new InvalidOperationException("Client settings are wider than their flyout presenter.");
                    if (section == "Stream")
                    {
                        var hdr = Children<ToggleSwitch>(settings).Single(toggle => AutomationProperties.GetName(toggle) == "Request HDR");
                        hdr.IsOn = false;
                        var frameRate = Children<ComboBox>(settings).Single(box => AutomationProperties.GetName(box) == "Frame rate");
                        var primary = Children<ComboBox>(settings).Select(AutomationProperties.GetName)
                            .Where(name => name is "Quality" or "Resolution" or "Frame rate").ToArray();
                        if (!primary.SequenceEqual(new[] { "Quality", "Resolution", "Frame rate" }))
                            throw new InvalidOperationException("Client quality controls are missing or out of order.");
                        frameRate.SelectedIndex = 1;
                        var color = Children<Expander>(settings).Single(group => Equals(group.Header, "Video format"));
                        color.IsExpanded = true;
                        await UntilAsync(() => Children<ComboBox>(settings).Any(box => Equals(box.Header, "Preferred bit depth")), "viewer color format");
                        var codec = Children<ComboBox>(settings).Single(box => Equals(box.Header, "Preferred video codec"));
                        if (theme == ElementTheme.Dark)
                        {
                            var videoScroll = Children<ScrollViewer>(settings).First();
                            await Task.Delay(330);
                            videoScroll.ChangeView(null, videoScroll.ScrollableHeight, null, true);
                            await RenderAsync(surface, 500, 622, Path.Combine(output, "settings-video.png"));
                            var colorSwitch = Children<ToggleSwitch>(color).Single();
                            if (AutomationProperties.GetName(colorSwitch) != "Full color resolution (4:4:4)" ||
                                colorSwitch.ActualWidth <= 0)
                                throw new InvalidOperationException("The video format switch is missing its label or layout.");
                            videoScroll.ChangeView(null, 0, null, true);
                        }
                        codec.SelectedIndex = 2;
                        Children<ComboBox>(settings).Single(box => Equals(box.Header, "Preferred bit depth")).SelectedIndex = 1;
                        var saved = ViewerPreferences.Load(Path.Combine(state, "preferences.dpapi"));
                        if (saved.RequestHdr || saved.FrameRate != 1 || saved.Media is not { Codec: "av1", BitDepth: 10 })
                            throw new InvalidOperationException("Viewer stream preferences were lost before connecting.");
                        var stockMac = new RemoteCatalog("Example Mac", [], false, 1, Wire.Decode<JsonElement>(Wire.Encode(new { none = new { } })), HostPlatform: "macos");
                        var macPin = new SavedHost("example.invalid", 7455, new byte[32]);
                        SetPrivateField(viewer, "currentCatalog", MacCompatibility.Project(stockMac, MacCompatibility.Evaluate(macPin, stockMac, true)));
                        InvokePrivate(viewer, "UpdateSessionControls");
                        if (theme == ElementTheme.Dark)
                        {
                            color.IsExpanded = false;
                            var shared = Children<Expander>(settings).Single(group => Equals(group.Header, "Shared stream"));
                            var hostReport = new RemoteHostSettings(remoteSettings with { VirtualDesktop = true, VirtualDesktopApps = true },
                                true, true, false, SessionPaired: true);
                            InvokePrivate(viewer, "UpdateHostSettings", hostReport);
                            shared.IsExpanded = true;
                            await UntilAsync(() => Children<ToggleSwitch>(settings).Any(t => AutomationProperties.GetName(t) == "Open apps on the virtual desktop"),
                                "paired virtual desktop controls");
                            var launch = Children<ToggleSwitch>(settings).Single(t => AutomationProperties.GetName(t) == "Open apps on the virtual desktop");
                            if (!launch.IsOn || !launch.IsEnabled) throw new InvalidOperationException("Host desktop state missing.");
                            var sharedScroll = Children<ScrollViewer>(settings).First();
                            await Task.Delay(330);
                            sharedScroll.ChangeView(null, 224, null, true);
                            await RenderAsync(surface, 500, 622, Path.Combine(output, "settings-shared.png"));
                            var messages = System.Threading.Channels.Channel.CreateUnbounded<WireMessage>();
                            SetPrivateField(viewer, "outbound", messages);
                            launch.IsOn = false;
                            if (!messages.Reader.TryRead(out var sent) || sent.Kind != MessageKind.ChangeSettings ||
                                Wire.Decode<SettingsChange>(sent.Payload) is not { VirtualDesktopApps: false, VirtualDesktop: null, SendAudio: null })
                                throw new InvalidOperationException("Changing app placement must send only the requested field.");
                            InvokePrivate(viewer, "UpdateHostSettings", hostReport with { SessionPaired = false });
                            if (launch.IsEnabled || !launch.IsOn || messages.Reader.TryRead(out _))
                                throw new InvalidOperationException("An unpaired reply must restore the host value without a write.");
                            SetPrivateField(viewer, "outbound", null);
                            shared.IsExpanded = false;
                            sharedScroll.ChangeView(null, 0, null, true);
                            color.IsExpanded = true;
                        }
                        var audio = Children<Expander>(settings).Single(group => Equals(group.Header, "Audio format"));
                        audio.IsExpanded = true;
                        await UntilAsync(() => Children<ComboBox>(settings).Any(box => Equals(box.Header, "Preferred audio codec")), "viewer audio format");
                        var audioCodec = Children<ComboBox>(settings).Single(box => Equals(box.Header, "Preferred audio codec"));
                        var channels = Children<ComboBox>(settings).Single(box => Equals(box.Header, "Preferred audio channels"));
                        if (((ComboBoxItem)codec.Items[2]).IsEnabled || !((ComboBoxItem)codec.Items[1]).IsEnabled ||
                            ((ComboBoxItem)audioCodec.Items[2]).IsEnabled || !((ComboBoxItem)audioCodec.Items[1]).IsEnabled ||
                            ((ComboBoxItem)channels.Items[2]).IsEnabled || !((ComboBoxItem)channels.Items[1]).IsEnabled)
                            throw new InvalidOperationException($"Stock Mac formats: AV1={((ComboBoxItem)codec.Items[2]).IsEnabled}, HEVC={((ComboBoxItem)codec.Items[1]).IsEnabled}, PCM={((ComboBoxItem)audioCodec.Items[2]).IsEnabled}, AAC={((ComboBoxItem)audioCodec.Items[1]).IsEnabled}, surround={((ComboBoxItem)channels.Items[2]).IsEnabled}, stereo={((ComboBoxItem)channels.Items[1]).IsEnabled}, refresh={GetPrivateField<Action?>(viewer, "refreshStreamControls") is not null}.");
                        if (ViewerPreferences.Load(Path.Combine(state, "preferences.dpapi")).Media is not { Codec: "av1", BitDepth: 10 })
                            throw new InvalidOperationException("Host capability restrictions overwrote saved viewer preferences.");
                        SetPrivateField(viewer, "currentCatalog", null);
                        InvokePrivate(viewer, "UpdateSessionControls");
                        audio.IsExpanded = false;
                        hdr.IsOn = true;
                        color.IsExpanded = false;
                    }
                    var settingsScroll = Children<ScrollViewer>(settings).First();
                    settings.Width = 254;
                    settingsScroll.MaxHeight = 329;
                    await RenderAsync(surface, 320, 461, Path.Combine(output, $"settings-{section}-narrow-{theme}.png"));
                    if (settings.ActualWidth > 255 || settingsScroll.ActualHeight > 330)
                        throw new InvalidOperationException("Viewer settings exceed the narrow flyout viewport.");
                    settings.Width = 460;
                    settingsScroll.MaxHeight = 490;
                }
            }
            Console.WriteLine("PASS viewer picture and stream preferences, host limits and local playback ownership in both themes and narrow layouts.");
            var toolsButton = GetPrivateField<Button>(viewer, "toolsButton");
            var toolsFlyout = (Flyout)toolsButton.Flyout;
            var toolsScroll = (ScrollViewer)toolsFlyout.Content;
            toolsFlyout.Content = null;
            const int smallWidth = 420, smallHeight = 300;
            var toolsContent = (FrameworkElement)toolsScroll.Content;
            var inputSection = Children<Expander>(toolsContent).Single(group => Equals(group.Header, "Input and sound"));
            if (inputSection.Content is not DependencyObject inputContent ||
                !Children<Button>(inputContent).Any(button => ReferenceEquals(button, GetPrivateField<Button>(viewer, "keyboardButton")) &&
                    AutomationProperties.GetName(button) == "Send keys"))
                throw new InvalidOperationException("Send keys must remain in Viewer settings under Input and sound.");
            toolsContent.Width = Math.Clamp(smallWidth - 64, 160, 380);
            toolsScroll.MaxHeight = ViewerWindow.ViewerFlyoutMaxHeight(smallHeight);
            viewer.Content = new FlyoutPresenter { Padding = new Thickness(16), Content = toolsScroll,
                RequestedTheme = ElementTheme.Dark, Style = toolsFlyout.FlyoutPresenterStyle };
            await RenderAsync((FrameworkElement)viewer.Content, smallWidth, smallHeight,
                Path.Combine(output, "viewer-controls-small-window.png"));
            if (toolsScroll.ActualHeight > smallHeight - 47 || toolsContent.ActualWidth > smallWidth - 64 ||
                toolsContent.ActualHeight > toolsScroll.ViewportHeight + 1 && toolsScroll.ScrollableHeight <= 0)
                throw new InvalidOperationException("Viewer controls did not fit a small window or allow overflow to scroll.");
            var recordingSection = Children<Expander>(toolsContent).Single(group => Equals(group.Header, "Recording"));
            double recordingBottom = recordingSection.TransformToVisual(toolsScroll).TransformPoint(default).Y + recordingSection.ActualHeight;
            if (new global::Windows.UI.ViewManagement.UISettings().TextScaleFactor == 1 &&
                recordingBottom > toolsScroll.ActualHeight + 1)
                throw new InvalidOperationException("Collapsed viewer settings clip Recording in a 300-pixel window.");
            var pictureOptions = Children<Expander>(toolsContent).Single(group => Equals(group.Header, "Picture"));
            pictureOptions.IsExpanded = true;
            await UntilAsync(() => Children<ComboBox>(toolsContent).Any(box => Equals(box.Header, "Scaling filter")), "viewer picture controls");
            var pictureMode = GetPrivateField<RadioButtons>(viewer, "displayMode");
            var choiceNames = pictureMode.Items.OfType<RadioButton>().Select(AutomationProperties.GetName).ToArray();
            var choiceLabels = pictureMode.Items.OfType<RadioButton>().Select(choice => (choice.Content as TextBlock)?.Text).ToArray();
            if (!choiceNames.SequenceEqual(["Fit to window", "Fill window", "Actual pixels"]) ||
                !(choiceLabels.SequenceEqual(["Fit", "Fill", "1:1"]) || choiceLabels.SequenceEqual(choiceNames)))
                throw new InvalidOperationException("Picture size options lost their labels or accessible names.");
            var scaler = Children<ComboBox>(toolsContent).Single(box => Equals(box.Header, "Scaling filter"));
            scaler.SelectedIndex = 1;
            if (ViewerPreferences.Load(Path.Combine(state, "preferences.dpapi")).ScalingFilter != 1)
                throw new InvalidOperationException("Viewer picture filter did not persist.");
            scaler.SelectedIndex = 0;
            if (Children<Button>(toolsContent).Any(button => Equals(button.Content, "This PC's host settings")) ||
                Children<ComboBox>(settings).Any(box => Equals(box.Header, "Host video codec")))
                throw new InvalidOperationException("The connected viewer exposes host administration.");
            toolsScroll.MaxHeight = 620;
            await RenderAsync((FrameworkElement)viewer.Content, 420, 720, Path.Combine(output, "viewer-settings-picture.png"));
            bool compactChoices = pictureMode.ActualWidth >= 300 * Math.Max(1, pictureMode.FontSize / 14);
            var renderedChoices = pictureMode.Items.OfType<RadioButton>().Select(choice => (choice.Content as TextBlock)?.Text);
            if (!renderedChoices.SequenceEqual(compactChoices ? ["Fit", "Fill", "1:1"] : choiceNames))
                throw new InvalidOperationException("The rendered picture options did not use labels appropriate to their width.");
            pictureOptions.IsExpanded = false;
            recordingSection.IsExpanded = true;
            await UntilAsync(() => Children<ToggleSwitch>(recordingSection).Any(toggle => AutomationProperties.GetName(toggle) == "Include sound"), "recording controls");
            if (!Children<ToggleSwitch>(recordingSection).Single(toggle => AutomationProperties.GetName(toggle) == "Include sound").IsOn ||
                Children<Button>(recordingSection).Single(button => Equals(button.Content, "Record video")).IsEnabled)
                throw new InvalidOperationException("Sound must default on and recording must be unavailable while disconnected.");
            GetPrivateField<TextBlock>(viewer, "recordingFolderLabel").Text = "Videos / Sill";
            ((Panel)recordingSection.Parent).Children.Remove(recordingSection);
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                var recordingSurface = new FlyoutPresenter { Padding = new Thickness(16), Content = recordingSection,
                    RequestedTheme = theme, Style = toolsFlyout.FlyoutPresenterStyle };
                viewer.Content = recordingSurface;
                await RenderAsync(recordingSurface, 420, 400, Path.Combine(output, $"viewer-recording-{theme}.png"));
                recordingSurface.Content = null;
            }
            using (var owner = new CancellationTokenSource())
            {
                var queue = Channel.CreateBounded<WireMessage>(1);
                var catalog = new RemoteCatalog("Fixture", [], false, 1,
                    Wire.Decode<JsonElement>(Wire.Encode(new { desktop = new { } })), Recordings: 1);
                var previousCatalog = GetPrivateField<RemoteCatalog?>(viewer, "currentCatalog");
                SetPrivateField(viewer, "currentCatalog", catalog);
                SetPrivateField(viewer, "session", owner);
                SetPrivateField(viewer, "outbound", queue);
                queue.Writer.TryWrite(new WireMessage(MessageKind.Ping, 0, false, []));
                InvokePrivate(viewer, "ReportRecording", true, owner, queue);
                InvokePrivate(viewer, "ReportRecording", false, owner, queue);
                InvokePrivate(viewer, "ReportRecording", true, owner, queue);
                queue.Reader.TryRead(out _);
                foreach (bool expected in new[] { true, false, true })
                {
                    InvokePrivate(viewer, "FlushRecordingNotices");
                    if (!queue.Reader.TryRead(out var notice) || notice.Kind != MessageKind.ClientStats ||
                        !RecordingReport.TryParse(notice.Payload, out bool actual, out _) || actual != expected)
                        throw new InvalidOperationException("Recording notices must retry in order when the outbound queue fills.");
                }
                SetPrivateField(viewer, "session", null);
                SetPrivateField(viewer, "outbound", null);
                SetPrivateField(viewer, "currentCatalog", previousCatalog);
                SetPrivateField(viewer, "recordingNoticeActive", false);
                SetPrivateField(viewer, "recordingNoticeSent", false);
            }
            Console.WriteLine("PASS recording controls, default sound, disconnected state and ordered notice retries.");
            Console.WriteLine("PASS viewer controls flyout layout in a small window.");
            Console.WriteLine("PASS native offscreen layouts for computers and viewer settings in both themes.");
            viewer.Content = root;
            using (var owner = new CancellationTokenSource())
            {
                var queue = Channel.CreateUnbounded<WireMessage>();
                var recording = new ViewerRecordingSession("", () => { }, _ => { });
                SetPrivateField(viewer, "session", owner);
                SetPrivateField(viewer, "outbound", queue);
                SetPrivateField(viewer, "recordingSession", recording);
                var fixtureWindow = new RemoteWindow(1, "Generated picture", "Fixture");
                ApplyCatalog(viewer, Catalog(new(SourceKind.Window, 1), [fixtureWindow]));
                var action = GetPrivateField<Button>(viewer, "recordingAction");
                var overlay = GetPrivateField<Button>(viewer, "recordingStopOverlay");
                InvokePrivate(viewer, "UpdateRecordingControls");
                if (!action.IsEnabled || !Equals(action.Content, "Record video"))
                    throw new InvalidOperationException("Connected viewers must be able to record.");
                var liveCatalog = GetPrivateField<RemoteCatalog>(viewer, "currentCatalog");
                foreach (var unavailable in new[] { liveCatalog with { Locked = true }, liveCatalog with { OffConsole = true } })
                {
                    SetPrivateField(viewer, "latestCatalog", unavailable);
                    InvokePrivate(viewer, "UpdateRecordingControls");
                    if (action.IsEnabled || !GetPrivateField<TextBlock>(viewer, "recordingStatus").Text.Contains("locked or paused"))
                        throw new InvalidOperationException("Locked or paused hosts must disable recording and explain why.");
                }
                SetPrivateField(viewer, "latestCatalog", null);
                SetPrivateField(recording, "state", new ViewerRecordingStatus(ViewerRecordingPhase.Countdown, default, 3, [], null, 0));
                InvokePrivate(viewer, "UpdateRecordingControls");
                if (!Equals(action.Content, "Cancel") || GetPrivateField<Button>(viewer, "recordingStopStatus").Visibility != Visibility.Visible || overlay.Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Countdown must expose cancel in the settings and overlay.");
                SetPrivateField(recording, "state", new ViewerRecordingStatus(ViewerRecordingPhase.Recording, TimeSpan.FromSeconds(5), 0, [], "Low disk space.", 1));
                InvokePrivate(viewer, "UpdateRecordingControls");
                if (!Equals(action.Content, "Stop recording") || !GetPrivateField<TextBlock>(viewer, "recordingStatus").Text.Contains("Low disk space."))
                    throw new InvalidOperationException("Recording state must expose stop and its warning.");
                SetSyntheticPicture(viewer);
                InvokePrivate(viewer, "UpdatePictureLayout");
                await RenderAsync(root, 800, 540, Path.Combine(output, "viewer-recording-regular.png"));
                var transfer = GetPrivateField<Button>(viewer, "filesButton");
                var transferVisibility = transfer.Visibility;
                bool transferEnabled = transfer.IsEnabled;
                transfer.Visibility = Visibility.Visible;
                transfer.IsEnabled = true;
                await RenderAsync(root, 320, 540, Path.Combine(output, "viewer-recording-transfer-narrow.png"));
                var recordingStop = GetPrivateField<Button>(viewer, "recordingStopStatus");
                var statusButtons = GetPrivateField<StackPanel>(viewer, "statusActions").Children.OfType<Button>()
                    .Where(button => button.Visibility == Visibility.Visible).Append(recordingStop);
                foreach (var statusButton in statusButtons)
                {
                    var bounds = statusButton.TransformToVisual(root).TransformBounds(new(0, 0, statusButton.ActualWidth, statusButton.ActualHeight));
                    if (!statusButton.IsHitTestVisible || bounds.Left < -.5 || bounds.Right > root.ActualWidth + .5 || bounds.Width < 24 ||
                        (statusButton == recordingStop || statusButton == transfer) && !statusButton.IsEnabled)
                        throw new InvalidOperationException($"A narrow recording or status action is unavailable or clipped: {AutomationProperties.GetName(statusButton)}, {bounds}.");
                }
                var footerAppearance = GetPrivateField<AppPreferencesStore>(viewer, "appPreferences");
                var savedFooterAppearance = footerAppearance.Current;
                try
                {
                    footerAppearance.Update(savedFooterAppearance with { TextSize = 150 });
                    await RenderAsync(root, 320, 540, Path.Combine(output, "viewer-recording-transfer-large-text.png"));
                    var actionScroll = GetPrivateField<ScrollViewer>(viewer, "statusActionsScroll");
                    var actionPanel = GetPrivateField<StackPanel>(viewer, "statusActions");
                    if (actionScroll.HorizontalScrollMode == ScrollMode.Disabled ||
                        actionPanel.ActualWidth > actionScroll.ViewportWidth + 1 && actionScroll.ScrollableWidth <= 0 ||
                        actionPanel.Children.OfType<Button>().Any(button => button.Visibility == Visibility.Visible && button.IsEnabled && !button.IsTabStop))
                        throw new InvalidOperationException("Large-text footer actions must remain scrollable and keyboard accessible.");
                }
                finally { footerAppearance.Update(savedFooterAppearance); }
                transfer.Visibility = transferVisibility;
                transfer.IsEnabled = transferEnabled;
                InvokePrivate(viewer, "ToggleSeamlessMode");
                if (!GetPrivateField<bool>(viewer, "isSeamless") || overlay.Visibility != Visibility.Visible ||
                    GetPrivateField<Button>(viewer, "recordingStopStatus").Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Seamless mode must keep the stop control visible.");
                await RenderAsync(root, 800, 540, Path.Combine(output, "viewer-recording-seamless.png"));
                while (queue.Reader.TryRead(out _)) { }
                ((IInvokeProvider)new ButtonAutomationPeer(overlay)).Invoke();
                await Task.Yield();
                if (queue.Reader.TryRead(out _)) throw new InvalidOperationException("Stopping recording must not send input to the host.");
                SetPrivateField(recording, "state", new ViewerRecordingStatus(ViewerRecordingPhase.Failed, default, 0, [Path.Combine(state, "fixture.mp4")], "Recording stopped.", 1));
                InvokePrivate(viewer, "UpdateRecordingControls");
                if (overlay.Visibility != Visibility.Collapsed || GetPrivateField<Button>(viewer, "recordingOpenFolder").Visibility != Visibility.Visible)
                    throw new InvalidOperationException("A failed recording with a retained file must expose its folder.");
                InvokePrivate(viewer, "ToggleSeamlessMode");
                SetPrivateField(viewer, "recordingSession", null);
                SetPrivateField(viewer, "session", null);
                SetPrivateField(viewer, "outbound", null);
                await recording.DisposeAsync();
            }
            await CheckTextSizeControlsAsync(viewer, root, output);
        }
        finally
        {
            // A failed synthetic fixture may already have disposed its session owner.
            SetPrivateField(viewer, "session", null);
            viewer.Close();
        }
    }

    private static async Task CheckTextSizeControlsAsync(ViewerWindow viewer, Grid root, string output)
    {
        var outbound = Channel.CreateUnbounded<WireMessage>();
        using var session = new CancellationTokenSource();
        var media = GetPrivateField<ViewerMediaPreferences>(viewer, "mediaPreferences");
        SetPrivateField(viewer, "outbound", outbound);
        SetPrivateField(viewer, "session", session);
        try
        {
            SetPrivateField(viewer, "currentCatalog", null);
            SetPrivateField(viewer, "streamRequestsSent", false);
            SetPrivateField(viewer, "mediaPreferences", media with { TargetBitrate = 25_000_000, CaptureScale = 2 });
            var reported = new RemoteHostSettings(new(60, 8_000_000, 1, false, false), false, false, false,
                SupportedBitrates: [8_000_000, 25_000_000], SupportedCaptureScales: [1, 2]);
            InvokePrivate(viewer, "UpdateHostSettings", reported);
            if (GetPrivateField<bool>(viewer, "streamRequestsSent") || outbound.Reader.TryRead(out _))
                throw new InvalidOperationException("Saved stream requests were sent before the initial catalog established host availability.");
            var window = new RemoteWindow(17, "Example document", "Editor", Width: 640, Height: 360);
            ApplyCatalog(viewer, Catalog(new(SourceKind.Window, window.Id), [window]));
            var requests = new List<SettingsChange>();
            while (outbound.Reader.TryRead(out var message))
                if (message.Kind == MessageKind.ChangeSettings && Wire.Decode<SettingsChange>(message.Payload) is { } change) requests.Add(change);
            if (requests is not [{ Bitrate: 25_000_000, CaptureScale: 2 }])
                throw new InvalidOperationException("Saved stream quality was not requested once after the initial host catalog.");
            InvokePrivate(viewer, "UpdateHostSettings", reported);
            while (outbound.Reader.TryRead(out var message))
                if (message.Kind == MessageKind.ChangeSettings)
                    throw new InvalidOperationException("A host settings response repeated the saved stream request.");
            var size = GetPrivateField<Slider>(viewer, "textScale");
            size.Value = 0;
            var button = GetPrivateField<Button>(viewer, "textSizeButton");
            if (!button.IsEnabled || !Equals(button.Content, "Aa Auto"))
                throw new InvalidOperationException("The status bar does not expose automatic host text size for a shared window.");
            var panel = (StackPanel)((ScrollViewer)((Flyout)button.Flyout).Content).Content;
            var actions = panel.Children.OfType<StackPanel>().Single(row => row.Children.OfType<Button>().Count() == 3);
            var increase = actions.Children.OfType<Button>().Single(action => Equals(action.Content, "A+"));
            var reset = actions.Children.OfType<Button>().Single(action => Equals(action.Content, "Automatic"));
            InvokeButton(increase);
            if (size.Value != 3 || !Equals(button.Content, "Aa 125%"))
                throw new InvalidOperationException("The direct text-size action does not report its requested scale.");
            InvokeButton(reset);
            SetPrivateField(viewer, "isSeamless", true);
            InvokePrivate(viewer, "UpdateTextSizeControls");
            if (!Equals(button.Content, "Aa 100%"))
                throw new InvalidOperationException("Seamless automatic fitting does not report its 100 percent scale.");
            SetPrivateField(viewer, "isSeamless", false);
            InvokePrivate(viewer, "UpdateTextSizeControls");
            ApplyCatalog(viewer, Catalog(new(SourceKind.Desktop), [window]));
            InvokeButton(increase);
            if (button.IsEnabled || size.Value != 0)
                throw new InvalidOperationException("Desktop viewing accepted a host-window text-size action.");
            ApplyCatalog(viewer, Catalog(new(SourceKind.Window, window.Id), [window], locked: true));
            InvokeButton(increase);
            if (button.IsEnabled || size.Value != 0)
                throw new InvalidOperationException("A locked host accepted a text-size action.");
            ApplyCatalog(viewer, Catalog(new(SourceKind.Window, window.Id), [window]));
            await RenderAsync(root, 900, 600, Path.Combine(output, "viewer-text-size-status.png"));
            Console.WriteLine("PASS status-bar text-size actions, automatic/seamless labels, desktop and locked-host gating.");
        }
        finally
        {
            SetPrivateField(viewer, "isSeamless", false);
            SetPrivateField(viewer, "session", null);
            SetPrivateField(viewer, "outbound", null);
            SetPrivateField(viewer, "mediaPreferences", media);
            outbound.Writer.TryComplete();
            InvokePrivate(viewer, "ResetSessionControls");
        }
    }

    private static async Task RenderConnectedAsync(string output, string state, string encoder)
    {
        await CheckCursorPolicyAsync(output, state, encoder);
        await CheckDesktopFullScreenAsync(output, state, encoder);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var hostId = HostIdentity.CreateEphemeral();
        using var viewerId = HostIdentity.CreateEphemeral();
        await CheckCatalogTransitionsAsync(output, state, encoder);
        await CheckSourceSelectionAsync(output, state, encoder);
        using var pairing = new PairingManager(hostId, null, "Studio PC");
        int port = 0;
        await using var host = new StreamHost("Studio PC", encoder, true, () => hostId.CreateSignedHostInfo("Studio PC", port),
            displayFixture: () => new LoopbackDisplayBackend(new LoopbackWindowPlacement()));
        bool requirePairing = true;
        var hostWindow = new HostWindow(host, pairing, 7455, true, null, () => { }, 0, () => (false, null),
            remotePreferences: new RemoteAccessPreferences(null),
            applyRemoteAccess: _ => throw new InvalidOperationException("Viewing settings changed remote access."),
            applyPairingRequirement: required => requirePairing = required);
        try
        {
            var hostRoot = (Grid)hostWindow.Content;
            hostRoot.RequestedTheme = ElementTheme.Dark;
            var nav = hostRoot.Children.OfType<NavigationView>().Single();
            foreach (NavigationViewItem item in nav.MenuItems)
            {
                nav.SelectedItem = item;
                if (Equals(item.Content, "Displays"))
                {
                    GetPrivateField<ToggleSwitch>(hostWindow, "virtualScreen").IsOn = true;
                    var high = GetPrivateField<ToggleSwitch>(hostWindow, "highResolution");
                    if (!host.State.Settings.VirtualDesktop || high.IsOn ||
                        !GetPrivateField<TextBlock>(hostWindow, "virtualScreenNote").Text.Contains("last viewer leaves", StringComparison.Ordinal))
                        throw new InvalidOperationException("Host display defaults do not match the active switches.");
                    var openApps = GetPrivateField<ToggleSwitch>(hostWindow, "desktopApps");
                    if (!openApps.IsOn || openApps.Visibility != Visibility.Visible)
                        throw new InvalidOperationException("App placement did not appear after enabling the virtual desktop.");
                    high.IsOn = true;
                    if (!host.HighResolutionDisplay)
                        throw new InvalidOperationException("Display preferences did not reach the host.");
                    high.IsOn = false;
                    await Task.Delay(420); // Capture the settled navigation indicator.
                    await RenderAsync(hostRoot, 760, 820, Path.Combine(output, "host-display-options.png"));
                    var displaySetup = GetPrivateField<Button>(hostWindow, "displaySetup");
                    hostWindow.ShowDisplaySupport(false, false, true, 0, VirtualDisplayDriver.SetupPrompt);
                    Require(displaySetup.Visibility == Visibility.Visible && displaySetup.IsEnabled, "Set up virtual display is available while idle");
                    await RenderWithThemeBackgroundAsync(hostRoot, 520, 620, Path.Combine(output, "host-display-setup.png"));
                    hostWindow.ShowDisplaySupport(true, false, true, 0, "SudoVDA is available.");
                    Require(displaySetup.IsEnabled && displaySetup.Visibility == Visibility.Visible &&
                        Equals(displaySetup.Content, "Set up Sill display service"),
                        "A compatible driver does not prevent choosing the optional Sill service.");
                    await RenderAsync(hostRoot, 760, 855, Path.Combine(output, "host-display-existing.png"));
                    hostWindow.ShowDisplaySupport(true, true, true, 1, null);
                    Require(!displaySetup.IsEnabled && Equals(displaySetup.Content, "Remove display support"), "Display support cannot be removed during a session");
                    hostWindow.ShowDisplaySupport(true, false, false, 0, host.State.VirtualDesktopNote);
                    GetPrivateField<ToggleSwitch>(hostWindow, "virtualScreen").IsOn = false;
                }
                await RenderAsync(hostRoot, 760, 615, Path.Combine(output, $"host-{item.Content}.png"));
                if (Equals(item.Content, "Sharing"))
                {
                    var page = (ScrollViewer)item.Tag;
                    var mode = GetPrivateField<ComboBox>(hostWindow, "pointerMode");
                    var speed = GetPrivateField<Slider>(hostWindow, "pointerSpeed");
                    if (mode.SelectedIndex != 0 || speed.Value != 1 || string.IsNullOrEmpty(AutomationProperties.GetName(speed)))
                        throw new InvalidOperationException("Mouse input must start at the normal speed.");
                    speed.Value = 1.6;
                    if (host.PointerOptions.Speed != 16) throw new InvalidOperationException("Host pointer speed was not applied.");
                    mode.SelectedIndex = 1;
                    if (!host.PointerOptions.Touch || GetPrivateField<StackPanel>(hostWindow, "pointerControls").Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("Touch mode did not hide mouse speed.");
                    await RenderAsync(hostRoot, 490, 755, Path.Combine(output, "host-touch.png"));
                    mode.SelectedIndex = 0;
                    if (host.PointerOptions.Touch || host.PointerOptions.Speed != 16)
                        throw new InvalidOperationException("Returning to mouse input must restore the selected speed.");
                    speed.Value = 1;
                    var remote = Children<Expander>(page).Single(control => Equals(control.Header, "Remote access"));
                    remote.IsExpanded = true;
                    await Task.Delay(350);
                    page.ChangeView(null, page.ScrollableHeight, null, true);
                    await RenderAsync(hostRoot, 490, 785, Path.Combine(output, "host-remote-access.png"));
                    var options = Children<ToggleSwitch>(remote).ToArray();
                    if (options.Length != 2 || options.Any(toggle => toggle.IsOn || string.IsNullOrEmpty(AutomationProperties.GetName(toggle))))
                        throw new InvalidOperationException("Remote access switches must be labeled and off by default.");
                    remote.IsExpanded = false;
                    page.ChangeView(null, 0, null, true);
                }
                if (Equals(item.Content, "Streaming"))
                {
                    var playback = GetPrivateField<TextBlock>(hostWindow, "runningStream");
                    var top = playback.TransformToVisual(hostRoot).TransformPoint(default).Y;
                    if (top <= 0 || top + playback.ActualHeight > hostRoot.ActualHeight)
                        throw new InvalidOperationException("The encoder status is outside the initial streaming settings view.");
                    var page = (ScrollViewer)item.Tag;
                    foreach (var section in Children<Expander>(page).Where(section => section.Header is "Encoder defaults" or "Audio format"))
                        section.IsExpanded = true;
                    await Task.Delay(400);
                    page.ChangeView(null, page.ScrollableHeight, null, true);
                    await RenderAsync(hostRoot, 490, 760, Path.Combine(output, "host-encoder-options.png"));
                }
                if (Equals(item.Content, "Devices"))
                {
                    var requirement = Children<ToggleSwitch>(hostRoot).Single(t => AutomationProperties.GetName(t) == "Require pairing");
                    if (!requirement.IsOn || !requirement.IsEnabled) throw new InvalidOperationException("Host pairing must default to required.");
                    requirement.IsOn = false;
                    await RenderAsync(hostRoot, 445, 660, Path.Combine(output, "host-optional-pairing.png"));
                    if (requirePairing) throw new InvalidOperationException("Turning off pairing did not reach the host.");
                    requirement.IsOn = true;
                    if (!requirePairing) throw new InvalidOperationException("The host did not resume requiring pairing.");
                }
            }
            nav.SelectedItem = nav.MenuItems[0];
            var toggle = GetPrivateField<Button>(hostWindow, "pause");
            ((IInvokeProvider)new ButtonAutomationPeer(toggle)).Invoke();
            await UntilAsync(() => host.SharingPaused, "pause sharing");
            hostRoot.RequestedTheme = ElementTheme.Light;
            await RenderAsync(hostRoot, 580, 590, Path.Combine(output, "host-paused-light.png"));
            ((IInvokeProvider)new ButtonAutomationPeer(toggle)).Invoke();
            await UntilAsync(() => !host.SharingPaused, "resume sharing");
            nav.SelectedItem = nav.MenuItems[1];
            var pairButton = GetPrivateField<Button>(hostWindow, "pair");
            ((IInvokeProvider)new ButtonAutomationPeer(pairButton)).Invoke();
            var pairImage = GetPrivateField<Image>(hostWindow, "pairingImage");
            await UntilAsync(() => pairImage.Source is WriteableBitmap && pairing.CurrentOffer != null, "pairing QR code");
            var qr = (WriteableBitmap)pairImage.Source;
            var result = PureQrReader().Decode(qr.PixelBuffer.ToArray(), qr.PixelWidth, qr.PixelHeight,
                ZXing.RGBLuminanceSource.BitmapFormat.BGRA32);
            if (result?.Text != pairing.CurrentOffer!.Link) throw new InvalidOperationException("Pairing QR did not decode to the active offer.");
            // Check camera-like detection using stable synthetic patterns at both viewport widths.
            await CheckRenderedPairingPatternsAsync(hostRoot, pairImage, state);
            var cancel = GetPrivateField<Button>(hostWindow, "cancel");
            ((IInvokeProvider)new ButtonAutomationPeer(cancel)).Invoke();
            await UntilAsync(() => pairing.CurrentOffer is null && pairImage.Source is null, "cancel pairing and clear QR");
            Console.WriteLine("PASS home pairing, scannable host QR, manual code and cancellation.");
            if (hostWindow.AppWindow.IsVisible) throw new InvalidOperationException("Host settings became visible during rendering.");
        }
        finally { hostWindow.PrepareToQuit(); hostWindow.Close(); }
        var setup = new EncoderSetupWindow(state, "Setting up the video tools.");
        try
        {
            await RenderAsync((Grid)setup.Content, 600, 445, Path.Combine(output, "setup.png"));
            if (setup.AppWindow.IsVisible) throw new InvalidOperationException("Setup became visible during rendering.");
        }
        finally { setup.Close(); }
        await using var server = new LanServer(hostId, pairing, (stream, _, ct) => host.RunSessionAsync(stream, ct));
        await server.StartAsync(0, lifetime.Token, loopbackOnly: true);
        port = server.Port;
        host.Start();
        const string loopback = "127.0.0.1";
        string playbackState = Path.Combine(state, "sdr-playback");
        Directory.CreateDirectory(playbackState);
        new ViewerPreferences(Media: new(Codec: "hevc", BitDepth: 8)).Save(Path.Combine(playbackState, "preferences.dpapi"));
        var client = new ViewerClient(viewerId, Path.Combine(playbackState, "loopback.dpapi"), encoder);
        await client.PairAsync(loopback, port, pairing.OpenPairingWindow(port).Code, lifetime.Token);
        var viewer = new ViewerWindow(client, false, playbackState);
        try
        {
            var root = (Grid)viewer.Content;
            root.RequestedTheme = ElementTheme.Dark;
            await RenderAsync(root, 820, 550, Path.Combine(output, "loopback-computers.png"));
            CheckNativeDwmBorderAttribute(viewer, immersive: false);
            viewer.SelectHost(new(loopback, port, "Studio PC", true));
            var source = Children<ComboBox>(root).Single(box => AutomationProperties.GetName(box) == "Stream source");
            await UntilAsync(() => source.Items.Count >= 3 && source.IsEnabled, "synthetic source list");
            source.SelectedIndex = 2;
            await UntilAsync(() => Elements<Image>(root).Any(image => image.Source is BitmapSource { PixelWidth: 640 }), "offscreen stream");
            await RenderAsync(root, 820, 550, Path.Combine(output, "stream.png"));
            await RenderWithThemeBackgroundAsync(root, 820, 550, Path.Combine(output, "viewer.png"));
            var toolbarButton = GetPrivateField<Button>(viewer, "toolsButton");
            var statusActions = GetPrivateField<StackPanel>(viewer, "statusActions");
            if (statusActions.Visibility != Visibility.Visible || !statusActions.Children.OfType<Button>().Where(button => button.Visibility == Visibility.Visible)
                .Select(AutomationProperties.GetName).SequenceEqual(["Host text size", "Clipboard", "Seamless app", "Viewer settings", "Picture in picture", "Full screen"]))
                throw new InvalidOperationException("The connected viewer is missing a display or clipboard action from its status bar.");
            var hostCommands = GetPrivateField<Button>(viewer, "hostCommandsButton");
            var toolbar = GetPrivateField<Grid>(viewer, "viewingToolbar");
            var disconnect = GetPrivateField<Button>(viewer, "endSession");
            if (hostCommands.Parent != toolbar || Grid.GetColumn(hostCommands) != Grid.GetColumn(disconnect) - 1 ||
                !toolbar.Children.OfType<Border>().Any(item => Grid.GetColumn(item) == Grid.GetColumn(hostCommands) - 1) ||
                hostCommands.Content is not PathIcon ||
                hostCommands.Flyout is not Flyout { Content: ScrollViewer { Content: StackPanel actions } } ||
                !Children<ListView>(actions).Any(list => ReferenceEquals(list, GetPrivateField<ListView>(viewer, "remoteMenuList"))))
                throw new InvalidOperationException("Host menus must follow the divider immediately before Disconnect.");
            toolbarButton.ApplyTemplate();
            if (!VisualStateManager.GoToState(toolbarButton, "PointerOver", false))
                throw new InvalidOperationException("The viewer controls toolbar did not expose its pointer-over state.");
            await RenderAsync(root, 820, 550, Path.Combine(output, "viewer-toolbar-hover.png"));
            if (!VisualStateManager.GoToState(toolbarButton, "Normal", false))
                throw new InvalidOperationException("The viewer controls toolbar did not restore its normal state.");
            await CheckScaledPlaybackAsync(viewer, root, source);
            var callbacks = viewer.CreateCallbacks();
            await CheckAppCursorAsync(viewer, root, callbacks);
            source.SelectedIndex = 1;
            await UntilAsync(() => GetPrivateField<int>(viewer, "imageWidth") > 0, "desktop picture for host cursor checks");
            var layer = GetPrivateField<Grid>(viewer, "pictureLayer");
            if (Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(layer).Clip is not null ||
                GetPrivateField<Border>(viewer, "pictureEdge").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("The app window mask remained on a desktop stream.");
            var cursorControl = GetPrivateField<ToggleSwitch>(viewer, "controlHost");
            cursorControl.IsOn = false;
            callbacks.Pointer!(new RemotePointer(.42, .65, true, 0));
            // Synthetic PNG sprites exercise the same shape and hotspot fields supplied by a Mac.
            await CheckCursorAsync(root, callbacks, 12, 23, 5, 12,
                "iVBORw0KGgoAAAANSUhEUgAAAAwAAAAXCAYAAAA/ZK6/AAAAX0lEQVR4nO2U2wrAIAxDTf//nzMcumVpH7p3Dwi9JCpCHUMgSc2remjdmysmgEcEFe3GTDWeYBVeqxldWF0pNT1Phg5xDA2iI1KOocPnlXxEq5H9PXG+4Y2dsFem82tc+k9MAP3GK6kAAAAASUVORK5CYII=");
            await CheckCursorAsync(root, callbacks, 27, 14, 13, 7,
                "iVBORw0KGgoAAAANSUhEUgAAABsAAAAOCAYAAADez2d9AAAAhElEQVR4nLWU2w7AIAhDLdn//3IXjSaMzRvDPhm0OYBoSgOR5Gh/97xEgVZ80jMASB4B6AIlEjQDYgTydBLGDxVAZEVf0kA5CbItxUmQVuZJLtE55duthAq8Kvw7IPbOLnWotLSuW/gxTTNRZdeWU3810fldcflRt2y892jf1o4x9CO+AXm0eukTDcUDAAAAAElFTkSuQmCC");
            cursorControl.IsOn = true;
            source.SelectedIndex = 2;
            await UntilAsync(() => GetPrivateField<int>(viewer, "imageWidth") > 0, "app picture after desktop cursor checks");
            await CheckAppCursorAsync(viewer, root, callbacks);
            viewer.ToggleSeamlessMode();
            var caption = root.Children.OfType<TitleBar>().Single();
            if (caption.Visibility != Visibility.Collapsed || viewer.AppWindow.IsVisible ||
                viewer.AppWindow.Presenter is not OverlappedPresenter { HasTitleBar: false, HasBorder: true })
                throw new InvalidOperationException("The hidden seamless viewer retained its caption or became visible.");
            CheckNativeDwmBorderAttribute(viewer, immersive: true);
            await RenderAsync(root, 490, 350, Path.Combine(output, "seamless.png"));
            var commands = Elements<Button>(root).Single(b => AutomationProperties.GetName(b) == "Minimize viewer");
            if (commands.Parent is not StackPanel { IsHitTestVisible: false } commandStrip)
                throw new InvalidOperationException("Hidden window commands intercept remote input.");
            viewer.RevealSeamlessCommands();
            if (!commandStrip.IsHitTestVisible || commandStrip.Children.Count != 3)
                throw new InvalidOperationException("Revealing the window commands failed.");
            await RenderAsync(root, 490, 350, Path.Combine(output, "seamless-controls.png"));
            await UntilAsync(() => !commandStrip.IsHitTestVisible, "idle window commands release remote input");
            viewer.ToggleSeamlessMode();
            if (caption.Visibility != Visibility.Visible || viewer.AppWindow.IsVisible ||
                viewer.AppWindow.Presenter is not OverlappedPresenter { HasTitleBar: true, HasBorder: true })
                throw new InvalidOperationException("The hidden viewer failed to restore its caption.");
            CheckNativeDwmBorderAttribute(viewer, immersive: false);
            host.SetPairingVisible(true);
            await UntilAsync(() => !source.IsEnabled && !Elements<Image>(root).Any(image => image.Source is BitmapSource { PixelWidth: 640 }), "privacy pause");
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                root.RequestedTheme = theme;
                await RenderAsync(root, 800, 540, Path.Combine(output, $"stream-paused-{theme}.png"));
                var paused = Elements<TextBlock>(root).Single(text => text.Text == "Sharing paused");
                if (!new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast &&
                    paused.Foreground is SolidColorBrush foreground && (foreground.Color.R > 128) != (theme == ElementTheme.Dark))
                    throw new InvalidOperationException($"The privacy message uses the wrong foreground in {theme} mode.");
            }
            Console.WriteLine("PASS offscreen playback, immersive and restored chrome, input hit testing and privacy pause.");
        }
        finally
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewer.Closed += (_, _) => closed.TrySetResult();
            viewer.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(12));
        }
    }

    private static Microsoft.UI.Composition.RectangleClip CheckPictureMask(ViewerWindow viewer, bool seamless)
    {
        var layer = GetPrivateField<Grid>(viewer, "pictureLayer");
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(layer);
        var edge = GetPrivateField<Border>(viewer, "pictureEdge");
        if (visual.Clip is not Microsoft.UI.Composition.RectangleClip clip ||
            visual.BorderMode != Microsoft.UI.Composition.CompositionBorderMode.Soft ||
            clip.Right <= clip.Left || clip.Bottom <= clip.Top || clip.TopLeftRadius.X <= 0 ||
            edge.Visibility != (seamless ? Visibility.Collapsed : Visibility.Visible))
            throw new InvalidOperationException("The shared picture mask or its regular viewer outline was lost.");
        if (!seamless && (Math.Abs(Canvas.GetLeft(edge) - clip.Left) > .01 ||
            Math.Abs(Canvas.GetTop(edge) - clip.Top) > .01 ||
            Math.Abs(edge.Width - (clip.Right - clip.Left)) > .01 ||
            Math.Abs(edge.Height - (clip.Bottom - clip.Top)) > .01 ||
            Math.Abs(edge.BorderThickness.Left * layer.XamlRoot!.RasterizationScale - 1) > .01))
            throw new InvalidOperationException("The one-pixel picture outline and mask are misaligned.");
        return clip;
    }

    private static async Task CheckScaledPlaybackAsync(ViewerWindow viewer, Grid root, ComboBox source)
    {
        var scalingFilter = GetPrivateField<ComboBox>(viewer, "scalingFilter");
        var pictureSize = GetPrivateField<RadioButtons>(viewer, "displayMode");
        var scaledPanel = GetPrivateField<SwapChainPanel>(viewer, "scaledPicturePanel");
        foreach (int filter in new[] { 1, 6 })
        {
            scalingFilter.SelectedIndex = filter;
            await UntilAsync(() => scaledPanel.Visibility == Visibility.Visible || GetPrivateField<bool>(viewer, "scalingUnavailable"),
                $"custom scaling filter {filter}");
            if (scaledPanel.Visibility != Visibility.Visible || GetPrivateField<bool>(viewer, "scalingUnavailable"))
                throw new InvalidOperationException($"Custom scaling filter {filter} fell back instead of rendering.");
            foreach (int size in new[] { 1, 2, 0 })
            {
                pictureSize.SelectedIndex = size;
                await Task.Delay(80);
                if (scaledPanel.Visibility != Visibility.Visible || GetPrivateField<bool>(viewer, "scalingUnavailable"))
                    throw new InvalidOperationException($"Custom scaling filter {filter} failed in picture size {size}.");
            }
        }
        // A stream can change its output surface dimensions while the viewer itself stays the same size.
        var stage = GetPrivateField<RemoteViewport>(viewer, "stage");
        root.UpdateLayout();
        var stageSize = new Size(stage.ActualWidth, stage.ActualHeight);
        var originalSize = new Size(scaledPanel.Width, scaledPanel.Height);
        double resizedWidth = Math.Floor(scaledPanel.ActualWidth * .7);
        double resizedHeight = Math.Floor(scaledPanel.ActualHeight * .7);
        if (resizedWidth <= 0 || resizedHeight <= 0)
            throw new InvalidOperationException("The scaled video surface has no layout size.");
        scaledPanel.Width = resizedWidth;
        scaledPanel.Height = resizedHeight;
        root.Measure(new Size(root.Width, root.Height));
        root.Arrange(new Rect(0, 0, root.Width, root.Height));
        root.UpdateLayout();
        var clip = CheckPictureMask(viewer, seamless: false);
        var layer = GetPrivateField<Grid>(viewer, "pictureLayer");
        var origin = scaledPanel.TransformToVisual(layer).TransformPoint(new Point(0, 0));
        var expected = ViewerCornerMaskGeometry.ForPicture(scaledPanel.ActualWidth, scaledPanel.ActualHeight, 640, 360,
            ViewerPictureSize.Fit, root.XamlRoot!.RasterizationScale, false)!.Value;
        if (stageSize != new Size(stage.ActualWidth, stage.ActualHeight) ||
            Math.Abs(clip.Right - origin.X - expected.Right) > .51 || Math.Abs(clip.Bottom - origin.Y - expected.Bottom) > .51)
            throw new InvalidOperationException("The video mask kept stale bounds after the surface resized in a fixed viewport.");
        scaledPanel.Width = originalSize.Width;
        scaledPanel.Height = originalSize.Height;
        Console.WriteLine("PASS resized app video surface updated its mask without resizing the viewer.");
        long decodedBefore = GetPrivateField<long>(viewer, "decodedFrames");
        scalingFilter.SelectedIndex = 0;
        await UntilAsync(() => scaledPanel.Visibility == Visibility.Collapsed, "automatic scaling restore");
        await UntilAsync(() => GetPrivateField<long>(viewer, "decodedFrames") > decodedBefore, "decoded frame after automatic scaling restore");
        var restored = CheckPictureMask(viewer, seamless: false);
        if (restored.Right - restored.Left <= resizedWidth)
            throw new InvalidOperationException("Automatic SDR retained the smaller swap chain mask.");
        var decodedBitmap = GetPrivateField<WriteableBitmap?>(viewer, "decodedBitmap");
        int imageWidth = GetPrivateField<int>(viewer, "imageWidth");
        int imageHeight = GetPrivateField<int>(viewer, "imageHeight");
        string diagnostics = GetPrivateField<TextBlock>(viewer, "diagnostics").Text;
        bool presented = Elements<Image>(root).Any(image => image.Source is WriteableBitmap { PixelWidth: 640 });
        if (!source.IsEnabled || !presented || decodedBitmap?.PixelWidth != 640 || imageWidth != 640 || imageHeight != 360 ||
            scaledPanel.Visibility != Visibility.Collapsed || GetPrivateField<bool>(viewer, "scalingUnavailable"))
            throw new InvalidOperationException($"Automatic SDR playback state was inconsistent: source={source.IsEnabled}, bitmap={decodedBitmap?.PixelWidth}x{decodedBitmap?.PixelHeight}, " +
                $"image={imageWidth}x{imageHeight}, presented={presented}, panel={scaledPanel.Visibility}, unavailable={GetPrivateField<bool>(viewer, "scalingUnavailable")}, diagnostics={diagnostics}");
        Console.WriteLine("PASS nearest and high-quality cubic scaling across Fit, Fill and Actual pixels; automatic scaling restored.");
    }

    private static async Task CheckCatalogTransitionsAsync(string output, string state, string encoder)
    {
        using var identity = HostIdentity.CreateEphemeral();
        string transitionState = Path.Combine(state, "catalog-transitions");
        Directory.CreateDirectory(transitionState);
        var viewer = new ViewerWindow(new ViewerClient(identity, Path.Combine(transitionState, "hosts.dpapi"), encoder), false, transitionState);
        var outbound = Channel.CreateUnbounded<WireMessage>();
        using var syntheticSession = new CancellationTokenSource();
        SetPrivateField(viewer, "outbound", outbound);
        SetPrivateField(viewer, "session", syntheticSession);
        try
        {
            var root = (Grid)viewer.Content;
            root.RequestedTheme = ElementTheme.Dark;
            var sources = Elements<ComboBox>(root).Single(box => AutomationProperties.GetName(box) == "Stream source");
            var first = new RemoteWindow(17, "Quarterly plan", "Editor", "org.example.editor", 640, 360);
            var second = new RemoteWindow(18, "Scratchpad", "Editor", "org.example.editor", 640, 360);
            var appCatalog = Catalog(new SourceChoice(SourceKind.Window, first.Id), [first, second]);
            var sharing = GetPrivateField<ToggleSwitch>(viewer, "receiveClipboard");
            var images = GetPrivateField<ToggleSwitch>(viewer, "includeClipboardImages");
            ApplyCatalog(viewer, appCatalog with { Clipboard = 2 });
            if (images.Visibility != Visibility.Collapsed || sharing.IsOn || images.IsOn)
                throw new InvalidOperationException("Clipboard images must require an explicit sharing preference.");
            sharing.IsOn = true;
            if (images.Visibility != Visibility.Visible)
                throw new InvalidOperationException("An image-capable host must expose the Include images switch.");
            images.IsOn = true;
            ApplyCatalog(viewer, appCatalog with { Clipboard = 1 });
            if (images.Visibility != Visibility.Collapsed || !sharing.IsEnabled)
                throw new InvalidOperationException("Text-only hosts must keep text sharing available.");
            SetPrivateField(viewer, "latestCatalog", appCatalog with { Clipboard = 2, Locked = true });
            ApplyCatalog(viewer, appCatalog with { Clipboard = 2 });
            if (images.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("A pending host lock must suppress image sharing immediately.");
            SetPrivateField(viewer, "latestCatalog", null);
            sharing.IsOn = false;
            images.IsOn = false;
            ApplyCatalog(viewer, appCatalog);
            var selected = SelectedSource(sources);
            if (selected.Source != new SourceChoice(SourceKind.Window, first.Id) || selected.Title != "Editor: Quarterly plan")
                throw new InvalidOperationException("The synthetic app and window title were not selected as expected.");

            var tilesPanel = GetPrivateField<StackPanel>(viewer, "previewItems");
            string LeftTile() => AutomationProperties.GetName((Button)tilesPanel.Children[0]);
            var desktopCatalog = Catalog(new SourceChoice(SourceKind.Desktop), [first, second]);
            ApplyCatalog(viewer, desktopCatalog with { FocusedWindowID = second.Id });
            if (!LeftTile().Contains("Scratchpad", StringComparison.Ordinal))
                throw new InvalidOperationException("The host's focused window did not move to the left.");
            ApplyCatalog(viewer, Catalog(new SourceChoice(SourceKind.Window, first.Id), [first, second]));
            if (!LeftTile().Contains("Scratchpad", StringComparison.Ordinal))
                throw new InvalidOperationException("Losing host window focus reordered the last focused app.");
            SetPrivateField(viewer, "pointerOverPreviews", true);
            ApplyCatalog(viewer, desktopCatalog with { FocusedWindowID = first.Id });
            if (!LeftTile().Contains("Scratchpad", StringComparison.Ordinal))
                throw new InvalidOperationException("Host focus moved a tile during pointer selection.");
            SetPrivateField(viewer, "pointerOverPreviews", false);
            ApplyCatalog(viewer, desktopCatalog with { FocusedWindowID = first.Id });
            if (!LeftTile().Contains("Quarterly plan", StringComparison.Ordinal))
                throw new InvalidOperationException("Focus order failed to update after pointer selection ended.");
            ApplyCatalog(viewer, Catalog(new SourceChoice(SourceKind.Window, first.Id), [first, second]));
            await CheckHighPrecisionViewerAsync(viewer);
            await CheckHdrPresenterRecoveryAsync(viewer);
            var samplePicture = SetSyntheticPicture(viewer);
            InvokePrivate(viewer, "UpdatePictureLayout");
            byte[] firstPreview = await EncodeJpegAsync(samplePicture);
            byte[] secondPreview = await EncodeJpegAsync(CreateSyntheticPicture(1));
            InvokePrivate(viewer, "AcceptWindowPreview", new RemoteImage("17", firstPreview));
            InvokePrivate(viewer, "AcceptWindowPreview", new RemoteImage("18", secondPreview));
            var previewTiles = (System.Collections.IDictionary)GetPrivateField<object>(viewer, "previewTiles");
            object[] tileValues = previewTiles.Values.Cast<object>().ToArray();
            await UntilAsync(() => tileValues.Length == 2 && tileValues.All(tile =>
            {
                var image = PreviewTileProperty<Image>(tile, "Image");
                return PreviewTileProperty<bool>(tile, "HasThumbnail") &&
                    PreviewTileProperty<Button>(tile, "Button").Visibility == Visibility.Visible &&
                    image.Source is BitmapImage { PixelWidth: > 0, DecodePixelWidth: 160 };
            }), "two synthetic app previews");
            var previewLabels = tileValues.Select(tile =>
                (App: PreviewTileProperty<TextBlock>(tile, "AppLabel").Text,
                 Title: PreviewTileProperty<TextBlock>(tile, "Label").Text)).ToArray();
            if (previewLabels.Length != 2 || previewLabels.Any(labels => labels.App != "Editor") ||
                !previewLabels.Any(labels => labels.Title == "Quarterly plan") || !previewLabels.Any(labels => labels.Title == "Scratchpad"))
                throw new InvalidOperationException("Preview tiles did not show both the app name and window title.");
            InvokePrivate(viewer, "AcceptRemoteIcon", new RemoteImage("org.example.editor", await CreateSyntheticEditorIconAsync()));
            await UntilAsync(() => tileValues.All(tile => PreviewTileProperty<Image>(tile, "AppIcon").Source is BitmapImage { PixelWidth: > 0, DecodePixelWidth: 64 }),
                "synthetic app icons");
            var appIcons = GetPrivateField<ToggleSwitch>(viewer, "useAppIcons");
            if (appIcons.IsOn || tileValues.Any(tile => PreviewTileProperty<Image>(tile, "Image").Visibility != Visibility.Visible))
                throw new InvalidOperationException("A new viewer did not default to window thumbnails.");
            await RenderAsync(root, 820, 550, Path.Combine(output, "synthetic-window-previews.png"));
            appIcons.IsOn = false;
            if (tileValues.Any(tile => PreviewTileProperty<Image>(tile, "Image").Visibility != Visibility.Visible ||
                PreviewTileProperty<Image>(tile, "AppIcon").Visibility != Visibility.Visible) ||
                ViewerPreferences.Load(Path.Combine(transitionState, "preferences.dpapi")).UseAppIconsInWindowSwitcher != appIcons.IsOn)
                throw new InvalidOperationException("Thumbnail preview mode did not restore thumbnails and persist the icon preference.");
            await RenderAsync(root, 820, 550, Path.Combine(output, "synthetic-window-previews-normal.png"));
            appIcons.IsOn = true;
            if (tileValues.Any(tile => PreviewTileProperty<Image>(tile, "Image").Visibility != Visibility.Collapsed ||
                PreviewTileProperty<Image>(tile, "AppIcon").Visibility != Visibility.Visible) ||
                ViewerPreferences.Load(Path.Combine(transitionState, "preferences.dpapi")).UseAppIconsInWindowSwitcher != appIcons.IsOn)
                throw new InvalidOperationException("Icon-only preview mode did not restore and persist the app icon preference.");
            await RenderAsync(root, 820, 550, Path.Combine(output, "synthetic-window-previews-icons.png"));
            CheckPictureMask(viewer, seamless: false);
            // Exercise the HDR panel's layout even when the test output is SDR.
            var hdrPanel = GetPrivateField<SwapChainPanel>(viewer, "hdrPanel");
            hdrPanel.Visibility = Visibility.Visible;
            root.UpdateLayout();
            CheckPictureMask(viewer, seamless: false);
            hdrPanel.Visibility = Visibility.Collapsed;
            root.UpdateLayout();
            CheckPictureMask(viewer, seamless: false);
            ApplyCatalog(viewer, Catalog(new SourceChoice(SourceKind.Window, first.Id), [second]));
            CheckPictureMask(viewer, seamless: false);
            ApplyCatalog(viewer, Catalog(new SourceChoice(SourceKind.Window, second.Id), [first, second]));
            SetSyntheticPicture(viewer);
            InvokePrivate(viewer, "UpdatePictureLayout");
            root.UpdateLayout();
            CheckPictureMask(viewer, seamless: false);
            ApplyCatalog(viewer, appCatalog);
            SetSyntheticPicture(viewer);
            InvokePrivate(viewer, "UpdatePictureLayout");
            root.UpdateLayout();
            CheckPictureMask(viewer, seamless: false);

            var headerStyle = GetPrivateField<RadioButtons>(viewer, "seamlessHeaderStyle");
            var showIcon = GetPrivateField<ToggleSwitch>(viewer, "showStreamingIcon");
            headerStyle.SelectedIndex = 1;
            showIcon.IsOn = true;
            viewer.ToggleSeamlessMode();
            var titleStrip = GetPrivateField<Border>(viewer, "seamlessTitleStrip");
            var titleText = GetPrivateField<TextBlock>(viewer, "seamlessTitle");
            if (titleStrip.Visibility != Visibility.Visible ||
                !titleText.Text.Contains("Editor", StringComparison.Ordinal) ||
                !titleText.Text.Contains("Quarterly plan", StringComparison.Ordinal))
                throw new InvalidOperationException("The app and window title strip did not show both synthetic labels.");
            const int captionWidth = 640, captionHeight = 360;
            var captionPixels = ArrayPool<byte>.Shared.Rent(captionWidth * captionHeight * 4);
            Array.Clear(captionPixels, 0, captionWidth * captionHeight * 4);
            var expectedCaption = global::Windows.UI.Color.FromArgb(255, 218, 230, 244);
            for (int y = 0; y < 8; y++)
            for (int x = 0; x < captionWidth; x++)
            {
                int pixel = ((captionHeight - 1 - y) * captionWidth + x) * 4;
                captionPixels[pixel] = expectedCaption.B;
                captionPixels[pixel + 1] = expectedCaption.G;
                captionPixels[pixel + 2] = expectedCaption.R;
                captionPixels[pixel + 3] = 255;
            }
            using (var frame = new ViewerVideoFrame(captionPixels, bgra: new(captionWidth, captionHeight)))
                InvokePrivate(viewer, "ObserveFrameColors", frame);
            if (titleStrip.Background is not SolidColorBrush appColorBrush || appColorBrush.Color != expectedCaption ||
                titleText.Foreground is not SolidColorBrush titleInk || titleInk.Color.R != 0 || titleInk.Color.G != 0 || titleInk.Color.B != 0)
                throw new InvalidOperationException("The synthetic light video band did not produce the expected app-color title strip and readable text.");
            InvokePrivate(viewer, "SetSeamlessCommandsVisible", false);
            await RenderAsync(root, 800, 450, Path.Combine(output, "synthetic-title-strip.png"));
            CheckPictureMask(viewer, seamless: true);
            AssertNoCustomWindowRegion(viewer);
            showIcon.IsOn = false;
            InvokePrivate(viewer, "SetSeamlessCommandsVisible", false);
            var idleMenu = GetPrivateField<Border>(viewer, "seamlessMenuSurface");
            if (idleMenu.Opacity != 1 || !idleMenu.IsHitTestVisible ||
                GetPrivateField<Button>(viewer, "seamlessMenuButton").Content is not FontIcon)
                throw new InvalidOperationException("The title strip must keep its streaming controls menu available at rest.");
            viewer.RevealSeamlessCommands();
            await RenderAsync(root, 800, 450, Path.Combine(output, "synthetic-title-strip-controls.png"));
            var hoverButton = GetPrivateField<Button>(viewer, "seamlessMenuButton");
            hoverButton.ApplyTemplate();
            SetPrivateField(viewer, "seamlessChromeHovered", true);
            try
            {
                VisualStateManager.GoToState(hoverButton, "PointerOver", false);
                await RenderAsync(root, 800, 450, Path.Combine(output, "synthetic-title-strip-hover.png"));
            }
            finally
            {
                VisualStateManager.GoToState(hoverButton, "Normal", false);
                SetPrivateField(viewer, "seamlessChromeHovered", false);
            }
            CheckTitleStripHover(viewer, root);
            await CheckSeamlessMenuAsync(viewer, root, output);
            var commandSurface = GetPrivateField<Border>(viewer, "seamlessCommandSurface");
            var menuSurface = GetPrivateField<Border>(viewer, "seamlessMenuSurface");
            var windowCommands = GetPrivateField<StackPanel>(viewer, "seamlessWindowCommands");
            var commandBounds = commandSurface.TransformToVisual(root).TransformBounds(new Rect(0, 0, commandSurface.ActualWidth, commandSurface.ActualHeight));
            var stripBounds = titleStrip.TransformToVisual(root).TransformBounds(new Rect(0, 0, titleStrip.ActualWidth, titleStrip.ActualHeight));
            if (windowCommands.Children.Count != 3 || commandBounds.Bottom > stripBounds.Bottom + .1 || commandBounds.Left < stripBounds.Width / 2 ||
                commandSurface.Background is not null || menuSurface.Background is not null || commandSurface.BorderThickness != new Thickness(0) ||
                menuSurface.BorderThickness != new Thickness(0) || titleStrip.BorderThickness != new Thickness(0))
                throw new InvalidOperationException($"Compact title strip controls: {commandBounds}, strip: {stripBounds}, " +
                    $"buttons: {windowCommands.Children.Count}, matched colors: {ReferenceEquals(commandSurface.Background, appColorBrush)}/{ReferenceEquals(menuSurface.Background, appColorBrush)}.");
            var seamlessSection = GetPrivateField<Expander>(viewer, "seamlessCommandsSection");
            if (seamlessSection.Visibility != Visibility.Visible || !seamlessSection.IsExpanded ||
                seamlessSection.Content is not StackPanel seamlessActions ||
                !new[] { "Return to viewer", "Minimize viewer", "Restore viewer", "Close viewer", "Host menus", "Host text size", "Clipboard", "Transfer files" }
                    .All(label => Children<Button>(seamlessActions).Any(button => ButtonLabel(button) == label ||
                        label == "Restore viewer" && ButtonLabel(button) == "Maximize viewer")) ||
                !Children<ComboBox>(seamlessActions).Any(box => AutomationProperties.GetName(box) == "Window controls" && box.Items.Count == 4) ||
                !Children<ToggleSwitch>(seamlessActions).Any(toggle => AutomationProperties.GetName(toggle) == "Show Sill icon"))
                throw new InvalidOperationException("The main viewer flyout did not expose the seamless commands and appearance settings.");
            var windowControls = Children<ComboBox>(seamlessActions).Single(box => AutomationProperties.GetName(box) == "Window controls");
            var returnButton = Children<Button>(seamlessActions).Single(button => ButtonLabel(button) == "Return to viewer");
            if (AutomationProperties.GetAcceleratorKey(returnButton) != "Ctrl+F6" || !returnButton.IsTabStop || !returnButton.IsEnabled)
                throw new InvalidOperationException("Returning to the viewer must expose its shortcut and a keyboard-accessible action.");
            windowControls.SelectedIndex = 2;
            if (headerStyle.SelectedIndex != 2) throw new InvalidOperationException("The seamless window control selector did not update the saved style.");
            headerStyle.SelectedIndex = 1;
            if (windowControls.SelectedIndex != 1) throw new InvalidOperationException("The seamless window control selector did not follow the saved style.");
            var darkCaption = global::Windows.UI.Color.FromArgb(255, 32, 36, 49);
            var nextPixels = ArrayPool<byte>.Shared.Rent(captionWidth * captionHeight * 4);
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(nextPixels.AsSpan(0, captionWidth * captionHeight * 4))
                .Fill(0xff202431);
            using (var frame = new ViewerVideoFrame(nextPixels, bgra: new(captionWidth, captionHeight)))
                InvokePrivate(viewer, "ObserveFrameColors", frame);
            if (GetPrivateField<Border[]>(viewer, "cornerPatches").Any(
                patch => patch.Background is not SolidColorBrush brush || brush.Color != darkCaption))
                throw new InvalidOperationException("The corner fill did not update from the next frame.");
            viewer.RevealSeamlessCommands();
            await RenderAsync(root, 800, 450, Path.Combine(output, "synthetic-title-strip-controls-dark.png"));
            if (titleStrip.Background is not SolidColorBrush darkFill || darkFill.Color != darkCaption ||
                commandSurface.Background is not null || menuSurface.Background is not null ||
                titleText.Foreground is not SolidColorBrush whiteInk || whiteInk.Color != Microsoft.UI.Colors.White)
                throw new InvalidOperationException("The dark sampled title strip did not apply its color and readable foreground.");
            var corners = GetPrivateField<Border[]>(viewer, "cornerPatches");
            headerStyle.SelectedIndex = 2;
            if (titleStrip.Background is not AcrylicBrush || corners.Take(2).Any(corner => corner.Background is not AcrylicBrush) ||
                corners.Skip(2).Any(corner => corner.Background is not SolidColorBrush fill || fill.Color != darkCaption))
                throw new InvalidOperationException("Glass did not share its material with the top corners and preserve the bottom fill.");
            viewer.RevealSeamlessCommands();
            await RenderAsync(root, 800, 450, Path.Combine(output, "synthetic-title-strip-glass.png"));
            CheckTitleStripHover(viewer, root);
            headerStyle.SelectedIndex = 3;
            if (Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported() &&
                (viewer.SystemBackdrop is not WindowMaterialBackdrop { Material: WindowMaterial.ThinAcrylic } || titleStrip.Background is not null ||
                 corners.Take(2).Any(corner => corner.Background is not null)))
                throw new InvalidOperationException("Acrylic did not expose the native Thin Acrylic backdrop in the strip and top corners.");
            await Task.Delay(200);
            await RenderAsync(root, 800, 450, Path.Combine(output, "synthetic-title-strip-acrylic.png"));
            headerStyle.SelectedIndex = 0;
            if (viewer.SystemBackdrop is not WindowMaterialBackdrop { Material: WindowMaterial.Mica } ||
                corners.Any(corner => corner.Background is not SolidColorBrush fill || fill.Color != darkCaption))
                throw new InvalidOperationException("Returning to floating controls did not restore Mica and the corner fills.");
            showIcon.IsOn = false;
            InvokePrivate(viewer, "SetSeamlessCommandsVisible", false);
            await RenderAsync(root, 800, 450, Path.Combine(output, "synthetic-floating-idle.png"));
            CheckPictureMask(viewer, seamless: true);
            viewer.RevealSeamlessCommands();
            await RenderAsync(root, 800, 450, Path.Combine(output, "synthetic-floating-controls.png"));
            var glow = GetPrivateField<Grid>(viewer, "seamlessBackdrop");
            if (!viewer.ProbeSeamlessBlur() ||
                Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementChildVisual(glow.Children[0]) is not Microsoft.UI.Composition.SpriteVisual { Brush: Microsoft.UI.Composition.CompositionMaskBrush })
                throw new InvalidOperationException("The local compositor did not create the feathered backdrop blur.");
            if (commandSurface.TransformToVisual(root).TransformPoint(new Point(0, 0)).X <=
                menuSurface.TransformToVisual(root).TransformPoint(new Point(menuSurface.ActualWidth, 0)).X ||
                menuSurface.Opacity != 1 || glow.Opacity != 1)
                throw new InvalidOperationException("The revealed menu and window controls did not render as separate surfaces.");
            viewer.AppWindow.Resize(new global::Windows.Graphics.SizeInt32(680, 430));
            await Task.Delay(130);
            AssertNoCustomWindowRegion(viewer);
            CheckSeamlessClientInput(viewer);
            InvokePrivate(viewer, "SetSeamlessCommandsVisible", false);
            if (commandSurface.IsHitTestVisible || menuSurface.IsHitTestVisible)
                throw new InvalidOperationException("Hidden seamless controls intercepted remote pointer input.");

            var renamed = new RemoteWindow(17, "Quarterly plan updated", "Editor", "org.example.editor", 640, 360);
            ApplyCatalog(viewer, Catalog(new SourceChoice(SourceKind.Window, renamed.Id),
                [renamed, new RemoteWindow(18, "Scratchpad", "Editor", "org.example.editor")]));
            await Task.Delay(80);
            selected = SelectedSource(sources);
            if (!IsSeamless(viewer) || selected.Source.Id != renamed.Id || selected.Title != "Editor: Quarterly plan updated")
                throw new InvalidOperationException("Renaming a window or refreshing its list exited seamless mode or lost the active selection.");

            var omitted = new RemoteWindow(18, "Scratchpad", "Editor", "org.example.editor");
            ApplyCatalog(viewer, Catalog(new SourceChoice(SourceKind.Window, renamed.Id), [omitted]));
            await Task.Delay(80);
            selected = SelectedSource(sources);
            if (!IsSeamless(viewer) || selected.Source.Id != renamed.Id || selected.Title != "Editor: Quarterly plan updated")
                throw new InvalidOperationException("The active window lost its last known app and title when omitted from the refreshed list.");

            var many = Enumerable.Range(1000, 300)
                .Select(id => new RemoteWindow((uint)id, $"Document {id}", "Editor", "org.example.editor")).ToArray();
            const uint beyondLimit = 1299;
            ApplyCatalog(viewer, Catalog(new SourceChoice(SourceKind.Window, beyondLimit), many));
            await Task.Delay(80);
            selected = SelectedSource(sources);
            int rowCount = ((System.Collections.IEnumerable)sources.ItemsSource!).Cast<object>().Count();
            if (!IsSeamless(viewer) || selected.Source.Id != beyondLimit || selected.Title != "Editor: Document 1299" || rowCount != many.Length + 2)
                throw new InvalidOperationException("The full window list lost a source or the active window metadata.");

            const uint unseenWindow = 4000;
            ApplyCatalog(viewer, Catalog(new SourceChoice(SourceKind.Window, unseenWindow), many));
            await Task.Delay(80);
            selected = SelectedSource(sources);
            if (!IsSeamless(viewer) || selected.Source.Id != unseenWindow || selected.Title != "Current window")
                throw new InvalidOperationException("A window absent from the refreshed list did not use the current-window fallback label.");

            var activeWindow = Catalog(new SourceChoice(SourceKind.Window, renamed.Id), [renamed]);
            var pausedWindow = Catalog(new SourceChoice(SourceKind.None), [renamed]);
            ApplyCatalog(viewer, activeWindow);
            string captionBeforePause = viewer.Title;
            SetSyntheticPicture(viewer);
            ApplyCatalog(viewer, pausedWindow);
            if (!IsSeamless(viewer) || viewer.Title != captionBeforePause ||
                GetPrivateField<int>(viewer, "imageWidth") != 0 || GetPrivateField<Image>(viewer, "picture").Source is not null)
                throw new InvalidOperationException("A temporary empty source should clear the picture and retain the seamless frame.");
            ApplyCatalog(viewer, activeWindow);
            if (!IsSeamless(viewer) || viewer.Title != captionBeforePause)
                throw new InvalidOperationException("Resuming the listed window forced the viewer out of seamless mode.");
            ApplyCatalog(viewer, pausedWindow);
            await Task.Delay(1200);
            InvokePrivate(viewer, "PresentLatestFrame");
            ApplyCatalog(viewer, pausedWindow);
            if (!IsSeamless(viewer) || GetPrivateField<int>(viewer, "imageWidth") != 0 ||
                GetPrivateField<Image>(viewer, "picture").Source is not null ||
                (bool)typeof(ViewerWindow).GetProperty("CanControl", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)! ||
                GetPrivateField<TextBlock>(viewer, "emptyTitle").Text != "Waiting for the window")
                throw new InvalidOperationException("A long capture pause lost the seamless waiting state or retained picture input.");
            var returnFromPause = GetPrivateField<Button>(viewer, "returnFromPause");
            if (returnFromPause.Visibility != Visibility.Visible || !((StackPanel)returnFromPause.Parent).IsHitTestVisible)
                throw new InvalidOperationException("Returning from paused seamless mode requires an accessible on-screen action.");
            var pauseBackground = root.Background;
            root.Background = new SolidColorBrush(AppAppearance.Neutral(root.ActualTheme));
            try { await RenderAsync(root, 820, 550, Path.Combine(output, "seamless-capture-paused.png")); }
            finally { root.Background = pauseBackground; }
            Invoke(returnFromPause);
            if (IsSeamless(viewer)) throw new InvalidOperationException("Exit seamless mode was unavailable during capture recovery.");
            if (returnFromPause.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Paused action remained in the regular viewer.");
            ApplyCatalog(viewer, activeWindow);
            viewer.ToggleSeamlessMode();
            ApplyCatalog(viewer, pausedWindow);
            var sourceMenu = (MenuFlyout)GetPrivateField<Button>(viewer, "sourceCommands").Flyout;
            InvokePrivate(viewer, "PopulateSourceActions", sourceMenu);
            var stopViewing = SourceMenuItem(sourceMenu, "Stop viewing");
            if (!stopViewing.IsEnabled) throw new InvalidOperationException("Stop viewing is unavailable during capture recovery.");
            DrainCommands(outbound);
            InvokeSourceMenuItem(stopViewing);
            if (IsSeamless(viewer)) throw new InvalidOperationException("Stopping a paused capture did not restore the regular viewer.");
            AssertSourceCommand(outbound, new(SourceKind.None));
            ApplyCatalog(viewer, activeWindow);
            viewer.ToggleSeamlessMode();
            ApplyCatalog(viewer, pausedWindow);
            ApplyCatalog(viewer, pausedWindow with { Windows = [] });
            if (IsSeamless(viewer)) throw new InvalidOperationException("Removing the paused window did not restore the regular viewer.");
            ApplyCatalog(viewer, activeWindow);
            viewer.ToggleSeamlessMode();
            ApplyCatalog(viewer, pausedWindow);
            ApplyCatalog(viewer, activeWindow with { OffConsole = true });
            if (IsSeamless(viewer) || sources.IsEnabled || GetPrivateField<int>(viewer, "imageWidth") != 0 ||
                GetPrivateField<TextBlock>(viewer, "emptyTitle").Text != "User switched")
                throw new InvalidOperationException("A user switch left the previous viewer session accessible.");
            ApplyCatalog(viewer, activeWindow);
            viewer.ToggleSeamlessMode();
            ApplyCatalog(viewer, pausedWindow);
            ApplyCatalog(viewer, pausedWindow with { Locked = true });
            if (IsSeamless(viewer) || GetPrivateField<int>(viewer, "imageWidth") != 0)
                throw new InvalidOperationException("Locking the host during capture recovery must immediately restore the regular viewer.");
            ApplyCatalog(viewer, activeWindow);
            viewer.ToggleSeamlessMode();
            SetSyntheticPicture(viewer);
            ApplyCatalog(viewer, Catalog(new SourceChoice(SourceKind.Desktop), []));
            AssertNoCustomWindowRegion(viewer);
            if (IsSeamless(viewer) || sources.SelectedItem is null ||
                SelectedSource(sources).Source.Kind != SourceKind.Desktop ||
                GetPrivateField<Image>(viewer, "picture").Source is not null || GetPrivateField<int>(viewer, "imageWidth") != 0)
                throw new InvalidOperationException("Selecting the desktop did not exit seamless mode and clear the previous picture.");
            ApplyCatalog(viewer, Catalog(new SourceChoice(SourceKind.None), []));
            if (SelectedSource(sources).Source.Kind != SourceKind.None || GetPrivateField<int>(viewer, "imageWidth") != 0)
                throw new InvalidOperationException("Selecting no source did not clear the picture.");

            ApplyCatalog(viewer, Catalog(new SourceChoice(SourceKind.Window, first.Id), [first]));
            SetSyntheticPicture(viewer);
            viewer.ToggleSeamlessMode();
            ApplyCatalog(viewer, Catalog(new SourceChoice(SourceKind.Window, first.Id), [first], locked: true));
            if (IsSeamless(viewer) || sources.IsEnabled || GetPrivateField<int>(viewer, "imageWidth") != 0 ||
                GetPrivateField<TextBlock>(viewer, "emptyTitle").Text != "Host locked")
                throw new InvalidOperationException("Locking the host did not restore viewer controls and clear the picture.");

            InvokePrivate(viewer, "ClearView");
            if (GetPrivateField<object?>(viewer, "currentCatalog") is not null || sources.ItemsSource is not null || sources.IsEnabled ||
                GetPrivateField<TextBlock>(viewer, "emptyTitle").Text != "No stream")
                throw new InvalidOperationException("Disconnect did not reset the viewer to its no-stream state.");
            Console.WriteLine("PASS offscreen window rename, list updates, omitted metadata retention, complete window list and unseen-window fallback.");
            Console.WriteLine("PASS offscreen video reset on desktop and none selection, host lock and disconnect.");
            Console.WriteLine("PASS long seamless capture recovery, cleared picture input, explicit stop, removed window and off-console exits.");
            Console.WriteLine("PASS title strip, acrylic and floating controls using synthetic Editor and Quarterly plan labels.");
        }
        finally
        {
            SetPrivateField(viewer, "session", null);
            outbound.Writer.TryComplete();
            SetPrivateField(viewer, "outbound", null);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewer.Closed += (_, _) => closed.TrySetResult();
            viewer.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(12));
        }
    }

    private static RemoteCatalog Catalog(SourceChoice active, RemoteWindow[] windows, bool locked = false)
    {
        using var document = JsonDocument.Parse(Wire.Encode(active.ToWire()));
        return new("Synthetic Mac", windows, locked, 2, document.RootElement.Clone(), DesktopDisplay: 1,
            DesktopDisplayNames: ["Primary", "Secondary"]);
    }

    private static void ApplyCatalog(ViewerWindow viewer, RemoteCatalog catalog)
        => InvokePrivate(viewer, "UpdateCatalog", catalog);

    private static T PreviewTileProperty<T>(object tile, string name)
    {
        var property = tile.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new MissingMemberException(tile.GetType().Name, name);
        if (property.PropertyType != typeof(T))
            throw new InvalidOperationException($"Preview tile property {name} has type {property.PropertyType.Name}, expected {typeof(T).Name}.");
        return (T)property.GetValue(tile)!;
    }

    private static (string Title, SourceChoice Source) SelectedSource(ComboBox sources)
    {
        var selected = sources.SelectedItem ?? throw new InvalidOperationException("The source selector has no active row.");
        var type = selected.GetType();
        string title = (string)(type.GetProperty("Title")?.GetValue(selected) ?? throw new InvalidOperationException("Source title is missing."));
        var source = (SourceChoice)(type.GetProperty("Source")?.GetValue(selected) ?? throw new InvalidOperationException("Source value is missing."));
        return (title, source);
    }

    private static bool IsSeamless(ViewerWindow viewer) => GetPrivateField<bool>(viewer, "isSeamless");

    private static void AssertNoCustomWindowRegion(ViewerWindow viewer)
    {
        nint region = CreateRectRgn(0, 0, 0, 0);
        try
        {
            int kind = GetWindowRgn(WinRT.Interop.WindowNative.GetWindowHandle(viewer), region);
            if (kind != 0)
                throw new InvalidOperationException("The viewer applied a custom region that can expose the native frame rim.");
        }
        finally { _ = DeleteObject(region); }
    }

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowRgn(nint window, nint region);
    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint handle);

    private static bool IsPreviewButton(Button button)
    {
        string name = AutomationProperties.GetName(button);
        return name.StartsWith("View ", StringComparison.Ordinal) || name.StartsWith("Viewing ", StringComparison.Ordinal);
    }

    private static WriteableBitmap SetSyntheticPicture(ViewerWindow viewer)
    {
        var bitmap = CreateSyntheticPicture();
        InvokePrivate(viewer, "SetSdrPicture", bitmap);
        SetPrivateField(viewer, "imageWidth", 640);
        SetPrivateField(viewer, "imageHeight", 360);
        GetPrivateField<StackPanel>(viewer, "empty").Visibility = Visibility.Collapsed;
        return bitmap;
    }

    private static WriteableBitmap CreateSyntheticPicture(int variant = 0)
    {
        var bitmap = new WriteableBitmap(640, 360);
        byte[] pixels = new byte[640 * 360 * 4];
        for (int y = 0; y < 360; y++)
        for (int x = 0; x < 640; x++)
        {
            int offset = (y * 640 + x) * 4;
            pixels[offset] = (byte)(variant == 0 ? 40 + x * 160 / 640 : 190 - y * 120 / 360);
            pixels[offset + 1] = (byte)(variant == 0 ? 35 + y * 155 / 360 : 45 + x * 120 / 640);
            pixels[offset + 2] = (byte)(variant == 0 ? 60 + (x + y) * 120 / 1000 : 55 + y * 120 / 360);
            pixels[offset + 3] = 255;
        }
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels, 0, pixels.Length);
        bitmap.Invalidate();
        return bitmap;
    }

    private static async Task<byte[]> EncodeJpegAsync(WriteableBitmap bitmap)
    {
        byte[] pixels;
        using (var source = bitmap.PixelBuffer.AsStream())
        {
            source.Position = 0;
            pixels = new byte[source.Length];
            source.ReadExactly(pixels);
        }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth,
            (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var reader = new DataReader(stream);
        await reader.LoadAsync((uint)stream.Size);
        byte[] result = new byte[(int)stream.Size];
        reader.ReadBytes(result);
        reader.DetachStream();
        return result;
    }

    private static async Task<byte[]> CreateSyntheticEditorIconAsync()
    {
        const int size = 48, left = 3, top = 3, right = 45, bottom = 45, radius = 9;
        byte[] pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            int dx = x < left + radius ? left + radius - x : x >= right - radius ? x - (right - radius - 1) : 0;
            int dy = y < top + radius ? top + radius - y : y >= bottom - radius ? y - (bottom - radius - 1) : 0;
            if (x < left || x >= right || y < top || y >= bottom || dx * dx + dy * dy > radius * radius) continue;

            byte blue = 232, green = 112, red = 52;
            if (x is >= 13 and <= 34 && y is >= 8 and <= 40)
            {
                blue = 250; green = 250; red = 252;
                if (x >= 29 && y <= 15) { blue = 208; green = 224; red = 250; }
                if (x is >= 18 and <= 29 && (y is >= 21 and <= 22 or >= 27 and <= 28 or >= 33 and <= 34))
                { blue = 194; green = 112; red = 52; }
            }
            int offset = (y * size + x) * 4;
            pixels[offset] = blue;
            pixels[offset + 1] = green;
            pixels[offset + 2] = red;
            pixels[offset + 3] = 255;
        }

        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, size, size, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var reader = new DataReader(stream);
        await reader.LoadAsync((uint)stream.Size);
        byte[] result = new byte[(int)stream.Size];
        reader.ReadBytes(result);
        reader.DetachStream();
        return result;
    }

    private static void CheckOpeningLayout(Grid root, ElementTheme theme)
    {
        var content = Elements<StackPanel>(root).Single(panel => panel.MaxWidth == 650);
        var bounds = content.TransformToVisual(root).TransformBounds(new Rect(0, 0, content.ActualWidth, content.ActualHeight));
        double left = bounds.Left;
        double right = root.ActualWidth - bounds.Right;
        if (root.ActualWidth < 1 || content.ActualWidth < 1 || Math.Abs(left - right) > 2)
            throw new InvalidOperationException($"The landing content margins are uneven in {theme} mode.");
        var hero = Elements<Border>(root).Single(border => AutomationProperties.GetAutomationId(border) == "ComputersBanner");
        var bannerVisual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual((Grid)hero.Parent);
        if (bannerVisual.Clip is not Microsoft.UI.Composition.RectangleClip { TopLeftRadius.X: 17 } ||
            bannerVisual.BorderMode != Microsoft.UI.Composition.CompositionBorderMode.Soft)
            throw new InvalidOperationException("The opening banner must use one antialiased 17 DIP corner.");
        if (hero.BorderThickness != new Thickness(0))
            throw new InvalidOperationException("The opening card has an unexpected border stroke.");
        if (hero.BorderBrush is SolidColorBrush stroke)
        {
            byte minimum = Math.Min(stroke.Color.R, Math.Min(stroke.Color.G, stroke.Color.B));
            byte maximum = Math.Max(stroke.Color.R, Math.Max(stroke.Color.G, stroke.Color.B));
            if (maximum - minimum > 12)
                throw new InvalidOperationException("The opening card border stroke is not neutral.");
        }
        Console.WriteLine($"PASS centered landing margins and neutral opening stroke in {theme} mode.");
    }

    private static void CheckNativeDwmBorderAttribute(ViewerWindow viewer, bool immersive)
    {
        const int borderColorAttribute = 34;
        nint handle = WinRT.Interop.WindowNative.GetWindowHandle(viewer);
        int result = DwmGetWindowAttribute(handle, borderColorAttribute, out int actual, sizeof(int));
        if (result < 0)
        {
            Console.WriteLine($"SKIP DWM border readback: the attribute is unavailable (0x{result:X8}).");
            return;
        }
        int expected = AppAppearance.HighContrast ? unchecked((int)0xffffffff) : 0x003f3e3e;
        if (actual != expected)
            throw new InvalidOperationException($"DWM border readback did not match {(immersive ? "immersive" : "normal")} mode.");
        Console.WriteLine($"PASS DWM border readback for {(immersive ? "immersive" : "normal")} mode.");
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);

    private static void InvokeButton(Button button)
    {
        if (!button.IsEnabled) throw new InvalidOperationException($"Disabled button: {ButtonLabel(button)}");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static void InvokePrivate(object instance, string name, params object?[] arguments)
    {
        var method = instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(instance.GetType().Name, name);
        method.Invoke(instance, arguments);
    }

    private static T GetPrivateField<T>(object instance, string name)
    {
        var field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(instance.GetType().Name, name);
        return (T)field.GetValue(instance)!;
    }

    private static void SetPrivateField(object instance, string name, object? value)
    {
        var field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(instance.GetType().Name, name);
        field.SetValue(instance, value);
    }

    private static async Task CheckCursorAsync(Grid root, ViewerCallbacks callbacks, int width, int height,
        int hotspotX, int hotspotY, string png)
    {
        byte[] imageData = Convert.FromBase64String(png);
        byte[] payload = new byte[16 + imageData.Length];
        BinaryPrimitives.WriteSingleBigEndian(payload, hotspotX);
        BinaryPrimitives.WriteSingleBigEndian(payload.AsSpan(4), hotspotY);
        BinaryPrimitives.WriteSingleBigEndian(payload.AsSpan(8), width);
        BinaryPrimitives.WriteSingleBigEndian(payload.AsSpan(12), height);
        imageData.CopyTo(payload, 16);
        callbacks.Cursor!(ViewerCommands.Cursor(payload) ?? throw new InvalidDataException("Invalid test cursor."));
        await UntilAsync(() => Elements<Image>(root).Any(image =>
            image.Source is BitmapImage bitmap && bitmap.PixelWidth == width && bitmap.PixelHeight == height &&
            image.Parent is Canvas { Visibility: Visibility.Visible } && double.IsFinite(Canvas.GetLeft(image))), "host cursor shape");
    }

    private static IEnumerable<T> Children<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T value) yield return value;
        if (parent is ContentControl { Content: DependencyObject content })
            foreach (var child in Children<T>(content)) yield return child;
        else if (parent is Panel panel)
        {
            foreach (var item in panel.Children)
                foreach (var child in Children<T>(item)) yield return child;
        }
        else if (parent is Border { Child: { } element })
            foreach (var child in Children<T>(element)) yield return child;
    }

    // RenderTargetBitmap excludes the DWM backdrop. Use a neutral, opaque base for repository images.
    private static async Task RenderWithThemeBackgroundAsync(Grid root, int width, int height, string path)
    {
        var original = root.Background;
        root.Background = new SolidColorBrush(AppAppearance.Neutral(root.ActualTheme));
        try { await RenderAsync(root, width, height, path); }
        finally { root.Background = original; }
    }

    private static async Task RenderAsync(FrameworkElement target, int width, int height, string path)
    {
        target.Width = width;
        target.Height = height;
        target.Measure(new Size(width, height));
        target.Arrange(new Rect(0, 0, width, height));
        target.UpdateLayout();
        await Task.Delay(220);
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(target, width, height).AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        var pixels = (await bitmap.GetPixelsAsync()).ToArray();
        double rasterScale = target.XamlRoot?.RasterizationScale ?? (double)bitmap.PixelWidth / width;
        if (rasterScale <= 0 || Math.Abs(bitmap.PixelWidth - width * rasterScale) > 1 ||
            Math.Abs(bitmap.PixelHeight - height * rasterScale) > 1 ||
            pixels.Length != checked(bitmap.PixelWidth * bitmap.PixelHeight * 4) || pixels.Distinct().Take(32).Count() < 32)
            throw new InvalidDataException($"Empty or clipped render: {Path.GetFileName(path)} ({bitmap.PixelWidth}x{bitmap.PixelHeight}, layout {width}x{height} at {rasterScale:0.##}x).");
        using var file = File.Create(path);
        using var stream = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96 * rasterScale, 96 * rasterScale, pixels);
        await encoder.FlushAsync();
    }

    private static async Task RenderPresentedAsync(FrameworkElement target, string path)
    {
        target.UpdateLayout();
        await Task.Delay(220);
        if (target.ActualWidth <= 0 || target.ActualHeight <= 0)
            throw new InvalidDataException("The presented flyout has no layout size.");
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(target).AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        var pixels = (await bitmap.GetPixelsAsync()).ToArray();
        double scale = target.XamlRoot?.RasterizationScale ?? 1;
        if (Math.Abs(bitmap.PixelWidth - target.ActualWidth * scale) > 2 ||
            Math.Abs(bitmap.PixelHeight - target.ActualHeight * scale) > 2 ||
            pixels.Length != checked(bitmap.PixelWidth * bitmap.PixelHeight * 4) || pixels.Distinct().Take(32).Count() < 32)
            throw new InvalidDataException($"Empty or clipped render: {Path.GetFileName(path)} ({bitmap.PixelWidth}x{bitmap.PixelHeight}).");
        using var file = File.Create(path);
        using var stream = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96 * scale, 96 * scale, pixels);
        await encoder.FlushAsync();
    }

    private static async Task CheckRenderedTitleCenterAsync(string path, int layoutWidth)
    {
        using var file = File.OpenRead(path);
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        var pixels = data.DetachPixelData();
        double scale = (double)decoder.PixelWidth / layoutWidth;
        int minX = (int)decoder.PixelWidth, maxX = -1, count = 0;
        for (int y = (int)(5 * scale); y < (int)(23 * scale); y++)
        for (int x = (int)(60 * scale); x < (int)((layoutWidth - 60) * scale); x++)
        {
            int offset = checked((y * (int)decoder.PixelWidth + x) * 4);
            if (pixels[offset] >= 100 || pixels[offset + 1] >= 100 || pixels[offset + 2] >= 100) continue;
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); count++;
        }
        if (count < 10 || Math.Abs((minX + maxX + 1) / 2.0 - decoder.PixelWidth / 2.0) > 3 * scale)
            throw new InvalidOperationException($"The rendered narrow title is not centered: ink={minX}..{maxX}, width={decoder.PixelWidth}.");
    }
}


