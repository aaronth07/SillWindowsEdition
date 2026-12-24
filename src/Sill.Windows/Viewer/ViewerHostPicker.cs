using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sill.Windows.Networking;

namespace Sill.Windows.Viewer;

internal sealed class ViewerHostPicker : StackPanel, IDisposable
{
    private readonly Func<KnownHost[]> saved;
    private readonly Action<ViewerHost> select;
    private readonly bool discoveryEnabled;
    private readonly Func<string?>? localServiceName;
    private readonly AppPreferencesStore preferences;
    private readonly DispatcherTimer scanTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private ViewerHost[] shown = [];
    private readonly StackPanel tiles = new() { Spacing = 8 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
        Style = (Style)Application.Current.Resources["ViewerSecondaryText"] };
    private readonly ProgressRing progress = new() { Width = 18, Height = 18, Visibility = Visibility.Collapsed };
    private readonly Button refresh = new() { Content = new FontIcon { Glyph = "\uE72C", FontSize = 15 },
        Width = 36, Height = 32, Padding = new Thickness(0), Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
    private CancellationTokenSource? search;
    private NearbyHost[] nearby = [];
    private bool hasSearched;

    internal ViewerHostPicker(Func<KnownHost[]> saved, Action<ViewerHost> select, bool discoveryEnabled, Func<string?>? localServiceName, AppPreferencesStore preferences)
    {
        this.saved = saved;
        this.select = select;
        this.discoveryEnabled = discoveryEnabled;
        this.localServiceName = localServiceName;
        this.preferences = preferences;
        Spacing = 8;
        var label = new TextBlock { Text = discoveryEnabled ? "Nearby and paired" : "Paired computers", FontSize = 19, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetHeadingLevel(label, AutomationHeadingLevel.Level2);
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(progress, 1);
        Grid.SetColumn(refresh, 2);
        AutomationProperties.SetName(refresh, "Refresh nearby computers");
        ToolTipService.SetToolTip(refresh, "Refresh nearby computers");
        AutomationProperties.SetName(progress, "Looking for nearby computers");
        refresh.HorizontalAlignment = HorizontalAlignment.Right;
        refresh.Visibility = discoveryEnabled ? Visibility.Visible : Visibility.Collapsed;
        row.Children.Add(label);
        row.Children.Add(progress);
        row.Children.Add(refresh);
        Children.Add(row);
        Children.Add(status);
        tiles.Visibility = Visibility.Collapsed;
        Children.Add(tiles);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        refresh.Click += async (_, _) => await RefreshAsync();
        scanTimer.Tick += async (_, _) => { if (search is null) await RefreshAsync(); };
    }

    internal static Border DeviceIcon(IconElement icon) => new()
    {
        Width = 38, Height = 38, CornerRadius = new CornerRadius(10),
        Style = (Style)Application.Current.Resources["DeviceIconStyle"], Child = icon
    };

    internal void UpdateHosts()
    {
        var rows = ViewerHost.Merge(saved(), nearby, localServiceName?.Invoke());
        if (shown.SequenceEqual(rows)) return;
        shown = rows;
        tiles.Children.Clear();
        tiles.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var host in rows)
        {
            var badge = DeviceIcon(new FontIcon { Glyph = "\uE7F8", FontSize = 19 });
            var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            details.Children.Add(new TextBlock { Text = host.Name, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            details.Children.Add(new TextBlock { Text = host.IsSaved ? "Paired" : "Nearby", FontSize = 13,
                Style = (Style)Application.Current.Resources["ViewerSecondaryText"] });
            var grid = new Grid { ColumnSpacing = 11 };
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var chevron = new FontIcon { Glyph = "\uE76C", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            grid.Children.Add(badge);
            Grid.SetColumn(details, 1); grid.Children.Add(details);
            Grid.SetColumn(chevron, 2); grid.Children.Add(chevron);
            var tile = new Button { Content = grid, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(12, 10, 14, 10),
                CornerRadius = new CornerRadius(11) };
            AutomationProperties.SetName(tile, $"Connect to {host.Name}");
            AutomationProperties.SetHelpText(tile, host.IsSaved ? "Paired computer" : "Nearby computer");
            ToolTipService.SetToolTip(tile, host.Name);
            tile.Click += (_, _) => select(host);
            tiles.Children.Add(tile);
        }
        ApplyAppearance();
    }

    internal void ApplyAppearance()
    {
        var settings = preferences.Current;
        foreach (var button in tiles.Children.OfType<Button>()) AppAppearance.ApplyPanelButton(button, settings);
        AppAppearance.ApplyTypography(this, settings);
    }

    internal void StartDiscovery()
    {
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
