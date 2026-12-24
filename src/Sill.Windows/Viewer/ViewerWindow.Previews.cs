using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private readonly StackPanel previewItems = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly ToggleButton previewToggle = new()
    {
        IsChecked = true, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center,
        MinWidth = 38, Height = 32, Padding = new Thickness(8, 0, 8, 0), BorderThickness = new Thickness(0)
    };
    private readonly ScrollViewer previewStrip = new() { Visibility = Visibility.Collapsed, HorizontalScrollMode = ScrollMode.Enabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly Dictionary<uint, PreviewTile> previewTiles = [];
    private readonly List<uint> recentWindows = [];
    private bool pointerOverPreviews, revealFocusedPreview, receivedWindowFocus;
    private readonly Dictionary<string, BitmapImage> remoteIcons = new(StringComparer.Ordinal);
    private readonly HashSet<string> loadingIcons = new(StringComparer.Ordinal);
    private bool useAppIconsInWindowSwitcher;
    private long iconGeneration;
    private readonly Button compact = new() { Content = "Picture in picture", IsEnabled = false, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button restoreView = new() { Content = "Return to viewer", HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(4), Visibility = Visibility.Collapsed };
    private Dictionary<UIElement, Visibility>? regularControls;
    private AppWindowPresenter? previousPresenter;
    private Thickness regularPadding;
    private double regularSpacing;

    private FrameworkElement BuildWindowPreviews()
    {
        var icon = new PathIcon
        {
            Width = 18, Height = 14,
            Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry),
                "F0 M1,0 H7 Q8,0 8,1 V9 Q8,10 7,10 H1 Q0,10 0,9 V1 Q0,0 1,0 Z M1,1 H7 V9 H1 Z " +
                "M11,0 H17 Q18,0 18,1 V9 Q18,10 17,10 H11 Q10,10 10,9 V1 Q10,0 11,0 Z M11,1 H17 V9 H11 Z " +
                "M0,12 H8 V13 H0 Z M10,12 H18 V13 H10 Z")
        };
        previewToggle.Content = icon;
        if (!AppAppearance.HighContrast)
        {
            icon.Style = (Style)Application.Current.Resources["PreviewToggleGlyphStyle"];
            previewToggle.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var resources = previewToggle.Resources;
            resources["ToggleButtonBackgroundChecked"] = new SolidColorBrush(global::Windows.UI.Color.FromArgb(45, 128, 128, 128));
            resources["ToggleButtonBackgroundCheckedPointerOver"] = new SolidColorBrush(global::Windows.UI.Color.FromArgb(74, 128, 128, 128));
            resources["ToggleButtonBackgroundCheckedPressed"] = new SolidColorBrush(global::Windows.UI.Color.FromArgb(92, 128, 128, 128));
        }
        AutomationProperties.SetName(previewToggle, "Window previews");
        AutomationProperties.SetHelpText(previewToggle, "Show or hide the row of windows below the toolbar.");
        previewToggle.RegisterPropertyChangedCallback(ToggleButton.IsCheckedProperty, (_, _) =>
        {
            ToolTipService.SetToolTip(previewToggle, previewToggle.IsChecked == true ? "Hide window previews" : "Show window previews");
            ShowPreviewStrip();
        });
        ToolTipService.SetToolTip(previewToggle, "Hide window previews");
        previewStrip.Content = previewItems;
        previewStrip.PointerEntered += (_, _) => pointerOverPreviews = true;
        previewStrip.PointerExited += (_, _) =>
        {
            pointerOverPreviews = false;
            if (currentCatalog is { } catalog) UpdateWindowPreviews(catalog);
        };
        previewStrip.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!windowClosed && revealFocusedPreview && currentCatalog is { } catalog) UpdateWindowPreviews(catalog);
        });
        AutomationProperties.SetName(previewStrip, "Window previews");
        return previewStrip;
    }

    private void UpdateWindowPreviews(RemoteCatalog catalog)
    {
        if (catalog.Locked == true)
        {
            ClearWindowPreviews();
            return;
        }
        compact.IsEnabled = SourceChoice.Parse(catalog.Active)?.Kind is SourceKind.Desktop or SourceKind.Window;
        if (!compact.IsEnabled) ExitCompactView();
        var activeSource = SourceChoice.Parse(catalog.Active);
        var byId = catalog.Windows.DistinctBy(window => window.Id).ToDictionary(window => window.Id);
        recentWindows.RemoveAll(id => !byId.ContainsKey(id));
        uint? focused = catalog.FocusedWindowID;
        if (focused.HasValue) receivedWindowFocus = true;
        // Hosts that report window focus omit the ID when a system surface takes focus.
        // Keep their most recent window first until another shareable window gains focus.
        if (!receivedWindowFocus && activeSource is { Kind: SourceKind.Window } app)
            focused = app.Id;
        if (!receivedWindowFocus && menuState?.BundleID is { Length: > 0 } bundle && activeSource?.Kind == SourceKind.Desktop)
        {
            uint recent = recentWindows.FirstOrDefault(id => byId[id].BundleID == bundle);
            focused = recent != 0 ? recent : catalog.Windows.FirstOrDefault(window => window.BundleID == bundle)?.Id;
        }
        if (focused is { } idToPromote && byId.ContainsKey(idToPromote) && (recentWindows.Count == 0 || recentWindows[0] != idToPromote))
        {
            recentWindows.Remove(idToPromote);
            recentWindows.Insert(0, idToPromote);
            revealFocusedPreview = true;
        }
        bool picking = pointerOverPreviews || previewTiles.Values.Any(tile => tile.Button.FocusState == FocusState.Keyboard);
        var ordered = recentWindows.Select(id => byId[id]).Concat(catalog.Windows);
        if (picking) ordered = previewTiles.Keys.Where(byId.ContainsKey).Select(id => byId[id]).Concat(ordered);
        var windows = ordered.DistinctBy(window => window.Id).Take(32).ToArray();
        foreach (uint id in previewTiles.Keys.Except(windows.Select(window => window.Id)).ToArray())
        {
            previewItems.Children.Remove(previewTiles[id].Button);
            previewTiles.Remove(id);
        }
        foreach (var window in windows)
        {
            if (!previewTiles.TryGetValue(window.Id, out var tile))
            {
                var image = new Image { Width = 120, Height = 68, Stretch = Stretch.Uniform };
                var appIcon = new Image { Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
                var windowGlyph = new PathIcon
                {
                    Data = WindowOutline(),
                    Style = (Style)Application.Current.Resources["PreviewWindowGlyphStyle"],
                    Visibility = Visibility.Collapsed
                };
                var preview = new Grid { Width = 120, Height = 68 };
                preview.Children.Add(image);
                preview.Children.Add(appIcon);
                preview.Children.Add(windowGlyph);
                var selectionOutline = new Border
                {
                    Style = (Style)Application.Current.Resources["PreviewSelectionOutlineStyle"],
                    // Extend through the button's fixed padding and stroke without changing its layout.
                    Margin = new Thickness(-8, -6, -8, -6),
                    Visibility = Visibility.Collapsed,
                    IsHitTestVisible = false
                };
                AutomationProperties.SetAccessibilityView(selectionOutline, AccessibilityView.Raw);
                var appLabel = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis,
                    Style = (Style)Application.Current.Resources["ViewerSecondaryText"] };
                var label = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
                var captions = new StackPanel { Spacing = 2, MaxWidth = 120, VerticalAlignment = VerticalAlignment.Center };
                captions.Children.Add(appLabel);
                captions.Children.Add(label);
                var panel = new StackPanel { Spacing = 2 };
                panel.Children.Add(preview);
                panel.Children.Add(captions);
                var content = new Grid();
                content.Children.Add(panel);
                content.Children.Add(selectionOutline);
                var button = new Button { Content = content, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
                    Padding = new Thickness(7, 5, 7, 5), Visibility = Visibility.Collapsed };
                uint id = window.Id;
                button.Click += (_, _) => SelectPreviewSource(new SourceChoice(SourceKind.Window, id));
                previewItems.Children.Add(button);
                AppAppearance.ApplyPanelButton(button, appPreferences.Current);
                AppAppearance.ApplyTypography(captions, appPreferences.Current);
                tile = new(button, image, appIcon, windowGlyph, selectionOutline, appLabel, label, panel, preview, captions);
                previewTiles.Add(id, tile);
            }
            tile.SetCompactLayout(windows.Length == 1 || useAppIconsInWindowSwitcher);
            var labels = WindowPreviewLabels.From(window);
            tile.AppLabel.Text = labels.AppName;
            tile.Label.Text = labels.WindowTitle;
            tile.BundleID = window.BundleID;
            SetPreviewIcon(tile, window.BundleID is { Length: > 0 } bundleID ? remoteIcons.GetValueOrDefault(bundleID) : null);
            ApplyPreviewVisual(tile);
            bool isViewing = activeSource == new SourceChoice(SourceKind.Window, window.Id);
            tile.SelectionOutline.Visibility = isViewing ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(tile.Button, isViewing ? $"Viewing {labels.SelectorText}" : $"View {labels.SelectorText}");
            AutomationProperties.SetItemStatus(tile.Button, isViewing ? "Currently viewing" : "");
            ToolTipService.SetToolTip(tile.Button, isViewing ? $"Viewing {labels.SelectorText}" : labels.SelectorText);
        }
        if (!picking)
        {
            for (int index = 0; index < windows.Length; index++)
            {
                var button = previewTiles[windows[index].Id].Button;
                if (previewItems.Children[index] == button) continue;
                previewItems.Children.Remove(button);
                previewItems.Children.Insert(index, button);
            }
            if (revealFocusedPreview) previewStrip.ChangeView(0, null, null, true);
            revealFocusedPreview = false;
        }
        ShowPreviewStrip();
        RefreshRemoteTitleIcon();
    }

    private void ClearWindowPreviews()
    {
        previewTiles.Clear();
        recentWindows.Clear();
        receivedWindowFocus = revealFocusedPreview = pointerOverPreviews = false;
        previewItems.Children.Clear();
        iconGeneration++;
        remoteIcons.Clear();
        loadingIcons.Clear();
        UpdateRemoteTitleIcon(null);
        compact.IsEnabled = false;
        ShowPreviewStrip();
    }

    private void ShowPreviewStrip()
    {
        bool available = previewTiles.Values.Any(tile => tile.Button.Visibility == Visibility.Visible);
        previewToggle.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        bool show = available && previewToggle.IsChecked == true && appSettingsPage?.Visibility != Visibility.Visible;
        if (regularControls != null) regularControls[previewStrip] = show ? Visibility.Visible : Visibility.Collapsed;
        else if (seamlessControls != null) seamlessControls[previewStrip] = show ? Visibility.Visible : Visibility.Collapsed;
        else if (fullScreenControls != null) fullScreenControls[previewStrip] = show ? Visibility.Visible : Visibility.Collapsed;
        else previewStrip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void SetUseAppIconsInWindowSwitcher(bool enabled)
    {
        if (useAppIconsInWindowSwitcher == enabled) return;
        useAppIconsInWindowSwitcher = enabled;
        foreach (var tile in previewTiles.Values)
        {
            tile.SetCompactLayout(previewTiles.Count == 1 || enabled);
            ApplyPreviewVisual(tile);
        }
        ShowPreviewStrip();
    }

    private void ApplyPreviewVisual(PreviewTile tile)
    {
        if (useAppIconsInWindowSwitcher || !tile.HasThumbnail)
        {
            tile.Image.Visibility = Visibility.Collapsed;
            tile.AppIcon.Width = tile.AppIcon.Height = tile.CompactLayout ? 32 : 48;
            tile.AppIcon.HorizontalAlignment = HorizontalAlignment.Center;
            tile.AppIcon.VerticalAlignment = VerticalAlignment.Center;
            tile.AppIcon.Margin = new Thickness(0);
            tile.AppIcon.Visibility = tile.AppIcon.Source is null ? Visibility.Collapsed : Visibility.Visible;
            tile.WindowGlyph.Visibility = tile.AppIcon.Source is null ? Visibility.Visible : Visibility.Collapsed;
            tile.Button.Visibility = Visibility.Visible;
            return;
        }

        tile.Image.Visibility = tile.HasThumbnail ? Visibility.Visible : Visibility.Collapsed;
        tile.AppIcon.Width = tile.AppIcon.Height = tile.CompactLayout ? 16 : 28;
        tile.AppIcon.HorizontalAlignment = HorizontalAlignment.Left;
        tile.AppIcon.VerticalAlignment = VerticalAlignment.Bottom;
        tile.AppIcon.Margin = new Thickness(tile.CompactLayout ? 2 : 5);
        tile.AppIcon.Visibility = tile.HasThumbnail && tile.AppIcon.Source is not null ? Visibility.Visible : Visibility.Collapsed;
        tile.WindowGlyph.Visibility = Visibility.Collapsed;
        tile.Button.Visibility = tile.HasThumbnail ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshRemoteTitleIcon()
    {
        string? id = null;
        if (!locked && currentCatalog is { } catalog && SourceChoice.Parse(catalog.Active) is { Kind: SourceKind.Window } selected)
            id = catalog.Windows.FirstOrDefault(window => window.Id == selected.Id)?.BundleID;
        UpdateRemoteTitleIcon(id == null ? null : remoteIcons.GetValueOrDefault(id));
    }

    private async void AcceptRemoteIcon(RemoteImage icon)
    {
        if (!windowClosed && Interlocked.Exchange(ref latestCatalog, null) is { } catalog) UpdateCatalog(catalog);
        if (windowClosed || locked || session == null || icon.Image.Length > 512 * 1024 || remoteIcons.ContainsKey(icon.Id) ||
            loadingIcons.Count >= 128) return;
        if (!loadingIcons.Add(icon.Id)) return;
        long generation = iconGeneration;
        try
        {
            var bitmap = await ReadSmallImageAsync(icon.Image, BitmapDecoder.PngDecoderId, 512, 64);
            if (bitmap == null || generation != iconGeneration || windowClosed || locked) return;
            if (remoteIcons.Count >= 512) remoteIcons.Remove(remoteIcons.Keys.First());
            remoteIcons[icon.Id] = bitmap;
            foreach (var tile in previewTiles.Values.Where(tile => tile.BundleID == icon.Id))
            {
                SetPreviewIcon(tile, bitmap);
                ApplyPreviewVisual(tile);
            }
            RefreshRemoteTitleIcon();
            if (appList.ItemsPanelRoot is ItemsStackPanel panel)
                for (int i = Math.Max(0, panel.FirstCacheIndex); i <= panel.LastCacheIndex && i < appList.Items.Count; i++)
                    if (appList.Items[i] is RemoteApp app && app.BundleID == icon.Id &&
                        appList.ContainerFromIndex(i) is ListViewItem { ContentTemplateRoot: Grid row })
                        SetAppIcon(row, bitmap);
        }
        catch (Exception error) when (error is IOException or ArgumentException or COMException) { }
        finally { if (generation == iconGeneration) loadingIcons.Remove(icon.Id); }
    }

    private static async Task<BitmapImage?> ReadSmallImageAsync(byte[] data, Guid codec, uint limit, int displayWidth)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(data);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(codec, stream);
        if (decoder.PixelWidth == 0 || decoder.PixelWidth > limit || decoder.PixelHeight == 0 || decoder.PixelHeight > limit) return null;
        stream.Seek(0);
        var bitmap = new BitmapImage { DecodePixelWidth = displayWidth };
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    private async void AcceptWindowPreview(RemoteImage preview)
    {
        if (!windowClosed && Interlocked.Exchange(ref latestCatalog, null) is { } catalog)
            UpdateCatalog(catalog);
        if (windowClosed || locked || session == null || preview.Image.Length > 512 * 1024 ||
            !uint.TryParse(preview.Id, CultureInfo.InvariantCulture, out uint id) ||
            !previewTiles.TryGetValue(id, out var tile) || tile.Loading) return;
        tile.Loading = true;
        try
        {
            var bitmap = await ReadSmallImageAsync(preview.Image, BitmapDecoder.JpegDecoderId, 2048, 160);
            if (bitmap == null || windowClosed || locked || !ReferenceEquals(previewTiles.GetValueOrDefault(id), tile)) return;
            tile.Image.Source = bitmap;
            tile.HasThumbnail = true;
            ApplyPreviewVisual(tile);
            ShowPreviewStrip();
        }
        catch (Exception error) when (error is IOException or ArgumentException or COMException) { }
        finally { tile.Loading = false; }
    }

    private static Geometry WindowOutline() => (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry),
        "F0 M2,0 H15 A2,2 0 0 1 17,2 V13 A2,2 0 0 1 15,15 H2 A2,2 0 0 1 0,13 V2 A2,2 0 0 1 2,0 Z " +
        "M2,1 H15 A1,1 0 0 1 16,2 V4 H1 V2 A1,1 0 0 1 2,1 Z " +
        "M1,5 H16 V13 A1,1 0 0 1 15,14 H2 A1,1 0 0 1 1,13 Z");

    private static void SetPreviewIcon(PreviewTile tile, BitmapImage? icon)
    {
        tile.AppIcon.Source = icon;
    }

    private sealed class PreviewTile(Button button, Image image, Image appIcon, PathIcon windowGlyph, Border selectionOutline,
        TextBlock appLabel, TextBlock label, StackPanel panel, Grid preview, StackPanel captions)
    {
        internal Button Button { get; } = button;
        internal Image Image { get; } = image;
        internal Image AppIcon { get; } = appIcon;
        internal PathIcon WindowGlyph { get; } = windowGlyph;
        internal Border SelectionOutline { get; } = selectionOutline;
        internal TextBlock AppLabel { get; } = appLabel;
        internal TextBlock Label { get; } = label;
        internal bool CompactLayout { get; private set; }
        internal void SetCompactLayout(bool compact)
        {
            if (CompactLayout == compact) return;
            CompactLayout = compact;
            panel.Orientation = compact ? Orientation.Horizontal : Orientation.Vertical;
            panel.Spacing = compact ? 8 : 2;
            preview.Width = Image.Width = compact ? 60 : 120;
            preview.Height = Image.Height = compact ? 36 : 68;
            captions.MaxWidth = compact ? 200 : 120;
        }
        internal string? BundleID { get; set; }
        internal bool HasThumbnail { get; set; }
        internal bool Loading { get; set; }
    }

    private Button BuildCompactButton()
    {
        compact.Click += (_, _) =>
        {
            if (regularControls != null || !compact.IsEnabled || pictureScroll.Parent is not Border pictureBorder) return;
            PrepareCompactView();
            ReleaseInput();
            var previous = AppWindow.Presenter;
            try
            {
                var presenter = CompactOverlayPresenter.Create();
                presenter.InitialSize = CompactOverlaySize.Medium;
                AppWindow.SetPresenter(presenter);
            }
            catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException)
            {
                status.Text = "Windows could not open picture in picture.";
                return;
            }
            previousPresenter = previous;
            regularPadding = interfaceRoot.Padding;
            regularSpacing = interfaceRoot.RowSpacing;
            regularControls = interfaceRoot.Children.Where(element => element != pictureBorder && element != restoreView && element != fileCard && element != recordingStopOverlay)
                .ToDictionary(element => element, element => element.Visibility);
            ApplyCanvasChrome();
            foreach (var child in regularControls.Keys) child.Visibility = Visibility.Collapsed;
            interfaceRoot.Padding = new Thickness(0);
            interfaceRoot.RowSpacing = 0;
            if (restoreView.Parent == null) interfaceRoot.Children.Add(restoreView);
            Grid.SetRow(restoreView, Grid.GetRow(pictureBorder));
            restoreView.Visibility = Visibility.Visible;
            restoreView.Focus(FocusState.Programmatic);
            ScheduleViewport();
        };
        restoreView.Click += (_, _) => ExitCompactView();
        return compact;
    }

    private void RestoreRegularView()
    {
        ExitSeamlessMode();
        ExitCompactView();
        if (isFullScreen && !windowClosed) ToggleFullScreen();
    }

    private void ExitCompactView()
    {
        if (regularControls == null) return;
        restoreView.Visibility = Visibility.Collapsed;
        foreach (var (child, visibility) in regularControls) child.Visibility = visibility;
        regularControls = null;
        ApplyCanvasChrome();
        interfaceRoot.Padding = regularPadding;
        interfaceRoot.RowSpacing = regularSpacing;
        if (!windowClosed && previousPresenter != null) AppWindow.SetPresenter(previousPresenter);
        previousPresenter = null;
        if (!windowClosed)
        {
            UpdateViewerTitleBar();
            compact.Focus(FocusState.Programmatic);
            ScheduleViewport();
        }
    }
}
