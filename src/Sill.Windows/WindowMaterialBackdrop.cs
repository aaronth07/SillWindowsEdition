using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Sill.Windows;

internal sealed class WindowMaterialBackdrop(Window window, WindowMaterial material) : SystemBackdrop
{
    private ISystemBackdropControllerWithTargets? controller;
    private SystemBackdropConfiguration? configuration;
    internal WindowMaterial Material { get; } = material;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        base.OnTargetConnected(target, root);
        configuration = new SystemBackdropConfiguration { IsInputActive = true };
        UpdateTheme(root);
        window.Activated += OnActivated;
        controller = Material switch
        {
            WindowMaterial.ThinAcrylic => new DesktopAcrylicController { Kind = DesktopAcrylicKind.Thin },
            WindowMaterial.Acrylic => new DesktopAcrylicController(),
            WindowMaterial.MicaAlt => new MicaController { Kind = MicaKind.BaseAlt },
            _ => new MicaController()
        };
        controller.SetSystemBackdropConfiguration(configuration);
        UpdateAcrylicContrast();
        controller.AddSystemBackdropTarget(target);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        window.Activated -= OnActivated;
        controller?.RemoveSystemBackdropTarget(target);
        controller?.Dispose();
        controller = null;
        configuration = null;
        base.OnTargetDisconnected(target);
    }

    // The controller owns its configuration. A queued notification can arrive after the old material is detached.
    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot root)
        => UpdateTheme(root);

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (configuration is not null)
            configuration.IsInputActive = args.WindowActivationState != WindowActivationState.Deactivated;
    }

    private void UpdateTheme(XamlRoot root)
    {
        if (configuration is null) return;
        configuration.Theme = (root.Content as FrameworkElement)?.ActualTheme switch
        {
            ElementTheme.Light => SystemBackdropTheme.Light,
            ElementTheme.Dark => SystemBackdropTheme.Dark,
            _ => SystemBackdropTheme.Default
        };
        UpdateAcrylicContrast();
    }

    private void UpdateAcrylicContrast()
    {
        if (Material != WindowMaterial.ThinAcrylic || controller is not DesktopAcrylicController acrylic) return;
        if (configuration?.Theme is not (SystemBackdropTheme.Dark or SystemBackdropTheme.Light))
        {
            acrylic.ResetProperties();
            return;
        }
        // Preserve label contrast when the window behind uses the opposite theme.
        bool light = configuration.Theme == SystemBackdropTheme.Light;
        acrylic.TintColor = AppAppearance.Neutral(light ? ElementTheme.Light : ElementTheme.Dark);
        acrylic.TintOpacity = light ? .38f : .32f;
        acrylic.LuminosityOpacity = .75f;
        acrylic.FallbackColor = acrylic.TintColor;
    }
}
