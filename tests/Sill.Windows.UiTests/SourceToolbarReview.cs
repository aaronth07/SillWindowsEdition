using System.Text.Json;
using System.Threading.Channels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using Windows.Foundation;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    private static async Task CheckSourceToolbarAsync(ViewerWindow viewer, Grid root, Channel<WireMessage> outbound,
        RemoteCatalog initial, string output)
    {
        var desktop = GetPrivateField<Button>(viewer, "desktopButton");
        var apps = GetPrivateField<Button>(viewer, "appsButton");
        var hostMenus = GetPrivateField<Button>(viewer, "hostCommandsButton");
        var disconnect = GetPrivateField<Button>(viewer, "endSession");
        var toolbar = GetPrivateField<Grid>(viewer, "viewingToolbar");
        var sources = GetPrivateField<ComboBox>(viewer, "sources");
        var preview = GetPrivateField<ToggleButton>(viewer, "previewToggle");
        var sourceActions = GetPrivateField<Button>(viewer, "sourceCommands");
        Require(AppAppearance.ReadableText(AppAppearance.ControlAccent(Microsoft.UI.Colors.Black, true)) == Microsoft.UI.Colors.Black &&
            AppAppearance.ReadableText(AppAppearance.ControlAccent(Microsoft.UI.Colors.White, false)) == Microsoft.UI.Colors.White,
            "Custom Windows accent colors must remain readable in each theme");
        Require(desktop.Parent == apps.Parent && Grid.GetColumn(desktop) == Grid.GetColumn(apps) + 1,
            "Desktop switching must sit beside the app drawer");
        Require(preview.Parent == sources.Parent && sourceActions.Parent == sources.Parent &&
            Grid.GetColumn(preview) < Grid.GetColumn(sources) && Grid.GetColumn(sourceActions) > Grid.GetColumn(sources),
            "Window previews must precede the source picker, with source actions beside it");
        var statusActions = GetPrivateField<StackPanel>(viewer, "statusActions");
        var statusButtons = statusActions.Children.OfType<Button>().ToArray();
        int settingsIndex = Array.IndexOf(statusButtons, GetPrivateField<Button>(viewer, "toolsButton"));
        Require(settingsIndex >= 0 && statusButtons.Skip(settingsIndex + 1).Take(2).Select(AutomationProperties.GetName)
            .SequenceEqual(["Picture in picture", "Full screen"]),
            "Viewer settings must immediately precede picture in picture and full screen");
        Require(hostMenus.Parent == toolbar && Grid.GetColumn(hostMenus) == Grid.GetColumn(disconnect) - 1 &&
            toolbar.Children.OfType<Border>().Any(item => Grid.GetColumn(item) == Grid.GetColumn(hostMenus) - 1) &&
            hostMenus.Content is PathIcon { Data: not null }, "Host menus must follow the divider immediately before Disconnect");
        Require(AutomationProperties.GetName(GetPrivateField<Button>(viewer, "toolsButton")) == "Viewer settings" &&
            AutomationProperties.GetName(GetPrivateField<Button>(viewer, "settingsButton")) == "Client settings",
            "Toolbar settings labels must match their destinations");
        var seamless = GetPrivateField<Button>(viewer, "seamlessButton");
        Require(AutomationProperties.GetName(seamless) == "Seamless app" &&
            Children<TextBlock>(seamless).Any(label => label.Text == "Seamless app" && label.Visibility == Visibility.Visible),
            "The wide viewer must show the seamless app label");

        var tiles = (System.Collections.IDictionary)GetPrivateField<object>(viewer, "previewTiles");
        var first = tiles[initial.Windows[0].Id]!;
        var second = tiles[initial.Windows[1].Id]!;
        var selected = PreviewTileProperty<Button>(first, "Button");
        var outline = PreviewTileProperty<Border>(first, "SelectionOutline");
        Require(PreviewTileProperty<PathIcon>(first, "WindowGlyph") is { Data: not null, Visibility: Visibility.Visible },
            "Windows without a thumbnail or app icon must have a visible window glyph");
        var otherOutline = PreviewTileProperty<Border>(second, "SelectionOutline");
        Require(outline.Visibility == Visibility.Visible && otherOutline.Visibility == Visibility.Collapsed &&
            outline.Child is null && !outline.IsHitTestVisible && outline.BorderThickness == new Thickness(2) &&
            AutomationProperties.GetItemStatus(selected) == "Currently viewing", "The selected app must use one accessible tile outline");
        var width = selected.ActualWidth;
        var height = selected.ActualHeight;
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        {
            root.RequestedTheme = theme;
            selected.ApplyTemplate();
            VisualStateManager.GoToState(selected, "PointerOver", false);
            await RenderAsync(root, 820, 550, Path.Combine(output, $"source-toolbar-{theme.ToString().ToLowerInvariant()}.png"));
            // A native backdrop is outside RenderTargetBitmap. Supply the theme's base color after theme propagation.
            root.Background = new SolidColorBrush(AppAppearance.Neutral(theme));
            await RenderAsync(root, 820, 550, Path.Combine(output, $"source-toolbar-{theme.ToString().ToLowerInvariant()}.png"));
            Point origin = outline.TransformToVisual(selected).TransformPoint(new Point());
            Require(Math.Abs(origin.X) < .1 && Math.Abs(origin.Y) < .1 &&
                Math.Abs(outline.ActualWidth - selected.ActualWidth) < .1 && Math.Abs(outline.ActualHeight - selected.ActualHeight) < .1,
                "The selection outline must enclose the entire tile during hover");
            VisualStateManager.GoToState(selected, "Normal", false);
        }
        await RenderAsync(root, 380, 510, Path.Combine(output, "stream-narrow.png"));
        Require(AutomationProperties.GetName(seamless) == "Seamless app" &&
            !Children<TextBlock>(seamless).Any(label => label.Text == "Seamless app" && label.Visibility == Visibility.Visible),
            "The narrow viewer must retain the seamless action's accessible name when its label is hidden");
        var sourceOrigin = sources.TransformToVisual(root).TransformPoint(new Point());
        var endOrigin = disconnect.TransformToVisual(root).TransformPoint(new Point());
        Require(sources.ActualWidth > 100 && sourceOrigin.X >= 0 && endOrigin.Y >= sourceOrigin.Y + sources.ActualHeight &&
            endOrigin.X + disconnect.ActualWidth <= root.ActualWidth + .5,
            "A narrow viewer must keep the source picker and Disconnect visible on separate rows");
        var styles = Application.Current.Resources.MergedDictionaries.First(dictionary => dictionary.ContainsKey("PreviewSelectionOutlineStyle"));
        Require(styles.ThemeDictionaries["HighContrast"] is ResourceDictionary contrast &&
            contrast["PreviewSelectionBorderBrush"] is SolidColorBrush, "High contrast must provide a system selection brush");
        ApplyCatalog(viewer, initial with { Active = JsonSerializer.SerializeToElement(new SourceChoice(SourceKind.Window, initial.Windows[1].Id).ToWire()) });
        await RenderAsync(root, 820, 550, Path.Combine(output, "source-selection-outline-changed.png"));
        Require(outline.Visibility == Visibility.Collapsed && otherOutline.Visibility == Visibility.Visible &&
            Math.Abs(selected.ActualWidth - width) < .1 && Math.Abs(selected.ActualHeight - height) < .1,
            "Selection changes must keep tile geometry fixed");

        await CheckSinglePreviewLayoutAsync(viewer, root, initial, output);
        await CheckPreviewToggleAsync(viewer, root, initial, output);
        await CheckSeamlessSourceAsync(viewer, root, outbound, initial, output);
        await CheckContextActionsAsync(viewer, root, outbound, initial, output);

        ApplyCatalog(viewer, initial);
        DrainCommands(outbound);
        Invoke(desktop);
        AssertSourceCommand(outbound, new(SourceKind.Desktop));
        var desktopCatalog = initial with
        {
            Active = JsonSerializer.SerializeToElement(new SourceChoice(SourceKind.Desktop).ToWire()), DesktopDisplays = 3,
            DesktopDisplay = 2, DesktopDisplayNames = ["Main display", "Second display", "Workspace"], DesktopVirtual = 3,
            HostPlatform = null, VideoCapabilities = null, EffectiveMacFeatures = null
        };
        ApplyCatalog(viewer, desktopCatalog);
        Require(AutomationProperties.GetName(desktop).Contains("Workspace (virtual desktop)", StringComparison.Ordinal),
            "The desktop action must name the next display, including a virtual desktop");
        DrainCommands(outbound);
        Invoke(desktop);
        var cycle = DrainCommands(outbound).Where(message => message.Kind == MessageKind.NextDisplay).ToArray();
        Require(cycle is [{ Payload.Length: 0 }], "Desktop cycling must use the stock-compatible empty kind 47 payload");
        ApplyCatalog(viewer, desktopCatalog with { DesktopDisplay = 3 });
        Require(AutomationProperties.GetName(desktop).Contains("Main display", StringComparison.Ordinal), "The desktop action must wrap to the first named display");

        var secondary = (MenuFlyout)desktop.ContextFlyout;
        secondary.ShowAt(desktop);
        await UntilAsync(() => secondary.Items.Count > 0, "stock desktop action flyout");
        Require(secondary.Items.Count == 1 && secondary.Items[0] is MenuFlyoutItem { Text: var text } && text.Contains("Main display", StringComparison.Ordinal),
            "Stock hosts must expose the compatible next-display action");
        secondary.Hide();
        await Task.Delay(200);
        ApplyCatalog(viewer, desktopCatalog with { HostPlatform = "windows" });
        secondary.ShowAt(desktop);
        await UntilAsync(() => secondary.Items.Count == 3, "Windows direct display selection");
        DrainCommands(outbound);
        var item = (ToggleMenuFlyoutItem)secondary.Items[0];
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(item) ?? new ToggleMenuFlyoutItemAutomationPeer(item);
        if (peer.GetPattern(PatternInterface.Toggle) is IToggleProvider toggle) toggle.Toggle();
        else if (peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke) invoke.Invoke();
        else throw new InvalidOperationException("The native display menu must expose its action through UI Automation");
        var direct = DrainCommands(outbound).Where(message => message.Kind == MessageKind.NextDisplay).ToArray();
        Require(direct.Length == 1, "Windows direct display selection must send one request");
        using var directPayload = JsonDocument.Parse(direct[0].Payload);
        Require(directPayload.RootElement.GetProperty("number").GetInt32() == 1,
            "Windows direct display selection must preserve its numeric target");
        secondary.Hide();
        ApplyCatalog(viewer, initial with { Active = JsonSerializer.SerializeToElement(new SourceChoice(SourceKind.None).ToWire()) });
        DrainCommands(outbound);
        Invoke(desktop);
        AssertSourceCommand(outbound, new(SourceKind.Desktop));
        ApplyCatalog(viewer, desktopCatalog);
        ApplyCatalog(viewer, desktopCatalog with { Locked = true });
        Require(!desktop.IsEnabled, "A protected host must disable desktop switching");
        Require(!viewer.AppWindow.IsVisible, "Source toolbar checks must keep the viewer hidden");
        Console.WriteLine("PASS hidden source tile outlines, fixed geometry, theme resources, toolbar order and stock/Windows desktop switching");

    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    private static IEnumerable<MenuFlyoutItemBase> SourceMenuItems(IEnumerable<MenuFlyoutItemBase> items)
    {
        foreach (var item in items)
        {
            yield return item;
            if (item is MenuFlyoutSubItem submenu)
                foreach (var child in SourceMenuItems(submenu.Items)) yield return child;
        }
    }

    private static MenuFlyoutItem SourceMenuItem(MenuFlyout menu, string text) =>
        SourceMenuItems(menu.Items).OfType<MenuFlyoutItem>().Single(item => item.Text == text);

    private static void InvokeSourceMenuItem(MenuFlyoutItem item)
    {
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(item) ?? new MenuFlyoutItemAutomationPeer(item);
        if (peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider action)
            throw new InvalidOperationException($"The {item.Text} menu action is not accessible.");
        action.Invoke();
    }

    private static async Task CheckContextActionsAsync(ViewerWindow viewer, Grid root, Channel<WireMessage> outbound,
        RemoteCatalog initial, string output)
    {
        var sourceButton = GetPrivateField<Button>(viewer, "sourceCommands");
        var hostButton = GetPrivateField<Button>(viewer, "hostCommandsButton");
        var control = GetPrivateField<ToggleSwitch>(viewer, "controlHost");
        bool previousControl = control.IsOn;
        var sourceMenu = (MenuFlyout)sourceButton.Flyout;
        var hostMenu = (Flyout)hostButton.Flyout;
        var sourceMode = sourceMenu.ShowMode;
        var hostMode = hostMenu.ShowMode;
        sourceMenu.ShowMode = FlyoutShowMode.Transient;
        hostMenu.ShowMode = FlyoutShowMode.Transient;
        try
        {
            control.IsOn = true;
            ApplyCatalog(viewer, initial);
            Require(AutomationProperties.GetName(sourceButton) == "Window actions", "The source action must describe the current window");
            sourceMenu.ShowAt(sourceButton);
            await UntilAsync(() => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                .Any(popup => popup.Child is MenuFlyoutPresenter), "source action menu");
            var sourcePresenter = VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                .Select(popup => popup.Child).OfType<MenuFlyoutPresenter>().Single();
            await RenderPresentedAsync(sourcePresenter, Path.Combine(output, "source-window-actions.png"));
            foreach (string label in new[] { "Minimize on host", "Full screen on host", "Close window on host", "Stop viewing" })
                Require(SourceMenuItem(sourceMenu, label).IsEnabled, $"{label} must be available for the current window");
            Require(!SourceMenuItems(sourceMenu.Items).OfType<MenuFlyoutSubItem>().Any(item => item.Text == "Desktop actions"),
                "Window actions must not offer desktop gestures");
            var stale = SourceMenuItem(sourceMenu, "Minimize on host");
            var staleStop = SourceMenuItem(sourceMenu, "Stop viewing");
            DrainCommands(outbound);
            InvokeSourceMenuItem(stale);
            var commands = DrainCommands(outbound).Where(message => message.Kind == MessageKind.WindowCommand).ToArray();
            Require(commands.Length == 1, "A window action must send exactly one window command");
            using (var payload = JsonDocument.Parse(commands[0].Payload))
                Require(payload.RootElement.GetProperty("id").GetUInt32() == initial.Windows[0].Id &&
                    payload.RootElement.GetProperty("action").GetString() == "minimize", "The command must target the selected window");
            sourceMenu.Hide();
            SetPrivateField(viewer, "latestCatalog", initial with { Active = JsonSerializer.SerializeToElement(new SourceChoice(SourceKind.Window, initial.Windows[1].Id).ToWire()) });
            try
            {
                DrainCommands(outbound);
                if (stale.IsEnabled) InvokeSourceMenuItem(stale);
                Require(!DrainCommands(outbound).Any(message => message.Kind == MessageKind.WindowCommand),
                    "A pending source change must block an action on the previous window");
            }
            finally { SetPrivateField(viewer, "latestCatalog", null); }
            ApplyCatalog(viewer, initial with { Active = JsonSerializer.SerializeToElement(new SourceChoice(SourceKind.Window, initial.Windows[1].Id).ToWire()) });
            DrainCommands(outbound);
            if (stale.IsEnabled) InvokeSourceMenuItem(stale);
            if (staleStop.IsEnabled) InvokeSourceMenuItem(staleStop);
            Require(!DrainCommands(outbound).Any(message => message.Kind is MessageKind.WindowCommand or MessageKind.SelectSource),
                "Actions retained from an earlier source must not affect the new window");

            var desktop = initial with { Active = JsonSerializer.SerializeToElement(new SourceChoice(SourceKind.Desktop).ToWire()), Gestures = 0 };
            ApplyCatalog(viewer, desktop);
            InvokePrivate(viewer, "PopulateSourceActions", sourceMenu);
            Require(AutomationProperties.GetName(sourceButton) == "Desktop actions" &&
                !SourceMenuItems(sourceMenu.Items).OfType<MenuFlyoutItem>().Any(item => item.Text == "Minimize on host") &&
                !SourceMenuItems(sourceMenu.Items).OfType<MenuFlyoutItem>().Any(item => item.Text is "Mission Control" or "Task view") &&
                SourceMenuItem(sourceMenu, "Stop viewing").IsEnabled, "Desktop actions must reflect the current source and host capabilities");
            ApplyCatalog(viewer, desktop with { Gestures = 1 });
            InvokePrivate(viewer, "PopulateSourceActions", sourceMenu);
            Require(SourceMenuItems(sourceMenu.Items).OfType<MenuFlyoutItem>().Any(item => (item.Text is "Mission Control" or "Task view") && item.IsEnabled),
                "Desktop gestures must be available when the host supports them");
            control.IsOn = false;
            InvokePrivate(viewer, "PopulateSourceActions", sourceMenu);
            Require(!SourceMenuItems(sourceMenu.Items).OfType<MenuFlyoutItem>().Any(item => (item.Text is "Mission Control" or "Task view") && item.IsEnabled) &&
                SourceMenuItem(sourceMenu, "Stop viewing").IsEnabled && !hostButton.IsEnabled,
                "Desktop gestures must respect control permission");
            control.IsOn = true;
            ApplyCatalog(viewer, initial);
            InvokePrivate(viewer, "PopulateSourceActions", sourceMenu);
            var blocked = SourceMenuItem(sourceMenu, "Minimize on host");
            control.IsOn = false;
            DrainCommands(outbound);
            if (blocked.IsEnabled) InvokeSourceMenuItem(blocked);
            Require(!DrainCommands(outbound).Any(message => message.Kind == MessageKind.WindowCommand),
                "A retained window action must respect revoked control permission");
            control.IsOn = true;
            ApplyCatalog(viewer, initial with { Locked = true });
            DrainCommands(outbound);
            if (blocked.IsEnabled) InvokeSourceMenuItem(blocked);
            Require(!DrainCommands(outbound).Any(message => message.Kind == MessageKind.WindowCommand) && !hostButton.IsEnabled,
                "A locked host must block retained window actions and host menus");

            ApplyCatalog(viewer, initial);
            DrainCommands(outbound);
            hostMenu.ShowAt(hostButton);
            var list = GetPrivateField<ListView>(viewer, "remoteMenuList");
            InvokePrivate(viewer, "UpdateRemoteMenu", new RemoteMenu(Version: 1, App: "Example app", Menus:
                [new RemoteMenuItem(Id: "file", Title: "File", Enabled: true, Submenu: true),
                 new RemoteMenuItem(Id: "edit", Title: "Edit", Enabled: true, Submenu: true)]));
            await UntilAsync(() => list.Items.Count == 2 && VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                .Any(popup => popup.Child is FlyoutPresenter presenter && ReferenceEquals(presenter.Content, hostMenu.Content)), "host menu flyout");
            var hostPresenter = VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Select(popup => popup.Child)
                .OfType<FlyoutPresenter>().Single(presenter => ReferenceEquals(presenter.Content, hostMenu.Content));
            Require(DrainCommands(outbound).Any(message => message.Kind == MessageKind.FetchMenu),
                "Opening host menus must request the current menu list");
            await RenderPresentedAsync(hostPresenter, Path.Combine(output, "host-menu.png"));
            await CheckHostSubmenuAsync(viewer, list, hostPresenter, outbound, output);
            Console.WriteLine("PASS contextual source actions, current source and permissions, and direct host menu flyout.");
        }
        finally
        {
            sourceMenu.Hide(); hostMenu.Hide();
            sourceMenu.ShowMode = sourceMode; hostMenu.ShowMode = hostMode;
            control.IsOn = previousControl;
            ApplyCatalog(viewer, initial);
            DrainCommands(outbound);
        }
    }

    private static async Task CheckHostSubmenuAsync(ViewerWindow viewer, ListView list, FlyoutPresenter presenter,
        Channel<WireMessage> outbound, string output)
    {
        async Task OpenRowAsync(int index)
        {
            await UntilAsync(() => list.ContainerFromIndex(index) is ListViewItem { ContentTemplateRoot: Grid }, "host menu item realization");
            var item = (ListViewItem)list.ContainerFromIndex(index);
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(item) ?? new ListViewItemAutomationPeer(item);
            var listPeer = FrameworkElementAutomationPeer.CreatePeerForElement(list) ?? new ListViewAutomationPeer(list);
            var dataPeer = listPeer.GetChildren().OfType<ListViewItemDataAutomationPeer>()
                .SingleOrDefault(candidate => ReferenceEquals(candidate.Item, list.Items[index]));
            if ((peer.GetPattern(PatternInterface.Invoke) ?? dataPeer?.GetPattern(PatternInterface.Invoke)) is not IInvokeProvider invoke)
                throw new InvalidOperationException("The host menu item does not expose its Invoke pattern.");
            invoke.Invoke();
        }
        long RequestToken(string expectedId)
        {
            var request = DrainCommands(outbound).Where(message => message.Kind == MessageKind.FetchMenu).ToArray();
            Require(request.Length == 1, "Opening a submenu must request it once");
            using var payload = JsonDocument.Parse(request[0].Payload);
            Require(payload.RootElement.GetProperty("id").GetString() == expectedId &&
                payload.RootElement.GetProperty("version").GetInt64() == 1, "The submenu request must identify its menu and version");
            return payload.RootElement.GetProperty("token").GetInt64();
        }

        var title = GetPrivateField<TextBlock>(viewer, "remoteMenuTitle");
        var back = GetPrivateField<Button>(viewer, "remoteMenuBack");
        await OpenRowAsync(0);
        long token = RequestToken("file");
        RemoteMenuItem[] fileItems = [new(Id: "new", Title: "New window", Enabled: true, Key: "⌘N"),
            new(Id: "save", Title: "Save", Enabled: false, Key: "⌘S"), new(Separator: true),
            new(Id: "sidebar", Title: "Show sidebar", Enabled: true, Mark: "✓", Key: "⌘⌥S"),
            new(Id: "arrange", Title: "Arrange", Enabled: true, Submenu: true)];
        InvokePrivate(viewer, "UpdateRemoteMenu", new RemoteMenu(Version: 1, Answering: token + 1, Items: fileItems));
        InvokePrivate(viewer, "UpdateRemoteMenu", new RemoteMenu(Version: 2, Answering: token, Items: fileItems));
        Require(title.Text == "Example app" && !list.IsEnabled && list.Items.Count == 2,
            "Replies with stale tokens or versions must not replace the pending menu");
        InvokePrivate(viewer, "UpdateRemoteMenu", new RemoteMenu(Version: 1, Answering: token, Items: fileItems));
        await UntilAsync(() => list.Items.Count == 4 &&
            list.ContainerFromIndex(3) is ListViewItem { ContentTemplateRoot: Grid last } && ((TextBlock)last.Children[1]).Text == "Arrange" &&
            list.ContainerFromIndex(1) is ListViewItem { ContentTemplateRoot: Grid inactive } && ((TextBlock)inactive.Children[1]).Text == "Save" &&
            list.ContainerFromIndex(2) is ListViewItem { ContentTemplateRoot: Grid grid } && ((TextBlock)grid.Children[1]).Text == "Show sidebar",
            "rendered host submenu rows");
        var disabled = (ListViewItem)list.ContainerFromIndex(1);
        var marked = (ListViewItem)list.ContainerFromIndex(2);
        var markedGrid = (Grid)marked.ContentTemplateRoot;
        Require(title.Text == "File" && back.Visibility == Visibility.Visible && !disabled.IsEnabled &&
            AutomationProperties.GetName(marked) == "Selected, Show sidebar" &&
            AutomationProperties.GetAcceleratorKey(marked) == "⌘⌥S" &&
            markedGrid.Children[0].Visibility == Visibility.Visible && markedGrid.Children[0].Opacity == 1 &&
            ((TextBlock)markedGrid.Children[2]).Text == "⌘⌥S" && markedGrid.BorderThickness.Top > 0,
            "The submenu must expose disabled commands, marks, shortcuts and groups");
        await RenderPresentedAsync(presenter, Path.Combine(output, "host-submenu.png"));
        await OpenRowAsync(3);
        long deepToken = RequestToken("arrange");
        InvokePrivate(viewer, "UpdateRemoteMenu", new RemoteMenu(Version: 1, Answering: deepToken,
            Items: [new(Id: "name", Title: "By name", Enabled: true, Mark: "✓"), new(Id: "date", Title: "By date", Enabled: true)]));
        Require(title.Text == "Arrange" && list.Items.Count == 2, "A deeper submenu must show its own commands");
        InvokeButton(back);
        Require(title.Text == "File" && list.Items.Count == 4 && back.Visibility == Visibility.Visible,
            "Back must return one level to the parent submenu");
        var refresh = Children<Button>((DependencyObject)presenter.Content).Single(button => AutomationProperties.GetName(button) == "Refresh host menus");
        DrainCommands(outbound);
        InvokeButton(refresh);
        Require(title.Text == "Example app" && back.Visibility == Visibility.Collapsed && list.Items.Count == 2 &&
            DrainCommands(outbound).Count(message => message.Kind == MessageKind.FetchMenu) == 1,
            "Refresh must return to the top level and request fresh host menus");
    }

    private static async Task CheckSeamlessSourceAsync(ViewerWindow viewer, Grid root, Channel<WireMessage> outbound, RemoteCatalog catalog, string output)
    {
        ApplyCatalog(viewer, catalog);
        SetSyntheticPicture(viewer);
        if (viewer.AppWindow.IsVisible) throw new InvalidOperationException("The source test viewer must remain hidden before entering seamless mode.");
        viewer.ToggleSeamlessMode();
        try
        {
            var picker = GetPrivateField<ComboBox>(viewer, "seamlessSource");
            var button = GetPrivateField<Button>(viewer, "seamlessMenuButton");
            var flyout = GetPrivateField<Flyout>(viewer, "viewerToolsFlyout");
            var oldMode = flyout.ShowMode;
            flyout.ShowMode = FlyoutShowMode.Transient;
            try
            {
                InvokeButton(button);
                await UntilAsync(() => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Any(p => p.Child is FlyoutPresenter), "seamless source picker");
                if (AutomationProperties.GetName(picker) != "Switch window" || picker.Visibility != Visibility.Visible || picker.Items.Count != catalog.Windows.Length)
                    throw new InvalidOperationException("The seamless window picker did not expose the available app windows.");
                await UntilAsync(() => picker.ActualWidth > 0 && picker.ActualHeight > 0, "seamless window picker layout");
                await Task.Delay(500);
                picker.IsDropDownOpen = true;
                try { await UntilAsync(() => picker.ContainerFromIndex(1) is ComboBoxItem, "seamless window selection item"); }
                catch (TimeoutException error)
                {
                    throw new InvalidOperationException($"Seamless picker: open={picker.IsDropDownOpen}, size={picker.ActualWidth}x{picker.ActualHeight}, " +
                        $"items={picker.Items.Count}, parent flyout={GetPrivateField<bool>(viewer, "seamlessFlyoutOpen")}, " +
                        $"popups={VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Count}.", error);
                }
                await ReviewWindowListAsync(picker, Path.Combine(output, "seamless-window-list.png"));
                DrainCommands(outbound);
                SelectSourceItem(picker, 1);
                picker.IsDropDownOpen = false;
                AssertSourceCommand(outbound, new(SourceKind.Window, catalog.Windows[1].Id));
                if (!IsSeamless(viewer)) throw new InvalidOperationException("Switching windows exited seamless mode.");
                ApplyCatalog(viewer, catalog);
                if (!IsSeamless(viewer)) throw new InvalidOperationException("A stale catalog exited seamless mode.");
                var confirmed = catalog with { Active = JsonSerializer.SerializeToElement(new SourceChoice(SourceKind.Window, catalog.Windows[1].Id).ToWire()) };
                ApplyCatalog(viewer, confirmed);
                await Task.Delay(250);
                InvokeButton(button);
                await UntilAsync(() => GetPrivateField<bool>(viewer, "seamlessFlyoutOpen"), "reopened seamless controls");
                if (!IsSeamless(viewer) || picker.SelectedIndex != 1)
                    throw new InvalidOperationException("The seamless picker did not follow the confirmed window selection.");
                picker.IsDropDownOpen = true;
                await UntilAsync(() => picker.ContainerFromIndex(0) is ComboBoxItem, "seamless stale window selection item");
                ApplyCatalog(viewer, confirmed with { Windows = [catalog.Windows[1]] });
                DrainCommands(outbound);
                SelectSourceItem(picker, 0);
                picker.IsDropDownOpen = false;
                if (DrainCommands(outbound).Any(message => message.Kind == MessageKind.SelectSource) || !IsSeamless(viewer))
                    throw new InvalidOperationException("The seamless picker requested a window removed while its list was open.");
                await UntilAsync(() => picker.Visibility == Visibility.Collapsed, "single-window seamless picker refresh");
                var section = GetPrivateField<Expander>(viewer, "seamlessCommandsSection");
                var back = Children<Button>((DependencyObject)section.Content).Single(item => AutomationProperties.GetName(item) == "Return to viewer");
                if (viewer.AppWindow.IsVisible) throw new InvalidOperationException("The source test viewer became visible before returning from seamless mode.");
                bool returnFocused = back.Focus(FocusState.Keyboard);
                InvokeButton(back);
                if (IsSeamless(viewer) || viewer.AppWindow.IsVisible) throw new InvalidOperationException("The Return to viewer action did not restore the hidden regular viewer.");
                if (returnFocused && GetPrivateField<Button>(viewer, "toolsButton").FocusState != FocusState.Keyboard)
                    throw new InvalidOperationException("Returning to the viewer lost keyboard focus.");
                InvokePrivate(viewer, "ReturnFromSeamlessMenu");
                if (IsSeamless(viewer)) throw new InvalidOperationException("Repeating the return action reentered seamless mode.");
                SetSyntheticPicture(viewer);
                await RenderWithThemeBackgroundAsync(root, 820, 550, Path.Combine(output, "synthetic-seamless-return.png"));
            }
            finally { flyout.Hide(); flyout.ShowMode = oldMode; }
        }
        finally
        {
            if (IsSeamless(viewer)) viewer.ToggleSeamlessMode();
            ApplyCatalog(viewer, catalog);
            DrainCommands(outbound);
        }
        Console.WriteLine("PASS seamless window picker selection, confirmation and single-window visibility.");
    }

    private static async Task CheckPreviewToggleAsync(ViewerWindow viewer, Grid root, RemoteCatalog catalog, string output)
    {
        ApplyCatalog(viewer, catalog);
        var toggle = GetPrivateField<ToggleButton>(viewer, "previewToggle");
        var strip = GetPrivateField<ScrollViewer>(viewer, "previewStrip");
        if (AutomationProperties.GetName(toggle) != "Window previews" || !toggle.IsEnabled || toggle.IsChecked != true || strip.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Window previews must initially be available and expanded.");
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(toggle);
        if (peer?.GetPattern(PatternInterface.Toggle) is not IToggleProvider action)
            throw new InvalidOperationException("Window previews must support the accessible toggle action.");
        action.Toggle();
        await RenderAsync(root, 820, 550, Path.Combine(output, "source-previews-collapsed.png"));
        if (toggle.IsChecked != false || strip.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("The preview toggle did not collapse the window previews.");
        ApplyCatalog(viewer, catalog with { Windows = [.. catalog.Windows.Reverse()] });
        if (toggle.IsChecked != false || strip.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("A catalog update reopened collapsed window previews.");
        // Changing the native presenter to full screen can show a hidden test window.
        // Exercise catalog updates while the full-screen state is active without changing the desktop.
        SetPrivateField(viewer, "isFullScreen", true);
        try { ApplyCatalog(viewer, catalog); }
        finally { SetPrivateField(viewer, "isFullScreen", false); }
        viewer.ToggleSeamlessMode();
        viewer.ToggleSeamlessMode();
        if (viewer.AppWindow.IsVisible || toggle.IsChecked != false || strip.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Window previews reopened after changing viewer modes.");
        ApplyCatalog(viewer, catalog with { Windows = [] });
        if (toggle.Visibility != Visibility.Collapsed || strip.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Window previews remained available with no preview tiles.");
        ApplyCatalog(viewer, catalog);
        if (toggle.Visibility != Visibility.Visible || !toggle.IsEnabled || toggle.IsChecked != false)
            throw new InvalidOperationException("Window preview availability or the collapsed preference was lost after the catalog returned.");
        action.Toggle();
        if (toggle.IsChecked != true || strip.Visibility != Visibility.Visible)
            throw new InvalidOperationException("The preview toggle did not reopen window previews.");
        Console.WriteLine("PASS preview toggle accessibility, catalog changes and viewer mode transitions.");
    }

    private static async Task CheckSinglePreviewLayoutAsync(ViewerWindow viewer, Grid root, RemoteCatalog catalog, string output)
    {
        ApplyCatalog(viewer, catalog);
        SetSyntheticPicture(viewer);
        await RenderLayoutAsync("source-layout-multiple.png");
        var tiles = (System.Collections.IDictionary)GetPrivateField<object>(viewer, "previewTiles");
        var tile = tiles[catalog.Windows[0].Id]!;
        var button = PreviewTileProperty<Button>(tile, "Button");
        var outline = PreviewTileProperty<Border>(tile, "SelectionOutline");
        var picture = GetPrivateField<ScrollViewer>(viewer, "pictureScroll");
        double multipleTileHeight = button.ActualHeight, multipleTileWidth = button.ActualWidth;
        double multipleCanvasHeight = picture.ActualHeight, multiplePictureArea = PictureArea();
        bool focused = button.Focus(FocusState.Keyboard);
        var single = catalog with { Windows = [catalog.Windows[0]] };
        ApplyCatalog(viewer, single);
        await RenderLayoutAsync("source-layout-single.png");
        double singleTileHeight = button.ActualHeight, singleCanvasHeight = picture.ActualHeight;
        Check(button.ActualHeight <= 60 && button.ActualWidth > multipleTileWidth &&
            singleCanvasHeight > multipleCanvasHeight + 40 && PictureArea() > multiplePictureArea,
            "A single window must use a shorter horizontal tile and increase the actual displayed picture area.");
        CheckTile();
        ApplyCatalog(viewer, catalog);
        await RenderLayoutAsync("source-layout-multiple-restored.png");
        Check(Math.Abs(button.ActualHeight - multipleTileHeight) < .1 && Math.Abs(button.ActualWidth - multipleTileWidth) < .1 &&
            Math.Abs(picture.ActualHeight - multipleCanvasHeight) < .1,
            $"Adding another window must restore the measured multi-window geometry: tile {button.ActualWidth} x {button.ActualHeight}, canvas {picture.ActualHeight}; expected {multipleTileWidth} x {multipleTileHeight}, canvas {multipleCanvasHeight}.");
        CheckTile();
        ApplyCatalog(viewer, single);
        await RenderLayoutAsync("source-layout-single-restored.png");
        Check(Math.Abs(button.ActualHeight - singleTileHeight) < .1 && Math.Abs(picture.ActualHeight - singleCanvasHeight) < .1,
            "Returning to one window must restore its compact tile and picture area.");
        CheckTile();
        File.WriteAllBytes(Path.Combine(output, "source-layout-measurements.json"), Wire.Encode(new
        {
            multipleTileHeight, singleTileHeight, multipleCanvasHeight, singleCanvasHeight,
            multiplePictureArea, singlePictureArea = PictureArea(), keyboardFocusEstablished = focused,
            keyboardFocusPreserved = focused && button.FocusState == FocusState.Keyboard
        }));
        if (!focused) Console.WriteLine("SKIP keyboard focus establishment: the hidden viewer declined focus; tab-stop and automation state were checked.");
        else Console.WriteLine("PASS keyboard focus preserved through single, multiple and restored single-window preview layouts.");
        button.Focus(FocusState.Programmatic);
        await CheckPreviewCaptionTypographyAsync(viewer, root, catalog, single, output);
        ApplyCatalog(viewer, catalog);
        await RenderLayoutAsync("source-layout-restored.png");
        var appIcons = GetPrivateField<ToggleSwitch>(viewer, "useAppIcons");
        bool previousIcons = appIcons.IsOn;
        try
        {
            appIcons.IsOn = true;
            await RenderLayoutAsync("source-layout-multiple-icons.png");
            Check(button.ActualHeight <= 60 && button.ActualWidth > multipleTileWidth && picture.ActualHeight > multipleCanvasHeight + 40,
                "Multiple icon-only previews must use compact horizontal tiles and give the picture more room.");
        }
        finally { appIcons.IsOn = previousIcons; }
        Console.WriteLine("PASS measured single-to-multiple-to-single tile layout, selection outline, labels and increased displayed picture area.");

        double PictureArea()
        {
            int width = GetPrivateField<int>(viewer, "imageWidth"), height = GetPrivateField<int>(viewer, "imageHeight");
            double scale = Math.Min(picture.ActualWidth / width, picture.ActualHeight / height);
            return width * height * scale * scale;
        }
        async Task RenderLayoutAsync(string filename)
        {
            // RenderTargetBitmap omits the native Mica backdrop.
            root.Background = new SolidColorBrush(AppAppearance.Neutral(root.ActualTheme));
            await RenderAsync(root, 820, 550, Path.Combine(output, filename));
        }
        void CheckTile()
        {
            Check(ReferenceEquals(((System.Collections.IDictionary)GetPrivateField<object>(viewer, "previewTiles"))[catalog.Windows[0].Id], tile) &&
                button.IsEnabled && button.IsTabStop && outline.Visibility == Visibility.Visible &&
                AutomationProperties.GetItemStatus(button) == "Currently viewing",
                "Layout changes must preserve the selected tile and its accessible action.");
            Point origin = outline.TransformToVisual(button).TransformPoint(new());
            Check(Math.Abs(origin.X) < .1 && Math.Abs(origin.Y) < .1 &&
                Math.Abs(outline.ActualWidth - button.ActualWidth) < .1 && Math.Abs(outline.ActualHeight - button.ActualHeight) < .1,
                "The selection outline must continue to enclose the entire resized tile.");
            foreach (string property in new[] { "AppLabel", "Label" })
            {
                var label = PreviewTileProperty<TextBlock>(tile, property);
                var bounds = label.TransformToVisual(button).TransformBounds(new(0, 0, label.ActualWidth, label.ActualHeight));
                Check(label.ActualHeight >= 12 && label.ActualWidth > 20 && bounds.Left >= 0 && bounds.Top >= 0 &&
                    bounds.Right <= button.ActualWidth && bounds.Bottom <= button.ActualHeight,
                    "App and window labels must stay readable inside the tile.");
            }
            if (focused) Check(button.FocusState == FocusState.Keyboard, "A catalog layout change moved keyboard focus away from the selected tile.");
        }
        static void Check(bool condition, string reason)
        {
            if (!condition) throw new InvalidOperationException(reason);
        }
    }

    private static async Task CheckPreviewCaptionTypographyAsync(ViewerWindow viewer, Grid root,
        RemoteCatalog multiple, RemoteCatalog single, string output)
    {
        var appearance = GetPrivateField<AppPreferencesStore>(viewer, "appPreferences");
        var saved = appearance.Current;
        try
        {
            ApplyCatalog(viewer, single);
            appearance.Update(saved with { Font = InterfaceFont.Segoe, TextSize = 125 });
            ApplyCatalog(viewer, multiple);
            root.Background = new SolidColorBrush(AppAppearance.Neutral(root.ActualTheme));
            await RenderAsync(root, 820, 550, Path.Combine(output, "source-layout-custom-text.png"));
            var tiles = (System.Collections.IDictionary)GetPrivateField<object>(viewer, "previewTiles");
            foreach (var tile in tiles.Values)
            {
                var app = PreviewTileProperty<TextBlock>(tile!, "AppLabel");
                var title = PreviewTileProperty<TextBlock>(tile!, "Label");
                if (app.FontFamily.Source != "Segoe UI" || title.FontFamily.Source != "Segoe UI" ||
                    Math.Abs(app.FontSize - 13.75) > .001 || Math.Abs(title.FontSize - 15) > .001)
                    throw new InvalidOperationException("Existing and newly added preview captions must both use the saved font and 125% text size.");
            }
            Console.WriteLine("PASS saved Segoe UI font and 125% caption text size on existing and lazily created preview tiles.");
        }
        finally { appearance.Update(saved); }
    }
}
