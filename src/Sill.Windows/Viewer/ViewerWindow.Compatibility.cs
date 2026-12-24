using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Networking;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private Action? refreshCompatibilityControls;
    private bool autoMacCompatibility;

    private void OnCompatibilityPreferenceChanged()
    {
        if (autoMacCompatibility == appPreferences.Current.AutoMacCompatibility) return;
        autoMacCompatibility = appPreferences.Current.AutoMacCompatibility;
        if (session is not null && TryReadPort(out int number) && ViewerClient.IsHostAddress(address.Text))
            client.RefreshMacCompatibility(address.Text, number);
        refreshCompatibilityControls?.Invoke();
    }

    private FrameworkElement BuildMacCompatibilitySettings()
    {
        var hosts = new ComboBox { Header = "Paired computer", HorizontalAlignment = HorizontalAlignment.Stretch };
        SettingsControls.Describe(hosts, "Choose which paired Mac this setting applies to.");
        var mode = SettingsControls.DropDown("Mac compatibility features", ["Follow app setting", "On for this Mac", "Off for this Mac"],
            "Use extra features that this Mac advertises, or limit this pairing to standard Sill.");
        var detail = SettingsNote("");
        var reconnect = new Button { Content = "Reconnect to apply video settings", Visibility = Visibility.Collapsed };
        var content = new StackPanel { Spacing = 8, Children = { hosts, mode, detail, reconnect } };
        var section = SettingsGroup("Mac compatibility", content);
        AutomationProperties.SetAutomationId(hosts, "MacCompatibilityHost");
        AutomationProperties.SetAutomationId(mode, "MacCompatibilityMode");
        AutomationProperties.SetAutomationId(detail, "MacCompatibilityStatus");
        bool refreshing = false;
        KnownHost[] choices = [];
        KnownHost? selected = null;
        void Refresh()
        {
            if (refreshing || windowClosed) return;
            refreshing = true;
            try
            {
                var available = client.KnownHosts.OrderBy(host => host.Name ?? host.Address, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(host => host.Address, StringComparer.OrdinalIgnoreCase).ThenBy(host => host.Port).ToArray();
                if (!choices.SequenceEqual(available))
                {
                    choices = available;
                    hosts.ItemsSource = choices.Select(host => string.IsNullOrWhiteSpace(host.Name) || choices.Any(other => other != host &&
                        string.Equals(other.Name, host.Name, StringComparison.CurrentCultureIgnoreCase))
                        ? $"{PairingManager.CleanLabel(host.Name, host.Address)} ({host.Address}, {host.Port})" : host.Name).ToArray();
                }
                var endpoint = TryReadPort(out int number) ? choices.FirstOrDefault(host =>
                    string.Equals(host.Address, address.Text.Trim(), StringComparison.OrdinalIgnoreCase) && host.Port == number) : null;
                if (session is not null) selected = endpoint;
                else if (selected is null || !choices.Contains(selected)) selected = endpoint ?? choices.FirstOrDefault();
                bool temporary = session is not null && endpoint is null;
                hosts.Visibility = temporary ? Visibility.Collapsed : Visibility.Visible;
                hosts.SelectedIndex = selected is null ? -1 : Array.IndexOf(choices, selected);
                hosts.IsEnabled = session is null && choices.Length > 1;
                var state = temporary && number > 0 && ViewerClient.IsHostAddress(address.Text)
                    ? client.CompatibilityFor(address.Text, number, appPreferences.Current.AutoMacCompatibility)
                    : selected is null ? null : client.CompatibilityFor(selected.Address, selected.Port, appPreferences.Current.AutoMacCompatibility);
                bool windows = state is { IsWindowsHost: true };
                section.Header = windows ? "Windows host compatibility" : "Mac compatibility";
                mode.Visibility = temporary || windows ? Visibility.Collapsed : Visibility.Visible;
                mode.IsEnabled = !temporary && state is { UiEnabled: true };
                mode.SelectedIndex = state?.Override switch { true => 1, false => 2, _ => 0 };
                detail.Text = state?.Status ?? "Pair a computer to choose its compatibility settings.";
                reconnect.Visibility = !temporary && session is not null && state is { ReconnectRequired: true } && (state.HandshakeHlg || requestHdr.IsOn)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            finally { refreshing = false; }
        }
        hosts.SelectionChanged += (_, _) =>
        {
            if (refreshing || hosts.SelectedIndex < 0 || hosts.SelectedIndex >= choices.Length) return;
            selected = choices[hosts.SelectedIndex]; Refresh();
        };
        mode.SelectionChanged += (_, _) =>
        {
            if (refreshing || selected is null || !mode.IsEnabled || mode.SelectedIndex < 0) return;
            try { client.SetMacCompatibility(selected.Address, selected.Port, mode.SelectedIndex switch { 1 => true, 2 => false, _ => null }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or ArgumentException)
            { Refresh(); detail.Text = "Windows could not save the compatibility setting for this computer."; return; }
            Refresh();
        };
        reconnect.Click += async (_, _) =>
        {
            if (activeSession is not { IsCompleted: false } current || session is null || selected is null) return;
            string previousAddress = address.Text;
            double previousPort = port.Value;
            reconnect.Visibility = Visibility.Collapsed;
            CancelSession();
            await current;
            if (!closing && !windowClosed && session is null && address.Text == previousAddress && port.Value == previousPort &&
                TryReadPort(out int number) && client.IsPaired(previousAddress, number)) activeSession = StartSessionAsync();
        };
        section.Loaded += (_, _) => { refreshCompatibilityControls = Refresh; Refresh(); };
        section.Unloaded += (_, _) => { if (refreshCompatibilityControls == Refresh) refreshCompatibilityControls = null; };
        return section;
    }
}
