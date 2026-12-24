using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Sill.Windows;

internal static class AppAppearance
{
    private static readonly DependencyProperty BaseFontSizeProperty = DependencyProperty.RegisterAttached(
        "SillBaseFontSize", typeof(double), typeof(AppAppearance), new PropertyMetadata(double.NaN));
    private static readonly DependencyProperty BaseFontFamilyProperty = DependencyProperty.RegisterAttached(
        "SillBaseFontFamily", typeof(FontFamily), typeof(AppAppearance), new PropertyMetadata(null));

    internal static bool HighContrast => new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;

    // Give all layers of a surface one antialiased edge. A rounded XAML border
    // with a child can clip its background to a second, aliased contour.
    internal static T RoundSurface<T>(T surface, float radius) where T : FrameworkElement
    {
        void Update()
        {
            if (surface.XamlRoot is null) return;
            var visual = ElementCompositionPreview.GetElementVisual(surface);
            var clip = visual.Clip as Microsoft.UI.Composition.RectangleClip ?? visual.Compositor.CreateRectangleClip();
            clip.Right = (float)surface.ActualWidth;
            clip.Bottom = (float)surface.ActualHeight;
            clip.TopLeftRadius = clip.TopRightRadius = clip.BottomLeftRadius = clip.BottomRightRadius =
                new System.Numerics.Vector2(Math.Min(radius, Math.Min(clip.Right, clip.Bottom) / 2));
            visual.BorderMode = Microsoft.UI.Composition.CompositionBorderMode.Soft;
            visual.Clip = clip;
        }
        surface.Loaded += (_, _) => Update();
        surface.SizeChanged += (_, _) => Update();
        return surface;
    }
    internal static Color Neutral(ElementTheme theme) => theme == ElementTheme.Light ? Color.FromArgb(255, 248, 249, 251) : Color.FromArgb(255, 31, 33, 38);

    internal static void ApplyBackdrop(Window window, Panel root, AppPreferences settings)
    {
        bool highContrast = HighContrast;
        var material = settings.Material;
        bool acrylic = material is WindowMaterial.Acrylic or WindowMaterial.ThinAcrylic;
        bool solid = material == WindowMaterial.Solid ||
            !(acrylic ? DesktopAcrylicController.IsSupported() : MicaController.IsSupported());
        if (highContrast || solid) window.SystemBackdrop = null;
        else if (window.SystemBackdrop is not WindowMaterialBackdrop backdrop || backdrop.Material != material)
            window.SystemBackdrop = new WindowMaterialBackdrop(window, material);
        Color background = highContrast ? ResourceBrush(root, "SystemColorWindowColor").Color :
            WithAlpha(Neutral(root.ActualTheme), solid ? 1 : settings.ForegroundAlpha);
        if (root.Background is not SolidColorBrush brush || brush.Color != background)
            root.Background = new SolidColorBrush(background);
    }

