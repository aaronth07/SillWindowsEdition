using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sill.Windows.Networking;

namespace Sill.Windows.Viewer;

internal sealed class ViewerHostPicker : StackPanel, IDisposable
{
    private readonly Func<KnownHost[]> saved;
    private readonly Action<ViewerHost> select;
    private readonly bool discoveryEnabled;
    private readonly Func<string?>? localServiceName;
    private readonly AppPreferencesStore preferences;
    private readonly Func<ViewerHost, MenuFlyout> computerMenu;
    private readonly ComputerPreviews previews;
    private readonly Func<ViewerHost, ComputerPreview?> preview;
    private readonly DispatcherTimer scanTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private readonly DispatcherTimer expiry = new() { Interval = TimeSpan.FromMinutes(1) };
    private ViewerHost[] shown = [];
    private readonly Grid tiles = new() { RowSpacing = 8, ColumnSpacing = 8 };
    private readonly Button layout = new() { Width = 36, Height = 32, Padding = new Thickness(0),
        Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
    private bool cards;
    private int previewRevision = -1;
    private readonly TextBlock heading = new() { FontSize = 19, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
        Style = (Style)Application.Current.Resources["ViewerSecondaryText"] };
    private readonly ProgressRing progress = new() { Width = 18, Height = 18, Visibility = Visibility.Collapsed };
    private readonly Button refresh = new() { Content = new FontIcon { Glyph = "\uE72C", FontSize = 15 },
        Width = 36, Height = 32, Padding = new Thickness(0), Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
    private CancellationTokenSource? search;
    private NearbyHost[] nearby = [];
    private bool hasSearched;

    internal ViewerHostPicker(Func<KnownHost[]> saved, Action<ViewerHost> select, bool discoveryEnabled, Func<string?>? localServiceName,
        AppPreferencesStore preferences, Func<ViewerHost, MenuFlyout> computerMenu, ComputerPreviews previews,
        Func<ViewerHost, ComputerPreview?> preview)
    {
        this.saved = saved;
        this.select = select;
        this.discoveryEnabled = discoveryEnabled;
        this.localServiceName = localServiceName;
        this.preferences = preferences;
        this.computerMenu = computerMenu;
        this.previews = previews;
        this.preview = preview;
        Spacing = 8;
        heading.Text = discoveryEnabled ? "Nearby and paired" : "Paired computers";
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(progress, 1);
        Grid.SetColumn(layout, 2);
        Grid.SetColumn(refresh, 3);
        AutomationProperties.SetAutomationId(layout, "ComputerLayout");
        layout.Click += (_, _) =>
        {
            preferences.Update(preferences.Current with { ComputerCards = !cards });
            UpdateHosts();
        };
        tiles.SizeChanged += (_, _) => ArrangeTiles();
        expiry.Tick += (_, _) => { previews.Expire(); UpdateHosts(); };
        AutomationProperties.SetName(refresh, "Refresh nearby computers");
        ToolTipService.SetToolTip(refresh, "Refresh nearby computers");
        AutomationProperties.SetName(progress, "Looking for nearby computers");
        refresh.HorizontalAlignment = HorizontalAlignment.Right;
        refresh.Visibility = discoveryEnabled ? Visibility.Visible : Visibility.Collapsed;
        row.Children.Add(heading);
        row.Children.Add(progress);
        row.Children.Add(layout);
        row.Children.Add(refresh);
        Children.Add(row);
        Children.Add(status);
        tiles.Visibility = Visibility.Collapsed;
        Children.Add(tiles);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        refresh.Click += async (_, _) => await RefreshAsync();
        scanTimer.Tick += async (_, _) => { if (search is null) await RefreshAsync(); };
    }

    internal static Border DeviceIcon(IconElement icon) => AppAppearance.RoundSurface(new Border
    {
        Width = 38, Height = 38,
        Style = (Style)Application.Current.Resources["DeviceIconStyle"], Child = icon
    }, 10);

    internal void UpdateHosts()
    {
        var rows = ViewerHost.Merge(saved(), nearby, localServiceName?.Invoke());
        if (shown.SequenceEqual(rows) && cards == preferences.Current.ComputerCards && previewRevision == previews.Revision) return;
        shown = rows;
        heading.Text = discoveryEnabled || rows.Any(host => !host.IsSaved) ? "Nearby and paired" : "Paired computers";
        cards = preferences.Current.ComputerCards;
        previewRevision = previews.Revision;
        layout.Content = new FontIcon { Glyph = cards ? "\uE8FD" : "\uE8A9", FontSize = 15 };
        AutomationProperties.SetName(layout, cards ? "Show list" : "Show cards");
        SettingsControls.Describe(layout, cards ? "Show computers in a list without previews." :
            "Show cards. Keep a preview of each paired session on this PC for up to 24 hours.");
        tiles.Children.Clear();
        tiles.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var host in rows)
        {
            var badge = DeviceIcon(new FontIcon { Glyph = "\uE7F8", FontSize = cards ? 28 : 19 });
            var recent = cards ? preview(host) : null;
            var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            details.Children.Add(new TextBlock { Text = host.Name, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            details.Children.Add(new TextBlock { Text = recent is not null ? "Last session" : host.IsSaved ? "Paired" : "Nearby", FontSize = 13,
                Style = (Style)Application.Current.Resources["ViewerSecondaryText"] });
            var tile = new Button { Content = cards ? Card(details, badge, recent) : ListRow(details, badge),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = cards ? new Thickness(10) : new Thickness(12, 10, 14, 10),
                CornerRadius = new CornerRadius(11) };
            AutomationProperties.SetName(tile, $"Connect to {host.Name}");
            AutomationProperties.SetHelpText(tile, host.IsSaved ? "Paired computer" : "Nearby computer");
            ToolTipService.SetToolTip(tile, host.Name);
            tile.Click += (_, _) => select(host);
            if (host.IsSaved) tile.ContextFlyout = computerMenu(host);
            tiles.Children.Add(tile);
        }
        ArrangeTiles();
        ApplyAppearance();
    }

    private void ArrangeTiles()
    {
        int columns = cards ? Math.Clamp((int)((tiles.ActualWidth + 8) / (184 * Math.Max(1, preferences.Current.TextSize / 100d))),
            1, shown.Length > 2 ? 3 : 2) : 1;
        int rows = (tiles.Children.Count + columns - 1) / columns;
        if (tiles.ColumnDefinitions.Count != columns || tiles.RowDefinitions.Count != rows)
        {
            tiles.ColumnDefinitions.Clear();
            tiles.RowDefinitions.Clear();
            for (int i = 0; i < columns; i++) tiles.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < rows; i++) tiles.RowDefinitions.Add(new() { Height = GridLength.Auto });
        }
        for (int i = 0; i < tiles.Children.Count; i++)
        {
            Grid.SetColumn((FrameworkElement)tiles.Children[i], i % columns);
            Grid.SetRow((FrameworkElement)tiles.Children[i], i / columns);
        }
    }

    private static Grid ListRow(StackPanel details, Border badge)
    {
        var row = new Grid { ColumnSpacing = 11 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var chevron = new FontIcon { Glyph = "\uE76C", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(badge);
        Grid.SetColumn(details, 1); row.Children.Add(details);
        Grid.SetColumn(chevron, 2); row.Children.Add(chevron);
        return row;
    }

    private static StackPanel Card(StackPanel details, Border badge, ComputerPreview? recent)
    {
        var surface = AppAppearance.RoundSurface(new Border
        {
            Height = 108, Style = (Style)Application.Current.Resources["DeviceIconStyle"]
        }, 6);
        if (recent is null)
        {
            badge.Background = null;
            surface.Child = badge;
        }
        else
        {
            var image = new WriteableBitmap(recent.Width, recent.Height);
            using (var stream = image.PixelBuffer.AsStream()) stream.Write(recent.Bgra);
            image.Invalidate();
            surface.Child = AppAppearance.RoundSurface(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Child = new Image { Source = image, Stretch = Stretch.Uniform }
            }, 6);
        }
        return new StackPanel { Spacing = 8, Children = { surface, details } };
    }

    internal void ApplyAppearance()
    {
        var settings = preferences.Current;
        if (cards) ArrangeTiles();
        foreach (var button in tiles.Children.OfType<Button>()) AppAppearance.ApplyPanelButton(button, settings);
        AppAppearance.ApplyTypography(this, settings);
    }

    internal void StartDiscovery()
    {
        previews.Expire();
        expiry.Start();
        if (discoveryEnabled) scanTimer.Start();
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (search is not null) return;
        UpdateHosts();
        if (!discoveryEnabled)
        {
            status.Text = tiles.Children.Count == 0 ? "Nearby discovery is off. Connect manually to add a computer." : "";
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        using var lookup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        search = lookup;
        refresh.IsEnabled = false;
        if (!hasSearched && tiles.Children.Count == 0) ShowSearching();
        else progress.IsActive = true;
        progress.Visibility = Visibility.Visible;
        try
        {
            var results = await Task.Run(() => NearbyHosts.FindAsync(lookup.Token), lookup.Token);
            if (search != lookup) return;
            lookup.Token.ThrowIfCancellationRequested();
            hasSearched = true;
            nearby = results;
            UpdateHosts();
            status.Text = tiles.Children.Count == 0 ? "No computers found. Open Sill on the other computer and check that it’s on the same network." : "";
        }
        catch (Exception error) when (error is OperationCanceledException or COMException or UnauthorizedAccessException or InvalidOperationException or IOException
            or System.Net.NetworkInformation.NetworkInformationException or System.Net.Sockets.SocketException)
        {
            if (search == lookup) status.Text = "Nearby discovery is unavailable. You can still connect manually.";
        }
        finally
        {
            if (search == lookup)
            {
                search = null;
                EndSearchUi();
            }
        }
    }

    internal void StopSearch()
    {
        expiry.Stop();
        scanTimer.Stop();
        var previous = search;
        search = null;
        previous?.Cancel();
        EndSearchUi();
    }

    private void ShowSearching()
    {
        progress.IsActive = true;
        progress.Visibility = Visibility.Visible;
        status.Visibility = Visibility.Visible;
        status.Text = "Looking for nearby computers…";
    }

    private void EndSearchUi()
    {
        refresh.IsEnabled = true;
        progress.IsActive = false;
        progress.Visibility = Visibility.Collapsed;
        if (status.Text == "Looking for nearby computers…") status.Text = "";
        status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    public void Dispose() => StopSearch();
}
