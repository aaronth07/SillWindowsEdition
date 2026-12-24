using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Sill.Windows;

internal static class SettingsControls
{
    internal static void Describe(FrameworkElement control, string help)
    {
        ToolTipService.SetToolTip(control, help);
        AutomationProperties.SetHelpText(control, help);
        if (control is RadioButtons group)
            foreach (var choice in group.Items.OfType<RadioButton>()) Describe(choice, help);
    }

    internal static Grid Row(string label, Control value, string help)
    {
        var row = new Grid { ColumnSpacing = 8, MinHeight = 36 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = new(1.45, GridUnitType.Star), MaxWidth = 188 });
        var name = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (value is ComboBox combo) combo.Header = null;
        if (value is ToggleSwitch toggle)
        {
            row.ColumnDefinitions[1].Width = GridLength.Auto;
            toggle.Header = null;
            toggle.OnContent = toggle.OffContent = null;
            toggle.MinWidth = 0;
            toggle.HorizontalAlignment = HorizontalAlignment.Right;
            void SyncEnabled() => name.Opacity = toggle.IsEnabled || AppAppearance.HighContrast ? 1 : .65;
            toggle.RegisterPropertyChangedCallback(Control.IsEnabledProperty, (_, _) => SyncEnabled());
            toggle.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => row.Visibility = toggle.Visibility);
            row.Visibility = toggle.Visibility;
            SyncEnabled();
            name.Tapped += (_, e) =>
            {
                if (!toggle.IsEnabled) return;
                toggle.IsOn = !toggle.IsOn;
                e.Handled = true;
            };
        }
        value.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(value, label);
        Describe(value, help);
        ToolTipService.SetToolTip(name, help);
        Grid.SetColumn(value, 1);
        row.Children.Add(name);
        row.Children.Add(value);
        if (value is ComboBox)
        {
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row.SizeChanged += (_, e) =>
            {
                bool stacked = e.NewSize.Width < 270 * Math.Max(1, name.FontSize / 14);
                if ((Grid.GetRow(value) == 1) == stacked) return;
                Grid.SetColumnSpan(name, stacked ? 2 : 1);
                Grid.SetColumn(value, stacked ? 0 : 1);
                Grid.SetColumnSpan(value, stacked ? 2 : 1);
                Grid.SetRow(value, stacked ? 1 : 0);
                row.RowSpacing = stacked ? 5 : 0;
            };
        }
        return row;
    }

    internal static Grid SwitchRow(ToggleSwitch value, string? help = null) => Preference(value, help: help);

    internal static Grid Preference(ToggleSwitch toggle, TextBlock? description = null, string? help = null)
    {
        string title = (string)toggle.Header;
        var row = Row(title, toggle, help ?? description?.Text ?? title);
        var label = (TextBlock)row.Children[0];
        if (description != null)
        {
            label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            row.Children.RemoveAt(0);
            row.Children.Insert(0, new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center,
                Children = { label, description } });
            if (help is null) AutomationProperties.SetHelpText(toggle, "");
            AutomationProperties.GetDescribedBy(toggle).Add(description);
            if (help is null)
            {
                // The description can change, for example after a failed startup registration.
                void SyncTip()
                {
                    ToolTipService.SetToolTip(toggle, description.Text);
                    ToolTipService.SetToolTip(label, description.Text);
                }
                SyncTip();
                description.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => SyncTip());
            }
        }
        return row;
    }

    internal static ComboBox DropDown(string header, string[] choices, string? help = null, string[]? optionHelp = null)
    {
        var box = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (optionHelp is null) box.ItemsSource = choices;
        else
        {
            if (optionHelp.Length != choices.Length) throw new ArgumentException("Each choice needs a description.", nameof(optionHelp));
            for (int i = 0; i < choices.Length; i++)
            {
                var item = new ComboBoxItem { Content = choices[i] };
                Describe(item, optionHelp[i]);
                box.Items.Add(item);
            }
        }
        if (help is not null) Describe(box, help);
        return box;
    }

    internal static RadioButtons Choices(string title, params string[] labels)
    {
        var choices = new RadioButtons { Header = title, MaxColumns = 1, HorizontalAlignment = HorizontalAlignment.Stretch };
        choices.SizeChanged += (_, args) => choices.MaxColumns = args.NewSize.Width >= 520 ? 2 : 1;
        foreach (string label in labels) AddChoice(choices, label);
        if (labels.Length > 0) choices.SelectedIndex = 0;
        return choices;
    }

    internal static void AddChoice(RadioButtons choices, string label, bool enabled = true)
    {
        var item = new RadioButton
        {
            Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
            IsEnabled = enabled
        };
        AutomationProperties.SetName(item, label);
        choices.Items.Add(item);
    }

    internal static void OnChoiceChanged(RadioButtons choices, Action changed)
        => choices.RegisterPropertyChangedCallback(RadioButtons.SelectedIndexProperty, (_, _) => changed());

    internal static void OnChoiceChanged(ComboBox choices, Action changed)
        => choices.SelectionChanged += (_, _) => changed();

    internal static Slider Slider(string title, double minimum, double maximum, double step = 1, string? help = null)
    {
        var slider = new Slider
        {
            Header = title, Minimum = minimum, Maximum = maximum, StepFrequency = step,
            SmallChange = step, LargeChange = step * 5, IsThumbToolTipEnabled = false
        };
        AutomationProperties.SetName(slider, title);
        if (help is not null) Describe(slider, help);
        return slider;
    }

    internal static StackPanel WithValue(Slider slider, Func<double, string> format) =>
        WithValue(slider, format, out _);

    internal static StackPanel WithValue(Slider slider, Func<double, string> format, out TextBlock valueLabel)
    {
        var title = new TextBlock { Text = (string)slider.Header, TextWrapping = TextWrapping.Wrap };
        slider.Header = null;
        var label = valueLabel = new TextBlock { Text = format(slider.Value), TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Right, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto, MaxWidth = 146 });
        header.Children.Add(title);
        Grid.SetColumn(label, 1);
        header.Children.Add(label);
        if (ToolTipService.GetToolTip(slider) is string help) ToolTipService.SetToolTip(header, help);
        void UpdateValue()
        {
            if (ToolTipService.GetToolTip(slider) is string) AutomationProperties.SetItemStatus(slider, label.Text);
            else AutomationProperties.SetHelpText(slider, label.Text);
        }
        slider.ValueChanged += (_, args) =>
        {
            label.Text = format(args.NewValue);
            UpdateValue();
        };
        UpdateValue();
        return new StackPanel { Spacing = 2, Children = { header, slider } };
    }
}
