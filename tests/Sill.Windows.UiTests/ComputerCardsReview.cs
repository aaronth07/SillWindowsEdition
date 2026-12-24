using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Sill.Windows.Networking;
using Sill.Windows.Viewer;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    private static MenuFlyout PairedMenu(ViewerHostPicker picker)
    {
        var grid = GetPrivateField<Grid>(picker, "tiles");
        var menus = grid.Children.OfType<Button>().Select(b => b.ContextFlyout).OfType<MenuFlyout>().ToArray();
        if (menus.Length != 1 || menus[0].Items.Count != 2 ||
            menus[0].Items[0] is not MenuFlyoutItem { Text: "Connect" } ||
            menus[0].Items[1] is not MenuFlyoutItem { Text: "Forget pairing…" })
            throw new InvalidOperationException("Pairing actions should appear only on a known computer.");
        return menus[0];
    }

    private static void InvokeComputerAction(ViewerHostPicker picker, int index)
    {
        var item = (MenuFlyoutItem)PairedMenu(picker).Items[index];
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static async Task CheckComputerCardsAsync(ViewerWindow viewer, ViewerHostPicker picker, Grid root,
        AppPreferencesStore preferences, string state, string output)
    {
        var layout = GetPrivateField<Button>(picker, "layout");
        var grid = GetPrivateField<Grid>(picker, "tiles");
        var previews = GetPrivateField<ComputerPreviews>(viewer, "computerPreviews");
        var client = GetPrivateField<ViewerClient>(viewer, "client");
        string key = client.PairedDevice("example.invalid", 7455) ?? throw new InvalidOperationException("Missing fixture pairing.");
        bool HasPicture() => Children<Image>(grid).Any(i => i.Source is WriteableBitmap);
        PairedMenu(picker);
        using var picture = SampleDocument.Frame(0);
        previews.Remember(ViewerWindow.SampleComputerFrame(key, picture, SampleDocument.Width, SampleDocument.Height));
        SetPrivateField(picker, "nearby", new NearbyHost[]
        {
            new("Office laptop", "office.invalid", 7455), new("Home PC", "home.invalid", 7455)
        });
        picker.UpdateHosts();
        if (HasPicture()) throw new InvalidOperationException("List mode revealed a saved image.");
        InvokeButton(layout);
        await UntilAsync(() => preferences.Current.ComputerCards && AutomationProperties.GetName(layout) == "Show list",
            "switching to computer cards");
        await RenderWithThemeBackgroundAsync(root, 900, 700, Path.Combine(output, "computer-cards.png"));
        if (!HasPicture() || grid.ColumnDefinitions.Count != 3 || !new AppPreferencesStore(state).Current.ComputerCards)
            throw new InvalidOperationException("Expected a saved card layout, two fallback icons and a preview.");
        PairedMenu(picker);
        root.RequestedTheme = ElementTheme.Light;
        await Task.Delay(160);
        await RenderWithThemeBackgroundAsync(root, 372, 770, Path.Combine(output, "computer-cards-narrow.png"));
        if (grid.ColumnDefinitions.Count != 1) throw new InvalidOperationException("Computer cards did not adapt to a narrow view.");
        var available = new RemoteCatalog("Test computer", [], false, 1, default);
        var current = typeof(ViewerWindow).GetMethod("CurrentComputerPreview",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var host = new ViewerHost("example.invalid", 7455, "Test computer", true);
        foreach (bool disconnect in new[] { false, true })
        {
            var frame = ViewerWindow.SampleComputerFrame(key, picture, SampleDocument.Width, SampleDocument.Height);
            previews.Remember(frame);
            SetPrivateField(viewer, "previewDevice", key);
            SetPrivateField(viewer, "latestPreview", frame);
            InvokePrivate(viewer, "ReceiveCatalog", disconnect ? available with { OffConsole = true } : available with { Locked = true });
            InvokePrivate(viewer, "ReceiveCatalog", available);
            if (current.Invoke(viewer, [host]) is not null)
                throw new InvalidOperationException("A preview was available after a coalesced lock.");
            InvokePrivate(viewer, disconnect ? "FinishComputerPreview" : "ApplyComputerPreviewRevocation");
            if (previews.Find(key) is not null || new ComputerPreviews(state, [key]).Find(key) is not null ||
                GetPrivateField<ComputerPreview?>(viewer, "latestPreview") is not null)
                throw new InvalidOperationException("A coalesced lock left a preview in memory or storage.");
            if (!disconnect) InvokePrivate(viewer, "FinishComputerPreview");
        }
        SetPrivateField(viewer, "latestCatalog", null);
        previews.Remove(key);
        SetPrivateField(picker, "nearby", Array.Empty<NearbyHost>());
        picker.UpdateHosts();
        root.RequestedTheme = ElementTheme.Dark;
        await Task.Delay(160);
        await RenderWithThemeBackgroundAsync(root, 800, 600, Path.Combine(output, "computer-icon-card.png"));
        if (HasPicture()) throw new InvalidOperationException("An expired preview stayed on its card.");
        InvokeButton(layout);
        await UntilAsync(() => !preferences.Current.ComputerCards, "returning to the computer list");
        Console.WriteLine("PASS computer actions, responsive cards and list, preview fallback and saved layout.");
    }
}