    internal static Color Tint(uint rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    internal static uint Rgb(Color c) => (uint)((c.R << 16) | (c.G << 8) | c.B);
    private static Color WithAlpha(Color c, double opacity) => Color.FromArgb((byte)Math.Round(opacity * 255), c.R, c.G, c.B);

    internal static Color Mix(Color baseColor, Color tint, double amount) => Color.FromArgb(255,
        (byte)Math.Round(baseColor.R + (tint.R - baseColor.R) * amount),
        (byte)Math.Round(baseColor.G + (tint.G - baseColor.G) * amount),
        (byte)Math.Round(baseColor.B + (tint.B - baseColor.B) * amount));

    internal static bool IsAcrylic(SurfaceBlend blend) => blend is SurfaceBlend.Acrylic or SurfaceBlend.ThinAcrylic or SurfaceBlend.LuminousAcrylic;

    internal static LinearGradientBrush BannerGradient() => new()
    {
        StartPoint = new(0, 0), EndPoint = new(1, .65),
        GradientStops =
        {
            new GradientStop { Offset = 0, Color = Color.FromArgb(255, 24, 45, 83) },
            new GradientStop { Offset = 1, Color = Color.FromArgb(255, 20, 75, 94) }
        }
    };

    // The preview and the home screen use the same material under the same gradient.
    internal static SolidColorBrush ApplyBanner(Border material, Brush gradient, AppPreferences settings)
    {
        var appearance = settings.BannerStyle;
        bool contrast = HighContrast;
        var blend = contrast ? SurfaceBlend.Original : appearance.Blend;
        double amount = appearance.Amount / 100d;
        gradient.Opacity = contrast ? 0 : blend switch
        {
            SurfaceBlend.Original => 1,
            SurfaceBlend.ColorOverlay => amount,
            _ => 1 - amount
        };
        var color = Color.FromArgb(255, 22, 60, 89);
        material.Background = IsAcrylic(blend) && amount > 0
            ? Surface(material, appearance with { Amount = 100 }, settings.AcrylicTint, color) : null;
        var neutral = material.Background is AcrylicBrush acrylic ? acrylic.FallbackColor : Neutral(material.ActualTheme);
        return contrast ? ResourceBrush(material, "SystemColorWindowTextColor") :
            new SolidColorBrush(ReadableText(Mix(neutral, color, gradient.Opacity)));
    }

    internal static Brush? Surface(FrameworkElement owner, SurfaceAppearance appearance, uint luminous, Color color, bool popup = false)
    {
        var blend = appearance.Blend;
        if (blend == SurfaceBlend.Original || HighContrast) return null;
        double amount = appearance.Amount / 100d;
        Color neutral = Neutral(owner.ActualTheme);
        if (IsAcrylic(blend))
        {
            Color tint = blend == SurfaceBlend.LuminousAcrylic ? Tint(luminous) : neutral;
            double tintOpacity = blend switch { SurfaceBlend.LuminousAcrylic => .160, SurfaceBlend.ThinAcrylic => .05, _ => .16 };
            double luminosity = blend switch { SurfaceBlend.LuminousAcrylic => .011, SurfaceBlend.ThinAcrylic => .30, _ => .62 };
            if (popup)
            {
                tint = Mix(neutral, tint, amount);
                tintOpacity = 1 - amount * (1 - tintOpacity);
                luminosity = 1 - amount * (1 - luminosity);
            }
            return new AcrylicBrush { TintColor = tint, TintOpacity = tintOpacity, TintLuminosityOpacity = luminosity,
                Opacity = popup ? 1 : amount, FallbackColor = Mix(neutral, tint, blend == SurfaceBlend.LuminousAcrylic ? .28 : .2) };
        }
        if (popup)
            return new SolidColorBrush(blend == SurfaceBlend.Backdrop ? Mix(neutral, color, .30 * (1 - amount)) : Mix(neutral, color, amount));
        return new SolidColorBrush(WithAlpha(color, blend == SurfaceBlend.Backdrop ? 1 - amount : amount));
    }

    internal static void ApplySurface(Border target, AppPreferences settings)
    {
        bool light = target.ActualTheme == ElementTheme.Light;
        var brush = Surface(target, settings.PanelStyle, settings.AcrylicTint,
            light ? Color.FromArgb(255, 222, 228, 236) : Color.FromArgb(255, 60, 67, 78));
        if (brush is null) target.ClearValue(Border.BackgroundProperty); else target.Background = brush;
    }

    internal static void ApplyPanelButton(Button button, AppPreferences settings)
    {
        var matte = Neutral(button.ActualTheme);
        var fill = Surface(button, settings.PanelStyle, settings.AcrylicTint,
            Mix(matte, button.ActualTheme == ElementTheme.Light ? Colors.Black : Colors.White, .18));
        if (fill is null) button.ClearValue(Control.BackgroundProperty); else button.Background = fill;
    }

    internal static void ApplyAccent(Button button, AppPreferences settings)
    {
        Color neutral = Neutral(button.ActualTheme);
        var color = ResourceBrush(button, "AccentFillColorDefaultBrush").Color;
        var style = settings.AccentStyle;
        var fill = Surface(button, style, settings.AcrylicTint, color);
        if (fill is null)
        {
            button.ClearValue(Control.BackgroundProperty);
            button.ClearValue(Control.ForegroundProperty);
            return;
        }
        button.Background = fill;
        double alpha = style.Amount / 100d;
        var visible = IsAcrylic(style.Blend) ? Mix(neutral, ((AcrylicBrush)fill).FallbackColor, alpha) :
            Mix(neutral, color, style.Blend == SurfaceBlend.Backdrop ? 1 - alpha : alpha);
        button.Foreground = new SolidColorBrush(ReadableText(visible));
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte c) => c <= 10 ? c / 3294.6 : Math.Pow((c / 255d + .055) / 1.055, 2.4);
        return .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
    }

