using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private static PathIcon CreateHostMenuIcon() => new()
    {
        Width = 18, Height = 16,
        Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry),
            "F0 M3,1 H17 A2,2 0 0 1 19,3 V15 A2,2 0 0 1 17,17 H3 A2,2 0 0 1 1,15 V3 A2,2 0 0 1 3,1 Z " +
            "M3,2.5 H17 A0.5,0.5 0 0 1 17.5,3 V15 A0.5,0.5 0 0 1 17,15.5 H3 A0.5,0.5 0 0 1 2.5,15 V3 A0.5,0.5 0 0 1 3,2.5 Z " +
            "M2.5,5 H17.5 V6.5 H2.5 Z M5,9 H8 V10.5 H5 Z M10,9 H15 V10.5 H10 Z M5,12 H15 V13.5 H5 Z")
    };

    private static bool SupportsDirectDisplaySelection(RemoteCatalog catalog) =>
        catalog.EffectiveMacFeatures?.IsWindowsHost ?? MacCompatibility.IsWindowsCatalog(catalog);

    private static string DisplayName(RemoteCatalog catalog, int number)
    {
        string fallback = catalog.DesktopVirtual == number ? "Virtual desktop" : $"Display {number}";
        string name = catalog.DesktopDisplayNames is { } names && number <= names.Length
            ? Networking.PairingManager.CleanLabel(names[number - 1], fallback) : fallback;
        return catalog.DesktopVirtual == number && !name.Contains("virtual", StringComparison.OrdinalIgnoreCase)
            ? $"{name} (virtual desktop)" : name;
    }

    private static string DesktopActionLabel(RemoteCatalog catalog)
    {
        if (SourceChoice.Parse(catalog.Active)?.Kind != SourceKind.Desktop) return "Show desktop";
        int count = Math.Clamp(catalog.DesktopDisplays ?? 1, 1, 64);
        int current = Math.Clamp(catalog.DesktopDisplay ?? 1, 1, count);
        return count > 1 ? $"Next display: {DisplayName(catalog, current % count + 1)}" : $"Viewing {DisplayName(catalog, current)}";
    }

    private void UpdateDesktopButton(bool available)
    {
        var catalog = currentCatalog;
        desktopButton.IsEnabled = available && catalog is not null &&
            (SourceChoice.Parse(catalog.Active)?.Kind != SourceKind.Desktop || (catalog.DesktopDisplays ?? 1) > 1);
        string label = catalog is null ? "Show desktop" : DesktopActionLabel(catalog);
        AutomationProperties.SetName(desktopButton, label);
        ToolTipService.SetToolTip(desktopButton, label);
        AutomationProperties.SetHelpText(desktopButton, catalog is not null && SupportsDirectDisplaySelection(catalog)
            ? "Right-click to choose a display." : "Switch to the desktop, then cycle through the host's displays.");
    }

    private void SwitchDesktop()
    {
        if (locked || outbound is null || currentCatalog is not { } catalog || !desktopButton.IsEnabled) return;
        if (SourceChoice.Parse(catalog.Active)?.Kind != SourceKind.Desktop)
        {
            RequestSource(new(SourceKind.Desktop));
            return;
        }
        if ((catalog.DesktopDisplays ?? 1) < 2) return;
        ReleaseInput();
        if (!Queue(MessageKind.NextDisplay, [], true)) return;
        ResetPicture();
        ShowEmpty("Opening display", "Waiting for the host to stream the next display.");
    }
}
