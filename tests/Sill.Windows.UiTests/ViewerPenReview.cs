using System.Threading.Channels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    internal static bool PenHarness;

    // Only the generated XAML tree is rendered. No window activation or pointer injection.
    private static async Task CheckViewerPenAsync(string output, string state)
    {
        Directory.CreateDirectory(output);
        using var identity = HostIdentity.CreateEphemeral();
        using var session = new CancellationTokenSource();
        string pinsPath = Path.Combine(state, "hosts.dpapi");
        byte[] fingerprint = Enumerable.Repeat((byte)1, 32).ToArray();
        SecretFile.Write(pinsPath, Wire.Encode(new[]
        {
            new SavedHost("example.invalid", 7455, fingerprint),
            new SavedHost("alias.example.invalid", 7455, fingerprint),
            new SavedHost("second.example.invalid", 7455, Enumerable.Repeat((byte)2, 32).ToArray())
        }));
        var client = new ViewerClient(identity, pinsPath, "");
        var viewer = new ViewerWindow(client, false, state);
        var outbound = Channel.CreateUnbounded<WireMessage>();
        var original = (Grid)viewer.Content;
        SetPrivateField(viewer, "session", session);
        SetPrivateField(viewer, "outbound", outbound);
        try
        {
            var address = GetPrivateField<TextBox>(viewer, "address");
            address.Text = "example.invalid";
            var stock = Catalog(new(SourceKind.Window, 17), [new(17, "Example drawing", "Drawing app", Width: 640, Height: 360)]) with
            { Pencil = 1, HostPlatform = "macos" };
            ApplyCatalog(viewer, stock);
            SetSyntheticPicture(viewer);
            var toggle = GetPrivateField<ToggleSwitch>(viewer, "penPressure");
            if (toggle.Visibility != Visibility.Visible || !toggle.IsEnabled || toggle.IsOn || stock.SillMacFeatures is not null)
                throw new InvalidOperationException("Stock pen support did not expose the default-off pen setting.");
            var tools = (Flyout)GetPrivateField<Button>(viewer, "toolsButton").Flyout;
            var scroll = (ScrollViewer)tools.Content;
            tools.Content = null;
            var content = (FrameworkElement)scroll.Content;
            content.Width = 380;
            scroll.MaxHeight = 620;
            var surface = new FlyoutPresenter { Content = scroll, Padding = new Thickness(16),
                Style = tools.FlyoutPresenterStyle, RequestedTheme = ElementTheme.Dark };
            viewer.Content = surface;
            var group = Children<Expander>(content).Single(expander => Equals(expander.Header, "Input and sound"));
            group.IsExpanded = true;
            await UntilAsync(() => group.IsLoaded && group.ActualHeight > 100, "expanded input settings");
            await Task.Delay(180);
            await RenderAsync(surface, 420, 720, Path.Combine(output, "viewer-pen-stock-default.png"));
            var command = GetPrivateField<ToggleSwitch>(viewer, "ctrlCommand");
            var word = GetPrivateField<ToggleSwitch>(viewer, "ctrlWordDelete");
            if (!command.IsOn || !word.IsOn || !command.IsLoaded || !word.IsLoaded)
                throw new InvalidOperationException("Mac keyboard mappings must appear together and default on.");
            command.IsOn = false;
            if (!word.IsOn) throw new InvalidOperationException("The Command setting changed word deletion.");
            command.IsOn = true;
            if (!Children<ToggleSwitch>(group).Contains(toggle) ||
                Children<ToggleSwitch>(content).Count(control => AutomationProperties.GetName(control) == "Pen pressure and tilt") != 1 ||
                toggle.Parent is not Grid row || row.Visibility != Visibility.Visible ||
                !Children<TextBlock>(row).Any(label => label.Text == "Pen pressure and tilt" && label.ActualWidth > 0) ||
                !toggle.IsLoaded || toggle.ActualWidth <= 0 || toggle.ActualHeight <= 0)
                throw new InvalidOperationException("The pen toggle has no visible layout or appears outside its single input setting.");
            var automation = (IToggleProvider)new ToggleSwitchAutomationPeer(toggle).GetPattern(PatternInterface.Toggle);
            automation.Toggle();
            if (!toggle.IsOn || !new ViewerClient(identity, pinsPath, "").PenPressureEnabled("alias.example.invalid", 7455))
                throw new InvalidOperationException("Automation could not enable and persist the connected host's pen setting.");
            await RenderAsync(surface, 420, 720, Path.Combine(output, "viewer-pen-stock-enabled.png"));

            // Exercise the real setting's cleanup hook against the production pen state and outbound queue.
            var pen = GetPrivateField<ViewerPen>(viewer, "pen");
            var reading = new ViewerPenReading(.4, .4, .7f, 20, -10, 1_000_000, true);
            pen.Down(5, reading, input => outbound.Writer.TryWrite(new(MessageKind.Pen, 0, false, input.Encode())));
            while (outbound.Reader.TryRead(out _)) { }
            long inputCount = GetPrivateField<long>(viewer, "sentInputCount");
            automation.Toggle();
            if (GetPrivateField<long>(viewer, "sentInputCount") != inputCount)
                throw new InvalidOperationException("Queued pen input was counted before transmission.");
            var callbacks = viewer.CreateCallbacks();
            var phases = new List<PenPhase>();
            while (outbound.Reader.TryRead(out var message))
                if (message.Kind == MessageKind.Pen)
                {
                    callbacks.SendingInput!();
                    phases.Add(PenInput.Parse(message.Payload)!.Phase);
                }
            if (pen.IsDown || !phases.SequenceEqual([PenPhase.Cancel, PenPhase.Leave]) ||
                GetPrivateField<long>(viewer, "sentInputCount") != inputCount + 2 ||
                GetPrivateField<ViewerPenRouting>(viewer, "penRouting").SuppressedContact != 5)
                throw new InvalidOperationException("Disabling the input setting did not cancel and suppress its active pen stroke.");
            automation.Toggle();

            address.Text = "second.example.invalid";
            InvokePrivate(viewer, "UpdateSessionControls");
            if (toggle.IsOn) throw new InvalidOperationException("The pen preference leaked to a second host.");
            address.Text = "alias.example.invalid";
            InvokePrivate(viewer, "UpdateSessionControls");
            if (!toggle.IsOn) throw new InvalidOperationException("The paired device's address alias lost its pen preference.");
            client.Forget("alias.example.invalid", 7455);
            InvokePrivate(viewer, "UpdateSessionControls");
            if (toggle.IsOn || toggle.IsEnabled) throw new InvalidOperationException("Forgetting the active address retained its pen preference.");
            address.Text = "example.invalid";
            InvokePrivate(viewer, "UpdateSessionControls");

            var control = GetPrivateField<ToggleSwitch>(viewer, "controlHost");
            control.IsOn = false;
            if (toggle.IsEnabled) throw new InvalidOperationException("View-only mode left the pen setting enabled.");
            control.IsOn = true;
            ApplyCatalog(viewer, stock with { Locked = true });
            if (toggle.IsEnabled) throw new InvalidOperationException("A locked host left the pen setting enabled.");
            ApplyCatalog(viewer, stock with { Pencil = null });
            if (toggle.Visibility != Visibility.Collapsed || row.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("A legacy host exposes unsupported pen controls.");
            await RenderAsync(surface, 420, 720, Path.Combine(output, "viewer-pen-unsupported.png"));
            ApplyCatalog(viewer, stock with { HostPlatform = "windows" });
            if (toggle.Visibility != Visibility.Visible || !toggle.IsEnabled || !toggle.IsOn)
                throw new InvalidOperationException("A Windows pen host did not restore the saved setting.");
            InvokePrivate(viewer, "ClearView");
            if (toggle.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Disconnect left the pen setting visible.");
            Console.WriteLine("PASS hidden pen setting layout, automation, default-off stock and Windows capability, unsupported peer hiding, per-host persistence, view-only and lock gating, cancellation and disconnect.");
        }
        finally
        {
            SetPrivateField(viewer, "outbound", null);
            SetPrivateField(viewer, "session", null);
            viewer.Content = original;
            viewer.Close();
        }
    }
}
