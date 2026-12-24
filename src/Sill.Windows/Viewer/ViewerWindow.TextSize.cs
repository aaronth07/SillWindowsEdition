using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private readonly Button textSizeButton = new() { MinWidth = 70, Height = 32, Padding = new Thickness(8, 0, 8, 0) };
    private Action? refreshTextSizeControls;

    private void UpdateTextSizeControls() => refreshTextSizeControls?.Invoke();

    private Button BuildTextSizeButton()
    {
        textSizeButton.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
        AutomationProperties.SetName(textSizeButton, "Host text size");
        var smaller = new Button { Content = "A-", MinWidth = 48 };
        var larger = new Button { Content = "A+", MinWidth = 48 };
        var reset = new Button { Content = "Automatic" };
        AutomationProperties.SetName(smaller, "Decrease host text size");
        AutomationProperties.SetName(larger, "Increase host text size");
        AutomationProperties.SetName(reset, "Use automatic host text size");
        smaller.Click += (_, _) => { if (textScale.IsEnabled) textScale.Value = textScale.Value == 0 ? 1 : Math.Max(1, textScale.Value - 1); };
        larger.Click += (_, _) => { if (textScale.IsEnabled) textScale.Value = textScale.Value == 0 ? 3 : Math.Min(textScale.Maximum, textScale.Value + 1); };
        reset.Click += (_, _) => { if (textScale.IsEnabled) textScale.Value = 0; };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { smaller, larger, reset } };
        textScaleRow = SettingsControls.WithValue(textScale, value => TextScaleLabels[(int)value], out var textSizeValue);
        var panel = new StackPanel { Width = 280, Spacing = 12, Children = { textScaleRow, actions,
            SettingsNote("Applies live to the selected host window by adjusting its requested size. The host controls whether the window can resize.") } };
        textSizeButton.Flyout = ScrollableViewerFlyout(panel, 280);
        textScale.ValueChanged += (_, _) => RefreshTextSize();
        void RefreshTextSize()
        {
            string value = (int)textScale.Value == 0 ? isSeamless ? "100% (automatic fit)" : "Automatic" : TextScaleLabels[(int)textScale.Value];
            textSizeButton.Content = "Aa " + ((int)textScale.Value == 0 ? isSeamless ? "100%" : "Auto" : value);
            textSizeValue.Text = value;
            AutomationProperties.SetHelpText(textScale, value);
            ToolTipService.SetToolTip(textSizeButton, "Host text size: " + value);
            AutomationProperties.SetHelpText(textSizeButton, "Current host text size: " + value);
            smaller.IsEnabled = textScale.Value != 1;
            larger.IsEnabled = textScale.Value < textScale.Maximum;
        }
        refreshTextSizeControls = RefreshTextSize;
        RefreshTextSize();
        return textSizeButton;
    }
}
