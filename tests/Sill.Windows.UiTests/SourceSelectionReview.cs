using System.Text.Json;
using System.Threading.Channels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    private static async Task CheckSourceSelectionAsync(string output, string state, string encoder)
    {
        Directory.CreateDirectory(output);
        using var identity = HostIdentity.CreateEphemeral();
        string directory = Path.Combine(state, "source-selection");
        Directory.CreateDirectory(directory);
        var viewer = new ViewerWindow(new ViewerClient(identity, Path.Combine(directory, "hosts.dpapi"), encoder), false, directory);
        var outbound = Channel.CreateUnbounded<WireMessage>();
        using var session = new CancellationTokenSource();
        SetPrivateField(viewer, "outbound", outbound);
        SetPrivateField(viewer, "session", session);
        try
        {
            var root = (Grid)viewer.Content;
            var sources = GetPrivateField<ComboBox>(viewer, "sources");
            var first = new RemoteWindow(17, "First document", "Editor", "org.example.editor", 640, 360);
            var second = new RemoteWindow(18, "Second document", "Editor", "org.example.editor", 640, 360);
            var initial = Catalog(new(SourceKind.Window, first.Id), [first, second]);
            ApplyCatalog(viewer, initial);
            SetSyntheticPicture(viewer);
            await RenderAsync(root, 820, 550, Path.Combine(output, "source-selection.png"));
            await CheckSourceToolbarAsync(viewer, root, outbound, initial, output);
            ApplyCatalog(viewer, initial);
            SetSyntheticPicture(viewer);
            DrainCommands(outbound);

            sources.IsDropDownOpen = true;
            await UntilAsync(() => sources.ContainerFromIndex(3) is ComboBoxItem, "source dropdown item realization");
            object originalRows = sources.ItemsSource;
            ApplyCatalog(viewer, Catalog(new(SourceKind.Window, first.Id), [second, first]));
            if (!ReferenceEquals(originalRows, sources.ItemsSource))
                throw new InvalidOperationException("A catalog refresh replaced the source dropdown while its items were open.");
            SelectSourceItem(sources, 3);
            sources.IsDropDownOpen = false;
            await UntilAsync(() => SelectedSource(sources).Source == new SourceChoice(SourceKind.Window, second.Id),
                "committed source dropdown selection");
            AssertSourceCommand(outbound, new(SourceKind.Window, second.Id));

            ApplyCatalog(viewer, initial);
            if (SelectedSource(sources).Source != new SourceChoice(SourceKind.Window, second.Id))
                throw new InvalidOperationException("A stale host catalog reversed the committed source selection.");
            var confirmed = Catalog(new(SourceKind.Window, second.Id), [first, second]);
            ApplyCatalog(viewer, confirmed);
            if (SelectedSource(sources).Source != new SourceChoice(SourceKind.Window, second.Id) ||
                GetPrivateField<object?>(viewer, "sourceRequest") is not null)
                throw new InvalidOperationException("The confirmed host catalog did not complete the pending source selection.");
            if (DrainCommands(outbound).Any(message => message.Kind == MessageKind.SelectSource))
                throw new InvalidOperationException("Catalog updates sent an additional source selection command.");

            sources.IsDropDownOpen = true;
            await UntilAsync(() => sources.ContainerFromIndex(2) is ComboBoxItem, "second source dropdown selection");
            SelectSourceItem(sources, 2);
            sources.IsDropDownOpen = false;
            AssertSourceCommand(outbound, new(SourceKind.Window, first.Id));
            ApplyCatalog(viewer, Catalog(new(SourceKind.Window, second.Id), [first, second], locked: true));
            if (sources.IsEnabled || GetPrivateField<object?>(viewer, "sourceRequest") is not null ||
                GetPrivateField<int>(viewer, "imageWidth") != 0 ||
                DrainCommands(outbound).Any(message => message.Kind == MessageKind.SelectSource))
                throw new InvalidOperationException("A protected host did not cancel the pending dropdown selection and suspend the picture.");

            ApplyCatalog(viewer, confirmed);
            var callbacks = viewer.CreateCallbacks();
            callbacks.Apps!([new("Editor", "org.example.editor"), new("Notes", "org.example.notes"),
                .. Enumerable.Range(1, 218).Select(i => new RemoteApp($"Program {i}", $"org.example.program{i}"))]);
            var apps = GetPrivateField<ListView>(viewer, "appList");
            await UntilAsync(() => apps.Items.Count == 220, "launcher app list");
            var appsButton = GetPrivateField<Button>(viewer, "appsButton");
            var appsFlyout = (Flyout)appsButton.Flyout;
            var mode = appsFlyout.ShowMode;
            appsFlyout.ShowMode = Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowMode.Transient;
            try
            {
                appsFlyout.ShowAt(appsButton);
                await UntilAsync(() => apps.ContainerFromIndex(1) is ListViewItem, "launcher item realization");
                var search = GetPrivateField<TextBox>(viewer, "appSearch");
                search.Text = "Program 218";
                await UntilAsync(() => apps.Items.Count == 1 &&
                    apps.ContainerFromIndex(0) is ListViewItem { ContentTemplateRoot: Grid result } &&
                    ((TextBlock)result.Children[1]).Text == "Program 218" &&
                    result.Children[2] is PathIcon { Data: not null, Visibility: Visibility.Visible },
                    "virtualized app and fallback glyph beyond the first 100 entries");
                double resultsHeight = ((FrameworkElement)apps.Parent).ActualHeight;
                var empty = GetPrivateField<TextBlock>(viewer, "noApps");
                search.Text = "Unlisted program";
                await UntilAsync(() => apps.Items.Count == 0 && empty.Visibility == Visibility.Visible &&
                    empty.ActualHeight > 0, "empty search results");
                if (empty.Text != "No matching apps" || resultsHeight <= 0 ||
                    Math.Abs(((FrameworkElement)apps.Parent).ActualHeight - resultsHeight) >= 1)
                    throw new InvalidOperationException("Empty search results must keep the app picker in place.");
                await RenderAsync((FrameworkElement)appsFlyout.Content, 340, 500, Path.Combine(output, "app-drawer-empty.png"));
                search.Text = "";
                await UntilAsync(() => empty.Visibility == Visibility.Collapsed && apps.Items.Count == 220 &&
                    apps.ContainerFromIndex(1) is ListViewItem { ContentTemplateRoot: Grid secondRow } &&
                    ((TextBlock)secondRow.Children[1]).Text == "Notes", "restored app name after recycling");
                await RenderAsync((FrameworkElement)appsFlyout.Content, 340, 500, Path.Combine(output, "app-drawer.png"));
                DrainCommands(outbound);
                var item = (ListViewItem)apps.ContainerFromIndex(1);
                var peer = FrameworkElementAutomationPeer.CreatePeerForElement(item) ?? new ListViewItemAutomationPeer(item);
                var listPeer = FrameworkElementAutomationPeer.CreatePeerForElement(apps) ?? new ListViewAutomationPeer(apps);
                var dataPeer = listPeer.GetChildren().OfType<ListViewItemDataAutomationPeer>()
                    .SingleOrDefault(candidate => ReferenceEquals(candidate.Item, apps.Items[1]));
                if ((peer.GetPattern(PatternInterface.Invoke) ?? dataPeer?.GetPattern(PatternInterface.Invoke)) is not IInvokeProvider invoke)
                    throw new InvalidOperationException("The launcher item does not expose its Invoke pattern.");
                invoke.Invoke();
                var launched = DrainCommands(outbound).Where(message => message.Kind == MessageKind.LaunchApp).ToArray();
                if (launched.Length != 1)
                    throw new InvalidOperationException("Invoking the launcher item did not send exactly one app launch command.");
                using var payload = JsonDocument.Parse(launched[0].Payload);
                if (payload.RootElement.GetProperty("bundleID").GetString() != "org.example.notes")
                    throw new InvalidOperationException("The launcher item sent the wrong app identifier.");
            }
            finally { appsFlyout.Hide(); appsFlyout.ShowMode = mode; }
            if (viewer.AppWindow.IsVisible)
                throw new InvalidOperationException("Dropdown and launcher checks exposed the hidden viewer.");
            Console.WriteLine("PASS real source dropdown commit, stale and confirmed catalog handling, protected-host cancellation and launcher app identifier.");
        }
        finally { viewer.Close(); }
    }

    private static void SelectSourceItem(ComboBox sources, int index)
    {
        var item = (ComboBoxItem)sources.ContainerFromIndex(index);
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(item) ?? new ComboBoxItemAutomationPeer(item);
        if (peer.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider select) select.Select();
        else
        {
            // WinUI supplies the SelectionItem implementation through the data peer
            // associated with a generated ComboBoxItem container.
            var comboPeer = FrameworkElementAutomationPeer.CreatePeerForElement(sources) ?? new ComboBoxAutomationPeer(sources);
            var dataPeer = comboPeer.GetChildren().OfType<ComboBoxItemDataAutomationPeer>()
                .SingleOrDefault(candidate => ReferenceEquals(candidate.Item, sources.Items[index]));
            if (dataPeer is null) throw new InvalidOperationException("The source item does not have a SelectionItem data peer.");
            dataPeer.Select();
        }
    }

    private static WireMessage[] DrainCommands(Channel<WireMessage> channel)
    {
        var messages = new List<WireMessage>();
        while (channel.Reader.TryRead(out var message)) messages.Add(message);
        return messages.ToArray();
    }

    private static void AssertSourceCommand(Channel<WireMessage> outbound, SourceChoice expected)
    {
        var requests = DrainCommands(outbound).Where(message => message.Kind == MessageKind.SelectSource).ToArray();
        if (requests.Length != 1) throw new InvalidOperationException("A committed dropdown item did not send exactly one source request.");
        using var payload = JsonDocument.Parse(requests[0].Payload);
        if (SourceChoice.Parse(payload.RootElement) != expected)
            throw new InvalidOperationException("The dropdown item requested the wrong source.");
    }
}
