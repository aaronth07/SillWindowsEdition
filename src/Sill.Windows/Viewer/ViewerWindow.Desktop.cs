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
        Width = 16, Height = 16,
        Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry),
            "M2,0 H14 A2,2 0 0 1 16,2 V10 L15,9 V2 A1,1 0 0 0 14,1 H2 A1,1 0 0 0 1,2 " +
            "V12 A1,1 0 0 0 2,13 H8 V14 H2 A2,2 0 0 1 0,12 V2 A2,2 0 0 1 2,0 Z " +
            "M3.5,3 H12.5 A.5,.5 0 0 1 12.5,4 H3.5 A.5,.5 0 0 1 3.5,3 Z " +
            "M3.5,6 H7.5 A.5,.5 0 0 1 7.5,7 H3.5 A.5,.5 0 0 1 3.5,6 Z " +
            "M3.5,9 H7.5 A.5,.5 0 0 1 7.5,10 H3.5 A.5,.5 0 0 1 3.5,9 Z " +
            "M10,6.5 Q10,5.6 10.8,6.3 L15.8,12 Q16.4,12.8 15.4,12.8 L12.7,12.4 L10.8,15.6 Q10,16.5 10,15.4 Z")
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
        bool canChoose = catalog is { DesktopDisplays: > 1 } && SupportsDirectDisplaySelection(catalog);
        const string choose = "Right-click or press and hold to choose a display.";
        ToolTipService.SetToolTip(desktopButton, canChoose ? label + "\n" + choose : label);
        AutomationProperties.SetHelpText(desktopButton, canChoose ? choose : "Switch to the desktop, then cycle through the host's displays.");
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
