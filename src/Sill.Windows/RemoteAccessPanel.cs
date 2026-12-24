using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Networking;

namespace Sill.Windows;

internal sealed class RemoteAccessPanel
{
    internal UIElement Content { get; }
    internal RemoteAccessPanel(RemoteAccessPreferences preferences, Action<RemoteAccessSettings> apply)
    {
        var saved = preferences.Current;
        var enabled = new ToggleSwitch { Header = "Allow paired devices to connect remotely", IsOn = saved.Enabled };
        var internet = new ToggleSwitch { Header = "Allow connections from the internet", IsOn = saved.Internet };
        var address = new TextBox { Header = "VPN host name or remote IP address", Text = saved.Address, MaxLength = 253 };
        var port = new TextBox { Header = "External port (optional)", Text = saved.Port?.ToString() ?? "", MaxLength = 5 };
        var kind = SettingsControls.Choices("Address type", "VPN", "Internet");
        SettingsControls.Describe(address, "Use the name or address a paired device can reach from outside this network.");
        SettingsControls.Describe(port, "Leave blank when the remote address uses the same port as this PC.");
        SettingsControls.Describe(kind, "Tell paired devices whether this address is on a private VPN or the public internet.");
        kind.SelectedIndex = saved.Kind == "internet" ? 1 : 0;
        var save = new Button { Content = "Save remote access" };
        var status = new TextBlock { Text = preferences.Error ?? (saved.Enabled ? "Remote access is enabled for paired devices." : "Remote access stays off until you save."), TextWrapping = TextWrapping.Wrap };
        var body = new StackPanel { Spacing = 10 };
        foreach (var item in new UIElement[] {
            SettingsControls.SwitchRow(enabled, "Allow previously paired devices to reach this host from another network."),
            SettingsControls.SwitchRow(internet, "Accept paired connections from public addresses. Sill leaves your router and firewall settings unchanged."),
            address, port, kind, new TextBlock
        {
            Text = "Pair on your local network first. Use an address reachable through your VPN or router. Sill authenticates paired devices and leaves router and firewall settings unchanged.",
            Style = (Style)Application.Current.Resources["ViewerSecondaryText"],
            TextWrapping = TextWrapping.Wrap
        }, save, status }) body.Children.Add(item);
        bool synchronizing = false;
        // Turning a switch off revokes sessions immediately, including while editing an address.
        enabled.Toggled += (_, _) =>
        {
            if (!synchronizing && !enabled.IsOn) Apply(preferences.Current with { Enabled = false });
        };
        internet.Toggled += (_, _) =>
        {
            if (!synchronizing && !internet.IsOn) Apply(preferences.Current with { Internet = false, Enabled = preferences.Current.Kind == "internet" ? false : preferences.Current.Enabled });
        };
        save.Click += (_, _) =>
        {
            int? externalPort = null;
            if (!string.IsNullOrWhiteSpace(port.Text))
            {
                if (!int.TryParse(port.Text, out int parsed) || parsed is < 1 or > 65535)
                { status.Text = "Enter an external port from 1 to 65535."; return; }
                externalPort = parsed;
            }
            Apply(new(enabled.IsOn, internet.IsOn, address.Text, externalPort, kind.SelectedIndex == 1 ? "internet" : "vpn"));
        };
        void Apply(RemoteAccessSettings value)
        {
            try
            {
                apply(value);
                synchronizing = true;
                try { enabled.IsOn = value.Enabled; internet.IsOn = value.Internet; }
                finally { synchronizing = false; }
                status.Text = value.Enabled ? "Remote access is enabled for paired devices." : "Remote access is off.";
            }
            catch (Exception error) when (error is ArgumentException or System.IO.IOException or System.UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            { status.Text = "Could not save remote access. " + (error is ArgumentException ? error.Message : "Check local settings storage."); }
        }
        Content = new Expander { Header = "Remote access", Content = body, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
    }
}
