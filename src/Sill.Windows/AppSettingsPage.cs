using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Sill.Windows;

internal sealed class AppSettingsPage : Grid
{
    private readonly AppPreferencesStore store;
    private readonly StartupRegistration startup = new();
    private readonly InfoBar feedback = new() { IsClosable = true, Severity = InfoBarSeverity.Warning };
    private readonly NavigationView navigation = new()
    {
        PaneDisplayMode = NavigationViewPaneDisplayMode.Top,
        IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
        IsSettingsVisible = false,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        ContentTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection
        {
            new Microsoft.UI.Xaml.Media.Animation.EntranceThemeTransition { FromHorizontalOffset = 0, FromVerticalOffset = 6 }
        }
    };
    private readonly List<Action<AppPreferences>> refresh = [];
    private readonly DispatcherTimer sliderTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly Dictionary<Slider, Func<AppPreferences, AppPreferences>> pendingSliderEdits = [];
    private bool updating;

    internal AppSettingsPage(AppPreferencesStore store, Action back, Func<StackPanel> playback)
    {
        this.store = store;
        sliderTimer.Tick += (_, _) => FlushSliderEdit();
        Unloaded += (_, _) => FlushSliderEdit();
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var heading = new Grid { ColumnSpacing = 12, Margin = new Thickness(24, 12, 24, 8) };
        heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var backButton = new Button { Content = new SymbolIcon(Symbol.Back), Width = 40, Height = 40,
            VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(backButton, "Back");
        ToolTipService.SetToolTip(backButton, "Back");
        void GoBack() { FlushSliderEdit(); back(); }
        backButton.Click += (_, _) => GoBack();
        KeyDown += (_, args) =>
        {
            if (args.Key != global::Windows.System.VirtualKey.Escape || args.Handled ||
                XamlRoot is null || VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Count != 0) return;
            args.Handled = true;
            GoBack();
        };
        heading.Children.Add(backButton);
        var title = new TextBlock { Text = "App settings", FontSize = 29, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        title.VerticalAlignment = VerticalAlignment.Center;
        title.TextWrapping = TextWrapping.Wrap;
        SetColumn(title, 1);
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        heading.Children.Add(title);
        Children.Add(heading);

        feedback.Margin = new Thickness(24, 0, 24, 8);
        SetRow(feedback, 1);
        Children.Add(feedback);

        AddPage("General", Symbol.Setting, BuildGeneral());
        AddPage("Appearance", Symbol.Pictures, BuildAppearance());
        var streamPage = Page();
        streamPage.Children.Add(playback());
        AddPage("Playback", Symbol.Video, streamPage);
        AddPage("About", Symbol.Help, BuildAbout());
        navigation.SelectionChanged += (_, args) =>
        {
            if (args.SelectedItem is NavigationViewItem { Tag: ScrollViewer page }) navigation.Content = page;
            AppAppearance.ApplyTypography(this, store.Current);
        };
        SelectTab(0);
        SetRow(navigation, 2);
        Children.Add(navigation);
        Loaded += (_, _) => Refresh();
    }

    internal void SelectTab(int index)
    {
        var item = (NavigationViewItem)navigation.MenuItems[index];
        navigation.SelectedItem = item;
        navigation.Content = item.Tag;
    }

    internal void Refresh()
    {
        updating = true;
        try
        {
            foreach (var apply in refresh) apply(store.Current);
            if (store.Error is { } error) Report(error);
            else if (Equals(feedback.Title, "App settings could not be saved")) feedback.IsOpen = false;
            AppAppearance.ApplyTypography(this, store.Current);
        }
        finally { updating = false; }
    }

    private StackPanel BuildGeneral()
    {
        var content = Page();
        content.Children.Add(Section("App behavior"));
        var launch = new ToggleSwitch { Header = "Launch at sign-in" };
        const string startupHelp = "Sill starts in the Windows notification area when you sign in.";
        var startupNote = Note(startupHelp);
        var useThisCopy = new Button { Content = "Use this copy", Visibility = Visibility.Collapsed };
        SettingsControls.Describe(useThisCopy, "Replace the registered copy of Sill with this one at sign-in.");
        var startupRow = SettingsControls.Preference(launch, startupNote);
        SetColumn(useThisCopy, 1);
        startupRow.Children.Add(useThisCopy);
        StartupSnapshot displayed = default;
        void ReadStartup()
        {
            useThisCopy.Visibility = Visibility.Collapsed;
            launch.Visibility = Visibility.Visible;
            try
            {
                displayed = startup.Inspect();
                launch.IsOn = displayed.State == StartupRegistrationState.CurrentExecutable;
                launch.IsEnabled = displayed.State is StartupRegistrationState.Disabled or StartupRegistrationState.CurrentExecutable;
                startupNote.Text = displayed.State switch
                {
                    StartupRegistrationState.OtherCopy => "Another copy of Sill is registered.",
                    StartupRegistrationState.OtherCommand => "A different command uses Sill’s startup entry.",
                    StartupRegistrationState.BlockedByWindows => "Windows has disabled startup. Check Startup apps in Windows Settings.",
                    _ => startupHelp
                };
                if (displayed.State == StartupRegistrationState.OtherCopy)
                {
                    launch.Visibility = Visibility.Collapsed;
                    startupRow.Visibility = Visibility.Visible;
                    useThisCopy.Visibility = Visibility.Visible;
                }
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                launch.IsOn = false;
                launch.IsEnabled = false;
                startupNote.Text = "Windows did not allow Sill to read its startup registration.";
            }
        }
        refresh.Add(_ => ReadStartup());
        void ChangeStartup(Action change)
        {
            if (updating) return;
            try
            {
                change();
                if (Equals(feedback.Title, "Startup setting unavailable")) feedback.IsOpen = false;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException
                or InvalidOperationException or WaitHandleCannotBeOpenedException)
            {
                Report("Windows could not change launch at sign-in. Check the Startup apps page in Windows Settings.", "Startup setting unavailable");
            }
            Refresh();
        }
        launch.Toggled += (_, _) => ChangeStartup(() => startup.SetEnabled(launch.IsOn));
        useThisCopy.Click += (_, _) => ChangeStartup(() => startup.UseThisCopy(displayed));
        content.Children.Add(Card(startupRow));
        var close = new ToggleSwitch { Header = "Keep Sill in the tray when I close the viewer" };
        close.Toggled += (_, _) => Save(p => p with { CloseToTray = close.IsOn });
        refresh.Add(p => close.IsOn = p.CloseToTray);
        content.Children.Add(Card(SettingsControls.Preference(close,
            Note("Turn this off to quit Sill and stop hosting when you close the viewer."))));
        var compatibility = new ToggleSwitch { Header = "Detect Mac compatibility features automatically" };
        compatibility.Toggled += (_, _) => Save(p => p with { AutoMacCompatibility = compatibility.IsOn });
        refresh.Add(p => compatibility.IsOn = p.AutoMacCompatibility);
        content.Children.Add(Card(SettingsControls.Preference(compatibility,
            Note("Checks available Mac features. Each computer can use its own compatibility settings."))));
        return content;
    }

    private StackPanel BuildAppearance()
    {
        var page = Page();
        page.Children.Add(Section("Window"));
        var material = Choose("Background", new[] { "Mica", "Mica Alt", "Acrylic", "Solid", "Thin acrylic" },
            p => (int)p.Material, (p, i) => p with { Material = (WindowMaterial)i });
        SettingsControls.Describe(material, "Mica uses your wallpaper colors. Acrylic blurs the windows behind Sill. Solid uses the theme color.");
        var windowFields = new StackPanel { Spacing = 10 };
        windowFields.Children.Add(material);
        var materialNote = Note("");
        windowFields.Children.Add(materialNote);
        var foreground = SettingsControls.Slider("Window tint opacity", 0, 100, 5,
            "Increase the tint to make text easier to read over a bright or busy background.");
        windowFields.Children.Add(SettingsControls.WithValue(foreground, value => $"{value:0}%"));
        page.Children.Add(Card(windowFields));
        foreground.ValueChanged += (_, args) => QueueSliderEdit(foreground, p => p with { WindowOpacity = (int)args.NewValue });
        refresh.Add(p =>
        {
            foreground.Value = Math.Round(p.ForegroundAlpha * 100);
            foreground.IsEnabled = p.Material != WindowMaterial.Solid && !AppAppearance.HighContrast;
            materialNote.Text = p.Material switch
            {
                WindowMaterial.Mica => "Uses your wallpaper color behind the window.",
                WindowMaterial.MicaAlt => "Uses a stronger wallpaper tint for more contrast.",
                WindowMaterial.Acrylic => "Blurs the desktop and windows behind Sill.",
                WindowMaterial.ThinAcrylic => "Uses a lighter acrylic with more of the desktop visible.",
                _ => "Fills the window with a solid theme color."
            };
            if (AppAppearance.HighContrast) materialNote.Text = "Windows contrast theme colors are active.";
        });
        page.Children.Add(BuildAppearancePreview());
        page.Children.Add(Section("Surfaces"));
        page.Children.Add(SurfaceOptions("Home banner", p => p.BannerStyle, (p, v) => p with { Banner = v }));
        page.Children.Add(SurfaceOptions("Cards", p => p.PanelStyle, (p, v) => p with { Panels = v }));
        page.Children.Add(SurfaceOptions("Menus and flyouts", p => p.MenuStyle, (p, v) => p with { Menus = v }));
        page.Children.Add(SurfaceOptions("Accent buttons", p => p.AccentStyle, (p, v) => p with { Accent = v }));
        var picker = new ColorPicker
        {
            IsAlphaEnabled = false, IsAlphaSliderVisible = false, IsMoreButtonVisible = false,
            IsColorChannelTextInputVisible = false
        };
        AutomationProperties.SetName(picker, "Luminous acrylic tint");
        SettingsControls.Describe(picker, "Choose the tint shared by all surfaces set to Luminous acrylic.");
        // Apply the chosen color on demand instead of writing settings for every picker movement.
        var applyTint = new Button { Content = "Apply tint" };
        applyTint.Click += (_, _) => Save(p => p with { AcrylicTint = AppAppearance.Rgb(picker.Color) });
        var tintFields = new StackPanel { Spacing = 8 };
        tintFields.Children.Add(picker);
        tintFields.Children.Add(applyTint);
        var tint = new Expander { Header = "Luminous acrylic tint", Content = tintFields, HorizontalAlignment = HorizontalAlignment.Stretch };
        refresh.Add(p =>
        {
            tint.Visibility = p.BannerStyle.Blend == SurfaceBlend.LuminousAcrylic || p.PanelStyle.Blend == SurfaceBlend.LuminousAcrylic ||
                p.AccentStyle.Blend == SurfaceBlend.LuminousAcrylic || p.MenuStyle.Blend == SurfaceBlend.LuminousAcrylic
                ? Visibility.Visible : Visibility.Collapsed;
            picker.Color = AppAppearance.Tint(p.AcrylicTint);
        });
        page.Children.Add(tint);
        page.Children.Add(Section("Text"));
        var textFields = new StackPanel { Spacing = 10 };
        var font = Choose("Font", AppAppearance.Fonts, AppAppearance.FontIndex,
            (p, i) => i <= (int)InterfaceFont.System
                ? p with { Font = (InterfaceFont)i, InstalledFont = null }
                : p with { Font = InterfaceFont.Small, InstalledFont = AppAppearance.Fonts[i] });
        font.IsEditable = true;
        font.IsTextSearchEnabled = true;
        font.TextSubmitted += (_, args) =>
        {
            args.Handled = true;
            int index = AppAppearance.FindFont(args.Text);
            if (index < 0) index = AppAppearance.FontIndex(store.Current);
            font.SelectedIndex = index;
            font.Text = AppAppearance.Fonts[index];
        };
        SettingsControls.Describe(font, "Choose an installed font or type its family name and press Enter.");
        textFields.Children.Add(font);
        var size = SettingsControls.Slider("Text size", 85, 150, help: "Resize text in Sill. Use the viewer’s text size control to change the remote picture.");
        refresh.Add(p => size.Value = p.TextSize);
        size.ValueChanged += (_, args) => QueueSliderEdit(size, p => p with { TextSize = (int)Math.Round(args.NewValue) });
        textFields.Children.Add(SettingsControls.WithValue(size, value => $"{value:0}%"));
        page.Children.Add(Card(textFields));
        var reset = new Button { Content = "Reset appearance" };
        reset.Click += (_, _) => Save(p => p with { Material = WindowMaterial.Mica, Foreground = ForegroundOpacity.Clear,
            Banner = null, Panels = null, Accent = null, Menus = null, AcrylicTint = 0x163C59,
            Font = InterfaceFont.Small, InstalledFont = null, TextSize = 100, WindowOpacity = null });
        page.Children.Add(reset);
        return page;
    }

    private Border BuildAppearancePreview()
    {
        var sample = new Button { Content = "Connect", IsTabStop = false, IsHitTestVisible = false,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        AutomationProperties.SetAccessibilityView(sample, AccessibilityView.Raw);
        var bannerTitle = new TextBlock { Text = "Sill", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var bannerDetail = new TextBlock { Text = "Remote apps and desktops", TextWrapping = TextWrapping.Wrap };
        var gradient = AppAppearance.BannerGradient();
        var banner = new Border { Background = gradient, Padding = new(16),
            Child = new StackPanel { Spacing = 4, Children = { bannerTitle, bannerDetail } } };
        var bannerMaterial = new Border();
        var bannerLayers = AppAppearance.RoundSurface(new Grid { Children = { bannerMaterial, banner } }, 8);
        var example = new Grid { ColumnSpacing = 12 };
        example.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        example.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var name = Note("Example computer");
        name.VerticalAlignment = VerticalAlignment.Center;
        example.Children.Add(name);
        SetColumn(sample, 1);
        example.Children.Add(sample);
        var card = Card(example);
        var contents = new StackPanel { Spacing = 8, Children = { Section("Preview"), bannerLayers, card } };
        var preview = new Border { Child = contents };
        void Apply()
        {
            var settings = store.Current;
            AppAppearance.ApplyAccent(sample, settings);
            bannerTitle.Foreground = bannerDetail.Foreground = AppAppearance.ApplyBanner(bannerMaterial, gradient, settings);
        }
        refresh.Add(_ => Apply());
        preview.ActualThemeChanged += (_, _) => Apply();
        return preview;
    }

    private StackPanel BuildAbout()
    {
        var page = Page();
        var title = Section("Sill for Windows");
        title.FontSize = 24;
        var details = new StackPanel { Spacing = 12, Children = {
            title, Note($"Version {AppInstance.DisplayVersion}"),
            Note("Share Windows apps and desktops with paired devices, or view another computer running Sill."),
            new HyperlinkButton { Content = "Upstream Sill and protocol", HorizontalAlignment = HorizontalAlignment.Left,
                NavigateUri = new Uri("https://github.com/Saffsanity/sill") },
            Note("Apache License 2.0. Third-party notices are included with the release.") } };
        page.Children.Add(Card(details));
        return page;
    }

    private Border Card(UIElement content)
    {
        var card = new Border { Child = content, Padding = new(16), CornerRadius = new(8),
            BorderThickness = new(1), Style = (Style)Application.Current.Resources["HostSettingsCard"] };
        refresh.Add(p => AppAppearance.ApplySurface(card, p));
        card.ActualThemeChanged += (_, _) => AppAppearance.ApplySurface(card, store.Current);
        return card;
    }

    private Expander SurfaceOptions(string label, Func<AppPreferences, SurfaceAppearance> read, Func<AppPreferences, SurfaceAppearance, AppPreferences> set)
    {
        var fields = new StackPanel { Spacing = 8 };
        var choice = Choose("Blend type", new[] { "Original", "Show window background", "Color overlay", "Acrylic", "Thin acrylic", "Luminous acrylic" },
            p => (int)read(p).Blend, (p, i) => set(p, read(p) with { Blend = (SurfaceBlend)i }));
        AutomationProperties.SetName(choice, label + " blend type");
        SettingsControls.Describe(choice, "Keep the original color or blend it with the window background, an overlay or a blur.");
        fields.Children.Add(choice);
        var strength = SettingsControls.Slider("Blend amount", 0, 100, help: "Adjust the strength of the selected effect for this surface.");
        AutomationProperties.SetName(strength, label + " blend amount");
        fields.Children.Add(SettingsControls.WithValue(strength, value => $"{value:0}%"));
        var expander = new Expander
        {
            Header = label, Content = fields, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        strength.ValueChanged += (_, args) =>
        {
            QueueSliderEdit(strength, p => set(p, read(p) with { Amount = (int)Math.Round(args.NewValue) }));
        };
        var hint = Note("");
        fields.Children.Add(hint);
        refresh.Add(p =>
        {
            var mode = read(p);
            strength.Value = mode.Amount;
            strength.IsEnabled = mode.Blend != SurfaceBlend.Original;
            hint.Text = mode.Blend switch
            {
                SurfaceBlend.Backdrop => "Higher values let more of the window background show through.",
                SurfaceBlend.ColorOverlay => "Higher values keep more of the original surface color.",
                SurfaceBlend.Original => "Uses Sill’s default appearance.",
                _ => "Higher values make the acrylic more visible."
            };
        });
        return expander;
    }

    private ComboBox Choose(string label, string[] items, Func<AppPreferences, int> read,
        Func<AppPreferences, int, AppPreferences> set)
    {
        var choice = SettingsControls.DropDown(label, items);
        choice.SelectionChanged += (_, _) =>
        {
            int selection = choice.SelectedIndex;
            if (selection >= 0) Save(p => set(p, selection));
        };
        refresh.Add(p => choice.SelectedIndex = read(p));
        return choice;
    }

    private void AddPage(string label, Symbol icon, StackPanel content)
    {
        var layout = new Grid();
        content.HorizontalAlignment = HorizontalAlignment.Left;
        layout.SizeChanged += (_, args) => content.Width = Math.Clamp(args.NewSize.Width - 48, 0, 680);
        layout.Children.Add(content);
        var page = new ScrollViewer { Content = layout, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        navigation.MenuItems.Add(new NavigationViewItem { Content = label, Icon = new SymbolIcon(icon), Tag = page });
    }

    private void Save(Func<AppPreferences, AppPreferences> edit)
    {
        if (updating) return;
        store.Update(edit(TakeSliderEdits()));
        Refresh();
    }

    private void QueueSliderEdit(Slider slider, Func<AppPreferences, AppPreferences> edit)
    {
        if (updating) return;
        pendingSliderEdits[slider] = edit;
        sliderTimer.Stop();
        sliderTimer.Start();
    }

    private void FlushSliderEdit()
    {
        if (pendingSliderEdits.Count == 0) return;
        store.Update(TakeSliderEdits());
        Refresh();
    }

    private AppPreferences TakeSliderEdits()
    {
        sliderTimer.Stop();
        var next = pendingSliderEdits.Values.Aggregate(store.Current, (current, edit) => edit(current));
        pendingSliderEdits.Clear();
        return next;
    }

    private void Report(string message, string title = "App settings could not be saved")
    {
        feedback.Title = title;
        feedback.Message = message;
        feedback.IsOpen = true;
    }

    private static StackPanel Page() => new() { Spacing = 12, MaxWidth = 680, Margin = new Thickness(24, 16, 24, 26) };
    private static TextBlock Section(string title) => new() { Text = title, FontSize = 19,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 0) };
    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap,
        Style = (Style)Application.Current.Resources["ViewerSecondaryText"] };
}