    internal static Color ReadableText(Color color) => Luminance(color) > .179 ? Colors.Black : Colors.White;

    // Custom Windows palettes can supply a dark Light2 value or a light Dark1.
    // Keep the system hue and only move an unreadable shade toward the text color of the theme.
    internal static Color ControlAccent(Color color, bool dark)
    {
        var target = dark ? Colors.White : Colors.Black;
        for (int step = 0; step < 20; step++)
        {
            Color candidate = step == 0 ? color : Mix(color, target, step / 20d);
            double luminance = Luminance(candidate);
            if (dark ? luminance >= .40 : luminance <= .145) return candidate;
        }
        return target;
    }

    internal static void ConfigureAccentResources(ResourceDictionary resources)
    {
        var settings = new UISettings();
        var dispatcher = resources.DispatcherQueue;
        var palette = new ResourceDictionary();
        var styles = resources.MergedDictionaries.FirstOrDefault(item => item.ContainsKey("PreviewSelectionOutlineStyle"));
        Action<Color> AddTheme(string name)
        {
            var theme = new ResourceDictionary();
            var fill = new SolidColorBrush();
            var hover = new SolidColorBrush { Opacity = .92 };
            var pressed = new SolidColorBrush { Opacity = .84 };
            foreach (var key in new[] { "AccentButtonBackground", "ToggleSwitchFillOn", "ToggleSwitchStrokeOn",
                "RadioButtonOuterEllipseCheckedFill", "RadioButtonOuterEllipseCheckedStroke",
                "SliderTrackValueFill", "SliderThumbBackground", "HyperlinkButtonForeground" })
            {
                theme[key] = fill;
                theme[key + "PointerOver"] = hover;
                theme[key + "Pressed"] = pressed;
            }
            theme["NavigationViewSelectionIndicatorForeground"] = fill;
            // The preview style resolves its own dictionary before the application palette.
            if (styles?.ThemeDictionaries[name] is ResourceDictionary previewTheme)
                previewTheme["PreviewSelectionBorderBrush"] = fill;
            theme["AccentFillColorDefaultBrush"] = fill;
            palette.ThemeDictionaries[name] = theme;
            return color => fill.Color = hover.Color = pressed.Color = color;
        }
        var dark = AddTheme("Dark");
        var light = AddTheme("Light");
        // Let the system contrast theme supply every control resource.
        palette.ThemeDictionaries["HighContrast"] = new ResourceDictionary();
        void Update()
        {
            dark(ControlAccent(settings.GetColorValue(UIColorType.AccentLight2), true));
            light(ControlAccent(settings.GetColorValue(UIColorType.AccentDark1), false));
        }
        Update();
        resources.MergedDictionaries.Add(palette);
        settings.ColorValuesChanged += (_, _) => dispatcher.TryEnqueue(Update);
    }

    internal static SolidColorBrush ResourceBrush(FrameworkElement owner, string key)
    {
        if (owner.Resources.TryGetValue(key, out var local) && local is SolidColorBrush brush) return brush;
        object? value = Application.Current.Resources.TryGetValue(key, out var resource) ? resource : null;
        return value as SolidColorBrush ?? new SolidColorBrush(value is Color color ? color : Neutral(owner.ActualTheme));
    }

