using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private readonly ComboBox seamlessSource = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Switch window",
        SelectionChangedTrigger = ComboBoxSelectionChangedTrigger.Committed, Visibility = Visibility.Collapsed
    };
    private bool updatingSeamlessPicker;

    private StackPanel BuildSeamlessActions()
    {
        var actions = new StackPanel { Spacing = 8 };
        actions.Children.Add(BuildSeamlessWindowButtons());
        AutomationProperties.SetName(seamlessSource, "Switch window");
        ToolTipService.SetToolTip(seamlessSource, "Switch windows without leaving seamless mode");
        seamlessSource.SelectionChanged += (_, _) =>
        {
            if (updatingSeamlessPicker || !isSeamless || locked || !seamlessFlyoutOpen ||
                seamlessSource.SelectedItem is not SourceRow { Source.Kind: SourceKind.Window } row) return;
            // A menu can stay open while the host closes or renames a window.
            if (currentCatalog?.Windows?.Any(window => window.Id == row.Source.Id) != true) return;
            if (sources.SelectedItem is SourceRow active && active.Source == row.Source) return;
            viewerToolsFlyout?.Hide();
            SelectPreviewSource(row.Source);
        };
        seamlessSource.DropDownClosed += (_, _) =>
        {
            if (seamlessFlyoutOpen) RefreshSeamlessSourcePicker();
        };
        var sourceRow = new Grid { ColumnSpacing = 4 };
        sourceRow.ColumnDefinitions.Add(new());
        sourceRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        SetToolbarIcon(seamlessSourceCommands, "\uE712", "Window actions");
        seamlessSourceCommands.Flyout = BuildSourceActionsFlyout();
        sourceRow.Children.Add(seamlessSource);
        Grid.SetColumn(seamlessSourceCommands, 1);
        sourceRow.Children.Add(seamlessSourceCommands);
        actions.Children.Add(sourceRow);

        var controls = SettingsControls.DropDown("Window controls", ["Floating", "Match app", "Glass", "Acrylic"], optionHelp: SeamlessHeaderHelp);
        controls.SelectionChangedTrigger = ComboBoxSelectionChangedTrigger.Committed;
        controls.SelectedIndex = seamlessHeaderStyle.SelectedIndex;
        controls.SelectionChanged += (_, _) =>
        {
            if (controls.SelectedIndex >= 0 && seamlessHeaderStyle.SelectedIndex != controls.SelectedIndex)
                seamlessHeaderStyle.SelectedIndex = controls.SelectedIndex;
        };
        SettingsControls.OnChoiceChanged(seamlessHeaderStyle, () => controls.SelectedIndex = seamlessHeaderStyle.SelectedIndex);
        actions.Children.Add(SettingsControls.Row("Window controls", controls, "Float the controls or give the window a title strip."));
        var icon = new ToggleSwitch { Header = showStreamingIcon.Header, IsOn = showStreamingIcon.IsOn };
        icon.Toggled += (_, _) => showStreamingIcon.IsOn = icon.IsOn;
        showStreamingIcon.Toggled += (_, _) => icon.IsOn = showStreamingIcon.IsOn;
        actions.Children.Add(SettingsControls.SwitchRow(icon, StreamingIconHelp));
        actions.Children.Add(BuildSeamlessShortcuts());
        return actions;
    }

    private void RefreshSeamlessSourcePicker()
    {
        if (seamlessSource.IsDropDownOpen && isSeamless && !locked) return;
        updatingSeamlessPicker = true;
        try
        {
            var availableIds = currentCatalog?.Windows?.Select(window => window.Id).ToHashSet() ?? [];
            var windows = isSeamless && !locked
                ? sourceRows.Where(row => row.Source.Kind == SourceKind.Window && availableIds.Contains(row.Source.Id)).ToArray() : [];
            seamlessSource.Visibility = windows.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            bool single = windows.Length <= 1;
            Grid.SetColumn(seamlessSourceCommands, single ? 0 : 1);
            Grid.SetColumnSpan(seamlessSourceCommands, single ? 2 : 1);
            seamlessSourceCommands.Width = single ? double.NaN : 38;
            seamlessSourceCommands.HorizontalAlignment = HorizontalAlignment.Stretch;
            if (single != (seamlessSourceCommands.Content is string))
                seamlessSourceCommands.Content = single ? "Window actions" : new FontIcon { Glyph = "\uE712", FontSize = 16 };
            if (windows.Length <= 1)
            {
                seamlessSource.ItemsSource = null;
                return;
            }
            if (seamlessSource.ItemsSource is not SourceRow[] old || !old.SequenceEqual(windows))
                seamlessSource.ItemsSource = windows;
            var active = (sources.SelectedItem as SourceRow)?.Source;
            seamlessSource.SelectedIndex = Array.FindIndex(windows, row => row.Source == active);
        }
        finally { updatingSeamlessPicker = false; }
    }

    private Grid BuildSeamlessWindowButtons()
    {
        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var label = new TextBlock { Text = "Return to viewer", TextWrapping = TextWrapping.Wrap };
        var shortcut = new TextBlock { Text = "Ctrl+F6", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var caption = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { label, shortcut } };
        var back = new Button { Content = caption, MinHeight = 32, Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 4, 8, 4) };
        AutomationProperties.SetName(back, label.Text);
        AutomationProperties.SetAcceleratorKey(back, shortcut.Text);
        ToolTipService.SetToolTip(back, "Return to viewer (Ctrl+F6)");
        back.Click += (_, _) => ReturnFromSeamlessMenu();
        back.Loaded += (_, _) => AppAppearance.ApplyAccent(back, appPreferences.Current);
        var minimize = new Button();
        var close = new Button();
        SetToolbarIcon(minimize, "\uE921", "Minimize viewer");
        SetToolbarIcon(seamlessMenuMaximize, "\uE922", "Maximize viewer");
        SetToolbarIcon(close, "\uE8BB", "Close viewer");
        foreach (var command in new[] { minimize, seamlessMenuMaximize, close })
            ((FontIcon)command.Content).FontSize = 13;
        close.Style = (Style)Application.Current.Resources["DisconnectButtonStyle"];
        minimize.Click += (_, _) => MinimizeSeamlessViewer();
        seamlessMenuMaximize.Click += (_, _) => { viewerToolsFlyout?.Hide(); ToggleSeamlessMaximize(); };
        close.Click += (_, _) => Close();
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2,
            Children = { minimize, seamlessMenuMaximize, close } };
        Grid.SetColumn(commands, 1);
        row.Children.Add(back);
        row.Children.Add(commands);
        row.SizeChanged += (_, e) =>
        {
            double scale = Math.Max(1, label.FontSize / 14);
            bool stacked = e.NewSize.Width < 130 * scale + 124;
            Grid.SetColumnSpan(back, stacked ? 2 : 1);
            Grid.SetRow(commands, stacked ? 1 : 0);
            Grid.SetColumn(commands, stacked ? 0 : 1);
            Grid.SetColumnSpan(commands, stacked ? 2 : 1);
            commands.HorizontalAlignment = stacked ? HorizontalAlignment.Center : HorizontalAlignment.Right;
            shortcut.Visibility = e.NewSize.Width >= 200 * scale + (stacked ? 0 : 124) ? Visibility.Visible : Visibility.Collapsed;
        };
        return row;
    }

    private void ReturnFromSeamlessMenu()
    {
        if (isSeamless) ToggleSeamlessMode();
    }

    private Grid BuildSeamlessShortcuts()
    {
        var row = new Grid { ColumnSpacing = 4 };
        AddShortcut(hostCommandsButton, CreateHostMenuIcon(), "Menus", "Host menus");
        AddShortcut(textSizeButton, new FontIcon { Glyph = "\uE8E9", FontSize = 16 }, "Text size", "Host text size");
        AddShortcut(clipboardButton, new FontIcon { Glyph = "\uE77F", FontSize = 16 }, "Clipboard", "Clipboard");
        AddShortcut(filesButton, new FontIcon { Glyph = "\uE8B7", FontSize = 16 }, "Files", "Transfer files");
        return row;

        void AddShortcut(Button target, IconElement icon, string title, string name)
        {
            var label = new TextBlock { Text = title, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            var shortcut = new Button
            {
                Content = new StackPanel { Spacing = 4, Children = { icon, label } },
                MinWidth = 0, MinHeight = 36, Padding = new Thickness(2, 6, 2, 6),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch
            };
            AutomationProperties.SetName(shortcut, name);
            ToolTipService.SetToolTip(shortcut, name);
            shortcut.Click += (_, _) =>
            {
                viewerToolsFlyout?.Hide();
                target.Flyout?.ShowAt(seamlessMenuButton);
            };
            shortcut.SizeChanged += (_, e) =>
                label.Visibility = e.NewSize.Width < 66 * Math.Max(1, label.FontSize / 12) ? Visibility.Collapsed : Visibility.Visible;
            var column = new ColumnDefinition();
            Grid.SetColumn(shortcut, row.ColumnDefinitions.Count);
            row.ColumnDefinitions.Add(column);
            row.Children.Add(shortcut);
            void SyncShortcut()
            {
                shortcut.IsEnabled = target.IsEnabled;
                shortcut.Visibility = target.Visibility;
                column.Width = target.Visibility == Visibility.Visible ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            }
            target.RegisterPropertyChangedCallback(Control.IsEnabledProperty, (_, _) => SyncShortcut());
            target.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => SyncShortcut());
            SyncShortcut();
        }
    }
}