    private static readonly Lazy<string[]> FontChoices = new(() =>
    {
        // Preserve the five saved enum positions and accept both localized and English names.
        var defaults = Enum.GetValues<InterfaceFont>().Select(font => FontName(font) ?? "Windows default");
        try
        {
            var installed = CanvasTextFormat.GetSystemFontFamilies(global::Windows.System.UserProfile.GlobalizationPreferences.Languages)
                .Concat(CanvasTextFormat.GetSystemFontFamilies(["en-US"]))
                .Where(name => AppPreferences.FamilyName(name) == name)
                .Order(StringComparer.CurrentCultureIgnoreCase);
            return defaults.Concat(installed).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or ArgumentException or
            NotSupportedException or TypeLoadException or DllNotFoundException or TypeInitializationException)
        {
            return defaults.ToArray();
        }
    });

    internal static string[] Fonts => FontChoices.Value;

    internal static int FindFont(string? text)
    {
        var requested = AppPreferences.FamilyName(text);
        return Array.FindIndex(Fonts, name => name.Equals(requested, StringComparison.OrdinalIgnoreCase));
    }

    internal static int FontIndex(AppPreferences settings)
    {
        if (settings.InstalledFont is null) return (int)settings.Font;
        int index = FindFont(settings.InstalledFont);
        return index >= 0 ? index : (int)InterfaceFont.Small;
    }

    private static string? FontName(InterfaceFont font) => font switch
    {
        InterfaceFont.Small => "Segoe UI Variable Small",
        InterfaceFont.Text => "Segoe UI Variable Text",
        InterfaceFont.Display => "Segoe UI Variable Display",
        InterfaceFont.Segoe => "Segoe UI",
        _ => null
    };

    internal static void ApplyTypography(FrameworkElement root, AppPreferences settings)
    {
        int index = FontIndex(settings);
        var name = index <= (int)InterfaceFont.System ? FontName((InterfaceFont)index) : Fonts[index];
        var family = name is null ? null : new FontFamily(name);
        double scale = settings.TextSize / 100d;

        void Visit(DependencyObject node)
        {
            // Walk app content. Native templates manage their own text and symbol fonts.
            if (node is IconElement or Image or SwapChainPanel) return;
            if (node is Control input)
            {
                var metrics = FontMetrics(input, input.FontFamily, input.FontSize);
                var target = family ?? metrics.Family;
                if (input.FontFamily.Source != target.Source) input.FontFamily = target;
                if (input.FontSize != metrics.Size * scale) input.FontSize = metrics.Size * scale;
            }
            else if (node is TextBlock text)
            {
                var metrics = FontMetrics(text, text.FontFamily, text.FontSize);
                var target = family ?? metrics.Family;
                if (text.FontFamily.Source != target.Source) text.FontFamily = target;
                if (text.FontSize != metrics.Size * scale) text.FontSize = metrics.Size * scale;
            }
            if (node is NavigationView navigation)
            {
                foreach (var item in navigation.MenuItems.OfType<FrameworkElement>()) Visit(item);
                if (navigation.Content is DependencyObject page) Visit(page);
            }
            else if (node is RadioButtons choices)
                foreach (var choice in choices.Items.OfType<FrameworkElement>()) Visit(choice);
            else if (node is Expander { Content: DependencyObject section }) Visit(section);
            else if (node is ContentControl { Content: DependencyObject content }) Visit(content);
            else if (node is Panel panel)
                foreach (var child in panel.Children) Visit(child);
            else if (node is Border { Child: { } child }) Visit(child);
            else if (node is ScrollViewer { Content: DependencyObject scrolled }) Visit(scrolled);
            else if (node is MenuFlyoutPresenter menu)
                foreach (var item in menu.Items.OfType<FrameworkElement>()) Visit(item);
        }

        Visit(root);
    }

    private static (FontFamily Family, double Size) FontMetrics(DependencyObject element, FontFamily family, double size)
    {
        if (element.GetValue(BaseFontSizeProperty) is double saved && double.IsFinite(saved))
            return ((FontFamily)element.GetValue(BaseFontFamilyProperty), saved);
        element.SetValue(BaseFontSizeProperty, size);
        element.SetValue(BaseFontFamilyProperty, family);
        return (family, size);
    }
}

